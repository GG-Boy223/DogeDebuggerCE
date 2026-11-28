using System.IO;
using System.Xml.Linq;

namespace DogeDebugger.Core.Search;

public sealed partial class CheatTableDocument
{
    internal Guid DocumentIdentity { get; } = Guid.NewGuid();
    internal Guid? SourceDocumentIdentity { get; private set; }
    internal int? SourceFilesRevision { get; private set; }
    internal void TrackFileEditSource(Guid identity, int revision)
    { SourceDocumentIdentity = identity; SourceFilesRevision = revision; }
    internal void MarkFilesChanged() => FilesRevision++;
    internal void CheckStreamLength(RuntimeTableFile current, long length)
    {
        if (length < 0 || length > CheatTableFileCodec.MaximumFileBytes) throw new InvalidDataException("Table stream exceeds the 64 MiB limit.");
        long allocated = _runtimeFiles.Values.Where(file => !ReferenceEquals(file, current)).Sum(file => file.LoadedLength);
        if (allocated + length > 256L * 1024 * 1024) throw new InvalidDataException("Decoded table streams exceed the 256 MiB table budget.");
    }
    public void SetLuaScript(string source) => _root.SetElementValue("LuaScript", source);
    private readonly Dictionary<XElement, RuntimeTableFile> _runtimeFiles = [];
    private XElement? FindFileNode(string name) => _root.Element("Files")?.Elements()
        .FirstOrDefault(node => ((string?)node.Attribute("Name") ?? node.Name.LocalName) == name);
    private CheatTableFile SnapshotFile(XElement node) => new(node, _runtimeFiles.TryGetValue(node, out var file) && file.DoNotSave);
    private void FlushFiles()
    {
        foreach (var file in _runtimeFiles.Values) file.Flush();
    }
    internal RuntimeTableFile? OpenRuntimeFile(string name)
    {
        XElement? node = FindFileNode(name);
        if (node is null) return null;
        if (!_runtimeFiles.TryGetValue(node, out var file))
            _runtimeFiles[node] = file = new(this, node);
        return file;
    }
    internal RuntimeTableFile CreateRuntimeFile(string name, ReadOnlySpan<byte> bytes)
    {
        PutFile(name, bytes);
        return OpenRuntimeFile(name)!;
    }
    internal void DeleteRuntimeFile(RuntimeTableFile file)
    {
        file.RequireAlive();
        if (!_runtimeFiles.Remove(file.Xml)) throw new InvalidOperationException("Table file belongs to a different document.");
        file.Xml.Remove(); file.Deleted = true; FilesRevision++;
    }
    public void SetFileDoNotSave(string name, bool value)
    {
        RuntimeTableFile file = OpenRuntimeFile(name) ?? throw new FileNotFoundException("Table file not found.", name);
        file.DoNotSave = value;
    }
    public CheatTableDocument Clone()
    {
        FlushFiles();
        CheatTableDocument result = new(new XElement(_root));
        result.Entries.AddRange(Entries.Select(entry => entry.Clone()));
        result.CopyTemporaryFlags(this);
        result.SourceDocumentIdentity = SourceDocumentIdentity;
        result.SourceFilesRevision = SourceFilesRevision;
        return result;
    }
    private void CopyTemporaryFlags(CheatTableDocument source)
    {
        var original = source._root.Element("Files")?.Elements().ToArray() ?? [];
        var copied = _root.Element("Files")?.Elements().ToArray() ?? [];
        for (int i = 0; i < Math.Min(original.Length, copied.Length); i++)
        {
            bool temporary = source._runtimeFiles.TryGetValue(original[i], out var file) && file.DoNotSave;
            if (_runtimeFiles.TryGetValue(copied[i], out var existing)) existing.DoNotSave = temporary;
            else if (temporary) _runtimeFiles[copied[i]] = new(this, copied[i]) { DoNotSave = true };
        }
    }
}

internal sealed class RuntimeTableFile(CheatTableDocument owner, XElement xml)
{
    private MemoryStream? _stream;
    private bool _dirty;
    internal XElement Xml { get; } = xml;
    private bool _deleted;
    internal bool Deleted
    {
        get => _deleted;
        set { _deleted = value; if (value) { _stream?.Dispose(); _stream = null; _dirty = false; } }
    }
    private bool _doNotSave;
    internal bool DoNotSave
    {
        get => _doNotSave;
        set { RequireAlive(); if (_doNotSave != value) { _doNotSave = value; owner.MarkFilesChanged(); } }
    }
    internal long LoadedLength => _stream?.Length ?? 0;
    internal void CheckLength(long length) => owner.CheckStreamLength(this, length);
    internal string Name
    {
        get { RequireAlive(); return (string?)Xml.Attribute("Name") ?? Xml.Name.LocalName; }
        set { RequireAlive(); ArgumentException.ThrowIfNullOrWhiteSpace(value); Xml.SetAttributeValue("Name", value); owner.MarkFilesChanged(); }
    }
    internal MemoryStream Stream
    {
        get
        {
            RequireAlive();
            if (_stream is null)
            {
                byte[] bytes = CheatTableFileCodec.Decode(Xml);
                CheckLength(bytes.Length);
                _stream = new MemoryStream(bytes.Length); _stream.Write(bytes); _stream.Position = 0;
            }
            return _stream;
        }
    }
    internal void RequireAlive() => ObjectDisposedException.ThrowIf(Deleted, "TableFile");
    internal void Changed() { RequireAlive(); _dirty = true; owner.MarkFilesChanged(); }
    internal void Flush()
    {
        if (!_dirty) return;
        XElement encoded = CheatTableFileCodec.Encode(Name, Stream.GetBuffer().AsSpan(0, checked((int)Stream.Length)), Xml.Name.LocalName);
        Xml.Value = encoded.Value; Xml.SetAttributeValue("Encoding", "Ascii85");
        _dirty = false;
    }
}
