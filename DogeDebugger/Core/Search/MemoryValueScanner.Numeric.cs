using DogeDebugger.Core.Process;

namespace DogeDebugger.Core.Search;

public sealed partial class MemoryValueScanner
{
    private static Dictionary<MemoryValueKind, MemoryNumericPredicate> NumericPlans(MemoryValueScanOptions options)
    {
        Dictionary<MemoryValueKind, MemoryNumericPredicate> plans = [];
        foreach (MemoryValueKind kind in MemoryScanNumericTypeSelection.GetKinds(options))
        {
            try { plans.Add(kind, new(kind, options)); }
            catch (FormatException) when (options.Kind == MemoryValueKind.AllTypes) { }
        }
        if (plans.Count == 0 && options.IncludedNumericTypes != MemoryScanNumericTypes.None)
            throw new FormatException("The scan values cannot be represented by any selected numeric type.");
        return plans;
    }
    private MemoryValueScanResult InitialNumericScan(ITargetProcess process, MemoryValueScanOptions options, CancellationToken token)
    {
        var plans = NumericPlans(options).Values.ToArray();
        if (plans.Length == 0) return new();
        int largest = plans.Max(plan => plan.Size), smallest = plans.Min(plan => plan.Size);
        var filter = MemoryScanAddressFilter.FromOptions(options);
        byte[] buffer = new byte[ChunkSize + largest - 1];
        List<MemoryValueMatch> matches = [];
        ulong scanned = 0;
        foreach (var range in ScanRanges(process, options, token))
        {
            token.ThrowIfCancellationRequested();
            ulong end = range.End;
            for (ulong cursor = range.Start; cursor < end;)
            {
                token.ThrowIfCancellationRequested();
                if (!filter.TryNext(cursor, end, out cursor)) break;
                var window = MemoryScanWindow.Create(end - cursor, ChunkSize, largest);
                int read = ReadScanWindow(process, cursor, buffer.AsSpan(0, window.ReadLength));
                scanned += (uint)read;
                int candidates = window.CandidateCount(read, smallest);
                int iteration = 0;
                for (int offset = filter.FirstOffset(cursor, candidates); offset < candidates; offset = filter.NextOffset(offset, candidates))
                {
                    if ((iteration++ & 1023) == 0) token.ThrowIfCancellationRequested();
                    foreach (var plan in plans)
                    {
                        // CE unknown-first scans retain raw memory, including
                        // nonfinite floats that may become finite on a rescan.
                        if (!plan.AddressFilter.Matches(cursor + (uint)offset) || plan.Size > read - offset || options.Comparison != MemoryValueComparison.UnknownInitialValue &&
                            !plan.Matches(buffer.AsSpan(offset, plan.Size))) continue;
                        byte[] bytes = buffer.AsSpan(offset, plan.Size).ToArray();
                        matches.Add(NumericMatch(cursor + (ulong)offset, plan.Kind, bytes, bytes, options));
                        if (matches.Count >= options.MaximumResults) return new() { Matches = matches, ScannedBytes = scanned, Truncated = true };
                    }
                }
                cursor += (uint)window.Advance(read, smallest, cursor);
            }
        }
        return new() { Matches = matches, ScannedBytes = scanned };
    }
    private static MemoryValueScanResult NextNumericScan(ITargetProcess process, IReadOnlyList<MemoryValueMatch> previous,
        MemoryValueScanOptions options, CancellationToken token)
    {
        var plans = NumericPlans(options);
        if (previous.Any(match => MemoryValueSample.SizeOf(match.Kind) == 0 || options.Kind != MemoryValueKind.AllTypes && match.Kind != options.Kind))
            throw new InvalidOperationException("The value type changed after the first scan. Start a new scan to change its interpretation.");
        List<MemoryValueMatch> matches = [];
        ulong scanned = 0;
        Span<byte> current = stackalloc byte[8];
        foreach (var old in previous)
        {
            token.ThrowIfCancellationRequested();
            if (!plans.TryGetValue(old.Kind, out var plan)) continue;
            if (old.Address < options.StartAddress || old.Address >= options.EndAddress || (ulong)plan.Size > options.EndAddress - old.Address) continue;
            if (old.CurrentBytes.Length != plan.Size) throw new InvalidOperationException("Stored scan sample has an invalid width.");
            int read = process.ReadBytesPartial(old.Address, current[..plan.Size]); scanned += (uint)read;
            if (read != plan.Size || !plan.Matches(current[..plan.Size], old.CurrentBytes)) continue;
            matches.Add(NumericMatch(old.Address, old.Kind, old.CurrentBytes, current[..plan.Size].ToArray(), options));
            if (matches.Count >= options.MaximumResults) return new() { Matches = matches, ScannedBytes = scanned, Truncated = true };
        }
        return new() { Matches = matches, ScannedBytes = scanned };
    }
    private static MemoryValueMatch NumericMatch(ulong address, MemoryValueKind kind, byte[] previous, byte[] current, MemoryValueScanOptions options)
        => new() { Address = address, Kind = kind, PreviousBytes = previous, CurrentBytes = current,
            PreviousValueText = FormatValue(previous, kind, false, options.TextEncoding), DisplayValue = FormatValue(current, kind, false, options.TextEncoding) };
}
