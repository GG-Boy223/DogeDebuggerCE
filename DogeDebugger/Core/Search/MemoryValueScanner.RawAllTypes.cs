using DogeDebugger.Core.Process;

namespace DogeDebugger.Core.Search;

public sealed partial class MemoryValueScanner
{
    private static void AppendAllResult(MemoryScanGeneration result, MemoryAllScanFormat format, ulong address, int type,
        ReadOnlySpan<byte> before, ReadOnlySpan<byte> current)
    {
        if (result.AllFormat is null) result.Append(address, format.At(type).Kind, before, current);
        else result.AppendVariable(address, before, current, typeIndex: type);
    }
    private static MemoryScanGeneration NextRawAllDiskScan(ITargetProcess process, MemoryScanGeneration previous, MemoryScanGeneration? reference,
        MemoryValueScanOptions options, Guid identity, DiskScanSettings settings, IProgress<MemoryScanProgress>? progress, CancellationToken token)
    {
        var format = new MemoryAllScanFormat(options);
        previous.ValidateRawAllTypes(format);
        if (options.Alignment != previous.Options.Alignment || options.AddressSuffix != previous.Options.AddressSuffix ||
            options.AlignAllTypesNaturally != previous.Options.AlignAllTypesNaturally)
            throw new InvalidOperationException("首次扫描的地址过滤与类型对齐规则已改变，请开始新的搜索。");
        var plans = AllPlans(options, format, false);
        long count = previous.CountRawAll(format, token);
        using var reader = reference is null ? null : new MemoryScanGeneration.AllComparisonReader(reference, format);
        MemoryScanGeneration result = new(options, identity, process.ProcessId, false, settings);
        try
        {
            result.ScannedBytes = RefineAll(process, options, plans, previous.EnumerateRawAll(format, token), count, reader,
                (address, type, before, current) => { AppendAllResult(result, format, address, type, before, current); return true; }, progress, token);
            token.ThrowIfCancellationRequested(); result.Seal(); token.ThrowIfCancellationRequested(); return result;
        }
        catch { result.Dispose(); throw; }
    }
}
