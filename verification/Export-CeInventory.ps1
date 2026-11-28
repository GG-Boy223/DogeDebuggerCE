param(
    [string]$ReferenceRoot = $env:CE_SOURCE_ROOT,
    [string]$OutputPath = (Join-Path (Split-Path $PSScriptRoot -Parent) 'docs/ce-source-inventory.json')
)
$ErrorActionPreference = 'Stop'
if ([string]::IsNullOrWhiteSpace($ReferenceRoot)) {
    throw 'Specify -ReferenceRoot or set CE_SOURCE_ROOT to the CE source directory.'
}
$ReferenceRoot = (Resolve-Path -LiteralPath $ReferenceRoot).Path
if (-not (Test-Path -LiteralPath (Join-Path $ReferenceRoot 'Cheat Engine/contexthandler.pas'))) {
    throw 'The reference root must contain Cheat Engine/contexthandler.pas.'
}
$commit = $null
if (Test-Path -LiteralPath (Join-Path $ReferenceRoot '.git')) {
    $commit = & git -C $ReferenceRoot rev-parse HEAD
    if ($LASTEXITCODE -ne 0) { throw 'Cannot identify the CE reference commit.' }
}
$previous = $null
$previousFiles = @{}
if (Test-Path -LiteralPath $OutputPath) {
    $previous = Get-Content -LiteralPath $OutputPath -Encoding UTF8 -Raw | ConvertFrom-Json
    foreach ($file in $previous.files) { $previousFiles[$file.path] = $file }
}
$extensions = @('.pas', '.lfm', '.lpr', '.inc', '.lua', '.c', '.cpp', '.h', '.hpp', '.asm', '.s', '.cs', '.dfm', '.frm', '.rc')
$paths = @(& rg --files --hidden --no-ignore (Join-Path $ReferenceRoot 'Cheat Engine') (Join-Path $ReferenceRoot 'lua'))
if ($LASTEXITCODE -ne 0) { throw 'Cannot enumerate CE source files.' }
$paths = @($paths | Where-Object { [IO.Path]::GetExtension($_).ToLowerInvariant() -in $extensions } |
    ForEach-Object { [IO.Path]::GetRelativePath($ReferenceRoot, $_).Replace('\', '/') })
[Array]::Sort($paths, [StringComparer]::Ordinal)
$utf8 = [Text.UTF8Encoding]::new($false, $true)
$snapshot = [Text.StringBuilder]::new()
$units = foreach ($path in $paths) {
    $absolute = Join-Path $ReferenceRoot $path
    $bytes = [IO.File]::ReadAllBytes($absolute)
    $hash = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($bytes)).ToLowerInvariant()
    $null = $snapshot.Append($path).Append([char]0).Append($hash).Append("`n")
    $source = $null
    $encoding = 'UTF-8'
    try {
        $source = $utf8.GetString($bytes)
        if ($source.Contains([char]0xFFFD)) { $source = $null; $encoding = 'requires-review' }
        elseif ($bytes.Length -ge 3 -and $bytes[0] -eq 239 -and $bytes[1] -eq 187 -and $bytes[2] -eq 191) { $encoding = 'UTF-8 BOM' }
    }
    catch [Text.DecoderFallbackException] { $encoding = 'requires-review' }
    $old = $previousFiles[$path]
    $entry = [ordered]@{
        path = $path
        sha256 = $hash
        encoding = $encoding
        status = if ($old -and $old.sha256 -eq $hash) { $old.status } else { 'unreviewed' }
        callableDeclarations = $null
    }
    if ($source -and [IO.Path]::GetExtension($path) -in @('.pas', '.lpr', '.inc')) {
        $lines = $source.Split("`n")
        $entry.callableDeclarations = @(for ($line = 0; $line -lt $lines.Length; $line++) {
            if ($lines[$line] -match '^\s*(?:class\s+)?(?:function|procedure|constructor|destructor)\s+([^\r\n;]+)') {
                [ordered]@{signature=$Matches[1].Trim();line=$line+1}
            }
        })
    }
    if ($old) {
        # Preserve review evidence only for identical bytes; changed sources
        # retain the prior review as history and require review again.
        if ($old.sha256 -eq $hash) {
            foreach ($property in $old.PSObject.Properties) {
                if (-not $entry.Contains($property.Name)) { $entry[$property.Name] = $property.Value }
            }
        }
        if ($old.sha256 -ne $hash -and $old.status -ne 'unreviewed') {
            $entry.previousReview = $old
        }
    }
    $entry
}
$document = [ordered]@{
    referenceKind = if ($commit) { 'git-checkout' } else { 'directory-snapshot' }
    referenceCommit = $commit
    sourceSnapshotSha256 = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($utf8.GetBytes($snapshot.ToString()))).ToLowerInvariant()
    scope = 'Cheat Engine and lua source inventory; local non-driver implementation; network/GDB/ceserver and Unreal deferred'
    files = @($units)
}
[IO.File]::WriteAllText($OutputPath, ($document | ConvertTo-Json -Depth 16), [Text.UTF8Encoding]::new($false))
"Indexed $(@($units).Count) source files; snapshot $($document.sourceSnapshotSha256)."
"$(@($units | Where-Object encoding -EQ 'requires-review').Count) files require encoding review; no declarations were parsed from them."
