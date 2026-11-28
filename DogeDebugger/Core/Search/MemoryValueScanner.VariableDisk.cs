using System.Diagnostics;
using DogeDebugger.Core.Process;

namespace DogeDebugger.Core.Search;

public sealed partial class MemoryValueScanner
{
    private MemoryScanGeneration InitialVariableDiskScan(ITargetProcess process, MemoryValueScanOptions options, Guid identity,
        DiskScanSettings settings, IProgress<MemoryScanProgress>? progress, CancellationToken token)
    {
        MemoryByteScanPredicate predicate = new(options, initial: true);
        int width = predicate.RequestedWidth!.Value;
        var filter = MemoryScanAddressFilter.FromOptions(options);
        MemoryScanGeneration result = new(options, identity, process.ProcessId, false, settings);
        try
        {
            var ranges = ScanRanges(process, options, token).ToArray();
            ulong total = 0, completed = 0;
            foreach (var range in ranges) total = checked(total + range.End - range.Start);
            byte[] buffer = new byte[checked(ChunkSize + width - 1)];
            Stopwatch report = Stopwatch.StartNew();
            progress?.Report(new("扫描并保存字节结果", 0, total, 0));
            foreach (var range in ranges)
            {
                for (ulong cursor = range.Start; cursor < range.End;)
                {
                    token.ThrowIfCancellationRequested();
                    if (!filter.TryNext(cursor, range.End, out ulong next)) { completed += range.End - cursor; break; }
                    completed += next - cursor; cursor = next;
                    var window = MemoryScanWindow.Create(range.End - cursor, ChunkSize, width);
                    int read = ReadScanWindow(process, cursor, buffer.AsSpan(0, window.ReadLength)); result.ScannedBytes += (uint)read;
                    int candidates = window.CandidateCount(read, width), iterations = 0;
                    for (int offset = filter.FirstOffset(cursor, candidates); offset < candidates; offset = filter.NextOffset(offset, candidates))
                    {
                        if ((iterations++ & 255) == 0) token.ThrowIfCancellationRequested();
                        if (predicate.CanSearchPattern)
                        {
                            int found = predicate.IndexOf(buffer.AsSpan(offset, candidates - offset + width - 1));
                            if (found < 0) break;
                            offset += found;
                            if (!filter.Matches(cursor + (uint)offset))
                            {
                                // The for increment must not skip the next legal start.
                                int aligned = filter.FirstOffset(cursor, candidates, offset + 1);
                                if (aligned >= candidates) break;
                                offset = aligned;
                                if (!predicate.Matches(buffer.AsSpan(offset, width))) continue;
                            }
                        }
                        else if (!predicate.Matches(buffer.AsSpan(offset, width))) continue;
                        result.AppendVariable(cursor + (uint)offset, buffer.AsSpan(offset, width), buffer.AsSpan(offset, width));
                    }
                    uint advance = (uint)window.Advance(read, width, cursor); cursor += advance; completed += advance;
                    if (report.ElapsedMilliseconds >= 100) { progress?.Report(new("扫描并保存字节结果", completed, total, result.Count)); report.Restart(); }
                }
            }
            token.ThrowIfCancellationRequested(); result.Seal();
            progress?.Report(new("完成", total, total, result.Count)); token.ThrowIfCancellationRequested(); return result;
        }
        catch { result.Dispose(); throw; }
    }
    private MemoryScanGeneration NextVariableDiskScan(ITargetProcess process, MemoryScanGeneration previous, MemoryScanGeneration.ReferenceReader? reference,
        MemoryValueScanOptions options,
        Guid identity, DiskScanSettings settings, IProgress<MemoryScanProgress>? progress, CancellationToken token)
    {
        MemoryByteScanPredicate predicate = new(options, initial: false);
        if (previous.StringFormat != predicate.StringFormat)
            throw new InvalidOperationException("字符串编码或终止符模式已改变，请开始新的搜索。");
        MemoryScanGeneration result = new(options, identity, process.ProcessId, false, settings);
        try
        {
            byte[] cache = new byte[65536]; ulong cacheAddress = 0, attemptedEnd = 0; int cacheRead = 0;
            long completed = 0; Stopwatch report = Stopwatch.StartNew();
            progress?.Report(new("筛选完整字节基线", 0, (ulong)previous.Count, 0));
            foreach (var candidate in previous.EnumerateVariable(0, long.MaxValue, token))
            {
                token.ThrowIfCancellationRequested(); completed++;
                int width = predicate.RequestedWidth ?? candidate.Current.Length;
                if (FitsScanRange(candidate.Address, width, options))
                {
                    if (cache.Length < width) { cache = new byte[width]; cacheRead = 0; attemptedEnd = 0; }
                    bool covered = candidate.Address >= cacheAddress && candidate.Address - cacheAddress <= (uint)cacheRead &&
                        (uint)width <= (uint)cacheRead - (candidate.Address - cacheAddress);
                    if (!covered && (cacheRead != 0 || candidate.Address < cacheAddress || candidate.Address >= attemptedEnd))
                    {
                        cacheAddress = candidate.Address;
                        int size = (int)Math.Min((ulong)cache.Length, options.EndAddress - cacheAddress);
                        cacheRead = ReadScanWindow(process, cacheAddress, cache.AsSpan(0, size)); result.ScannedBytes += (uint)cacheRead;
                        if (cacheRead > 0 && cacheRead < width)
                        { cacheRead = process.ReadBytesPartial(cacheAddress, cache.AsSpan(0, width)); result.ScannedBytes += (uint)cacheRead; }
                        uint advance = cacheRead > 0 ? (uint)cacheRead : (uint)(Environment.SystemPageSize - (int)(cacheAddress % (uint)Environment.SystemPageSize));
                        attemptedEnd = cacheAddress > ulong.MaxValue - advance ? options.EndAddress : Math.Min(options.EndAddress, cacheAddress + advance);
                    }
                    ulong offset = candidate.Address - cacheAddress;
                    if (offset <= (uint)cacheRead && (uint)width <= (uint)cacheRead - offset)
                    {
                        var current = cache.AsSpan((int)offset, width);
                        var before = reference is null ? candidate.Current.Span : reference.Read(candidate.Address, options.Kind, token);
                        if (predicate.Matches(current, before))
                            result.AppendVariable(candidate.Address, before, current);
                    }
                }
                if (report.ElapsedMilliseconds >= 100) { progress?.Report(new("筛选完整字节基线", (ulong)completed, (ulong)previous.Count, result.Count)); report.Restart(); }
            }
            token.ThrowIfCancellationRequested(); result.Seal();
            progress?.Report(new("完成", (ulong)previous.Count, (ulong)previous.Count, result.Count)); token.ThrowIfCancellationRequested(); return result;
        }
        catch { result.Dispose(); throw; }
    }
}
