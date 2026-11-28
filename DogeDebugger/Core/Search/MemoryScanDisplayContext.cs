namespace DogeDebugger.Core.Search;

internal static class MemoryScanDisplayContext
{
    internal static int Width(MemoryValueScanOptions options, MemoryValueMatch row, int allWidth)
    {
        // CE TMemScan.Getbinarysize reports bits; menu filtering divides by 8.
        return options.Kind switch
        {
            MemoryValueKind.AllTypes => Math.Max(8, allWidth),
            MemoryValueKind.Grouped => 1,
            MemoryValueKind.Binary => (row.BitFormat?.Length ?? options.BitLength) / 8,
            MemoryValueKind.Custom => row.CustomFormat?.Type.ByteSize ?? row.CurrentBytes.Length,
            MemoryValueKind.Utf8String or MemoryValueKind.Utf16String => row.CurrentBytes.Length -
                (row.StringFormat is { ZeroTerminate: true } text ? text.CodeUnitSize : 0),
            _ => row.CurrentBytes.Length
        };
    }
    internal static int AllWidth(MemoryValueScanOptions options) => options.ResultDisplayByteSize ?? options.AllCustomTypeBindings?
        .Select(type => type.Info.ByteSize).DefaultIfEmpty(8).Max() ?? 8;
}
