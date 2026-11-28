using System.IO;
using System.Runtime.CompilerServices;
using System.Text;
using DogeDebugger.Core.Search;

namespace DogeDebugger.Core.Scripting;

// This protocol is paired with lua_table_files.c. Buffers cross the ABI only
// during a call; the VM owns userdata and the CT document owns file storage.
internal enum TableFileOperation
{
    Create = 1, Find, Delete, GetName, SetName, GetDoNotSave, SetDoNotSave,
    GetSize, SetSize, GetPosition, SetPosition, Read, Write, Clear, LoadFile, SaveFile, CopyFrom
}

internal sealed class LuaTableFileBridge(Func<CheatTableDocument> document)
{
    private sealed record Identity(long Id);
    private readonly ConditionalWeakTable<RuntimeTableFile, Identity> _identities = new();
    private readonly Dictionary<long, WeakReference<RuntimeTableFile>> _objects = [];
    private long _nextId;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private long Id(RuntimeTableFile file)
    {
        if (_identities.TryGetValue(file, out var identity)) return identity.Id;
        long id = checked(++_nextId);
        _identities.Add(file, new(id)); _objects[id] = new(file);
        if (_objects.Count % 256 == 0)
            foreach (var expired in _objects.Where(pair => !pair.Value.TryGetTarget(out var value) || value.Deleted).Select(pair => pair.Key).ToArray()) _objects.Remove(expired);
        return id;
    }
    private RuntimeTableFile File(long id)
    {
        if (!_objects.TryGetValue(id, out var reference) || !reference.TryGetTarget(out var file)) throw new ObjectDisposedException("TableFile");
        file.RequireAlive(); return file;
    }
    private static string Text(ReadOnlySpan<byte> bytes)
    {
        string text = Utf8.GetString(bytes);
        if (text.Contains('\0')) throw new ArgumentException("File names and paths cannot contain NUL.");
        return text;
    }
    private static int Count(long value)
    {
        if (value < 0 || value > CheatTableFileCodec.MaximumFileBytes) throw new ArgumentOutOfRangeException(nameof(value), "Stream range must be between 0 and 64 MiB.");
        return (int)value;
    }
    private static byte[] Load(string path)
    {
        using FileStream input = new(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        int size = Count(input.Length);
        byte[] bytes = new byte[size]; input.ReadExactly(bytes);
        return bytes;
    }
    internal long Invoke(TableFileOperation operation, long id, long argument, long second, ReadOnlySpan<byte> input, Span<byte> output)
    {
        if (operation == TableFileOperation.Create)
        {
            int separator = input.IndexOf((byte)0);
            string name = Text(separator < 0 ? input : input[..separator]);
            string path = separator < 0 ? "" : Text(input[(separator + 1)..]);
            if (document().OpenRuntimeFile(name) is not null) throw new InvalidDataException("Table file entry already exists: " + name);
            return Id(document().CreateRuntimeFile(name, path.Length == 0 ? [] : Load(path)));
        }
        if (operation == TableFileOperation.Find)
        {
            var found = document().OpenRuntimeFile(Text(input));
            if (found is null) return 0;
            found.Stream.Position = 0;
            return Id(found);
        }
        RuntimeTableFile file = File(id);
        switch (operation)
        {
            case TableFileOperation.Delete: document().DeleteRuntimeFile(file); return 0;
            case TableFileOperation.GetName: return Utf8.GetBytes(file.Name, output);
            case TableFileOperation.SetName: file.Name = Text(input); return 0;
            case TableFileOperation.GetDoNotSave: return file.DoNotSave ? 1 : 0;
            case TableFileOperation.SetDoNotSave: file.DoNotSave = argument != 0; return 0;
        }
        MemoryStream stream = file.Stream;
        switch (operation)
        {
            case TableFileOperation.GetSize: return stream.Length;
            case TableFileOperation.GetPosition: return stream.Position;
            case TableFileOperation.SetPosition: stream.Position = Count(argument); return 0;
            case TableFileOperation.SetSize: file.CheckLength(Count(argument)); stream.SetLength(argument); file.Changed(); return 0;
            case TableFileOperation.Clear: stream.SetLength(0); stream.Position = 0; file.Changed(); return 0;
            case TableFileOperation.Read:
            {
                int count = Count(argument);
                if (count > output.Length) throw new ArgumentException("Output buffer is too small.");
                if (second != 0 && count > 0 && count > stream.Length - stream.Position) throw new EndOfStreamException("Stream does not contain the requested value.");
                return stream.Read(output[..count]);
            }
            case TableFileOperation.Write:
                if (input.IsEmpty) return 0;
                file.CheckLength(Math.Max(stream.Length, checked(stream.Position + input.Length))); stream.Write(input); file.Changed(); return 0;
            case TableFileOperation.LoadFile:
            {
                byte[] bytes = Load(Text(input));
                file.CheckLength(bytes.Length);
                stream.SetLength(0); stream.Position = 0; stream.Write(bytes); stream.Position = 0; file.Changed(); return 0;
            }
            case TableFileOperation.SaveFile:
            {
                string path = input.IsEmpty ? file.Name : Text(input);
                if (argument != 0) stream.Position = 0;
                string absolute = Path.GetFullPath(path);
                string temporary = absolute + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try
                {
                    using (FileStream target = new(temporary, FileMode.CreateNew, FileAccess.Write)) stream.WriteTo(target);
                    System.IO.File.Move(temporary, absolute, overwrite: true);
                }
                finally { if (System.IO.File.Exists(temporary)) System.IO.File.Delete(temporary); }
                return 0;
            }
            case TableFileOperation.CopyFrom:
            {
                MemoryStream source = File(argument).Stream;
                long start = second == 0 ? 0 : source.Position;
                int count = Count(second == 0 ? source.Length : second);
                if (count > source.Length - start) throw new EndOfStreamException("Source stream has fewer bytes than requested.");
                long destination = ReferenceEquals(source, stream) && second == 0 ? 0 : stream.Position;
                file.CheckLength(Math.Max(stream.Length, checked(destination + count)));
                // Copy before resizing also defines overlapping/self-copy.
                byte[] bytes = source.GetBuffer().AsSpan(checked((int)start), count).ToArray();
                source.Position = start + count;
                stream.Position = destination; stream.Write(bytes); file.Changed(); return count;
            }
            default: throw new NotSupportedException("Unknown table-file operation.");
        }
    }
}
