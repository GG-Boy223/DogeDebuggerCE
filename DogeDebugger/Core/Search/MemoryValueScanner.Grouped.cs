using System.Diagnostics;
using DogeDebugger.Core.Process;

namespace DogeDebugger.Core.Search;

public sealed partial class MemoryValueScanner
{
    private delegate bool GroupSink(ulong address, ReadOnlySpan<byte> previous, ReadOnlySpan<byte> current);
    private static GroupScanPattern CompileGroup(ITargetProcess process, MemoryValueScanOptions options)
    {
        if (options.Comparison != MemoryValueComparison.Exact || options.Percentage)
            throw new NotSupportedException("分组扫描使用分组表达式匹配，不接受增减、百分比或未知值比较。");
        var pattern = GroupScanPattern.Parse(options.Value, process.Is64Bit ? 8 : 4);
        // All callers own an options snapshot. Group BA is authoritative;
        // stale ordinary fast-scan fields must neither filter nor reject it.
        options.Alignment = pattern.BlockAlignment; options.AddressSuffix = null;
        return pattern;
    }
    private MemoryValueScanResult InitialGroupScan(ITargetProcess process, MemoryValueScanOptions options, CancellationToken token)
    {
        var pattern = CompileGroup(process, options);
        List<MemoryValueMatch> matches = []; bool truncated = false;
        ulong scanned = ScanGroups(process, options, pattern, (address, previous, current) =>
        {
            matches.Add(GroupScanSnapshot.Match(address, pattern, current, pattern, previous));
            truncated = matches.Count >= options.MaximumResults; return !truncated;
        }, null, token);
        return new() { Matches = matches, ScannedBytes = scanned, Truncated = truncated };
    }
    private MemoryScanGeneration InitialGroupDiskScan(ITargetProcess process, MemoryValueScanOptions options, Guid identity,
        DiskScanSettings settings, IProgress<MemoryScanProgress>? progress, CancellationToken token)
    {
        var pattern = CompileGroup(process, options);
        MemoryScanGeneration result = new(options, identity, process.ProcessId, false, settings, pattern);
        try
        {
            result.ScannedBytes = ScanGroups(process, options, pattern, (address, previous, current) =>
            { result.AppendVariable(address, previous, current); return true; }, progress, token);
            token.ThrowIfCancellationRequested(); result.Seal(); token.ThrowIfCancellationRequested(); return result;
        }
        catch { result.Dispose(); throw; }
    }
    private ulong ScanGroups(ITargetProcess process, MemoryValueScanOptions options, GroupScanPattern pattern,
        GroupSink sink, IProgress<MemoryScanProgress>? progress, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        GroupPointerMap? pointers = pattern.RequiresPointerMap ? new(_regions.Enumerate(process)) : null;
        var ranges = ScanRanges(process, options, token).ToArray();
        var filter = MemoryScanAddressFilter.Aligned((uint)pattern.BlockAlignment);
        int width = pattern.BlockSize; byte[] buffer = new byte[ChunkSize + width - 1], payload = new byte[pattern.PayloadSize];
        int[] offsets = new int[pattern.Elements.Length];
        ulong scanned = 0, total = 0, completed = 0; long matches = 0;
        foreach (var range in ranges) total = checked(total + range.End - range.Start);
        Stopwatch report = Stopwatch.StartNew(); progress?.Report(new("分组扫描", 0, total, 0));
        foreach (var range in ranges)
        {
            for (ulong cursor = range.Start; cursor < range.End;)
            {
                token.ThrowIfCancellationRequested();
                if (!filter.TryNext(cursor, range.End, out ulong next)) { completed += range.End - cursor; break; }
                completed += next - cursor; cursor = next;
                var window = MemoryScanWindow.Create(range.End - cursor, ChunkSize, width);
                int read = ReadScanWindow(process, cursor, buffer.AsSpan(0, window.ReadLength)); scanned += (uint)read;
                int candidates = window.CandidateCount(read, width);
                for (int offset = filter.FirstOffset(cursor, candidates); offset < candidates; offset = filter.NextOffset(offset, candidates))
                {
                    token.ThrowIfCancellationRequested();
                    var block = buffer.AsSpan(offset, width);
                    if (pattern.TryMatch(block, offsets, pointers, token))
                    {
                        GroupScanSnapshot.Encode(pattern, offsets, block, payload); matches++;
                        if (!sink(cursor + (uint)offset, payload, payload)) return scanned;
                    }
                    if (report.ElapsedMilliseconds >= 100)
                    { progress?.Report(new("分组扫描", completed + (uint)offset, total, matches)); report.Restart(); }
                }
                uint advance = (uint)window.Advance(read, width, cursor); cursor += advance; completed += advance;
                if (report.ElapsedMilliseconds >= 100) { progress?.Report(new("分组扫描", completed, total, matches)); report.Restart(); }
            }
        }
        progress?.Report(new("完成", total, total, matches)); return scanned;
    }
    private MemoryValueScanResult NextGroupScan(ITargetProcess process, IReadOnlyList<MemoryValueMatch> previous,
        MemoryValueScanOptions options, CancellationToken token)
    {
        if (previous.Any(row => row.Kind != MemoryValueKind.Grouped || row.Group is null))
            throw new InvalidOperationException("分组复扫需要包含元素偏移的分组结果。");
        var pattern = CompileGroup(process, options);
        var previousPattern = previous.Count == 0 ? pattern : previous[0].Group!.Pattern;
        if (previous.Any(row => row.Group!.Pattern.Source != previousPattern.Source || row.Group.Pattern.PointerSize != previousPattern.PointerSize))
            throw new InvalidOperationException("不能混合不同分组表达式的结果进行一次复扫。");
        List<MemoryValueMatch> matches = []; bool truncated = false;
        var rows = previous.Select(row => new StoredByteValue(row.Address, row.CurrentBytes, row.CurrentBytes));
        ulong scanned = RefineGroups(process, rows, previous.Count, pattern, options, (address, before, current) =>
        {
            matches.Add(GroupScanSnapshot.Match(address, pattern, current, previousPattern, before));
            truncated = matches.Count >= options.MaximumResults; return !truncated;
        }, null, token);
        return new() { Matches = matches, ScannedBytes = scanned, Truncated = truncated };
    }
    private MemoryScanGeneration NextGroupDiskScan(ITargetProcess process, MemoryScanGeneration previous,
        MemoryValueScanOptions options, Guid identity, DiskScanSettings settings, IProgress<MemoryScanProgress>? progress, CancellationToken token)
    {
        var pattern = CompileGroup(process, options);
        if (pattern.PointerSize != previous.GroupPattern!.PointerSize) throw new InvalidOperationException("分组目标指针宽度已改变。");
        MemoryScanGeneration result = new(options, identity, process.ProcessId, false, settings, pattern, previous.GroupPattern);
        try
        {
            result.ScannedBytes = RefineGroups(process, previous.EnumerateVariable(0, long.MaxValue, token), previous.Count,
                pattern, options, (address, before, current) => { result.AppendVariable(address, before, current); return true; }, progress, token);
            token.ThrowIfCancellationRequested(); result.Seal(); token.ThrowIfCancellationRequested(); return result;
        }
        catch { result.Dispose(); throw; }
    }
    private ulong RefineGroups(ITargetProcess process, IEnumerable<StoredByteValue> previous, long count, GroupScanPattern pattern,
        MemoryValueScanOptions options, GroupSink sink, IProgress<MemoryScanProgress>? progress, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        GroupPointerMap? pointers = pattern.RequiresPointerMap ? new(_regions.Enumerate(process)) : null;
        byte[] cache = new byte[Math.Max(65536, pattern.BlockSize)], payload = new byte[pattern.PayloadSize];
        int[] offsets = new int[pattern.Elements.Length];
        ulong scanned = 0, cacheAddress = 0, attemptedEnd = 0; int cacheRead = 0; long completed = 0, matches = 0;
        Stopwatch report = Stopwatch.StartNew(); progress?.Report(new("筛选分组起点", 0, (ulong)count, 0));
        foreach (var candidate in previous)
        {
            token.ThrowIfCancellationRequested(); completed++;
            if (!FitsScanRange(candidate.Address, pattern.BlockSize, options)) continue;
            bool covered = candidate.Address >= cacheAddress && candidate.Address - cacheAddress <= (uint)cacheRead &&
                (uint)pattern.BlockSize <= (uint)cacheRead - (candidate.Address - cacheAddress);
            if (!covered && (cacheRead != 0 || candidate.Address < cacheAddress || candidate.Address >= attemptedEnd))
            {
                cacheAddress = candidate.Address;
                int readSize = (int)Math.Min((ulong)cache.Length, options.EndAddress - cacheAddress);
                cacheRead = ReadScanWindow(process, cacheAddress, cache.AsSpan(0, readSize)); scanned += (uint)cacheRead;
                if (cacheRead > 0 && cacheRead < pattern.BlockSize)
                { cacheRead = process.ReadBytesPartial(cacheAddress, cache.AsSpan(0, pattern.BlockSize)); scanned += (uint)cacheRead; }
                uint advance = cacheRead > 0 ? (uint)cacheRead : (uint)(Environment.SystemPageSize - (int)(cacheAddress % (uint)Environment.SystemPageSize));
                attemptedEnd = cacheAddress > ulong.MaxValue - advance ? options.EndAddress : Math.Min(options.EndAddress, cacheAddress + advance);
            }
            ulong offset = candidate.Address - cacheAddress;
            if (offset <= (uint)cacheRead && (uint)pattern.BlockSize <= (uint)cacheRead - offset)
            {
                var block = cache.AsSpan((int)offset, pattern.BlockSize);
                if (pattern.TryMatch(block, offsets, pointers, token))
                {
                    GroupScanSnapshot.Encode(pattern, offsets, block, payload); matches++;
                    if (!sink(candidate.Address, candidate.Current.Span, payload)) return scanned;
                }
            }
            if (report.ElapsedMilliseconds >= 100) { progress?.Report(new("筛选分组起点", (ulong)completed, (ulong)count, matches)); report.Restart(); }
        }
        progress?.Report(new("完成", (ulong)count, (ulong)count, matches)); return scanned;
    }
}
