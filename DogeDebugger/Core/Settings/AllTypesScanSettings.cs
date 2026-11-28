using System.Text.Json.Serialization;
using DogeDebugger.Core.Search;

namespace DogeDebugger.Core.Settings;

/// <summary>CE MainUnit2 defaults and the seven global ScanAllTypes switches.</summary>
public sealed class AllTypesScanSettings
{
    public bool Byte { get; set; }
    public bool Int16 { get; set; }
    public bool Int32 { get; set; } = true;
    public bool Int64 { get; set; }
    public bool Single { get; set; } = true;
    public bool Double { get; set; } = true;
    public bool Custom { get; set; }

    [JsonIgnore]
    public MemoryScanNumericTypes NumericTypes =>
        (Byte ? MemoryScanNumericTypes.Byte : 0) | (Int16 ? MemoryScanNumericTypes.Int16 : 0) |
        (Int32 ? MemoryScanNumericTypes.Int32 : 0) | (Int64 ? MemoryScanNumericTypes.Int64 : 0) |
        (Single ? MemoryScanNumericTypes.Single : 0) | (Double ? MemoryScanNumericTypes.Double : 0);
}
