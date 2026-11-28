using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Text;

namespace DogeDebugger.Core.Search;

/// <summary>Immutable interpretation captured with scan bytes, independent of later UI choices.</summary>
public sealed partial record MemoryStringFormat(int CodePage, bool ZeroTerminate)
{
    private static readonly ConcurrentDictionary<int, Encoding> Encodings = new();
    static MemoryStringFormat() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    public static int SystemCodePage => checked((int)GetACP());
    public int CodeUnitSize => CodePage is 1200 or 1201 ? 2 : CodePage is 12000 or 12001 ? 4 : 1;
    public string DisplayName => CodePage switch
    {
        65001 => "UTF-8", 1200 => "UTF-16", 1201 => "UTF-16 BE", 12000 => "UTF-32 LE", 12001 => "UTF-32 BE",
        936 => "GBK", 54936 => "GB18030", 950 => "Big5", 932 => "Shift-JIS", 20127 => "ASCII", 1252 => "Windows-1252",
        _ => $"CP{CodePage}"
    };
    private Encoding StrictEncoding => Encodings.GetOrAdd(CodePage, static codePage =>
    {
        if (codePage <= 0) throw new ArgumentOutOfRangeException(nameof(codePage), "Encoding must be a concrete positive code page.");
        return Encoding.GetEncoding(codePage, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
    });
    // Encoding's fallback properties are mutable. Never expose the shared
    // codec to a caller that could alter another record's interpretation.
    public Encoding GetEncoding() => (Encoding)StrictEncoding.Clone();
    public byte[] Encode(string value) => StrictEncoding.GetBytes(value);
    public byte[] EncodeSearch(string value)
    {
        byte[] payload = Encode(value);
        return ZeroTerminate ? [.. payload, .. new byte[CodeUnitSize]] : payload;
    }
    public int ContentByteCount(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length % CodeUnitSize != 0) throw new DecoderFallbackException("Incomplete string code unit.");
        for (int i = 0; i < bytes.Length; i += CodeUnitSize)
            if (bytes.Slice(i, CodeUnitSize).IndexOfAnyExcept((byte)0) < 0) return i;
        return bytes.Length;
    }
    public string DecodeValue(ReadOnlySpan<byte> bytes) => StrictEncoding.GetString(bytes[..ContentByteCount(bytes)]);
    public string DecodeSearch(ReadOnlySpan<byte> bytes) => StrictEncoding.GetString(bytes);
    public static MemoryStringFormat FromOptions(MemoryValueScanOptions options) =>
        new(options.Kind == MemoryValueKind.Utf16String ? 1200 : options.TextEncoding.CodePage, options.ZeroTerminate);
    public static MemoryStringFormat FromEntry(CheatTableEntry entry) =>
        new(entry.StringCodePage ?? (entry.IsUnicode ? 1200 : entry.UsesCodePage ? SystemCodePage : 65001), entry.ZeroTerminate);
    public void ApplyTo(CheatTableEntry entry)
    {
        _ = GetEncoding();
        entry.VariableType = "String";
        entry.IsUnicode = CodePage == 1200;
        entry.UsesCodePage = CodePage != 1200 && CodePage == SystemCodePage && CodePage != 65001;
        entry.StringCodePage = CodePage is 65001 or 1200 ? null : CodePage;
        entry.ZeroTerminate = ZeroTerminate;
    }
    [LibraryImport("kernel32.dll")]
    private static partial uint GetACP();
}
