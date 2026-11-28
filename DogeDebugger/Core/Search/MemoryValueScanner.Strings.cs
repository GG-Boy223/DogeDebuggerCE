using System.Text;
using DogeDebugger.Core.Process;

namespace DogeDebugger.Core.Search;

public sealed partial class MemoryValueScanner
{
    private const int MaximumStringScanBytes = 1024 * 1024;

    private MemoryValueScanResult InitialStringScan(ITargetProcess process, MemoryValueScanOptions options, CancellationToken token)
    {
        if (options.Comparison is not (MemoryValueComparison.Exact or MemoryValueComparison.NotEqual))
            throw new NotSupportedException("A first string scan requires an exact or not-equal value with a defined encoded length.");
        MemoryStringFormat format = MemoryStringFormat.FromOptions(options);
        byte[] expected = format.EncodeSearch(options.Value);
        ValidateStringWidth(expected.Length);
        string expectedText = format.DecodeSearch(expected);
        List<MemoryValueMatch> matches = [];
        byte[] buffer = new byte[checked(ChunkSize + expected.Length - 1)];
        ulong scanned = 0;
        bool exactBytes = options.Comparison == MemoryValueComparison.Exact && !options.IgnoreCase;
        var filter = MemoryScanAddressFilter.FromOptions(options);
        foreach (var range in ScanRanges(process, options, token))
        {
            token.ThrowIfCancellationRequested();
            ulong start = range.Start;
            ulong end = range.End;
            for (ulong cursor = start; cursor < end;)
            {
                token.ThrowIfCancellationRequested();
                if (!filter.TryNext(cursor, end, out cursor)) break;
                var window = MemoryScanWindow.Create(end - cursor, ChunkSize, expected.Length);
                int read = ReadScanWindow(process, cursor, buffer.AsSpan(0, window.ReadLength));
                scanned += (ulong)read;
                int count = window.CandidateCount(read, expected.Length);
                int offset = filter.FirstOffset(cursor, count);
                int iteration = 0;
                while (offset < count)
                {
                    if ((iteration++ & 1023) == 0) token.ThrowIfCancellationRequested();
                    if (exactBytes)
                    {
                        // Span substring search uses runtime vectorization;
                        // only actual matches allocate result byte arrays.
                        int found = buffer.AsSpan(offset, count - offset + expected.Length - 1).IndexOf(expected);
                        if (found < 0) break;
                        offset += found;
                        if (!filter.Matches(cursor + (ulong)offset)) { offset = filter.FirstOffset(cursor, count, offset + 1); continue; }
                    }
                    ReadOnlySpan<byte> bytes = buffer.AsSpan(offset, expected.Length);
                    bool matched = exactBytes;
                    if (!exactBytes)
                    {
                        try
                        {
                            bool equal = string.Equals(format.DecodeSearch(bytes), expectedText,
                                options.IgnoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
                            matched = options.Comparison == MemoryValueComparison.Exact ? equal : !equal;
                        }
                        catch (DecoderFallbackException) { }
                    }
                    if (matched)
                    {
                        byte[] captured = bytes.ToArray();
                        string display = format.DecodeValue(captured);
                        matches.Add(new() { Address = cursor + (ulong)offset, Kind = options.Kind, StringFormat = format,
                            PreviousBytes = captured, CurrentBytes = captured, PreviousValueText = display, DisplayValue = display });
                        if (matches.Count >= options.MaximumResults) return new() { Matches = matches, ScannedBytes = scanned, Truncated = true };
                    }
                    offset = filter.NextOffset(offset, count);
                }
                cursor += (uint)window.Advance(read, expected.Length, cursor);
            }
        }
        return new() { Matches = matches, ScannedBytes = scanned };
    }

    private static MemoryValueScanResult NextStringScan(ITargetProcess process, IReadOnlyList<MemoryValueMatch> previousMatches,
        MemoryValueScanOptions options, CancellationToken token)
    {
        if (options.Comparison is not (MemoryValueComparison.Exact or MemoryValueComparison.NotEqual or MemoryValueComparison.Changed or
            MemoryValueComparison.Unchanged or MemoryValueComparison.UnknownInitialValue))
            throw new NotSupportedException("String rescans support exact, not-equal, changed and unchanged comparisons.");
        MemoryStringFormat requested = MemoryStringFormat.FromOptions(options);
        if (previousMatches.Any(match => match.Kind != options.Kind || match.StringFormat is { } format && format != requested))
            throw new InvalidOperationException("The string type, encoding or terminator mode changed. Start a new scan to change its interpretation.");
        byte[]? expected = options.Comparison is MemoryValueComparison.Exact or MemoryValueComparison.NotEqual ? requested.EncodeSearch(options.Value) : null;
        if (expected is not null) ValidateStringWidth(expected.Length);
        string? expectedText = expected is not null ? requested.DecodeSearch(expected) : null;
        List<MemoryValueMatch> matches = [];
        ulong scanned = 0;
        foreach (var previous in previousMatches)
        {
            token.ThrowIfCancellationRequested();
            MemoryStringFormat format = previous.StringFormat ?? requested;
            int size = expected?.Length ?? previous.CurrentBytes.Length;
            ValidateStringWidth(size);
            if (previous.Address < options.StartAddress || previous.Address >= options.EndAddress ||
                (ulong)size > options.EndAddress - previous.Address) continue;
            byte[] current = process.ReadBytes(previous.Address, size);
            scanned += (ulong)current.Length;
            if (current.Length != size) continue;
            try
            {
                string prior = format.DecodeSearch(previous.CurrentBytes);
                string now = format.DecodeSearch(current);
                StringComparison comparison = options.IgnoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
                bool equal = string.Equals(expectedText ?? prior, now, comparison);
                bool matched = options.Comparison switch
                {
                    MemoryValueComparison.Exact or MemoryValueComparison.Unchanged => equal,
                    MemoryValueComparison.NotEqual or MemoryValueComparison.Changed => !equal,
                    _ => true
                };
                if (!matched) continue;
                matches.Add(new() { Address = previous.Address, Kind = previous.Kind, StringFormat = format,
                    PreviousBytes = previous.CurrentBytes, CurrentBytes = current,
                    PreviousValueText = format.DecodeValue(previous.CurrentBytes), DisplayValue = format.DecodeValue(current) });
                if (matches.Count >= options.MaximumResults) return new() { Matches = matches, ScannedBytes = scanned, Truncated = true };
            }
            catch (DecoderFallbackException) { }
        }
        return new() { Matches = matches, ScannedBytes = scanned };
    }

    private static void ValidateStringWidth(int size)
    {
        if (size is <= 0 or > MaximumStringScanBytes)
            throw new ArgumentOutOfRangeException(nameof(size), "Encoded string scan width must be between 1 byte and 1 MiB.");
    }
}
