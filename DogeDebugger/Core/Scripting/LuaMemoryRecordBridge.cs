using System.Runtime.CompilerServices;
using System.Buffers.Binary;
using System.Text;
using DogeDebugger.Core.Search;

namespace DogeDebugger.Core.Scripting;

internal enum MemoryRecordOperation
{
    Count = 1, ByIndex, ByDescription, ById, Create, Get, Set, Child,
    Offset, SetOffset, OffsetText, SetOffsetText, AppendTo, Delete, Reinterpret,
    Address, BeginEdit, EndEdit, GetNumber, SetNumber, Freeze, Unfreeze, Text, CopyText, ReleaseText, BaseAddress,
    SelectedRecord, SelectRecord, SelectedAt, SelectionCount, SelectedRecords
}
internal enum MemoryRecordProperty
{
    Id = 1, Description, Address, CurrentAddress, Type, Value, Active, OffsetCount, Count, Parent,
    ShowAsHex, ShowAsSigned, IsGroupHeader, IsAddressGroupHeader, Script,
    StringSize, StringUnicode, StringCodePage, BinaryStart, BinarySize, AobSize, AllowIncrease, AllowDecrease, Color, Selected, CustomTypeName
}

internal sealed class LuaMemoryRecordBridge(WeakReference<AddressTableRuntime> owner)
{
    private sealed record Identity(long Value);
    private readonly ConditionalWeakTable<CheatTableEntry, Identity> _identities = new();
    private readonly Dictionary<long, WeakReference<CheatTableEntry>> _objects = [];
    private long _next;
    private readonly Dictionary<long, byte[]> _textResults = [];
    private long _nextText;
    private int _textBytes;
    private long StoreTransfer(byte[] bytes, Span<byte> output)
    {
        if ((long)_textBytes + bytes.Length > 16 * 1024 * 1024) throw new InvalidOperationException("Nested record data exceeds the 16 MiB transfer budget.");
        long ticket = checked(++_nextText); _textResults[ticket] = bytes; _textBytes += bytes.Length;
        BinaryPrimitives.WriteInt32LittleEndian(output, bytes.Length); return ticket;
    }
    internal long ExistingId(CheatTableEntry entry) => _identities.TryGetValue(entry, out var id) ? id.Value : 0;
    internal void Transfer(CheatTableEntry previous, CheatTableEntry replacement)
    {
        if (ReferenceEquals(previous, replacement) || !_identities.TryGetValue(previous, out var id)) return;
        _identities.Remove(previous); _identities.Remove(replacement);
        _identities.Add(replacement, id); _objects[id.Value] = new(replacement);
    }
    private static readonly UTF8Encoding Utf8 = new(false, true);
    internal long Id(CheatTableEntry? entry)
    {
        if (entry is null) return 0;
        if (_identities.TryGetValue(entry, out var identity)) return identity.Value;
        long id = checked(++_next); _identities.Add(entry, new(id)); _objects[id] = new(entry);
        if (_objects.Count % 256 == 0)
            foreach (var dead in _objects.Where(pair => !pair.Value.TryGetTarget(out _)).Select(pair => pair.Key).ToArray()) _objects.Remove(dead);
        return id;
    }
    private CheatTableEntry Entry(long id, AddressTableRuntime table)
    {
        if (!_objects.TryGetValue(id, out var weak) || !weak.TryGetTarget(out var entry) || !table.Document.EnumerateEntries().Contains(entry))
            throw new InvalidOperationException("MemoryRecord has been deleted or replaced.");
        return entry;
    }
    internal long Invoke(MemoryRecordOperation operation, long id, long argument, long second, ReadOnlySpan<byte> input, Span<byte> output)
    {
        if (operation is MemoryRecordOperation.CopyText or MemoryRecordOperation.ReleaseText)
        {
            if (!_textResults.TryGetValue(id, out var bytes)) return 0;
            if (operation == MemoryRecordOperation.CopyText) bytes.CopyTo(output);
            _textResults.Remove(id); _textBytes -= bytes.Length; return bytes.Length;
        }
        if (!owner.TryGetTarget(out var table)) throw new ObjectDisposedException("AddressList");
        string text = Utf8.GetString(input);
        if (text.Contains('\0')) throw new ArgumentException("MemoryRecord text cannot contain NUL.");
        var all = table.Document.EnumerateEntries();
        switch (operation)
        {
            case MemoryRecordOperation.Text:
                string result = (string)table.LuaGetRecord(Entry(id, table), (MemoryRecordProperty)argument)!;
                byte[] bytes = Utf8.GetBytes(result);
                return StoreTransfer(bytes, output);
            case MemoryRecordOperation.Count: return all.Count();
            case MemoryRecordOperation.ByIndex: return Id(argument is >= 0 and <= int.MaxValue ? all.ElementAtOrDefault((int)argument) : null);
            case MemoryRecordOperation.ByDescription: return Id(table.LuaFindDescription(text));
            case MemoryRecordOperation.ById: return Id(all.FirstOrDefault(entry => entry.Id == argument));
            case MemoryRecordOperation.Create: return Id(table.LuaCreateRecord());
            case MemoryRecordOperation.SelectedRecord: return Id(table.LuaSelectedRecord);
            case MemoryRecordOperation.SelectRecord: table.LuaSelectRecord(argument == 0 ? null : Entry(argument, table)); return 0;
            case MemoryRecordOperation.SelectionCount: return all.Count(table.LuaIsSelected);
            case MemoryRecordOperation.SelectedRecords:
                var selected = all.Select((item, index) => (item, index)).Where(pair => table.LuaIsSelected(pair.item)).ToArray();
                if (selected.Length > 1024 * 1024) throw new InvalidOperationException("Selection exceeds the transfer limit.");
                byte[] packed = new byte[checked(selected.Length * 16)];
                for (int i = 0; i < selected.Length; i++)
                {
                    BinaryPrimitives.WriteInt64LittleEndian(packed.AsSpan(i * 16), selected[i].index + 1L);
                    BinaryPrimitives.WriteInt64LittleEndian(packed.AsSpan(i * 16 + 8), Id(selected[i].item));
                }
                return StoreTransfer(packed, output);
            case MemoryRecordOperation.SelectedAt:
                var indexed = argument is >= 0 and <= int.MaxValue ? all.ElementAtOrDefault((int)argument) : null;
                return Id(indexed is not null && table.LuaIsSelected(indexed) ? indexed : null);
        }
        CheatTableEntry entry = Entry(id, table);
        switch (operation)
        {
            case MemoryRecordOperation.Get:
                object? value = table.LuaGetRecord(entry, (MemoryRecordProperty)argument);
                return value switch
                {
                    string str => Utf8.GetBytes(str, output), bool boolean => boolean ? 1 : 0,
                    CheatTableEntry record => Id(record), null => 0, ulong unsigned => unchecked((long)unsigned),
                    _ => Convert.ToInt64(value, System.Globalization.CultureInfo.InvariantCulture)
                };
            case MemoryRecordOperation.Set: table.LuaSetRecord(entry, (MemoryRecordProperty)argument, second, text); return 0;
            case MemoryRecordOperation.Child: return Id(argument is >= 0 and <= int.MaxValue ? entry.Children.ElementAtOrDefault((int)argument) : null);
            case MemoryRecordOperation.Offset: return table.LuaGetOffset(entry, checked((int)argument));
            case MemoryRecordOperation.OffsetText: return Utf8.GetBytes(entry.OffsetDefinitions[checked((int)argument)].Expression, output);
            case MemoryRecordOperation.SetOffset: table.LuaSetOffset(entry, checked((int)argument), unchecked((int)second).ToString("X", System.Globalization.CultureInfo.InvariantCulture)); return 0;
            case MemoryRecordOperation.SetOffsetText: table.LuaSetOffset(entry, checked((int)argument), text); return 0;
            case MemoryRecordOperation.AppendTo: table.LuaMoveRecord(entry, argument == 0 ? null : Entry(argument, table)); return 0;
            case MemoryRecordOperation.Delete: table.LuaDeleteRecord(entry); return 0;
            case MemoryRecordOperation.Reinterpret: table.LuaReinterpret(entry); return 0;
            case MemoryRecordOperation.Address: table.LuaSetAddress(entry, text, input: second == 0 ? null : argument); return 0;
            case MemoryRecordOperation.BeginEdit: table.LuaBeginEdit(entry); return 0;
            case MemoryRecordOperation.EndEdit: table.LuaEndEdit(entry); return 0;
            case MemoryRecordOperation.GetNumber: return table.LuaGetNumber(entry, output);
            case MemoryRecordOperation.SetNumber: table.LuaSetNumber(entry, argument, second); return 0;
            case MemoryRecordOperation.Freeze: table.LuaFreeze(entry, checked((int)argument)); return 0;
            case MemoryRecordOperation.Unfreeze: table.LuaSetRecord(entry, MemoryRecordProperty.Active, 0, ""); return 0;
            case MemoryRecordOperation.BaseAddress: return unchecked((long)table.LuaBaseAddress(entry));
            default: throw new NotSupportedException("Unknown MemoryRecord operation.");
        }
    }
}
