using System.Globalization;
using System.IO;
using System.Xml;
using System.Xml.Linq;

namespace DogeDebugger.Core.Search;

/// <summary>
/// CT is a document, not a list of resolved addresses. Keep expressions, child
/// records and extension nodes intact even when no process is open.
/// </summary>
public sealed partial class CheatTableDocument
{
    private readonly XElement _root;
    public List<CheatTableEntry> Entries { get; } = [];
    public int Version => (int?)_root.Attribute("CheatEngineTableVersion") ?? 46;
    public string LuaScript => _root.Element("LuaScript")?.Value ?? string.Empty;
    public IReadOnlyList<CheatTableFile> Files { get { FlushFiles(); return _root.Element("Files")?.Elements().Select(SnapshotFile).ToArray() ?? []; } }
    public CheatTableFile? FindFile(string name)
    {
        FlushFiles();
        return FindFileNode(name) is { } found ? SnapshotFile(found) : null;
    }
    internal int FilesRevision { get; private set; }
    public byte[] ReadFile(string name) => FindFile(name)?.ReadBytes()
        ?? throw new FileNotFoundException($"Table file not found: {name}.", name);
    public void PutFile(string name, ReadOnlySpan<byte> bytes, bool replace = false)
    {
        XElement? files = _root.Element("Files");
        XElement? existing = files?.Elements().FirstOrDefault(file => ((string?)file.Attribute("Name") ?? file.Name.LocalName) == name);
        if (existing is not null && !replace) throw new InvalidDataException($"A table file named '{name}' already exists.");
        XElement encoded = CheatTableFileCodec.Encode(name, bytes, existing?.Name.LocalName ?? "File" + (files?.Elements().Count() ?? 0));
        if (existing is not null)
        {
            bool temporary = _runtimeFiles.TryGetValue(existing, out var original) && original.DoNotSave;
            if (_runtimeFiles.Remove(existing, out var runtime)) runtime.Deleted = true;
            existing.Value = encoded.Value;
            existing.SetAttributeValue("Name", name);
            existing.SetAttributeValue("Encoding", "Ascii85");
            if (temporary) _runtimeFiles[existing] = new(this, existing) { DoNotSave = true };
        }
        else
        {
            if (files is null) { files = new XElement("Files"); _root.Add(files); }
            files.Add(encoded);
        }
        FilesRevision++;
    }
    public bool RemoveFile(string name)
    {
        var node = _root.Element("Files")?.Elements().FirstOrDefault(file => ((string?)file.Attribute("Name") ?? file.Name.LocalName) == name);
        if (node is null) return false;
        if (_runtimeFiles.Remove(node, out var runtime)) runtime.Deleted = true;
        node.Remove();
        FilesRevision++;
        return true;
    }
    public void CopyFilesFrom(CheatTableDocument source)
    {
        source.FlushFiles();
        if (ReferenceEquals(source, this)) return;
        FlushFiles();
        XElement? replacement = source._root.Element("Files") is { } files ? new(files) : null;
        XElement? current = _root.Element("Files");
        HashSet<XElement> retained = [];
        foreach (XElement incoming in replacement?.Elements().ToArray() ?? [])
        {
            XElement? same = current?.Elements().FirstOrDefault(node => !retained.Contains(node) && XNode.DeepEquals(node, incoming));
            if (same is null) continue;
            retained.Add(same);
            same.Remove(); incoming.ReplaceWith(same);
        }
        foreach (var pair in _runtimeFiles.Where(pair => !retained.Contains(pair.Key)).ToArray())
        { pair.Value.Deleted = true; _runtimeFiles.Remove(pair.Key); }
        if (current is not null)
        {
            if (replacement is null) current.Remove(); else current.ReplaceWith(replacement);
        }
        else if (replacement is not null) _root.Add(replacement);
        CopyTemporaryFlags(source);
        FilesRevision++;
    }
    public IEnumerable<XElement> Metadata { get { FlushFiles(); return _root.Elements().Where(e => e.Name != "CheatEntries").Select(e => new XElement(e)); } }

    public CheatTableDocument() : this(new XElement("CheatTable", new XAttribute("CheatEngineTableVersion", 46))) { }
    private CheatTableDocument(XElement root) => _root = root;

    public static CheatTableDocument Parse(string xml)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(xml);
        using StringReader text = new(xml);
        using XmlReader reader = XmlReader.Create(text, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersInDocument = 128 * 1024 * 1024,
            IgnoreWhitespace = false
        });
        XDocument parsed = XDocument.Load(reader, LoadOptions.PreserveWhitespace | LoadOptions.SetLineInfo);
        if (parsed.Root is not { Name.LocalName: "CheatTable" } root || root.Name.Namespace != XNamespace.None)
            throw new InvalidDataException("Expected a CheatTable document.");
        CheatTableDocument document = new(new XElement(root));
        foreach (XElement entry in root.Element("CheatEntries")?.Elements("CheatEntry") ?? [])
            document.Entries.Add(CheatTableEntry.Parse(entry, 0));
        document.ValidateIds();
        return document;
    }

    public IEnumerable<CheatTableEntry> EnumerateEntries()
    {
        Stack<CheatTableEntry> pending = new(Entries.AsEnumerable().Reverse());
        while (pending.TryPop(out var entry))
        {
            yield return entry;
            for (int index = entry.Children.Count - 1; index >= 0; index--) pending.Push(entry.Children[index]);
        }
    }

    public string Serialize()
    {
        FlushFiles();
        ValidateIds();
        XElement root = new(_root);
        var sourceFiles = _root.Element("Files")?.Elements().ToArray() ?? [];
        var outputFiles = root.Element("Files")?.Elements().ToArray() ?? [];
        for (int i = 0; i < sourceFiles.Length; i++)
            if (_runtimeFiles.TryGetValue(sourceFiles[i], out var file) && file.DoNotSave) outputFiles[i].Remove();
        root.Element("CheatEntries")?.Remove();
        root.AddFirst(new XElement("CheatEntries", Entries.Select(e => e.ToXml())));
        return new XDocument(new XDeclaration("1.0", "utf-8", null), root).ToString(SaveOptions.DisableFormatting);
    }

    public void Append(CheatTableDocument other)
    {
        ArgumentNullException.ThrowIfNull(other);
        FlushFiles();
        HashSet<int> ids = EnumerateEntries().Where(e => e.Id.HasValue).Select(e => e.Id!.Value).ToHashSet();
        if (other.EnumerateEntries().Any(e => e.Id is int id && ids.Contains(id)))
            throw new InvalidDataException("The imported table contains record IDs already present in this workspace.");
        // Root scripts and custom sections can reference record IDs. Never
        // silently concatenate or overwrite a second conflicting definition.
        foreach (XElement metadata in other.Metadata)
        {
            XElement? existing = _root.Element(metadata.Name);
            if (existing is not null && !XNode.DeepEquals(existing, metadata))
                throw new InvalidDataException($"Conflicting table metadata: {metadata.Name}. Import it in a new search tab.");
        }
        foreach (XElement metadata in other.Metadata)
            if (_root.Element(metadata.Name) is null)
            {
                _root.Add(metadata);
                if (metadata.Name == "Files") FilesRevision++;
            }
        CopyTemporaryFlags(other);
        Entries.AddRange(other.Entries.Select(e => e.Clone()));
    }

    private void ValidateIds()
    {
        HashSet<int> ids = [];
        foreach (var entry in EnumerateEntries())
            if (entry.Id is int id && !ids.Add(id)) throw new InvalidDataException($"Duplicate CheatEntry ID: {id}.");
    }
}

public sealed class CheatTableEntry
{
    private readonly XElement _xml;
    public List<CheatTableEntry> Children { get; } = [];
    public CheatTableEntry() : this(new XElement("CheatEntry")) { }
    private CheatTableEntry(XElement xml) => _xml = xml;

    public int? Id { get => ReadInt("ID"); set => Set("ID", value); }
    public string Description
    {
        get
        {
            string value = Get("Description");
            return value.Length >= 2 && value[0] == '"' && value[^1] == '"' ? value[1..^1] : value;
        }
        set => Set("Description", $"\"{value}\"");
    }
    public string AddressExpression { get => Get("Address"); set => Set("Address", value); }
    public string VariableType { get => Get("VariableType", "4 Bytes"); set => Set("VariableType", value); }
    public bool IsCustom => VariableType.Equals("Custom", StringComparison.OrdinalIgnoreCase);
    public string CustomTypeName { get => Get("CustomType"); set => Set("CustomType", value); }
    public bool IsGroup { get => Get("GroupHeader") == "1"; set => Set("GroupHeader", value ? "1" : null); }
    public bool IsAddressGroup => IsGroup && !string.IsNullOrWhiteSpace(AddressExpression);
    public bool IsScript => string.Equals(VariableType, "Auto Assembler Script", StringComparison.OrdinalIgnoreCase);
    public string Script { get => Get("AssemblerScript"); set => Set("AssemblerScript", value); }
    public bool IsHexadecimal { get => Get("ShowAsHex") == "1"; set => Set("ShowAsHex", value ? "1" : "0"); }
    public bool? SignedOverride
    {
        get => _xml.Element("ShowAsSigned") is { } node ? node.Value == "1" : null;
        set => Set("ShowAsSigned", value is { } signed ? signed ? "1" : "0" : null);
    }
    internal bool InheritedSigned { get; set; }
    public bool IsSigned { get => SignedOverride ?? InheritedSigned; set => SignedOverride = value; }
    public bool IsString => VariableType.ToUpperInvariant() is "STRING" or "UNICODE STRING" or "CODEPAGE STRING";
    public bool IsUnicode { get => Get("Unicode") == "1" || VariableType.Equals("Unicode String", StringComparison.OrdinalIgnoreCase); set => Set("Unicode", value ? "1" : "0"); }
    public bool UsesCodePage { get => Get("CodePage") == "1" || VariableType.Equals("CodePage String", StringComparison.OrdinalIgnoreCase); set => Set("CodePage", value ? "1" : "0"); }
    public int? StringCodePage
    {
        get => (int?)_xml.Element("DogeStringEncoding")?.Attribute("CodePage");
        set
        {
            XElement? node = _xml.Element("DogeStringEncoding");
            if (node is null && value is not null) { node = new XElement("DogeStringEncoding"); _xml.Add(node); }
            node?.SetAttributeValue("CodePage", value);
            if (node is not null && !node.HasAttributes && !node.HasElements && node.Value.Length == 0) node.Remove();
        }
    }
    public bool ZeroTerminate { get => Get("ZeroTerminate", "1") != "0"; set => Set("ZeroTerminate", value ? "1" : "0"); }
    public int Length { get => ReadInt("Length") ?? 10; set => Set("Length", value); }
    public int ByteLength { get => ReadInt("ByteLength") ?? 1; set => Set("ByteLength", value); }
    public int BitStart { get => ReadInt("BitStart") ?? 0; set => Set("BitStart", value); }
    public int BitLength { get => ReadInt("BitLength") ?? 1; set => Set("BitLength", value); }
    public bool ShowAsBinary { get => Get("ShowAsBinary") == "1"; set => Set("ShowAsBinary", value ? "1" : "0"); }
    public string StoredValue { get => Get("Value"); set => Set("Value", value); }
    public IReadOnlyList<string> Offsets => _xml.Element("Offsets")?.Elements("Offset").Select(e => e.Value).ToArray() ?? [];
    public IReadOnlyList<MemoryRecordOffset> OffsetDefinitions => _xml.Element("Offsets")?.Elements("Offset")
        .Select(e => new MemoryRecordOffset(e)).ToArray() ?? [];
    internal int OffsetRevision { get; private set; }
    public bool HasOption(string name) => (string?)_xml.Element("Options")?.Attribute(name) == "1";
    public string? DropDownList => _xml.Element("DropDownList")?.Value;
    public string DropDownLink { get => Get("DropDownListLink"); set => Set("DropDownListLink", string.IsNullOrWhiteSpace(value) ? null : value); }
    public bool DropDownReadOnly => (string?)_xml.Element("DropDownList")?.Attribute("ReadOnly") == "1";
    public bool DropDownDescriptionOnly => (string?)_xml.Element("DropDownList")?.Attribute("DescriptionOnly") == "1";
    public bool DisplayAsDropDownItem => (string?)_xml.Element("DropDownList")?.Attribute("DisplayValueAsItem") == "1";
    public string? Color => _xml.Element("Color")?.Value;
    internal void SetColor(string color) => Set("Color", color);
    internal void ApplyDefinition(CheatTableEntry source)
    {
        // Keep the live entry identity and child objects while replacing only
        // its definition. Lua userdata must survive property edits.
        _xml.ReplaceAttributes(source._xml.Attributes());
        _xml.ReplaceNodes(source._xml.Nodes());
        OffsetRevision++;
    }
    public IReadOnlyList<MemoryRecordHotkey> Hotkeys => _xml.Element("Hotkeys")?.Elements("Hotkey")
        .Select(node => new MemoryRecordHotkey(node)).ToArray() ?? [];

    public void SetHotkeys(IEnumerable<MemoryRecordHotkey> hotkeys)
    {
        MemoryRecordHotkey[] values = hotkeys.ToArray();
        HashSet<int> ids = [];
        foreach (var value in values)
        {
            if (value.Id is int id && !ids.Add(id)) throw new FormatException($"Duplicate hotkey ID: {id}.");
        }
        foreach (var value in values.Where(h => h.Id is null))
        {
            int id = 0;
            while (ids.Contains(id)) id++;
            value.Id = id;
            ids.Add(id);
        }
        _xml.Element("Hotkeys")?.Remove();
        if (values.Length > 0) _xml.Add(new XElement("Hotkeys", values.Select(h => h.ToXml())));
    }

    public void SetOption(string name, bool enabled)
    {
        XElement? options = _xml.Element("Options");
        if (options is null && !enabled) return;
        if (options is null) { options = new XElement("Options"); _xml.Add(options); }
        options.SetAttributeValue(name, enabled ? "1" : null);
        if (!options.HasAttributes && !options.HasElements) options.Remove();
    }

    public void SetDropDown(string content, bool readOnly, bool descriptionOnly, bool displayAsItem)
    {
        if (string.IsNullOrEmpty(content)) { _xml.Element("DropDownList")?.Remove(); return; }
        XElement? list = _xml.Element("DropDownList");
        if (list is null) { list = new XElement("DropDownList"); _xml.Add(list); }
        list.Value = content;
        list.SetAttributeValue("ReadOnly", readOnly ? "1" : null);
        list.SetAttributeValue("DescriptionOnly", descriptionOnly ? "1" : null);
        list.SetAttributeValue("DisplayValueAsItem", displayAsItem ? "1" : null);
    }

    public void SetOffsets(IEnumerable<string> offsets)
    {
        SetOffsetDefinitions(offsets.Select(text => new MemoryRecordOffset { Expression = text }));
    }

    public void SetOffsetDefinitions(IEnumerable<MemoryRecordOffset> offsets)
    {
        XElement[] values = offsets.Select(offset => offset.ToXml()).ToArray();
        if (values.Length > 128) throw new FormatException("Pointer chain exceeds 128 offsets.");
        XElement? container = _xml.Element("Offsets");
        XElement[] previous = container?.Elements("Offset").ToArray() ?? [];
        if (previous.Length == values.Length && previous.Zip(values).All(pair => XNode.DeepEquals(pair.First, pair.Second))) return;
        if (container is null && values.Length > 0) { container = new XElement("Offsets"); _xml.Add(container); }
        if (container is not null)
        {
            int common = Math.Min(previous.Length, values.Length);
            for (int i = 0; i < common; i++) previous[i].ReplaceWith(values[i]);
            for (int i = common; i < previous.Length; i++) previous[i].Remove();
            for (int i = common; i < values.Length; i++)
            {
                if (i == 0) container.AddFirst(values[i]);
                else values[i - 1].AddAfterSelf(values[i]);
            }
            if (!container.HasAttributes && !container.HasElements) container.Remove();
        }
        OffsetRevision++;
    }

    public CheatTableEntry Clone()
    {
        var copy = Parse(ToXml(), 0);
        void CopyContext(CheatTableEntry source, CheatTableEntry target)
        {
            target.InheritedSigned = source.InheritedSigned;
            for (int i = 0; i < source.Children.Count; i++) CopyContext(source.Children[i], target.Children[i]);
        }
        CopyContext(this, copy); return copy;
    }
    internal static CheatTableEntry Parse(XElement xml, int depth)
    {
        if (depth > 128) throw new InvalidDataException("CheatEntry nesting exceeds 128 levels.");
        CheatTableEntry entry = new(new XElement(xml));
        foreach (XElement child in xml.Element("CheatEntries")?.Elements("CheatEntry") ?? [])
            entry.Children.Add(Parse(child, depth + 1));
        return entry;
    }

    public XElement ToXml()
    {
        XElement xml = new(_xml);
        xml.Element("CheatEntries")?.Remove();
        if (Children.Count > 0) xml.Add(new XElement("CheatEntries", Children.Select(child => child.ToXml())));
        return xml;
    }

    private string Get(string name, string fallback = "") => _xml.Element(name)?.Value ?? fallback;
    private int? ReadInt(string name) => _xml.Element(name) is { } node
        ? int.Parse(node.Value, NumberStyles.Integer, CultureInfo.InvariantCulture) : null;
    private void Set(string name, object? value)
    {
        if (value is null) _xml.Element(name)?.Remove();
        else _xml.SetElementValue(name, value);
    }
}
