using System.Globalization;
using System.Xml.Linq;

namespace DogeDebugger.Core.Search;

/// <summary>A detached editable offset definition; runtime cache state never lives in XML.</summary>
public sealed class MemoryRecordOffset
{
    private readonly XElement _xml;
    public MemoryRecordOffset() : this(new XElement("Offset", "0")) { }
    internal MemoryRecordOffset(XElement xml) => _xml = new XElement(xml);
    public string Expression { get => _xml.Value; set => _xml.Value = value; }
    public int? IntervalMilliseconds
    {
        get => (string?)_xml.Attribute("Interval") is { } value ? int.Parse(value, CultureInfo.InvariantCulture) : null;
        set => _xml.SetAttributeValue("Interval", value);
    }
    public bool UpdateOnFullRefresh
    {
        get => (string?)_xml.Attribute("UpdateOnFullRefresh") == "1";
        set => _xml.SetAttributeValue("UpdateOnFullRefresh", value ? "1" : null);
    }
    public XElement ToXml() => new(_xml);
    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(Expression)) throw new FormatException("Pointer offset expression is empty.");
        if (Expression.Length > 65536 || Expression.Contains('\0')) throw new FormatException("Invalid pointer offset expression length or NUL character.");
        if (IntervalMilliseconds is < 0) throw new FormatException("Pointer offset interval cannot be negative.");
    }
}
