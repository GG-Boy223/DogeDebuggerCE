using DogeDebugger.Core.Process;

namespace DogeDebugger.Core.Search;

public sealed partial class MemoryValueScanner
{
    private readonly record struct ScanRange(ulong Start, ulong End);
    private IEnumerable<ScanRange> ScanRanges(ITargetProcess process, MemoryValueScanOptions options, CancellationToken token)
    {
        ScanRange? pending = null;
        foreach (var region in _regions.Enumerate(process))
        {
            token.ThrowIfCancellationRequested();
            if (!region.IsReadable || !ShouldScan(region, options)) continue;
            ulong start = Math.Max(region.BaseAddress, options.StartAddress);
            ulong end = Math.Min(region.Size > ulong.MaxValue - region.BaseAddress ? ulong.MaxValue : region.BaseAddress + region.Size, options.EndAddress);
            if (start >= end) continue;
            // Protection changes split VirtualQueryEx regions, but a value may
            // cross them when every byte belongs to a selected readable region.
            if (pending is { } previous && previous.End == start) pending = new(previous.Start, end);
            else
            {
                if (pending.HasValue) yield return pending.Value;
                pending = new(start, end);
            }
        }
        if (pending.HasValue) yield return pending.Value;
    }
    private static bool FitsScanRange(ulong address, int width, MemoryValueScanOptions options) =>
        address >= options.StartAddress && address < options.EndAddress && (ulong)width <= options.EndAddress - address;
    private static int ReadScanWindow(ITargetProcess process, ulong address, Span<byte> output)
    {
        int read = process.ReadBytesPartial(address, output);
        if (read != 0) return read;
        // A later page can lose access after region enumeration. Retry only
        // the readable first-page prefix rather than dropping that page too.
        int pageRemaining = Environment.SystemPageSize - (int)(address % (uint)Environment.SystemPageSize);
        return output.Length > pageRemaining ? process.ReadBytesPartial(address, output[..pageRemaining]) : 0;
    }
}
