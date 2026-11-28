using System.Diagnostics;
using System.Numerics;
using DogeDebugger.Core.Process;

namespace DogeDebugger.Core.Search;

public sealed partial class MemoryValueScanner
{
    private delegate bool BitSink(ulong address, int start, ReadOnlySpan<byte> previous, ReadOnlySpan<byte> current);
    private static MemoryBitPattern CompileBits(MemoryValueScanOptions options)
    {
        if (options.Comparison != MemoryValueComparison.Exact || options.Percentage)
            throw new NotSupportedException("位扫描支持精确位串（含通配符）匹配；不使用未知值、增减或历史值比较。");
        return MemoryBitPattern.Parse(options.Value, options.BinaryStringAsDecimal);
    }
    private MemoryValueScanResult InitialBitScan(ITargetProcess process, MemoryValueScanOptions options, CancellationToken token)
    {
        token.ThrowIfCancellationRequested(); var pattern = CompileBits(options);
        List<MemoryValueMatch> matches = []; bool truncated = false;
        ulong scanned = ScanBits(process, options, pattern, (address, start, before, current) =>
        {
            matches.Add(MemoryBitScanFormat.Match(address, start, pattern.Format, current, pattern.Format, before));
            truncated = matches.Count >= options.MaximumResults; return !truncated;
        }, null, token);
        return new() { Matches = matches, Truncated = truncated, ScannedBytes = scanned };
    }
    private MemoryScanGeneration InitialBitDiskScan(ITargetProcess process, MemoryValueScanOptions options, Guid identity,
        DiskScanSettings settings, IProgress<MemoryScanProgress>? progress, CancellationToken token)
    {
        token.ThrowIfCancellationRequested(); var pattern = CompileBits(options);
        MemoryScanGeneration result = new(options, identity, process.ProcessId, false, settings, bitFormat: pattern.Format);
        try
        {
            result.ScannedBytes = ScanBits(process, options, pattern, (address, start, before, current) =>
            { result.AppendVariable(address, before, current, start); return true; }, progress, token);
            token.ThrowIfCancellationRequested(); result.Seal(); token.ThrowIfCancellationRequested(); return result;
        }
        catch { result.Dispose(); throw; }
    }
    private ulong ScanBits(ITargetProcess process, MemoryValueScanOptions options, MemoryBitPattern pattern, BitSink sink,
        IProgress<MemoryScanProgress>? progress, CancellationToken token)
    {
        var ranges = ScanRanges(process, options, token).ToArray();
        var filter = MemoryScanAddressFilter.FromOptions(options);
        byte[] buffer = new byte[ChunkSize + pattern.MaximumBytes - 1];
        ulong scanned = 0, completed = 0, total = 0; long matches = 0;
        foreach (var range in ranges) total = checked(total + range.End - range.Start);
        Stopwatch report = Stopwatch.StartNew(); progress?.Report(new("扫描位位置", 0, total, 0));
        foreach (var range in ranges)
        {
            for (ulong cursor = range.Start; cursor < range.End;)
            {
                token.ThrowIfCancellationRequested();
                if (!filter.TryNext(cursor, range.End, out ulong next)) { completed += range.End - cursor; break; }
                completed += next - cursor; cursor = next;
                var window = MemoryScanWindow.Create(range.End - cursor, ChunkSize, pattern.MaximumBytes);
                int read = ReadScanWindow(process, cursor, buffer.AsSpan(0, window.ReadLength)); scanned += (uint)read;
                int candidates = window.CandidateCount(read, pattern.MinimumBytes), iteration = 0;
                for (int offset = filter.FirstOffset(cursor, candidates); offset < candidates; offset = filter.NextOffset(offset, candidates))
                {
                    if ((iteration++ & 255) == 0) token.ThrowIfCancellationRequested();
                    var bytes = buffer.AsSpan(offset, Math.Min(pattern.MaximumBytes, read - offset));
                    uint matching = pattern.MatchingStartBits(bytes, token);
                    while (matching != 0)
                    {
                        int start = BitOperations.TrailingZeroCount(matching); matching &= matching - 1;
                        var value = bytes[..pattern.Format.ByteCount(start)]; matches++;
                        if (!sink(cursor + (uint)offset, start, value, value)) return scanned;
                    }
                    if (report.ElapsedMilliseconds >= 100) { progress?.Report(new("扫描位位置", completed + (uint)offset, total, matches)); report.Restart(); }
                }
                uint advance = (uint)window.Advance(read, pattern.MinimumBytes, cursor); cursor += advance; completed += advance;
            }
        }
        progress?.Report(new("完成", total, total, matches)); return scanned;
    }
    private MemoryValueScanResult NextBitScan(ITargetProcess process, IReadOnlyList<MemoryValueMatch> previous,
        MemoryValueScanOptions options, CancellationToken token)
    {
        token.ThrowIfCancellationRequested(); var pattern = CompileBits(options);
        if (previous.Any(row => row.Kind != MemoryValueKind.Binary || row.BitFormat is null || (uint)row.BitStart > 7))
            throw new InvalidOperationException("位复扫需要包含起始位及位宽的扫描结果。");
        var previousFormat = previous.Count == 0 ? pattern.Format : previous[0].BitFormat!;
        if (previous.Any(row => row.BitFormat != previousFormat || row.CurrentBytes.Length != previousFormat.ByteCount(row.BitStart)))
            throw new InvalidOperationException("不能混用不同位宽或损坏的位扫描结果。");
        List<MemoryValueMatch> matches = []; bool truncated = false;
        var rows = previous.Select(row => new StoredByteValue(row.Address, row.CurrentBytes, row.CurrentBytes, row.BitStart));
        ulong scanned = RefineBits(process, rows, previous.Count, options, pattern, (address, start, before, current) =>
        {
            matches.Add(MemoryBitScanFormat.Match(address, start, pattern.Format, current, previousFormat, before));
            truncated = matches.Count >= options.MaximumResults; return !truncated;
        }, null, token);
        return new() { Matches = matches, Truncated = truncated, ScannedBytes = scanned };
    }
    private MemoryScanGeneration NextBitDiskScan(ITargetProcess process, MemoryScanGeneration previous, MemoryValueScanOptions options,
        Guid identity, DiskScanSettings settings, IProgress<MemoryScanProgress>? progress, CancellationToken token)
    {
        token.ThrowIfCancellationRequested(); var pattern = CompileBits(options);
        MemoryScanGeneration result = new(options, identity, process.ProcessId, false, settings,
            bitFormat: pattern.Format, previousBitFormat: previous.BitFormat);
        try
        {
            result.ScannedBytes = RefineBits(process, previous.EnumerateVariable(0, long.MaxValue, token), previous.Count, options, pattern,
                (address, start, before, current) => { result.AppendVariable(address, before, current, start); return true; }, progress, token);
            token.ThrowIfCancellationRequested(); result.Seal(); token.ThrowIfCancellationRequested(); return result;
        }
        catch { result.Dispose(); throw; }
    }
    private static ulong RefineBits(ITargetProcess process, IEnumerable<StoredByteValue> previous, long count,
        MemoryValueScanOptions options, MemoryBitPattern pattern, BitSink sink, IProgress<MemoryScanProgress>? progress, CancellationToken token)
    {
        byte[] cache = new byte[Math.Max(65536, pattern.MaximumBytes)];
        ulong cacheAddress = 0, attemptedEnd = 0, scanned = 0; int cacheRead = 0;
        long completed = 0, matches = 0; Stopwatch report = Stopwatch.StartNew();
        progress?.Report(new("筛选原有位位置", 0, (ulong)count, 0));
        foreach (var candidate in previous)
        {
            token.ThrowIfCancellationRequested(); completed++;
            int width = pattern.Format.ByteCount(candidate.BitStart);
            if (FitsScanRange(candidate.Address, width, options))
            {
                bool covered = candidate.Address >= cacheAddress && candidate.Address - cacheAddress <= (uint)cacheRead &&
                    (uint)width <= (uint)cacheRead - (candidate.Address - cacheAddress);
                if (!covered && (cacheRead != 0 || candidate.Address < cacheAddress || candidate.Address >= attemptedEnd))
                {
                    cacheAddress = candidate.Address;
                    int size = (int)Math.Min((ulong)cache.Length, options.EndAddress - cacheAddress);
                    cacheRead = ReadScanWindow(process, cacheAddress, cache.AsSpan(0, size)); scanned += (uint)cacheRead;
                    if (cacheRead > 0 && cacheRead < width)
                    { cacheRead = process.ReadBytesPartial(cacheAddress, cache.AsSpan(0, width)); scanned += (uint)cacheRead; }
                    uint advance = cacheRead > 0 ? (uint)cacheRead : (uint)(Environment.SystemPageSize - (int)(cacheAddress % (uint)Environment.SystemPageSize));
                    attemptedEnd = cacheAddress > ulong.MaxValue - advance ? options.EndAddress : Math.Min(options.EndAddress, cacheAddress + advance);
                }
                ulong offset = candidate.Address - cacheAddress;
                if (offset <= (uint)cacheRead && (uint)width <= (uint)cacheRead - offset)
                {
                    var bytes = cache.AsSpan((int)offset, width);
                    if (pattern.Matches(bytes, candidate.BitStart, token))
                    { matches++; if (!sink(candidate.Address, candidate.BitStart, candidate.Current.Span, bytes)) return scanned; }
                }
            }
            if (report.ElapsedMilliseconds >= 100) { progress?.Report(new("筛选原有位位置", (ulong)completed, (ulong)count, matches)); report.Restart(); }
        }
        progress?.Report(new("完成", (ulong)count, (ulong)count, matches)); return scanned;
    }
}
