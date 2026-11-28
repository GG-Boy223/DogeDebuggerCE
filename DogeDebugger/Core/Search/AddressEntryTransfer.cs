using System.Globalization;
using System.IO;
using System.Xml;
using System.Xml.Linq;

namespace DogeDebugger.Core.Search;

public enum AddressEntryPlacement { Before, After, Child, RootEnd }
public sealed record AddressEntryPasteOptions(string Find = "", string Replace = "", long AddressAdjustment = 0,
    long FinalOffsetAdjustment = 0, bool IncludeChildren = true, bool AdjustRelativeAddresses = false);

public sealed class AddressEntryTransfer
{
    public string Xml { get; }
    public int RootCount => Roots.Length;
    public int EntryCount { get; }
    internal Guid SourceDocument { get; }
    internal CheatTableEntry[] Roots { get; }
    internal XElement[] Definitions { get; }
    internal AddressEntryTransfer(Guid source, CheatTableEntry[] roots)
    {
        SourceDocument = source; Roots = roots;
        Definitions = roots.Select(entry => entry.ToXml()).ToArray();
        static int Count(CheatTableEntry entry) => checked(1 + entry.Children.Sum(Count));
        EntryCount = roots.Sum(Count);
        Xml = new XDocument(new XDeclaration("1.0", "utf-8", null),
            new XElement("CheatTable", new XElement("CheatEntries", Definitions.Select(node => new XElement(node)))))
            .ToString(SaveOptions.DisableFormatting);
        if (Xml.Length > AddressEntryTransferCodec.MaximumTextCharacters) throw new InvalidOperationException("所选条目超过剪贴板 XML 大小限制。");
    }
}

public static class AddressEntryTransferCodec
{
    public const int MaximumTextCharacters = 128 * 1024 * 1024;
    public static IReadOnlyList<CheatTableEntry> Parse(string xml)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(xml);
        using StringReader input = new(xml);
        using XmlReader reader = XmlReader.Create(input, new XmlReaderSettings
        { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = MaximumTextCharacters });
        XElement? root = XDocument.Load(reader, LoadOptions.PreserveWhitespace).Root;
        if (root?.Name != "CheatTable" || root.Element("CheatEntries") is not { } entries)
            throw new InvalidDataException("剪贴板中没有 CE 地址条目 XML。请先复制地址表条目。");
        CheatTableEntry[] result = entries.Elements("CheatEntry").Select(node => CheatTableEntry.Parse(node, 0)).ToArray();
        if (result.Length == 0) throw new InvalidDataException("剪贴板中的地址条目列表为空。");
        // Clipboard duplicates are valid: the runtime remaps IDs against all
        // existing and incoming records before attaching any node.
        return result;
    }
    public static long ParseAdjustment(string text)
    {
        string digits = text.Trim();
        if (digits.Length == 0) return 0;
        bool negative = digits.StartsWith('-');
        if (digits.StartsWith('+') || digits.StartsWith('-')) digits = digits[1..];
        if (digits.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) digits = digits[2..];
        else if (digits.StartsWith('$')) digits = digits[1..];
        if (digits.Length == 0 || !ulong.TryParse(digits, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out ulong value))
            throw new FormatException("偏移请填写十六进制整数，可带正负号。");
        if (negative)
        {
            if (value > 0x8000000000000000UL) throw new OverflowException("偏移超出 Int64 范围。");
            return unchecked(-(long)value);
        }
        return unchecked((long)value);
    }
}
