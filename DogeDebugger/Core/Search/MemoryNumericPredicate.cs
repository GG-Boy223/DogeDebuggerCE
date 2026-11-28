using System.Buffers.Binary;
using System.Globalization;

namespace DogeDebugger.Core.Search;

/// <summary>Immutable parsed scan criteria. Candidate comparisons allocate no objects or byte arrays.</summary>
internal sealed class MemoryNumericPredicate
{
    public MemoryValueKind Kind { get; }
    public int Size { get; }
    public MemoryScanAddressFilter AddressFilter { get; }
    private readonly MemoryValueComparison _comparison;
    private readonly MemoryFloatScanMode _mode;
    private readonly bool _floating, _single, _percentage;
    private readonly bool _exclusiveExtreme;
    private readonly bool _allowNonFinite;
    private readonly double _expected, _second, _step, _minimum, _maximum, _delta;
    private readonly decimal _integer, _integerSecond;

    public MemoryNumericPredicate(MemoryValueKind kind, MemoryValueScanOptions options, bool exclusiveExtreme = false, bool allowNonFinite = false)
    {
        Kind = kind; Size = MemoryValueSample.SizeOf(kind);
        AddressFilter = MemoryScanNumericTypeSelection.FilterFor(options, kind);
        if (Size == 0) throw new NotSupportedException($"Unsupported numeric scan type: {kind}.");
        _comparison = options.Comparison; _mode = options.FloatMode; _percentage = options.Percentage;
        _single = kind == MemoryValueKind.Single; _floating = _single || kind == MemoryValueKind.Double;
        _exclusiveExtreme = exclusiveExtreme;
        _allowNonFinite = allowNonFinite;
        if (!RequiresValue(_comparison)) return;
        if (_floating || _percentage)
        {
            string first = NormalizeFloat(options.Value);
            double expected = ParseFloat(first), second = _comparison == MemoryValueComparison.Between || _percentage
                ? ParseFloat(NormalizeFloat(options.SecondValue ?? "")) : 0;
            int digits = first.Contains('E', StringComparison.OrdinalIgnoreCase) ? 0 : first.IndexOf('.') is int dot && dot >= 0 ? first.Length - dot - 1 : 0;
            if (digits > 37 && _mode != MemoryFloatScanMode.Exact) throw new FormatException("CE floating precision supports at most 37 decimal places. Use exact comparison for longer literals.");
            _step = Math.Pow(10, -Math.Min(digits, 323));
            double singleDelta = (float)expected;
            if (!_percentage && _mode != MemoryFloatScanMode.Exact && digits != 0) singleDelta = Round(singleDelta, true);
            if (_percentage)
            {
                if (expected > second) (expected, second) = (second, expected);
                expected /= 100; second /= 100;
                // CE integer percent checks use its Single ratio fields.
                if (_single || !_floating) { expected = (float)expected; second = (float)second; }
            }
            else
            {
                if (_single) { expected = (float)expected; second = (float)second; }
                if (!double.IsFinite(expected) || !double.IsFinite(second)) throw new FormatException("Value exceeds the selected floating-point type.");
                if (_mode != MemoryFloatScanMode.Exact && digits != 0)
                { expected = Round(expected, _single); second = Round(second, _single); }
                if (_comparison == MemoryValueComparison.Between && expected > second) (expected, second) = (second, expected);
            }
            _expected = expected; _second = second;
            _minimum = _single ? (float)(expected - _step) : expected - _step;
            _maximum = _single ? (float)(expected + _step) : expected + _step;
            // The supplied CE source uses svalue in both Single and Double By routines.
            _delta = _mode == MemoryFloatScanMode.Exact ? expected : singleDelta;
        }
        else
        {
            _integer = ParseInteger(options.Value);
            _integerSecond = _comparison == MemoryValueComparison.Between ? ParseInteger(options.SecondValue ?? "") : 0;
            if (_comparison == MemoryValueComparison.Between && _integer > _integerSecond) (_integer, _integerSecond) = (_integerSecond, _integer);
        }
    }
    internal static bool RequiresValue(MemoryValueComparison comparison) => comparison is not
        (MemoryValueComparison.UnknownInitialValue or MemoryValueComparison.Changed or MemoryValueComparison.Unchanged or MemoryValueComparison.Increased or MemoryValueComparison.Decreased);
    private static string NormalizeFloat(string text)
    {
        string value = text.Trim();
        // CE retries the alternate decimal separator. Group separators are not accepted.
        if (!value.Contains('.') && value.Count(c => c == ',') == 1) value = value.Replace(',', '.');
        return value;
    }
    private static double ParseFloat(string text)
    {
        if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double result) || !double.IsFinite(result))
            throw new FormatException($"Invalid finite floating-point value: '{text}'.");
        return result;
    }
    private decimal ParseInteger(string text)
    {
        if (!MemoryValueSample.TryParse(text, Kind, false, out var value) || value is null)
            throw new FormatException($"Could not parse '{text}' as {Kind}.");
        return ReadInteger(value.Bytes);
    }
    private decimal ReadInteger(ReadOnlySpan<byte> bytes) => Kind switch
    {
        MemoryValueKind.Byte => bytes[0], MemoryValueKind.SByte => unchecked((sbyte)bytes[0]),
        MemoryValueKind.Int16 => BinaryPrimitives.ReadInt16LittleEndian(bytes), MemoryValueKind.UInt16 => BinaryPrimitives.ReadUInt16LittleEndian(bytes),
        MemoryValueKind.Int32 => BinaryPrimitives.ReadInt32LittleEndian(bytes), MemoryValueKind.UInt32 => BinaryPrimitives.ReadUInt32LittleEndian(bytes),
        MemoryValueKind.Int64 => BinaryPrimitives.ReadInt64LittleEndian(bytes), MemoryValueKind.UInt64 => BinaryPrimitives.ReadUInt64LittleEndian(bytes),
        _ => throw new InvalidOperationException("Not an integer scan.")
    };
    private double ReadFloat(ReadOnlySpan<byte> bytes) => _single ? BinaryPrimitives.ReadSingleLittleEndian(bytes) : BinaryPrimitives.ReadDoubleLittleEndian(bytes);
    private double Round(double value, bool single)
    {
        double scale = single ? (float)_step : _step;
        if (scale == 0) return value;
        double quotient = single ? (float)((float)value / (float)scale) : value / scale;
        // FPC RoundTo uses an Int64 Round intermediate. Preserve huge finite
        // candidates instead of emulating undefined integer-overflow behavior.
        if (!double.IsFinite(quotient) || Math.Abs(quotient) >= 9223372036854775808d) return value;
        double rounded = Math.Round(quotient, MidpointRounding.ToEven);
        return single ? (float)((float)rounded * (float)scale) : rounded * scale;
    }
    public bool Matches(ReadOnlySpan<byte> current, ReadOnlySpan<byte> previous = default, bool? backingChanged = null)
    {
        if (current.Length != Size || !previous.IsEmpty && previous.Length != Size) return false;
        if (_floating) return MatchesFloat(current, previous, backingChanged);
        decimal now = ReadInteger(current), old = previous.IsEmpty ? 0 : ReadInteger(previous);
        if (_percentage)
        {
            var (lower, upper) = PercentageBounds((double)old);
            if (double.IsNaN(lower) || double.IsNaN(upper)) return false;
            // Inputs are at most UInt64, so bounds beyond Decimal's range
            // have an unambiguous ordering and need no narrowing conversion.
            int CompareBound(double bound) => bound >= (double)decimal.MaxValue ? -1 : bound <= (double)decimal.MinValue ? 1
                : now.CompareTo((decimal)Math.Truncate(bound));
            return CompareBound(lower) > 0 && (_comparison == MemoryValueComparison.Between ? CompareBound(upper) <= 0 : CompareBound(upper) < 0);
        }
        return _comparison switch
        {
            MemoryValueComparison.UnknownInitialValue => true,
            MemoryValueComparison.Exact => now == _integer, MemoryValueComparison.NotEqual => now != _integer,
            MemoryValueComparison.GreaterThan => now > _integer, MemoryValueComparison.GreaterThanOrEqual => now >= _integer,
            MemoryValueComparison.LessThan => now < _integer, MemoryValueComparison.LessThanOrEqual => now <= _integer,
            MemoryValueComparison.Between => now >= _integer && now <= _integerSecond,
            MemoryValueComparison.Changed => now != old, MemoryValueComparison.Unchanged => now == old,
            MemoryValueComparison.Increased => now > old, MemoryValueComparison.Decreased => now < old,
            MemoryValueComparison.IncreasedBy => now - old == _integer, MemoryValueComparison.DecreasedBy => old - now == _integer,
            _ => throw new ArgumentOutOfRangeException()
        };
    }
    private bool MatchesFloat(ReadOnlySpan<byte> current, ReadOnlySpan<byte> previous, bool? backingChanged)
    {
        double now = ReadFloat(current), old = previous.IsEmpty ? 0 : ReadFloat(previous);
        // CE materialized floating results exclude NaN/infinity. Initial
        // unknown snapshots bypass this predicate and preserve raw bytes.
        if (!_allowNonFinite && !double.IsFinite(now)) return false;
        if (_percentage)
        {
            var (lower, upper) = PercentageBounds(old);
            return now > lower && (_comparison == MemoryValueComparison.Between ? now <= upper : now < upper);
        }
        bool rawChanged = backingChanged ?? !current.SequenceEqual(previous);
        bool Exact() => _mode switch
        {
            MemoryFloatScanMode.Exact => now == _expected,
            MemoryFloatScanMode.Rounded => Round(now, _single) == _expected,
            MemoryFloatScanMode.ExtremeRounded => _single && !_exclusiveExtreme ? now >= _minimum && now <= _maximum : now > _minimum && now < _maximum,
            MemoryFloatScanMode.Truncated => now >= _expected && now < _maximum,
            _ => throw new ArgumentOutOfRangeException()
        };
        bool Difference(bool decreasing)
        {
            if (_expected == 0) return now == old;
            if (!rawChanged) return false;
            double target = decreasing ? old - _delta : old + _delta;
            if (_mode == MemoryFloatScanMode.Exact) return now == (_single ? (float)target : target);
            return Round(now, _single) == Round(target, _single);
        }
        return _comparison switch
        {
            MemoryValueComparison.UnknownInitialValue => true,
            MemoryValueComparison.Exact => Exact(), MemoryValueComparison.NotEqual => !Exact(),
            MemoryValueComparison.GreaterThan => now > _expected, MemoryValueComparison.GreaterThanOrEqual => now >= _expected,
            MemoryValueComparison.LessThan => now < _expected, MemoryValueComparison.LessThanOrEqual => now <= _expected,
            MemoryValueComparison.Between => now >= _expected && now <= _second,
            MemoryValueComparison.Changed => now != old, MemoryValueComparison.Unchanged => now == old,
            MemoryValueComparison.Increased => now > old, MemoryValueComparison.Decreased => now < old,
            MemoryValueComparison.IncreasedBy => Difference(false), MemoryValueComparison.DecreasedBy => Difference(true),
            _ => throw new ArgumentOutOfRangeException()
        };
    }
    private (double Lower, double Upper) PercentageBounds(double old)
    {
        double lower, upper;
        double Product(double ratio) => _single ? (float)((float)old * (float)ratio) : old * ratio;
        double Add(double delta) => _single ? (float)((float)old + (float)delta) : old + delta;
        switch (_comparison)
        {
            case MemoryValueComparison.IncreasedBy: lower = Add(Product(_expected)); upper = Add(Product(_second)); break;
            case MemoryValueComparison.DecreasedBy: lower = Add(-Product(_second)); upper = Add(-Product(_expected)); break;
            case MemoryValueComparison.Between: lower = Product(_expected); upper = Product(_second); break;
            default: throw new InvalidOperationException("Percentage scans require Between, IncreasedBy or DecreasedBy.");
        }
        return (lower, upper);
    }
}
