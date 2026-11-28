using System.Diagnostics;
using DogeDebugger.Core.Process;

namespace DogeDebugger.Core.Search;

public sealed partial class MemoryValueScanner
{
    private sealed class AllScanPlan
    {
        internal MemoryAllScanFormat.Entry Entry { get; }
        internal MemoryNumericPredicate? Numeric { get; }
        internal MemoryCustomScanPredicate? Custom { get; }
        internal bool Active { get; }
        internal AllScanPlan(MemoryAllScanFormat.Entry entry, MemoryValueScanOptions options, bool initial)
        {
            Entry = entry;
            try
            {
                if (entry.Custom is null) Numeric = new(entry.Kind, options);
                else
                {
                    var custom = options.Snapshot(); custom.Kind = MemoryValueKind.Custom;
                    custom.CustomTypeName = entry.Custom.Type.Name;
                    custom.CustomTypeBinding = options.AllCustomTypeBindings!.Single(type => type.Info == entry.Custom.Type);
                    Custom = new(custom, initial);
                }
                Active = true;
            }
            catch (FormatException) { } // Like built-in AllTypes: an unrepresentable input excludes this interpretation only.
        }
    }
    private static AllScanPlan[] AllPlans(MemoryValueScanOptions options, MemoryAllScanFormat format, bool initial)
    {
        if (initial && (options.Percentage || options.Comparison is MemoryValueComparison.Changed or MemoryValueComparison.Unchanged or
            MemoryValueComparison.Increased or MemoryValueComparison.Decreased or MemoryValueComparison.IncreasedBy or MemoryValueComparison.DecreasedBy))
            throw new InvalidOperationException("This comparison requires a previous scan.");
        var plans = format.Entries.Select(entry => new AllScanPlan(entry, options, initial)).ToArray();
        if (plans.Length > 0 && !plans.Any(plan => plan.Active)) throw new FormatException("输入值不能用于任何已选数值类型。");
        return plans;
    }
    private delegate bool AllSink(ulong address, int type, ReadOnlySpan<byte> previous, ReadOnlySpan<byte> current);
    private MemoryScanGeneration InitialAllDiskScan(ITargetProcess process, MemoryValueScanOptions options, Guid identity,
        DiskScanSettings settings, IProgress<MemoryScanProgress>? progress, CancellationToken token)
    {
        var format = new MemoryAllScanFormat(options); var plans = AllPlans(options, format, true);
        bool raw = options.Comparison == MemoryValueComparison.UnknownInitialValue;
        MemoryScanGeneration result = new(options, identity, process.ProcessId, raw, settings);
        try
        {
            result.ScannedBytes = ScanAll(process, options, plans, (address, type, previous, current) =>
            { result.AppendVariable(address, previous, current, typeIndex: type); return true; }, raw ? result : null, progress, token);
            token.ThrowIfCancellationRequested(); result.Seal(); token.ThrowIfCancellationRequested(); return result;
        }
        catch { result.Dispose(); throw; }
    }
    private MemoryValueScanResult InitialAllScan(ITargetProcess process, MemoryValueScanOptions options, CancellationToken token)
    {
        var format = new MemoryAllScanFormat(options); var plans = AllPlans(options, format, true);
        List<MemoryValueMatch> matches = []; bool truncated = false;
        ulong scanned = ScanAll(process, options, plans, (address, type, previous, current) =>
        {
            matches.Add(format.At(type).Match(address, previous, current, false));
            truncated = matches.Count >= options.MaximumResults; return !truncated;
        }, null, null, token);
        return new() { Matches = matches, Truncated = truncated, ScannedBytes = scanned };
    }
    private ulong ScanAll(ITargetProcess process, MemoryValueScanOptions options, AllScanPlan[] plans, AllSink sink,
        MemoryScanGeneration? raw, IProgress<MemoryScanProgress>? progress, CancellationToken token)
    {
        int largest = Math.Max(8, plans.Select(plan => plan.Entry.Width).DefaultIfEmpty(8).Max());
        int smallest = plans.Select(plan => plan.Entry.Width).DefaultIfEmpty(1).Min();
        byte[] buffer = new byte[ChunkSize + largest - 1], payload = new byte[largest + 5];
        Span<byte> logical = stackalloc byte[4];
        bool unknown = options.Comparison == MemoryValueComparison.UnknownInitialValue;
        var filter = MemoryScanAddressFilter.FromOptions(options); var ranges = ScanRanges(process, options, token).ToArray();
        ulong scanned = 0, completed = 0, total = 0; long matches = 0;
        foreach (var range in ranges) total = checked(total + range.End - range.Start);
        Stopwatch report = Stopwatch.StartNew(); progress?.Report(new("全部类型扫描", 0, total, 0));
        foreach (var range in ranges)
        {
            for (ulong cursor = range.Start; cursor < range.End;)
            {
                token.ThrowIfCancellationRequested();
                ulong next = cursor;
                if (raw is null && !filter.TryNext(cursor, range.End, out next)) { completed += range.End - cursor; break; }
                completed += next - cursor; cursor = next;
                var window = MemoryScanWindow.Create(range.End - cursor, ChunkSize, largest);
                int read = ReadScanWindow(process, cursor, buffer.AsSpan(0, window.ReadLength)); scanned += (uint)read;
                if (raw is not null) { raw.AppendRaw(cursor, buffer.AsSpan(0, read), Math.Min(window.PrimaryLength, read)); matches = raw.Count; }
                else
                {
                    int candidates = window.CandidateCount(read, smallest);
                    for (int offset = filter.FirstOffset(cursor, candidates); offset < candidates; offset = filter.NextOffset(offset, candidates))
                    {
                        token.ThrowIfCancellationRequested(); ulong address = cursor + (uint)offset;
                        for (int type = 0; type < plans.Length; type++)
                        {
                            var plan = plans[type]; var entry = plan.Entry;
                            if (!plan.Active || entry.Width > read - offset || !entry.AddressFilter.Matches(address)) continue;
                            var bytes = buffer.AsSpan(offset, entry.Width);
                            ReadOnlySpan<byte> captured = bytes;
                            if (plan.Custom is { } custom)
                            {
                                if (!unknown)
                                {
                                    int length = custom.Type.Decode(bytes, address, logical);
                                    if (length != 4) throw new FormatException("Invalid AllTypes numeric conversion width.");
                                    if (!custom.Matches(logical, [])) continue;
                                }
                                int size = custom.Format.Pack(bytes, unknown ? [] : logical, !unknown, payload);
                                captured = payload.AsSpan(0, size);
                            }
                            else if (!unknown && !plan.Numeric!.Matches(bytes)) continue;
                            matches++;
                            if (!sink(address, type, captured, captured)) return scanned;
                        }
                        if (report.ElapsedMilliseconds >= 100)
                        { progress?.Report(new("全部类型扫描", completed + (uint)offset, total, matches)); report.Restart(); }
                    }
                }
                uint advance = (uint)(raw is not null && read > 0 ? Math.Min(window.PrimaryLength, read) : window.Advance(read, smallest, cursor));
                cursor += advance; completed += advance;
                if (report.ElapsedMilliseconds >= 100) { progress?.Report(new("全部类型扫描", completed, total, matches)); report.Restart(); }
            }
        }
        progress?.Report(new("完成", total, total, matches)); return scanned;
    }
    private MemoryScanGeneration NextAllDiskScan(ITargetProcess process, MemoryScanGeneration previous, MemoryScanGeneration? reference,
        MemoryValueScanOptions options, Guid identity, DiskScanSettings settings, IProgress<MemoryScanProgress>? progress, CancellationToken token)
    {
        var format = new MemoryAllScanFormat(options);
        if (!format.HasSameTypes(previous.AllFormat ?? new MemoryAllScanFormat(previous.Options)))
            throw new InvalidOperationException("全部类型的自定义类型集合、所属表或定义版本已改变，请开始新的搜索。");
        var plans = AllPlans(options, format, false);
        using var reader = reference is null ? null : new MemoryScanGeneration.AllComparisonReader(reference, format);
        MemoryScanGeneration result = new(options, identity, process.ProcessId, false, settings);
        try
        {
            result.ScannedBytes = RefineAll(process, options, plans, previous.EnumerateMaterializedAll(format, token), previous.Count, reader,
                (address, type, before, current) => { AppendAllResult(result, format, address, type, before, current); return true; }, progress, token);
            token.ThrowIfCancellationRequested(); result.Seal(); token.ThrowIfCancellationRequested(); return result;
        }
        catch { result.Dispose(); throw; }
    }
    private MemoryValueScanResult NextAllScan(ITargetProcess process, IReadOnlyList<MemoryValueMatch> previous,
        MemoryValueScanOptions options, CancellationToken token)
    {
        var format = new MemoryAllScanFormat(options); var plans = AllPlans(options, format, false);
        IEnumerable<StoredAllValue> Rows()
        {
            foreach (var row in previous)
            {
                int index = -1;
                for (int i = 0; i < format.Entries.Length; i++)
                    if (row.Kind == format.Entries[i].Kind && row.CustomFormat == format.Entries[i].Custom) { index = i; break; }
                if (index < 0 || row.CurrentBytes.Length != format.At(index).Width)
                    throw new InvalidOperationException("全部类型的候选类型、版本或字段宽度不一致。");
                yield return new(row.Address, index, row.CustomPayload ?? row.CurrentBytes, row.CustomPayload ?? row.CurrentBytes, row.CustomPayload is null);
            }
        }
        List<MemoryValueMatch> matches = []; bool truncated = false;
        ulong scanned = RefineAll(process, options, plans, Rows(), previous.Count, null, (address, type, before, current) =>
        {
            matches.Add(format.At(type).Match(address, before, current, false));
            truncated = matches.Count >= options.MaximumResults; return !truncated;
        }, null, token);
        return new() { Matches = matches, Truncated = truncated, ScannedBytes = scanned };
    }
    private static ulong RefineAll(ITargetProcess process, MemoryValueScanOptions options, AllScanPlan[] plans,
        IEnumerable<StoredAllValue> previous, long count, MemoryScanGeneration.AllComparisonReader? reader, AllSink sink,
        IProgress<MemoryScanProgress>? progress, CancellationToken token)
    {
        int largest = plans.Select(plan => plan.Entry.Width).DefaultIfEmpty(8).Max();
        byte[] cache = new byte[Math.Max(65536, largest)], beforePayload = new byte[largest + 5], currentPayload = new byte[largest + 5];
        Span<byte> oldLogical = stackalloc byte[4], nowLogical = stackalloc byte[4];
        ulong scanned = 0, cacheAddress = 0, attemptedEnd = 0; int cacheRead = 0; long completed = 0, matches = 0;
        Stopwatch report = Stopwatch.StartNew(); progress?.Report(new("筛选全部类型", 0, (ulong)count, 0));
        foreach (var row in previous)
        {
            token.ThrowIfCancellationRequested(); completed++;
            var plan = plans[row.TypeIndex]; int width = plan.Entry.Width;
            if (!plan.Active || !FitsScanRange(row.Address, width, options)) continue;
            bool covered = row.Address >= cacheAddress && row.Address - cacheAddress <= (uint)cacheRead &&
                (uint)width <= (uint)cacheRead - (row.Address - cacheAddress);
            if (!covered && (cacheRead != 0 || row.Address < cacheAddress || row.Address >= attemptedEnd))
            {
                cacheAddress = row.Address;
                int readSize = (int)Math.Min((ulong)cache.Length, options.EndAddress - cacheAddress);
                cacheRead = ReadScanWindow(process, cacheAddress, cache.AsSpan(0, readSize)); scanned += (uint)cacheRead;
                if (cacheRead > 0 && cacheRead < width)
                { cacheRead = process.ReadBytesPartial(cacheAddress, cache.AsSpan(0, width)); scanned += (uint)cacheRead; }
                uint advance = cacheRead > 0 ? (uint)cacheRead : (uint)(Environment.SystemPageSize - (int)(cacheAddress % (uint)Environment.SystemPageSize));
                attemptedEnd = cacheAddress > ulong.MaxValue - advance ? options.EndAddress : Math.Min(options.EndAddress, cacheAddress + advance);
            }
            ulong offset = row.Address - cacheAddress;
            if (offset <= (uint)cacheRead && (uint)width <= (uint)cacheRead - offset)
            {
                var current = cache.AsSpan((int)offset, width);
                var baseline = reader?.Read(row.Address, row.TypeIndex, token) ?? row;
                ReadOnlySpan<byte> before = baseline.Current.Span, captured = current;
                bool matched;
                if (plan.Custom is { } custom)
                {
                    var oldRaw = custom.Format.Raw(before);
                    bool unknown = options.Comparison == MemoryValueComparison.UnknownInitialValue;
                    if (!unknown && custom.Type.Decode(current, row.Address, nowLogical) != 4) throw new FormatException("Invalid AllTypes conversion width.");
                    if (custom.NeedsPrevious && custom.Type.Decode(oldRaw, row.Address, oldLogical) != 4) throw new FormatException("Invalid AllTypes previous conversion width.");
                    matched = unknown || custom.Matches(nowLogical, oldLogical, !current.SequenceEqual(oldRaw));
                    if (matched)
                    {
                        int size = custom.Format.Pack(current, unknown ? [] : nowLogical, !unknown, currentPayload);
                        captured = currentPayload.AsSpan(0, size);
                        if (custom.NeedsPrevious || baseline.Raw)
                        {
                            int oldSize = custom.Format.Pack(oldRaw, custom.NeedsPrevious ? oldLogical : [], custom.NeedsPrevious, beforePayload);
                            before = beforePayload.AsSpan(0, oldSize);
                        }
                    }
                }
                else matched = plan.Numeric!.Matches(current, before);
                if (matched) { matches++; if (!sink(row.Address, row.TypeIndex, before, captured)) return scanned; }
            }
            if (report.ElapsedMilliseconds >= 100) { progress?.Report(new("筛选全部类型", (ulong)completed, (ulong)count, matches)); report.Restart(); }
        }
        progress?.Report(new("完成", (ulong)count, (ulong)count, matches)); return scanned;
    }
}
