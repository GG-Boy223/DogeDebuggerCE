using System.Text;

namespace DogeDebugger.Core.Search;

internal sealed class MemoryByteScanPredicate
{
    private readonly MemoryValueComparison _comparison;
    private readonly bool _ignoreCase;
    private readonly BytePattern? _pattern;
    private readonly byte[]? _expected;
    private readonly string? _expectedText;
    public MemoryStringFormat? StringFormat { get; }
    public int? RequestedWidth => _pattern?.Length ?? _expected?.Length;
    public MemoryByteScanPredicate(MemoryValueScanOptions options, bool initial)
    {
        _comparison = options.Comparison; _ignoreCase = options.IgnoreCase;
        if (initial ? options.Comparison is not (MemoryValueComparison.Exact or MemoryValueComparison.NotEqual)
            : options.Comparison is not (MemoryValueComparison.Exact or MemoryValueComparison.NotEqual or MemoryValueComparison.Changed or MemoryValueComparison.Unchanged or MemoryValueComparison.UnknownInitialValue))
            throw new NotSupportedException("Byte/string scan comparison requires a defined initial pattern or a supported rescan comparison.");
        bool patternNeeded = options.Comparison is MemoryValueComparison.Exact or MemoryValueComparison.NotEqual;
        if (MemoryValueSample.IsString(options.Kind))
        {
            StringFormat = MemoryStringFormat.FromOptions(options);
            if (patternNeeded) { _expected = StringFormat.EncodeSearch(options.Value); _expectedText = StringFormat.DecodeSearch(_expected); }
        }
        else if (options.Kind == MemoryValueKind.ByteArray)
        {
            if (patternNeeded && (!BytePattern.TryParse(options.Value, out _pattern, out string error) || _pattern is null)) throw new FormatException(error);
        }
        else throw new ArgumentException("Expected a string or byte-array scan type.");
        if (RequestedWidth is int size) ValidateWidth(size);
    }
    public static void ValidateWidth(int width)
    { if (width is < 1 or > 1024 * 1024) throw new ArgumentOutOfRangeException(nameof(width), "Byte/string scan width must be 1 byte to 1 MiB."); }
    public bool CanSearchPattern => _comparison == MemoryValueComparison.Exact && (StringFormat is null || !_ignoreCase);
    public int IndexOf(ReadOnlySpan<byte> data) => _pattern is not null ? _pattern.IndexOf(data) : data.IndexOf(_expected);
    public bool Matches(ReadOnlySpan<byte> current, ReadOnlySpan<byte> previous = default)
    {
        bool equal;
        if (StringFormat is { } format)
        {
            try
            {
                if (!_ignoreCase && _expected is not null) return _comparison == MemoryValueComparison.Exact
                    ? current.SequenceEqual(_expected) : ValidNotEqual(current, format);
                if (!_ignoreCase && current.SequenceEqual(previous)) return _comparison != MemoryValueComparison.Changed;
                // Decode the full captured width even when a NUL occurs early,
                // matching the existing string scanner's malformed-byte policy.
                string now = format.DecodeSearch(current);
                string before = _expectedText ?? format.DecodeSearch(previous);
                equal = string.Equals(now, before, _ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
            }
            catch (DecoderFallbackException) { return false; }
        }
        else equal = _pattern?.Matches(current) ?? current.SequenceEqual(previous);
        return _comparison switch
        {
            MemoryValueComparison.Exact or MemoryValueComparison.Unchanged => equal,
            MemoryValueComparison.NotEqual or MemoryValueComparison.Changed => !equal,
            _ => true
        };
    }
    private bool ValidNotEqual(ReadOnlySpan<byte> current, MemoryStringFormat format)
    {
        if (current.SequenceEqual(_expected)) return false;
        _ = format.DecodeSearch(current); return true;
    }
}
