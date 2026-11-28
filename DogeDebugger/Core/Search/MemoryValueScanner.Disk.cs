using System.Buffers.Binary;
using System.Diagnostics;
using DogeDebugger.Core.Process;

namespace DogeDebugger.Core.Search;

public sealed partial class MemoryValueScanner
{
    public static bool SupportsDiskScan(MemoryValueKind kind) => MemoryValueSample.SizeOf(kind) > 0 || kind == MemoryValueKind.AllTypes ||
        kind is MemoryValueKind.ByteArray or MemoryValueKind.Grouped or MemoryValueKind.Binary or MemoryValueKind.Custom || MemoryValueSample.IsString(kind);
    public MemoryScanGeneration InitialDiskScan(ITargetProcess process, MemoryValueScanOptions request, Guid targetIdentity,
        DiskScanSettings? settings = null, IProgress<MemoryScanProgress>? progress = null, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(process); ArgumentNullException.ThrowIfNull(request);
        MemoryValueScanOptions options = request.Snapshot(); ValidateOptions(options);
        if (!SupportsDiskScan(options.Kind)) throw new NotSupportedException("Unsupported disk scan type.");
        if (options.Kind == MemoryValueKind.AllTypes && options.IncludeCustomTypes) return InitialAllDiskScan(process, options, targetIdentity, settings ?? new(), progress, token);
        if (options.Kind == MemoryValueKind.Custom) return InitialCustomDiskScan(process, options, targetIdentity, settings ?? new(), progress, token);
        if (options.Kind == MemoryValueKind.Binary) return InitialBitDiskScan(process, options, targetIdentity, settings ?? new(), progress, token);
        if (options.Kind == MemoryValueKind.Grouped) return InitialGroupDiskScan(process, options, targetIdentity, settings ?? new(), progress, token);
        if (options.Percentage || options.Comparison is MemoryValueComparison.Changed or MemoryValueComparison.Unchanged or MemoryValueComparison.Increased or
            MemoryValueComparison.Decreased or MemoryValueComparison.IncreasedBy or MemoryValueComparison.DecreasedBy) throw new InvalidOperationException("This comparison requires a previous scan.");
        if (options.Kind == MemoryValueKind.ByteArray || MemoryValueSample.IsString(options.Kind))
            return InitialVariableDiskScan(process, options, targetIdentity, settings ?? new(), progress, token);
        var plans = NumericPlans(options).Values.ToArray();
        int largest = plans.Select(plan => plan.Size).DefaultIfEmpty(8).Max(), smallest = plans.Select(plan => plan.Size).DefaultIfEmpty(1).Min();
        if (options.Kind == MemoryValueKind.AllTypes) largest = Math.Max(8, largest);
        var filter = MemoryScanAddressFilter.FromOptions(options);
        bool raw = options.Comparison == MemoryValueComparison.UnknownInitialValue;
        MemoryScanGeneration result = new(options, targetIdentity, process.ProcessId, raw, settings ?? new());
        try
        {
            var ranges = ScanRanges(process, options, token).ToArray();
            ulong total = 0, completed = 0;
            foreach (var range in ranges) total = checked(total + range.End - range.Start);
            byte[] buffer = new byte[ChunkSize + largest - 1];
            Stopwatch report = Stopwatch.StartNew();
            progress?.Report(new(raw ? "保存原始快照" : "扫描并保存结果", 0, total, 0));
            foreach (var range in ranges)
            {
                for (ulong cursor = range.Start; cursor < range.End;)
                {
                    token.ThrowIfCancellationRequested();
                    ulong next = cursor;
                    if (!raw && !filter.TryNext(cursor, range.End, out next)) { completed += range.End - cursor; break; }
                    completed += next - cursor; cursor = next;
                    var window = MemoryScanWindow.Create(range.End - cursor, ChunkSize, largest);
                    int read = ReadScanWindow(process, cursor, buffer.AsSpan(0, window.ReadLength));
                    result.ScannedBytes += (uint)read;
                    if (raw) result.AppendRaw(cursor, buffer.AsSpan(0, read), Math.Min(window.PrimaryLength, read));
                    else
                    {
                        int candidates = window.CandidateCount(read, smallest), iterations = 0;
                        for (int offset = filter.FirstOffset(cursor, candidates); offset < candidates; offset = filter.NextOffset(offset, candidates))
                        {
                            if ((iterations++ & 1023) == 0) token.ThrowIfCancellationRequested();
                            foreach (var plan in plans)
                                if (plan.AddressFilter.Matches(cursor + (uint)offset) && plan.Size <= read - offset && plan.Matches(buffer.AsSpan(offset, plan.Size)))
                                    result.Append(cursor + (uint)offset, plan.Kind, buffer.AsSpan(offset, plan.Size), buffer.AsSpan(offset, plan.Size));
                        }
                    }
                    uint advance = (uint)(raw && read > 0 ? Math.Min(window.PrimaryLength, read) : window.Advance(read, smallest, cursor));
                    cursor += advance; completed += advance;
                    if (report.ElapsedMilliseconds >= 100) { progress?.Report(new(raw ? "保存原始快照" : "扫描并保存结果", completed, total, result.Count)); report.Restart(); }
                }
            }
            token.ThrowIfCancellationRequested(); result.Seal();
            progress?.Report(new("完成", total, total, result.Count)); token.ThrowIfCancellationRequested(); return result;
        }
        catch { result.Dispose(); throw; }
    }
    public MemoryScanGeneration NextDiskScan(ITargetProcess process, MemoryScanGeneration previous, MemoryValueScanOptions request,
        Guid targetIdentity, DiskScanSettings? settings = null, IProgress<MemoryScanProgress>? progress = null, CancellationToken token = default)
        => NextDiskScanCore(process, previous, null, request, targetIdentity, settings, progress, token);

    public MemoryScanGeneration NextDiskScanAgainst(ITargetProcess process, MemoryScanGeneration previous, MemoryScanGeneration reference,
        MemoryValueScanOptions request, Guid targetIdentity, DiskScanSettings? settings = null,
        IProgress<MemoryScanProgress>? progress = null, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(reference);
        return NextDiskScanCore(process, previous, reference, request, targetIdentity, settings, progress, token);
    }

    private MemoryScanGeneration NextDiskScanCore(ITargetProcess process, MemoryScanGeneration previous, MemoryScanGeneration? reference,
        MemoryValueScanOptions request, Guid targetIdentity, DiskScanSettings? settings, IProgress<MemoryScanProgress>? progress, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(process); ArgumentNullException.ThrowIfNull(previous); ArgumentNullException.ThrowIfNull(request);
        if (previous.TargetIdentity != targetIdentity || previous.ProcessId != process.ProcessId) throw new InvalidOperationException("目标会话已改变，请开始新的搜索。");
        var options = request.Snapshot(); ValidateOptions(options);
        if (options.Kind != previous.Options.Kind) throw new InvalidOperationException("The value type changed after the first scan.");
        if (options.Kind == MemoryValueKind.AllTypes && !previous.IsRawSnapshot &&
            (options.IncludedNumericTypes != previous.Options.IncludedNumericTypes || options.AlignAllTypesNaturally != previous.Options.AlignAllTypesNaturally ||
             options.IncludeCustomTypes != previous.Options.IncludeCustomTypes))
            throw new InvalidOperationException("全部类型的参与类型和类型对齐规则已改变，请开始新的搜索。");
        if (reference is not null)
        {
            if (reference.TargetIdentity != targetIdentity || reference.ProcessId != process.ProcessId)
                throw new InvalidOperationException("比较基线属于不同目标会话，请开始新的搜索。");
            if (reference.Options.Kind != options.Kind || reference.StringFormat != previous.StringFormat)
                throw new InvalidOperationException("比较基线的数值类型、字符串编码或终止符模式不一致。");
        }
        if (options.Kind == MemoryValueKind.AllTypes && previous.IsRawSnapshot)
            return NextRawAllDiskScan(process, previous, reference, options, targetIdentity, settings ?? new(), progress, token);
        if (options.Kind == MemoryValueKind.AllTypes) return NextAllDiskScan(process, previous, reference, options, targetIdentity, settings ?? new(), progress, token);
        if (previous.CustomFormat is not null) return NextCustomDiskScan(process, previous, reference, options, targetIdentity, settings ?? new(), progress, token);
        if (previous.BitFormat is not null)
        {
            if (reference is not null) throw new NotSupportedException("位扫描按新的位串重新匹配原有位位置，不使用保存值比较基线。");
            return NextBitDiskScan(process, previous, options, targetIdentity, settings ?? new(), progress, token);
        }
        using var referenceReader = reference?.OpenReference();
        if (previous.GroupPattern is not null)
        {
            if (reference is not null) throw new NotSupportedException("分组复扫按新表达式重新匹配原有组起点，不使用历史值比较基线。");
            return NextGroupDiskScan(process, previous, options, targetIdentity, settings ?? new(), progress, token);
        }
        if (previous.HasVariableValues) return NextVariableDiskScan(process, previous, referenceReader, options, targetIdentity, settings ?? new(), progress, token);
        var plans = NumericPlans(options);
        MemoryScanGeneration result = new(options, targetIdentity, process.ProcessId, false, settings ?? new());
        try
        {
            byte[] cache = new byte[65536]; ulong cacheAddress = 0, attemptedEnd = 0; int cacheRead = 0;
            Span<byte> old = stackalloc byte[8]; long completed = 0;
            Stopwatch report = Stopwatch.StartNew();
            progress?.Report(new("筛选完整基线", 0, (ulong)previous.Count, 0));
            foreach (var candidate in previous.Enumerate(0, long.MaxValue, token))
            {
                if ((completed++ & 1023) == 0) token.ThrowIfCancellationRequested();
                if (plans.TryGetValue(candidate.Kind, out var plan) && FitsScanRange(candidate.Address, plan.Size, options))
                {
                    bool covered = candidate.Address >= cacheAddress && candidate.Address - cacheAddress <= (uint)cacheRead &&
                        (uint)plan.Size <= (uint)cacheRead - (candidate.Address - cacheAddress);
                    if (!covered && (cacheRead != 0 || candidate.Address < cacheAddress || candidate.Address >= attemptedEnd))
                    {
                        cacheAddress = candidate.Address;
                        int size = (int)Math.Min((ulong)cache.Length, options.EndAddress - cacheAddress);
                        cacheRead = ReadScanWindow(process, cacheAddress, cache.AsSpan(0, size)); result.ScannedBytes += (uint)cacheRead;
                        if (cacheRead > 0 && cacheRead < plan.Size)
                        {
                            // The large read may have failed on a later page.
                            // A complete cross-page candidate can still be readable.
                            cacheRead = process.ReadBytesPartial(cacheAddress, cache.AsSpan(0, plan.Size));
                            result.ScannedBytes += (uint)cacheRead;
                        }
                        uint advance = cacheRead > 0 ? (uint)cacheRead : (uint)(Environment.SystemPageSize - (int)(cacheAddress % (uint)Environment.SystemPageSize));
                        attemptedEnd = cacheAddress > ulong.MaxValue - advance ? options.EndAddress : Math.Min(options.EndAddress, cacheAddress + advance);
                    }
                    ulong offset = candidate.Address - cacheAddress;
                    if (offset <= (uint)cacheRead && (ulong)plan.Size <= (uint)cacheRead - offset)
                    {
                        BinaryPrimitives.WriteUInt64LittleEndian(old, candidate.Current);
                        // The candidate set always comes from the last scan.
                        // A saved reference changes only the comparison value.
                        if (referenceReader is not null) referenceReader.Read(candidate.Address, candidate.Kind, token).CopyTo(old);
                        var bytes = cache.AsSpan((int)offset, plan.Size);
                        if (plan.Matches(bytes, old[..plan.Size])) result.Append(candidate.Address, candidate.Kind, old[..plan.Size], bytes);
                    }
                }
                if (report.ElapsedMilliseconds >= 100) { progress?.Report(new("筛选完整基线", (ulong)completed, (ulong)previous.Count, result.Count)); report.Restart(); }
            }
            token.ThrowIfCancellationRequested(); result.Seal();
            progress?.Report(new("完成", (ulong)previous.Count, (ulong)previous.Count, result.Count)); token.ThrowIfCancellationRequested(); return result;
        }
        catch { result.Dispose(); throw; }
    }
}
