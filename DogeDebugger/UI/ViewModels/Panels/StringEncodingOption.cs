using System.Text;
using DogeDebugger.Core.Search;

namespace DogeDebugger.UI.ViewModels.Panels;

public enum StringEncodingKind
{
    Utf8,
    Gbk,
    Ascii,
    Utf16,
    Big5,
    Utf16BigEndian,
    Utf32,
    Utf32BigEndian,
    ShiftJis,
    EucKr,
    Gb18030,
    Latin1,
    Windows1252,
    Custom,
    SystemAnsi
}

public sealed record StringEncodingOption(
    string DisplayName,
    StringEncodingKind Value);

public static class StringEncodingCatalog
{
    static StringEncodingCatalog()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    }

    public static Encoding Resolve(
        StringEncodingKind kind,
        int customCodePage)
    {
        int codePage = kind switch
        {
            StringEncodingKind.Utf8 => 65001, StringEncodingKind.Gbk => 936, StringEncodingKind.Ascii => 20127,
            StringEncodingKind.Utf16 => 1200, StringEncodingKind.Big5 => 950, StringEncodingKind.Utf16BigEndian => 1201,
            StringEncodingKind.Utf32 => 12000, StringEncodingKind.Utf32BigEndian => 12001, StringEncodingKind.ShiftJis => 932,
            StringEncodingKind.EucKr => 51949, StringEncodingKind.Gb18030 => 54936, StringEncodingKind.Latin1 => 28591,
            StringEncodingKind.Windows1252 => 1252, StringEncodingKind.Custom => customCodePage,
            StringEncodingKind.SystemAnsi => MemoryStringFormat.SystemCodePage,
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };
        return new MemoryStringFormat(codePage, false).GetEncoding();
    }

    public static bool IsValidCodePage(int codePage)
    {
        try
        {
            _ = new MemoryStringFormat(codePage, false).GetEncoding();
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
        catch (NotSupportedException)
        {
            return false;
        }
    }

    public static IReadOnlyList<StringEncodingOption> Options { get; } =
    [
        new("UTF-8", StringEncodingKind.Utf8), new("UTF-16 LE", StringEncodingKind.Utf16),
        new("UTF-16 BE", StringEncodingKind.Utf16BigEndian), new("UTF-32 LE", StringEncodingKind.Utf32),
        new("UTF-32 BE", StringEncodingKind.Utf32BigEndian), new("系统代码页", StringEncodingKind.SystemAnsi),
        new("ASCII", StringEncodingKind.Ascii), new("GBK (简体中文)", StringEncodingKind.Gbk),
        new("GB18030", StringEncodingKind.Gb18030), new("BIG5 (繁体中文)", StringEncodingKind.Big5),
        new("Shift-JIS (日文)", StringEncodingKind.ShiftJis), new("EUC-KR (韩文)", StringEncodingKind.EucKr),
        new("Latin-1 (ISO-8859-1)", StringEncodingKind.Latin1), new("Windows-1252", StringEncodingKind.Windows1252),
        new("自定义代码页…", StringEncodingKind.Custom)
    ];
    public static StringEncodingKind KindForCodePage(int codePage) => Options
        .FirstOrDefault(option => option.Value is not (StringEncodingKind.Custom or StringEncodingKind.SystemAnsi) &&
            Resolve(option.Value, 936).CodePage == codePage)?.Value ?? StringEncodingKind.Custom;
}
