namespace DogeDebugger.Core.Search;

[Flags]
public enum MemoryScanNumericTypes
{
    None = 0,
    Byte = 1,
    Int16 = 2,
    Int32 = 4,
    Int64 = 8,
    Single = 16,
    Double = 32,
    All = Byte | Int16 | Int32 | Int64 | Single | Double
}

internal static class MemoryScanNumericTypeSelection
{
    // Keep address/type ordering identical for materialized records, raw
    // snapshots and the sparse reference index.
    private static readonly (MemoryScanNumericTypes Flag, MemoryValueKind Kind)[] Types =
    [
        (MemoryScanNumericTypes.Byte, MemoryValueKind.Byte),
        (MemoryScanNumericTypes.Int16, MemoryValueKind.Int16),
        (MemoryScanNumericTypes.Int32, MemoryValueKind.Int32),
        (MemoryScanNumericTypes.Int64, MemoryValueKind.Int64),
        (MemoryScanNumericTypes.Single, MemoryValueKind.Single),
        (MemoryScanNumericTypes.Double, MemoryValueKind.Double)
    ];

    internal static void Validate(MemoryValueScanOptions options)
    {
        if (options.Kind == MemoryValueKind.AllTypes &&
            (options.IncludedNumericTypes & ~MemoryScanNumericTypes.All) != 0)
            throw new ArgumentException("Unsupported numeric type flags for an AllTypes scan.");
    }

    internal static MemoryValueKind[] GetKinds(MemoryValueScanOptions options)
    {
        Validate(options);
        return options.Kind == MemoryValueKind.AllTypes
            ? Types.Where(item => (options.IncludedNumericTypes & item.Flag) != 0).Select(item => item.Kind).ToArray()
            : [options.Kind];
    }

    internal static MemoryScanAddressFilter FilterFor(MemoryValueScanOptions options, MemoryValueKind kind)
    {
        var filter = MemoryScanAddressFilter.FromOptions(options);
        if (options.Kind != MemoryValueKind.AllTypes || !options.AlignAllTypesNaturally) return filter;
        // CE memscan.pas: Qword and Double use 4-byte alignment, not 8.
        uint alignment = kind switch
        {
            MemoryValueKind.Byte => 1,
            MemoryValueKind.Int16 => 2,
            MemoryValueKind.Int32 or MemoryValueKind.Int64 or MemoryValueKind.Single or MemoryValueKind.Double => 4,
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };
        return filter.IntersectTypeAlignment(alignment);
    }
}
