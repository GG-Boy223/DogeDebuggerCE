namespace DogeDebugger.Core.Search;

public sealed partial class MemoryRecordRuntime
{
    private MemoryCustomTypeInfo? _frozenCustomType;
    private bool _customReading;
    private bool _customWriting;
    internal bool IsConvertingCustom => _customReading || _customWriting;
    private MemoryRecordWritePlan PrepareCustomWrite(MemoryCustomType type, string literal, ulong address)
    {
        if (_customWriting) throw new FormatException("Recursive custom record reverse conversion.");
        _customWriting = true;
        try { return type.Write(literal, address, entry); }
        finally { _customWriting = false; }
    }
    internal PreparedRecordValue PrepareInput(string value) => entry.IsCustom && resolver.GetCustomType(entry.CustomTypeName).Info.Kind == MemoryCustomValueKind.String
        ? new(value, false, false) : MemoryRecordValueExpression.Prepare(entry, value, ValueLookup);

    private MemoryRecordSnapshot RefreshCustom(ulong address, bool applyFreeze)
    {
        if (_customReading) return Fail("Recursive custom MemoryRecord access.", address);
        _customReading = true;
        try
        {
            var type = resolver.GetCustomType(entry.CustomTypeName);
            byte[] bytes = target.ReadBytes(address, type.Info.ByteSize);
            if (bytes.Length != type.Info.ByteSize) return Fail($"Cannot read {type.Info.ByteSize} custom bytes at 0x{address:X}.", address);
            string value = type.Read(bytes, address, entry);
            if (Active && applyFreeze)
            {
                if (_frozenCustomType != type.Info) return Fail("Custom type definition changed; deactivate and reactivate this record before freezing.", address);
                string literal = _frozenLiteral!;
                if (_frozenExpression is not null)
                {
                    if (FreezeMode != MemoryFreezeMode.Frozen) return Fail("Ordered custom freezing requires a literal bound.", address);
                    literal = ResolveCustomInput(PrepareInput(_frozenExpression), value, address);
                }
                else if (FreezeMode != MemoryFreezeMode.Frozen)
                {
                    int? order = type.Compare(value, literal, entry);
                    if (FreezeMode == MemoryFreezeMode.AllowIncrease && order > 0 || FreezeMode == MemoryFreezeMode.AllowDecrease && order < 0) literal = value;
                }
                // Reverse conversion receives the current pointee address on
                // every freeze, including pointer moves and address-dependent codecs.
                var write = PrepareCustomWrite(type, literal, address);
                if (!target.TryWriteBytes(address, write.Apply([]))) return Fail("Custom freeze write failed.", address);
                _frozenLiteral = literal;
                bytes = target.ReadBytes(address, type.Info.ByteSize);
                if (bytes.Length != type.Info.ByteSize) return Fail("Cannot verify the custom frozen value.", address);
                value = type.Read(bytes, address, entry);
            }
            return Snapshot = new(address, value, Active, null);
        }
        catch (Exception exception) when (exception is FormatException or ArgumentException or OverflowException or NotSupportedException)
        { return Fail(exception.Message, address); }
        finally { _customReading = false; }
    }
    private string ResolveCustomInput(PreparedRecordValue prepared, string current, ulong address)
    {
        if (!prepared.IsLua) return prepared.Text;
        if (entry.IsHexadecimal) throw new FormatException("Custom Lua value expressions require decimal display.");
        return resolver.EvaluateValue(prepared.Text[1..^1], current, entry, address);
    }
    private MemoryRecordSnapshot SetCustomActive(bool active, ulong? parentAddress)
    {
        if (!active)
        {
            Active = false; _frozenCustomType = null; _frozenLiteral = _frozenExpression = null; FreezeMode = MemoryFreezeMode.Frozen;
            return Snapshot = Snapshot with { Active = false, Error = null };
        }
        var current = Refresh(parentAddress, false);
        if (current.Error is not null || current.Address is null) return current;
        var type = resolver.GetCustomType(entry.CustomTypeName);
        if (FreezeMode != MemoryFreezeMode.Frozen && type.Info.Kind == MemoryCustomValueKind.String) return Fail("Ordered freezing requires a numeric custom type.", current.Address);
        var write = PrepareCustomWrite(type, current.Value, current.Address.Value);
        if (!target.TryWriteBytes(current.Address.Value, write.Apply([]))) return Fail("Cannot activate custom freezing.", current.Address);
        _frozenCustomType = type.Info; _frozenLiteral = current.Value; _frozenExpression = null; Active = true;
        return Snapshot = current with { Active = true };
    }
    private MemoryRecordSnapshot WriteCustom(string source, PreparedRecordValue prepared, ulong address)
    {
        try
        {
            var type = resolver.GetCustomType(entry.CustomTypeName);
            if (Active && _frozenCustomType != type.Info) return Fail("Custom type changed while active; deactivate this record before writing.", address);
            var before = RefreshCustom(address, false);
            if (before.Error is not null && prepared.IsLua) return before;
            string literal = ResolveCustomInput(prepared, before.Value, address);
            var write = PrepareCustomWrite(type, literal, address);
            // Conversion is complete and checked before making any target write.
            if (!target.TryWriteBytes(address, write.Apply([]))) return Fail("Custom value write failed.", address);
            if (Active) { _frozenCustomType = type.Info; _frozenLiteral = literal; _frozenExpression = prepared.IsDynamic ? source : null; }
            var after = RefreshCustom(address, false);
            if (before.Error is null && after.Error is null && before.Value != after.Value) UndoValue = before.Value;
            return after;
        }
        catch (Exception exception) when (exception is FormatException or ArgumentException or OverflowException or NotSupportedException)
        { return Fail(exception.Message, address); }
    }
}
