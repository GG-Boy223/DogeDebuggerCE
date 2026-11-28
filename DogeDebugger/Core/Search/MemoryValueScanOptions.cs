using System.Text;

namespace DogeDebugger.Core.Search;

public sealed class MemoryValueScanOptions
{
    internal MemoryValueScanOptions Snapshot()
    {
        var copy = (MemoryValueScanOptions)MemberwiseClone();
        copy.TextEncoding = (Encoding)TextEncoding.Clone();
        return copy;
    }
    // Exact retains the original API's finite-value equality semantics.
    // The CE-facing UI explicitly selects Rounded by default.
    public MemoryFloatScanMode FloatMode { get; set; } = MemoryFloatScanMode.Exact;
    public bool Percentage { get; set; }
    public MemoryValueKind Kind { get; set; } = MemoryValueKind.Int32;

    public MemoryScanNumericTypes IncludedNumericTypes { get; set; } = MemoryScanNumericTypes.All;
    public bool IncludeCustomTypes { get; set; }
    public bool ResultHexadecimal { get; set; }
    internal int? ResultDisplayByteSize { get; set; }
    internal MemoryCustomType[]? AllCustomTypeBindings { get; set; }

    // Explicit because Alignment == 1 cannot distinguish CE's fast scan at
    // stride one from a scan with fast scan disabled. Existing API defaults
    // retain their bytewise AllTypes interpretation.
    public bool AlignAllTypesNaturally { get; set; }

    public MemoryValueComparison Comparison { get; set; } = MemoryValueComparison.Exact;

    public string Value { get; set; } = string.Empty;

    public string? SecondValue { get; set; }

    public string? ModuleName { get; set; }

    public ulong StartAddress { get; set; }

    public ulong EndAddress { get; set; } = ulong.MaxValue;

    public int Alignment { get; set; } = 1;
    /// <summary>When set, matches these hexadecimal low digits instead of Alignment. Leading zeros are significant.</summary>
    public string? AddressSuffix { get; set; }

    public int MaximumResults { get; set; } = 100_000;

    public bool SearchPrivateMemory { get; set; } = true;

    public bool SearchImageMemory { get; set; } = true;

    public bool SearchMappedMemory { get; set; }

    public bool WritableOnly { get; set; }

    public bool ExecutableOnly { get; set; }

    public bool? RequireWritable { get; set; }

    public bool? RequireExecutable { get; set; }

    public bool? RequireCopyOnWrite { get; set; }

    public bool PauseWhileScanning { get; set; }

    public bool IgnoreCase { get; set; }

    public Encoding TextEncoding { get; set; } = Encoding.UTF8;

    public bool IncludeAddressListStrings { get; set; }

    public bool ZeroTerminate { get; set; }

    public int BitStart { get; set; }

    public int BitLength { get; set; }

    /// <summary>Binary scan input is an unsigned decimal integer; false selects a bit string with ?/* wildcards.</summary>
    public bool BinaryStringAsDecimal { get; set; }
    public string CustomTypeName { get; set; } = "";
    internal MemoryCustomType? CustomTypeBinding { get; set; }
}

public enum MemoryFloatScanMode { Exact, Rounded, ExtremeRounded, Truncated }
