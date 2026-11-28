using System.Diagnostics;
using DogeDebugger.Core.Process;

namespace DogeDebugger.Core.Search;

public sealed partial class MemoryValueScanner
{
    private delegate bool CustomSink(ulong address, ReadOnlySpan<byte> before, ReadOnlySpan<byte> current);
    private MemoryScanGeneration InitialCustomDiskScan(ITargetProcess process, MemoryValueScanOptions options, Guid identity,
        DiskScanSettings settings, IProgress<MemoryScanProgress>? progress, CancellationToken token)
    {
        token.ThrowIfCancellationRequested(); MemoryCustomScanPredicate predicate = new(options, true);
        bool raw = options.Comparison == MemoryValueComparison.UnknownInitialValue;
        MemoryScanGeneration result = new(options, identity, process.ProcessId, raw, settings);
        try
        {
            result.ScannedBytes = ScanCustom(process, options, predicate, (address, before, current) =>
            { result.AppendVariable(address, before, current); return true; }, raw ? result : null, progress, token);
            token.ThrowIfCancellationRequested(); result.Seal(); token.ThrowIfCancellationRequested(); return result;
        }
        catch { result.Dispose(); throw; }
    }
    private MemoryValueScanResult InitialCustomScan(ITargetProcess process, MemoryValueScanOptions options, CancellationToken token)
    {
        MemoryCustomScanPredicate predicate = new(options, true); List<MemoryValueMatch> matches = []; bool truncated = false;
        ulong scanned = ScanCustom(process, options, predicate, (address, before, current) =>
        {
            matches.Add(predicate.Format.Match(address, before, false, current, false));
            truncated = matches.Count >= options.MaximumResults; return !truncated;
        }, null, null, token);
        return new() { Matches = matches, Truncated = truncated, ScannedBytes = scanned };
    }
    private ulong ScanCustom(ITargetProcess process, MemoryValueScanOptions options, MemoryCustomScanPredicate predicate,
        CustomSink sink, MemoryScanGeneration? raw, IProgress<MemoryScanProgress>? progress, CancellationToken token)
    {
        int width = predicate.Type.Info.ByteSize;
        byte[] buffer = new byte[ChunkSize + width - 1], logical = new byte[predicate.LogicalCapacity], payload = new byte[width + 1 + logical.Length];
        var ranges = ScanRanges(process, options, token).ToArray(); var filter = MemoryScanAddressFilter.FromOptions(options);
        ulong total = 0, scanned = 0, completed = 0; long matches = 0;
        foreach (var range in ranges) total = checked(total + range.End - range.Start);
        Stopwatch report = Stopwatch.StartNew(); progress?.Report(new("自定义类型扫描", 0, total, 0));
        foreach (var range in ranges)
        {
            for (ulong cursor = range.Start; cursor < range.End;)
            {
                token.ThrowIfCancellationRequested();
                if (!filter.TryNext(cursor, range.End, out ulong next)) { completed += range.End - cursor; break; }
                completed += next - cursor; cursor = next;
                var window = MemoryScanWindow.Create(range.End - cursor, ChunkSize, width);
                int read = ReadScanWindow(process, cursor, buffer.AsSpan(0, window.ReadLength)); scanned += (uint)read;
                if (raw is not null) { raw.AppendRaw(cursor, buffer.AsSpan(0, read), window.PrimaryLength); matches = raw.Count; }
                else
                {
                    int candidates = window.CandidateCount(read, width);
                    for (int offset = filter.FirstOffset(cursor, candidates); offset < candidates; offset = filter.NextOffset(offset, candidates))
                    {
                        token.ThrowIfCancellationRequested(); ulong address = cursor + (uint)offset;
                        bool unknown = options.Comparison == MemoryValueComparison.UnknownInitialValue;
                        int length = unknown ? 0 : predicate.Type.Decode(buffer.AsSpan(offset, width), address, logical);
                        if (unknown || predicate.Matches(logical.AsSpan(0, length), []))
                        {
                            int size = predicate.Format.Pack(buffer.AsSpan(offset, width), logical.AsSpan(0, length), !unknown, payload); matches++;
                            if (!sink(address, payload.AsSpan(0, size), payload.AsSpan(0, size))) return scanned;
                        }
                        if (report.ElapsedMilliseconds >= 100) { progress?.Report(new("自定义类型扫描", completed + (uint)offset, total, matches)); report.Restart(); }
                    }
                }
                uint advance = (uint)window.Advance(read, width, cursor); cursor += advance; completed += advance;
                if (report.ElapsedMilliseconds >= 100) { progress?.Report(new("自定义类型扫描", completed, total, matches)); report.Restart(); }
            }
        }
        progress?.Report(new("完成", total, total, matches)); return scanned;
    }
    private MemoryScanGeneration NextCustomDiskScan(ITargetProcess process, MemoryScanGeneration previous, MemoryScanGeneration? reference,
        MemoryValueScanOptions options, Guid identity, DiskScanSettings settings, IProgress<MemoryScanProgress>? progress, CancellationToken token)
    {
        MemoryCustomScanPredicate predicate = new(options, false);
        if (previous.CustomFormat != predicate.Format || reference is not null && reference.CustomFormat != predicate.Format)
            throw new InvalidOperationException("自定义类型的所属表、定义或版本已改变，请开始新的搜索。");
        using var reader = reference?.OpenReference();
        MemoryScanGeneration result = new(options, identity, process.ProcessId, false, settings);
        try
        {
            result.ScannedBytes = RefineCustom(process, previous.EnumerateCustom(0, long.MaxValue, token), previous.Count, options, predicate, reader,
                (address, before, current) => { result.AppendVariable(address, before, current); return true; }, progress, token);
            token.ThrowIfCancellationRequested(); result.Seal(); token.ThrowIfCancellationRequested(); return result;
        }
        catch { result.Dispose(); throw; }
    }
    private MemoryValueScanResult NextCustomScan(ITargetProcess process, IReadOnlyList<MemoryValueMatch> previous,
        MemoryValueScanOptions options, CancellationToken token)
    {
        MemoryCustomScanPredicate predicate = new(options, false);
        if (previous.Any(row => row.Kind != MemoryValueKind.Custom || row.CustomFormat != predicate.Format || row.CurrentBytes.Length != predicate.Type.Info.ByteSize))
            throw new InvalidOperationException("自定义复扫结果的类型、版本或字段宽度不一致。");
        List<MemoryValueMatch> matches = []; bool truncated = false;
        var rows = previous.Select(row => new StoredByteValue(row.Address, row.CustomPayload ?? row.CurrentBytes, row.CustomPayload ?? row.CurrentBytes));
        ulong scanned = RefineCustom(process, rows, previous.Count, options, predicate, null, (address, before, current) =>
        {
            matches.Add(predicate.Format.Match(address, before, false, current, false));
            truncated = matches.Count >= options.MaximumResults; return !truncated;
        }, null, token);
        return new() { Matches = matches, Truncated = truncated, ScannedBytes = scanned };
    }
    private static ulong RefineCustom(ITargetProcess process, IEnumerable<StoredByteValue> previous, long count,
        MemoryValueScanOptions options, MemoryCustomScanPredicate predicate, MemoryScanGeneration.ReferenceReader? reference,
        CustomSink sink, IProgress<MemoryScanProgress>? progress, CancellationToken token)
    {
        int width = predicate.Type.Info.ByteSize;
        byte[] cache = new byte[Math.Max(65536, width)], now = new byte[predicate.LogicalCapacity], old = new byte[now.Length];
        byte[] payload = new byte[width + 1 + now.Length], beforePayload = new byte[payload.Length];
        ulong scanned = 0, cacheAddress = 0, attemptedEnd = 0; int cacheRead = 0; long completed = 0, matches = 0;
        Stopwatch report = Stopwatch.StartNew(); progress?.Report(new("筛选自定义类型", 0, (ulong)count, 0));
        foreach (var candidate in previous)
        {
            token.ThrowIfCancellationRequested(); completed++;
            if (!FitsScanRange(candidate.Address, width, options)) continue;
            bool covered = candidate.Address >= cacheAddress && candidate.Address - cacheAddress <= (uint)cacheRead && (uint)width <= (uint)cacheRead - (candidate.Address - cacheAddress);
            if (!covered && (cacheRead != 0 || candidate.Address < cacheAddress || candidate.Address >= attemptedEnd))
            {
                cacheAddress = candidate.Address; int size = (int)Math.Min((ulong)cache.Length, options.EndAddress - cacheAddress);
                cacheRead = ReadScanWindow(process, cacheAddress, cache.AsSpan(0, size)); scanned += (uint)cacheRead;
                if (cacheRead > 0 && cacheRead < width) { cacheRead = process.ReadBytesPartial(cacheAddress, cache.AsSpan(0, width)); scanned += (uint)cacheRead; }
                uint advance = cacheRead > 0 ? (uint)cacheRead : (uint)(Environment.SystemPageSize - (int)(cacheAddress % (uint)Environment.SystemPageSize));
                attemptedEnd = cacheAddress > ulong.MaxValue - advance ? options.EndAddress : Math.Min(options.EndAddress, cacheAddress + advance);
            }
            ulong offset = candidate.Address - cacheAddress;
            if (offset <= (uint)cacheRead && (uint)width <= (uint)cacheRead - offset)
            {
                var bytes = cache.AsSpan((int)offset, width);
                var savedPayload = reference is null ? candidate.Current.Span : reference.Read(candidate.Address, MemoryValueKind.Custom, token);
                var previousBytes = predicate.Format.Raw(savedPayload);
                bool unknown = options.Comparison == MemoryValueComparison.UnknownInitialValue;
                int currentLength = unknown ? 0 : predicate.Type.Decode(bytes, candidate.Address, now);
                int oldLength = predicate.NeedsPrevious ? predicate.Type.Decode(previousBytes, candidate.Address, old) : 0;
                if (unknown || predicate.Matches(now.AsSpan(0, currentLength), old.AsSpan(0, oldLength), !bytes.SequenceEqual(previousBytes)))
                {
                    int currentSize = predicate.Format.Pack(bytes, now.AsSpan(0, currentLength), !unknown, payload);
                    int oldSize = predicate.Format.Pack(previousBytes, old.AsSpan(0, oldLength), predicate.NeedsPrevious, beforePayload);
                    // Absolute comparisons need not execute the old converter.
                    // Keep its captured value when available; raw snapshots stay explicit.
                    var historical = !predicate.NeedsPrevious && savedPayload.Length > width ? savedPayload : beforePayload.AsSpan(0, oldSize);
                    matches++; if (!sink(candidate.Address, historical, payload.AsSpan(0, currentSize))) return scanned;
                }
            }
            if (report.ElapsedMilliseconds >= 100) { progress?.Report(new("筛选自定义类型", (ulong)completed, (ulong)count, matches)); report.Restart(); }
        }
        progress?.Report(new("完成", (ulong)count, (ulong)count, matches)); return scanned;
    }
}
