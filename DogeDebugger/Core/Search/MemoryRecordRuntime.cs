using DogeDebugger.Core.Process;
using DogeDebugger.Core.Scripting.AutoAssembler;

namespace DogeDebugger.Core.Search;

public sealed record MemoryRecordSnapshot(ulong? Address, string Value, bool Active, string? Error)
{
    public MemoryFreezeMode FreezeMode { get; init; }
    public string DisplayValue { get; init; } = Value;
    public bool CanUndoValue { get; init; }
    public string? FrozenExpression { get; init; }
    public bool IsBeingEdited { get; init; }
}

/// <summary>
/// One target-bound memory record. Calls are owned by the address-table worker;
/// snapshots cross to WPF, mutable interpreter state never does.
/// </summary>
public sealed partial class MemoryRecordRuntime(ITargetProcess target, AddressExpressionResolver resolver,
    CheatTableEntry entry, AutoAssemblerEngine? assembler = null)
{
    private byte[]? _frozenBytes;
    private MemoryRecordWritePlan? _frozenWrite;
    private string? _frozenExpression;
    private string? _frozenLiteral;
    internal Func<string, MemoryRecordValueReference?>? ValueLookup { get; init; }
    internal Func<bool, bool, bool, bool>? ActivationCallback { get; init; }
    private bool _changingActivation;
    internal bool IsChangingActivation => _changingActivation;
    internal string? UndoValue { get; private set; }
    public CheatTableEntry Entry => entry;
    public bool Active { get; private set; }
    public MemoryFreezeMode FreezeMode { get; private set; }
    private MemoryRecordSnapshot _snapshot = new(null, string.Empty, false, null);
    public MemoryRecordSnapshot Snapshot { get => _snapshot with { FreezeMode = FreezeMode, CanUndoValue = !string.IsNullOrEmpty(UndoValue), FrozenExpression = _frozenExpression }; private set => _snapshot = value; }

    public MemoryRecordSnapshot SetFreezeMode(MemoryFreezeMode mode)
    {
        if (!Enum.IsDefined(mode)) throw new ArgumentOutOfRangeException(nameof(mode));
        if (entry.IsCustom)
        {
            try
            {
                if (mode != MemoryFreezeMode.Frozen && resolver.GetCustomType(entry.CustomTypeName).Info.Kind == MemoryCustomValueKind.String)
                    return Fail("Ordered freezing requires a numeric custom type.");
                FreezeMode = mode; return Snapshot = Snapshot with { Error = null };
            }
            catch (FormatException exception) { return Fail(exception.Message); }
        }
        if (mode != MemoryFreezeMode.Frozen && !entry.IsGroup && !entry.IsScript && !MemoryRecordValueCodec.SupportsOrderedFreeze(entry))
            return Fail("Allow-increase/decrease freezing requires a numeric value.");
        FreezeMode = mode;
        return Snapshot = Snapshot with { Error = null };
    }

    internal ulong? ResolveAddress(ulong? parentAddress) =>
        resolver.TryResolve(entry, out ulong address, out _, parentAddress) ? address : null;

    public MemoryRecordSnapshot Refresh(ulong? parentAddress = null) => Refresh(parentAddress, true);

    public MemoryRecordSnapshot Refresh(ulong? parentAddress, bool applyFreeze)
    {
        if (entry.IsGroup && !entry.IsAddressGroup || entry.IsScript)
            return Snapshot = new(null, entry.IsScript ? "Auto Assembler" : string.Empty, Active, Snapshot.Error);
        if (!target.IsOpen) return Fail("Target process is not open.");
        if (!resolver.TryResolve(entry, out ulong address, out string error, parentAddress)) return Fail(error);
        if (entry.IsCustom) return RefreshCustom(address, applyFreeze);
        try
        {
            if (entry.IsAddressGroup) return Snapshot = new(address, string.Empty, Active, null);
            int size = MemoryRecordValueCodec.ByteCount(entry);
            int readSize = Active && applyFreeze && _frozenExpression is null && _frozenWrite!.NeedsPrevious ? Math.Max(size, _frozenWrite.Length) : size;
            byte[] bytes = target.ReadBytes(address, readSize);
            if (bytes.Length != readSize) return Fail($"Cannot read {readSize} bytes at 0x{address:X}.", address);
            if (Active && applyFreeze)
            {
                byte[] candidate = _frozenBytes!;
                MemoryRecordWritePlan write;
                string? literal = _frozenLiteral;
                if (_frozenExpression is not null)
                {
                    if (FreezeMode != MemoryFreezeMode.Frozen) return Fail("CE ordered freezing requires a literal bound, not a value expression.", address);
                    PreparedRecordValue expression = MemoryRecordValueExpression.Prepare(entry, _frozenExpression, ValueLookup);
                    write = PrepareValue(expression, MemoryRecordValueCodec.Decode(entry, bytes.AsSpan(0, size)), address);
                }
                else write = _frozenWrite!;
                if (FreezeMode != MemoryFreezeMode.Frozen)
                {
                    int? order = MemoryRecordValueCodec.CompareNumeric(entry, bytes, _frozenBytes!);
                    if (FreezeMode == MemoryFreezeMode.AllowIncrease && order > 0 ||
                        FreezeMode == MemoryFreezeMode.AllowDecrease && order < 0)
                    {
                        candidate = bytes;
                        literal = MemoryRecordValueCodec.Decode(entry, bytes);
                        write = MemoryRecordValueCodec.PrepareWrite(entry, literal);
                    }
                }
                if (write.NeedsPrevious && write.Length > bytes.Length)
                {
                    bytes = target.ReadBytes(address, write.Length);
                    if (bytes.Length != write.Length) return Fail("Cannot read the backing bytes for the current freeze expression.", address);
                }
                byte[] frozen = write.Apply(bytes);
                if (!target.TryWriteBytes(address, frozen)) return Fail($"Freeze write failed at 0x{address:X}.", address);
                write.CommitLength(entry);
                size = MemoryRecordValueCodec.ByteCount(entry);
                _frozenBytes = candidate;
                _frozenWrite = write;
                _frozenLiteral = literal;
                bytes = target.ReadBytes(address, size);
                if (bytes.Length != size) return Fail("Cannot verify the frozen value.", address);
            }
            return Snapshot = new(address, MemoryRecordValueCodec.Decode(entry, bytes.AsSpan(0, size)), Active, null);
        }
        catch (Exception exception) when (exception is FormatException or OverflowException or ArgumentException or NotSupportedException)
        {
            return Fail(exception.Message, address);
        }
    }

    public MemoryRecordSnapshot SetActive(bool active, ulong? parentAddress = null)
    {
        if (active == Active) return Snapshot;
        if (_changingActivation) return Fail("Recursive MemoryRecord activation.");
        _changingActivation = true;
        try
        {
            if (ActivationCallback?.Invoke(active, true, Active) == false) { ClearError(); return Snapshot; }
            MemoryRecordSnapshot result = SetActiveCore(active, parentAddress);
            ActivationCallback?.Invoke(active, false, Active);
            return result.Error is null ? Snapshot : result;
        }
        catch (Exception exception) when (exception is FormatException or InvalidOperationException or ArgumentException or NotSupportedException or OverflowException)
        { return Fail(exception.Message); }
        finally { _changingActivation = false; }
    }

    private MemoryRecordSnapshot SetActiveCore(bool active, ulong? parentAddress)
    {
        if (active == Active) return Snapshot;
        if (entry.IsScript)
        {
            if (assembler is null) return Fail("Auto Assembler runtime is unavailable.");
            AutoAssemblerResult result = assembler.Execute(entry.Script, active);
            if (!result.Success) return Fail($"Line {result.ErrorLine}: {result.ErrorMessage}");
            Active = active;
            if (!active) FreezeMode = MemoryFreezeMode.Frozen;
            return Snapshot = new(null, "Auto Assembler", Active, null);
        }
        if (entry.IsGroup)
        {
            Active = active;
            if (!active) FreezeMode = MemoryFreezeMode.Frozen;
            return Snapshot = Snapshot with { Active = active, Error = null };
        }
        if (entry.IsCustom) return SetCustomActive(active, parentAddress);
        if (active)
        {
            var current = Refresh(parentAddress);
            if (current.Error is not null || current.Address is null) return current;
            int size = MemoryRecordValueCodec.ByteCount(entry);
            _frozenBytes = target.ReadBytes(current.Address.Value, size);
            if (_frozenBytes.Length != size) return Fail("Cannot capture the value to freeze.");
            try
            {
                MemoryRecordWritePlan write = MemoryRecordValueCodec.PrepareWrite(entry, current.Value);
                if (!target.TryWriteBytes(current.Address.Value, write.Apply(_frozenBytes)))
                    return Fail("Cannot write the value to activate freezing.", current.Address);
                write.CommitLength(entry);
                _frozenWrite = write;
                _frozenExpression = null;
                _frozenLiteral = current.Value;
            }
            catch (Exception exception) when (exception is FormatException or OverflowException or ArgumentException or NotSupportedException)
            {
                return Fail(exception.Message, current.Address);
            }
        }
        else
        {
            _frozenBytes = null;
            _frozenWrite = null;
            _frozenExpression = null;
            _frozenLiteral = null;
            FreezeMode = MemoryFreezeMode.Frozen;
        }
        Active = active;
        return Snapshot = Snapshot with { Active = active, Error = null };
    }

    public MemoryRecordSnapshot Write(string value, ulong? parentAddress = null)
    {
        try { return WritePrepared(value, PrepareInput(value), parentAddress); }
        catch (Exception exception) when (exception is FormatException or OverflowException or ArgumentException or NotSupportedException)
        { return Fail(exception.Message); }
    }

    internal MemoryRecordSnapshot WritePrepared(string source, PreparedRecordValue prepared, ulong? parentAddress)
    {
        if (entry.IsScript || entry.IsGroup) return Fail("This record does not hold a writable value.");
        if (!resolver.TryResolve(entry, out ulong address, out string error, parentAddress)) return Fail(error);
        if (entry.IsCustom) return WriteCustom(source, prepared, address);
        try
        {
            MemoryRecordSnapshot before = ReadAt(address);
            if (prepared.IsLua && before.Error is not null) return before;
            MemoryRecordWritePlan write = PrepareValue(prepared, before.Value, address);
            int readSize = write.NeedsPrevious ? write.Length : 0;
            byte[] original = target.ReadBytes(address, readSize);
            if (original.Length != readSize) return Fail("Cannot read the backing bytes for a masked write.", address);
            byte[] bytes = write.Apply(original);
            if (!target.TryWriteBytes(address, bytes)) return Fail($"Write failed at 0x{address:X}.", address);
            write.CommitLength(entry);
            if (Active)
            {
                _frozenWrite = write;
                _frozenBytes = bytes;
                _frozenExpression = prepared.IsDynamic ? source : null;
                _frozenLiteral = prepared.IsDynamic ? null : prepared.Text;
            }
            MemoryRecordSnapshot after = ReadAt(address);
            if (before.Error is null && after.Error is null && before.Value != after.Value) UndoValue = before.Value;
            return Snapshot;
        }
        catch (Exception exception) when (exception is FormatException or OverflowException or ArgumentException or NotSupportedException)
        {
            return Fail(exception.Message, address);
        }
    }

    private MemoryRecordWritePlan PrepareValue(PreparedRecordValue prepared, string current, ulong address)
    {
        string value = prepared.Text;
        if (prepared.IsLua)
        {
            // CE prefixes a hexadecimal integer with '$' before its legacy
            // bracket check, so that combination is not a Lua expression.
            if (entry.IsHexadecimal && entry.VariableType.ToUpperInvariant() is not ("FLOAT" or "DOUBLE"))
                throw new FormatException("CE Lua value expressions require decimal display for integer records.");
            value = resolver.EvaluateValue(value[1..^1], current, entry, address);
        }
        return MemoryRecordValueCodec.PrepareWrite(entry, value);
    }

    internal void ApplyDefinition(CheatTableEntry draft, bool layoutChanged)
    {
        if (entry.IsCustom || draft.IsCustom)
        {
            if (Active && (layoutChanged || entry.CustomTypeName != draft.CustomTypeName || entry.IsHexadecimal != draft.IsHexadecimal || entry.IsSigned != draft.IsSigned))
                throw new FormatException("Deactivate the custom record before changing its interpretation.");
            entry.ApplyDefinition(draft); return;
        }
        MemoryRecordWritePlan? write = _frozenWrite;
        byte[]? bytes = _frozenBytes;
        string? literal = _frozenLiteral;
        if (Active)
        {
            if (FreezeMode != MemoryFreezeMode.Frozen && !MemoryRecordValueCodec.SupportsOrderedFreeze(draft))
                throw new FormatException("The new type cannot represent this ordered freeze rule.");
            if (layoutChanged && _frozenExpression is null)
            {
                write = MemoryRecordValueCodec.PrepareWrite(draft, literal!);
                // Only ordered numeric rules compare this payload. Masked and
                // string writes always merge with live memory when replayed.
                bytes = write.Apply(new byte[write.Length]);
            }
            else if (layoutChanged) write = null; // Recompile the expression before its next actual write.
            else if (_frozenExpression is null && MemoryRecordValueCodec.SupportsOrderedFreeze(entry) &&
                (entry.IsHexadecimal != draft.IsHexadecimal || entry.IsSigned != draft.IsSigned))
                literal = MemoryRecordValueCodec.Decode(draft, bytes!);
        }
        entry.ApplyDefinition(draft);
        _frozenWrite = write; _frozenBytes = bytes; _frozenLiteral = literal;
    }

    private MemoryRecordSnapshot ReadAt(ulong address)
    {
        if (entry.IsCustom) return RefreshCustom(address, false);
        try
        {
            int size = MemoryRecordValueCodec.ByteCount(entry);
            byte[] bytes = target.ReadBytes(address, size);
            if (bytes.Length != size) return Fail($"Cannot read {size} bytes at 0x{address:X}.", address);
            return Snapshot = new(address, MemoryRecordValueCodec.Decode(entry, bytes), Active, null);
        }
        catch (Exception exception) when (exception is FormatException or OverflowException or ArgumentException or NotSupportedException)
        { return Fail(exception.Message, address); }
    }

    private MemoryRecordSnapshot Fail(string error, ulong? address = null) => Snapshot = new(address, "???", Active, error);

    internal void ReportError(string error) => Snapshot = Snapshot with { Error = error };
    internal void ClearError() => Snapshot = Snapshot with { Error = null };
}
