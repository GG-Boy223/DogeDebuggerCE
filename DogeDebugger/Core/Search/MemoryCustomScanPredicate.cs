using System.Buffers.Binary;

namespace DogeDebugger.Core.Search;

internal sealed class MemoryCustomScanPredicate
{
    private readonly MemoryValueScanOptions _options;
    private readonly MemoryNumericPredicate? _numeric;
    private readonly uint _integerDelta;
    public MemoryCustomType Type { get; }
    public MemoryCustomScanFormat Format { get; }
    public bool NeedsPrevious => _options.Percentage || _options.Comparison is MemoryValueComparison.Changed or MemoryValueComparison.Unchanged or
        MemoryValueComparison.Increased or MemoryValueComparison.Decreased or MemoryValueComparison.IncreasedBy or MemoryValueComparison.DecreasedBy;
    public int LogicalCapacity => Type.Info.Kind == MemoryCustomValueKind.String ? MemoryCustomScanFormat.MaximumTextBytes : 4;
    public MemoryCustomScanPredicate(MemoryValueScanOptions options, bool initial)
    {
        _options = options;
        Type = options.CustomTypeBinding ?? throw new InvalidOperationException("Custom scans must run through their owning address table.");
        if (!string.Equals(options.CustomTypeName, Type.Info.Name, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("Custom type name does not match its binding.");
        Format = new(Type.OwnerId, Type.Info);
        if (initial && NeedsPrevious) throw new InvalidOperationException("This comparison requires a previous custom scan.");
        if (Type.Info.Kind == MemoryCustomValueKind.String)
        {
            if (options.Comparison != MemoryValueComparison.Exact || options.Percentage)
                throw new NotSupportedException("CE string custom types support exact converted-text matching only.");
            return;
        }
        var logical = options.Snapshot(); logical.CustomTypeBinding = null;
        logical.Kind = Type.Info.Kind == MemoryCustomValueKind.Float ? MemoryValueKind.Single : MemoryValueKind.Int32;
        // CE custom integer Between selects unsigned ordering unless a negative
        // endpoint requests signed ordering. Other ordered custom checks are Int32.
        if (Type.Info.Kind == MemoryCustomValueKind.Integer && options.Comparison == MemoryValueComparison.Between && !options.Percentage &&
            !options.Value.TrimStart().StartsWith('-') && !(options.SecondValue ?? "").TrimStart().StartsWith('-')) logical.Kind = MemoryValueKind.UInt32;
        if (Type.Info.Kind == MemoryCustomValueKind.Integer && !options.Percentage && MemoryNumericPredicate.RequiresValue(options.Comparison))
        {
            static string IntegerLiteral(string value, bool unsigned)
            {
                byte[] bytes = MemoryRecordValueCodec.Encode(new() { VariableType = "4 Bytes" }, value, new byte[4]);
                return unsigned ? BinaryPrimitives.ReadUInt32LittleEndian(bytes).ToString(System.Globalization.CultureInfo.InvariantCulture)
                    : BinaryPrimitives.ReadInt32LittleEndian(bytes).ToString(System.Globalization.CultureInfo.InvariantCulture);
            }
            logical.Value = IntegerLiteral(options.Value, logical.Kind == MemoryValueKind.UInt32);
            if (options.Comparison == MemoryValueComparison.Between) logical.SecondValue = IntegerLiteral(options.SecondValue ?? "", logical.Kind == MemoryValueKind.UInt32);
        }
        _numeric = new(logical.Kind, logical, exclusiveExtreme: true, allowNonFinite: true);
        if (Type.Info.Kind == MemoryCustomValueKind.Integer && !options.Percentage && options.Comparison is MemoryValueComparison.IncreasedBy or MemoryValueComparison.DecreasedBy)
            _integerDelta = BinaryPrimitives.ReadUInt32LittleEndian(MemoryRecordValueCodec.Encode(new() { VariableType = "4 Bytes" }, options.Value, new byte[4]));
    }
    public bool Matches(ReadOnlySpan<byte> current, ReadOnlySpan<byte> previous, bool backingChanged = false)
    {
        if (Type.Info.Kind == MemoryCustomValueKind.String)
            return string.Equals(MemoryCustomScanFormat.Utf8.GetString(current), _options.Value,
                _options.IgnoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
        if (Type.Info.Kind == MemoryCustomValueKind.Integer && !_options.Percentage &&
            _options.Comparison is MemoryValueComparison.IncreasedBy or MemoryValueComparison.DecreasedBy)
        {
            int now = BinaryPrimitives.ReadInt32LittleEndian(current), old = BinaryPrimitives.ReadInt32LittleEndian(previous);
            // Int32 + UInt32 in CE's native expression is evaluated in a wider
            // signed intermediate. A negative requested delta is its UInt32 bit pattern.
            long expected = _options.Comparison == MemoryValueComparison.IncreasedBy ? (long)old + _integerDelta : (long)old - _integerDelta;
            return now == expected;
        }
        return _numeric!.Matches(current, previous, backingChanged);
    }
}
