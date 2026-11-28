param(
    [string]$VisualStudioRoot = $env:VSINSTALLDIR,
    [switch]$IncludeX86,
    [string]$ArtifactsDirectory
)
$ErrorActionPreference = 'Stop'
$workspace = Split-Path $PSScriptRoot -Parent
if ([string]::IsNullOrWhiteSpace($VisualStudioRoot)) {
    $vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio/Installer/vswhere.exe'
    if (-not (Test-Path -LiteralPath $vswhere)) {
        throw 'Specify -VisualStudioRoot or run from a Visual Studio Developer PowerShell.'
    }
    $VisualStudioRoot = & $vswhere -latest -products '*' -requires Microsoft.Component.MSBuild -property installationPath
    if ($LASTEXITCODE -ne 0 -or [string]::IsNullOrWhiteSpace($VisualStudioRoot)) {
        throw 'No Visual Studio installation with MSBuild was found. Specify -VisualStudioRoot.'
    }
}
$msbuild = Join-Path $VisualStudioRoot 'MSBuild/Current/Bin/MSBuild.exe'
$vcVersion = (Get-Content -LiteralPath (Join-Path $VisualStudioRoot 'VC/Auxiliary/Build/Microsoft.VCToolsVersion.default.txt') -Encoding UTF8 -Raw).Trim()
$vcRoot = Join-Path $VisualStudioRoot "VC/Tools/MSVC/$vcVersion"
$sdkRoot = (Get-ItemProperty 'HKLM:/SOFTWARE/Microsoft/Windows Kits/Installed Roots').KitsRoot10
$sdkVersion = Get-ChildItem (Join-Path $sdkRoot 'Include') -Directory |
    Where-Object Name -Match '^10\.' | Sort-Object { [version]$_.Name } -Descending | Select-Object -First 1 -ExpandProperty Name
Push-Location $workspace
try {
    $outputArguments = @()
    $harnessPath = Join-Path $workspace 'verification/DebuggerSmoke/bin/Release/net10.0-windows/DebuggerSmoke.dll'
    if ($ArtifactsDirectory) {
        $absoluteOutput = [IO.Path]::GetFullPath($ArtifactsDirectory, $workspace).TrimEnd('\','/') + '/'
        $outputArguments = @("/p:OutDir=$absoluteOutput")
        $harnessPath = Join-Path $absoluteOutput 'DebuggerSmoke.dll'
    }
    & $msbuild DogeDebugger.sln /restore /m /t:Build /p:Configuration=Release /p:Platform=x64 @outputArguments /v:minimal /nologo
    if ($LASTEXITCODE -ne 0) { throw 'Release x64 build failed.' }
    & $msbuild verification/DebuggerSmoke/DebuggerSmoke.csproj /restore /t:Build /p:Configuration=Release @outputArguments /v:minimal /nologo
    if ($LASTEXITCODE -ne 0) { throw 'Verification harness build failed.' }
    $architectures = if ($IncludeX86) { @('x64','x86') } else { @('x64') }
    foreach ($architecture in $architectures) {
        $output = "verification/NativeFixture/fixture-$architecture"
        & "$vcRoot/bin/Hostx64/$architecture/cl.exe" /nologo /Zi /Od /MD /utf-8 `
            "/I$vcRoot/include" "/I$sdkRoot/Include/$sdkVersion/ucrt" `
            "/I$sdkRoot/Include/$sdkVersion/um" "/I$sdkRoot/Include/$sdkVersion/shared" `
            verification/NativeFixture/fixture.c "/Fe$output.exe" "/Fo$output.obj" "/Fd$output.pdb" `
            /link /DEBUG /INCREMENTAL:NO "/LIBPATH:$vcRoot/lib/$architecture" `
            "/LIBPATH:$sdkRoot/Lib/$sdkVersion/ucrt/$architecture" "/LIBPATH:$sdkRoot/Lib/$sdkVersion/um/$architecture" kernel32.lib
        if ($LASTEXITCODE -ne 0) { throw "Native fixture build failed: $architecture" }
        & dotnet $harnessPath "$output.exe"
        if ($LASTEXITCODE -ne 0) { throw "Debugger verification failed: $architecture" }
    }
}
finally { Pop-Location }
