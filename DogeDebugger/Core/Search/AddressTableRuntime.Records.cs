using System.Buffers.Binary;
using System.Globalization;
using System.Numerics;
using DogeDebugger.Core.Scripting;

namespace DogeDebugger.Core.Search;

public sealed partial class AddressTableRuntime
{
    private readonly HashSet<CheatTableEntry> _luaRecordOperations = [];
    private readonly HashSet<CheatTableEntry> _luaRecordReads = [];
    private readonly Dictionary<CheatTableEntry, int> _luaEditDepths = [];
    internal CheatTableEntry? LuaFindDescription(string text) => ReservedDescriptions.Contains(text) ? null :
        Document.EnumerateEntries().LastOrDefault(entry => !_destroyNotified.Contains(entry) && entry.Description.Equals(text, StringComparison.OrdinalIgnoreCase));
    internal CheatTableEntry LuaCreateRecord()
    {
        if (_destroyingWholeTable) throw new InvalidOperationException("Cannot add records while destroying the table.");
        CheatTableEntry entry = new() { Description = "Plugin Address", AddressExpression = "0", VariableType = "4 Bytes" };
        HashSet<int> ids = Document.EnumerateEntries().Where(item => item.Id.HasValue).Select(item => item.Id!.Value).ToHashSet();
        int id = 0; while (ids.Contains(id)) id = checked(id + 1);
        entry.Id = id; Document.Entries.Add(entry); GetRecord(entry); RebuildHotkeys();
        return entry;
    }
    private CheatTableEntry? LuaParent(CheatTableEntry entry) => Document.EnumerateEntries().FirstOrDefault(item => item.Children.Contains(entry));
    private MemoryRecordSnapshot LuaReadRecord(CheatTableEntry entry)
    {
        if (_boundGeneration != Volatile.Read(ref _generation)) return new(null, "???", GetRecord(entry).Active, "Target changed while running Lua.");
        if (!_luaRecordReads.Add(entry)) throw new FormatException("Recursive MemoryRecord value/address access.");
        try { return GetRecord(entry).Refresh(PreviewParent(LuaParent(entry)), false); }
        finally { _luaRecordReads.Remove(entry); }
    }
    private ulong LuaCurrentAddress(CheatTableEntry entry)
    {
        if (_boundGeneration != Volatile.Read(ref _generation)) return 0;
        if (!_luaRecordReads.Add(entry)) throw new FormatException("Recursive MemoryRecord address access.");
        try { return _addresses!.TryResolve(entry, out ulong address, out _, PreviewParent(LuaParent(entry))) ? address : 0; }
        finally { _luaRecordReads.Remove(entry); }
    }
    internal object? LuaGetRecord(CheatTableEntry entry, MemoryRecordProperty property) => property switch
    {
        MemoryRecordProperty.Id => entry.Id ?? -1, MemoryRecordProperty.Description => entry.Description,
        MemoryRecordProperty.Address => entry.AddressExpression,
        MemoryRecordProperty.CurrentAddress => LuaCurrentAddress(entry),
        MemoryRecordProperty.Type => CeType(entry), MemoryRecordProperty.Value => LuaReadRecord(entry).Value,
        MemoryRecordProperty.Active => GetRecord(entry).Active, MemoryRecordProperty.OffsetCount => entry.Offsets.Count,
        MemoryRecordProperty.Count => entry.Children.Count, MemoryRecordProperty.Parent => LuaParent(entry),
        MemoryRecordProperty.ShowAsHex => entry.IsHexadecimal, MemoryRecordProperty.ShowAsSigned => entry.IsSigned,
        MemoryRecordProperty.IsGroupHeader => entry.IsGroup, MemoryRecordProperty.IsAddressGroupHeader => entry.IsAddressGroup,
        MemoryRecordProperty.Script => entry.Script, MemoryRecordProperty.StringSize => entry.Length,
        MemoryRecordProperty.StringUnicode => entry.IsUnicode, MemoryRecordProperty.StringCodePage => entry.UsesCodePage,
        MemoryRecordProperty.BinaryStart => entry.BitStart, MemoryRecordProperty.BinarySize => entry.BitLength,
        MemoryRecordProperty.AobSize => entry.ByteLength,
        MemoryRecordProperty.AllowIncrease => GetRecord(entry).FreezeMode == MemoryFreezeMode.AllowIncrease,
        MemoryRecordProperty.AllowDecrease => GetRecord(entry).FreezeMode == MemoryFreezeMode.AllowDecrease,
        MemoryRecordProperty.Color => entry.Color is { } color ? long.Parse(color, NumberStyles.HexNumber, CultureInfo.InvariantCulture) : 0,
        MemoryRecordProperty.Selected => LuaIsSelected(entry),
        MemoryRecordProperty.CustomTypeName => entry.CustomTypeName,
        _ => throw new NotSupportedException("Unsupported MemoryRecord property.")
    };
    private static int CeType(CheatTableEntry entry) => entry.VariableType.ToUpperInvariant() switch
    {
        "BYTE" => 0, "2 BYTES" => 1, "4 BYTES" => 2, "8 BYTES" => 3, "FLOAT" => 4, "DOUBLE" => 5,
        "STRING" => 6, "UNICODE STRING" => 7, "ARRAY OF BYTE" or "ARRAY OF BYTES" => 8,
        "BINARY" => 9, "AUTO ASSEMBLER SCRIPT" => 11, "CUSTOM" => 13, "CODEPAGE STRING" => 16,
        _ => throw new NotSupportedException("Custom MemoryRecord types are not yet available in Lua.")
    };
    private void SetCeType(CheatTableEntry entry, long type)
    {
        entry.VariableType = type switch
        {
            0 => "Byte", 1 => "2 Bytes", 2 => "4 Bytes", 3 => "8 Bytes", 4 => "Float", 5 => "Double",
            6 or 7 or 16 => "String", 8 => "Array of byte", 9 => "Binary", 11 => "Auto Assembler Script", 13 => "Custom",
            12 => _boundTarget.Is64Bit ? "8 Bytes" : "4 Bytes", _ => throw new NotSupportedException($"CE type {type} is not implemented.")
        };
        if (type is 6 or 7 or 16) entry.ZeroTerminate = true;
        if (type is 7 or 16) { entry.IsUnicode = type == 7; entry.UsesCodePage = type == 16; entry.StringCodePage = null; }
        if (type == 12) entry.IsHexadecimal = true;
    }
    internal void LuaSetAddress(CheatTableEntry entry, string text, long? input)
    {
        LuaSetRecord(entry, MemoryRecordProperty.Address, 0, input.HasValue ? unchecked((ulong)input.Value).ToString("X", CultureInfo.InvariantCulture) : text);
    }
    internal ulong LuaBaseAddress(CheatTableEntry entry) => _addresses!.TryResolve(entry.AddressExpression, out ulong address, out _, PreviewParent(LuaParent(entry))) ? address : 0;
    internal void LuaSetRecord(CheatTableEntry entry, MemoryRecordProperty property, long value, string text)
    {
        RequireEntry(entry);
        if (_destroyingRecords.Contains(entry)) throw new InvalidOperationException("Cannot modify a MemoryRecord during OnDestroy.");
        if ((_addresses!.IsEvaluating(entry) || GetRecord(entry).IsConvertingCustom) && property is not (MemoryRecordProperty.Description or MemoryRecordProperty.Color))
            throw new InvalidOperationException("Cannot change a record's definition or value from its own expression.");
        if (property == MemoryRecordProperty.Value) { LuaWriteRecord(entry, text); return; }
        if (property == MemoryRecordProperty.Active) { LuaActivateRecord(entry, value != 0); return; }
        if (property is MemoryRecordProperty.AllowIncrease or MemoryRecordProperty.AllowDecrease)
        {
            var result = GetRecord(entry).SetFreezeMode(value == 0 ? MemoryFreezeMode.Frozen : property == MemoryRecordProperty.AllowIncrease ? MemoryFreezeMode.AllowIncrease : MemoryFreezeMode.AllowDecrease);
            RequireSuccess(result); return;
        }
        CheatTableEntry draft = entry.Clone();
        switch (property)
        {
            case MemoryRecordProperty.Id:
                if (value < 0 || value > int.MaxValue || Document.EnumerateEntries().Any(other => !ReferenceEquals(other, entry) && other.Id == value))
                    throw new ArgumentException("MemoryRecord ID must be a unique nonnegative Int32.");
                draft.Id = (int)value; break;
            case MemoryRecordProperty.Description: draft.Description = text; break;
            case MemoryRecordProperty.Address: draft.AddressExpression = text; draft.SetOffsets([]); break;
            case MemoryRecordProperty.Type: SetCeType(draft, value); break;
            case MemoryRecordProperty.CustomTypeName: draft.CustomTypeName = text; break;
            case MemoryRecordProperty.ShowAsHex: draft.IsHexadecimal = value != 0; break;
            case MemoryRecordProperty.ShowAsSigned: draft.IsSigned = value != 0; break;
            case MemoryRecordProperty.IsGroupHeader: draft.IsGroup = value != 0; if (value != 0 && draft.AddressExpression == "0") draft.AddressExpression = ""; break;
            case MemoryRecordProperty.IsAddressGroupHeader: draft.IsGroup = value != 0; if (value == 0) draft.AddressExpression = ""; break;
            case MemoryRecordProperty.Script: draft.Script = text; break;
            case MemoryRecordProperty.StringSize: draft.Length = checked((int)value); break;
            case MemoryRecordProperty.StringUnicode: draft.IsUnicode = value != 0; if (value != 0) draft.UsesCodePage = false; draft.StringCodePage = null; break;
            case MemoryRecordProperty.StringCodePage: draft.UsesCodePage = value != 0; if (value != 0) draft.IsUnicode = false; draft.StringCodePage = null; break;
            case MemoryRecordProperty.BinaryStart: draft.BitStart = checked((int)value); break;
            case MemoryRecordProperty.BinarySize: draft.BitLength = checked((int)value); break;
            case MemoryRecordProperty.AobSize: draft.ByteLength = checked((int)value); break;
            case MemoryRecordProperty.OffsetCount:
                if (value is < 0 or > 128) throw new ArgumentException("OffsetCount must be between 0 and 128.");
                var offsets = draft.OffsetDefinitions.Take((int)value).ToList();
                while (offsets.Count < value) offsets.Add(new());
                draft.SetOffsetDefinitions(offsets); break;
            case MemoryRecordProperty.Color: draft.SetColor(unchecked((uint)value).ToString("X", CultureInfo.InvariantCulture)); break;
            default: throw new InvalidOperationException("Property is read-only or unsupported.");
        }
        if (draft.Length < 0 || draft.ByteLength < 0 || draft.BitLength < 1 || draft.BitStart is < 0 or > 7)
            throw new ArgumentException("Invalid string, byte-array or binary field size.");
        if (!draft.IsGroup && !draft.IsScript && !draft.IsCustom) _ = MemoryRecordValueCodec.ByteCount(draft);
        bool layout = property is MemoryRecordProperty.Type or MemoryRecordProperty.Script or MemoryRecordProperty.IsGroupHeader or
            MemoryRecordProperty.IsAddressGroupHeader or MemoryRecordProperty.StringSize or MemoryRecordProperty.StringUnicode or
            MemoryRecordProperty.StringCodePage or MemoryRecordProperty.BinaryStart or MemoryRecordProperty.BinarySize or MemoryRecordProperty.AobSize;
        var runtime = GetRecord(entry);
        bool changesExecutionKind = entry.IsScript != draft.IsScript || entry.IsGroup != draft.IsGroup;
        if (runtime.Active && changesExecutionKind) RequireInactive(runtime.SetActive(false));
        if (!entry.IsGroup && !entry.IsScript && !draft.IsGroup && !draft.IsScript) runtime.ApplyDefinition(draft, layout);
        else entry.ApplyDefinition(draft);
        _addresses!.Forget(entry);
    }
    private static void RequireSuccess(MemoryRecordSnapshot snapshot)
    { if (snapshot.Error is { } error) throw new FormatException(error); }
    private static void RequireInactive(MemoryRecordSnapshot snapshot)
    {
        RequireSuccess(snapshot);
        if (snapshot.Active) throw new InvalidOperationException("A MemoryRecord callback prevented deactivation; the active record has been preserved.");
    }
    private void LuaWriteRecord(CheatTableEntry entry, string text)
    {
        if (GetRecord(entry).IsConvertingCustom) throw new InvalidOperationException("Cannot write a record during its custom conversion.");
        if (_destroyingRecords.Contains(entry)) throw new InvalidOperationException("Cannot write a MemoryRecord during OnDestroy.");
        if (_boundGeneration != Volatile.Read(ref _generation)) throw new InvalidOperationException("Target changed while running Lua; write cancelled.");
        if (!_luaRecordOperations.Add(entry)) throw new FormatException("Recursive MemoryRecord write.");
        try
        {
            var prepared = GetRecord(entry).PrepareInput(text);
            if (entry.HasOption("moRecursiveSetValue")) foreach (var child in entry.Children.ToArray()) LuaWriteRecord(child, prepared.Text);
            if (!entry.IsGroup) RequireSuccess(GetRecord(entry).WritePrepared(text, prepared, PreviewParent(LuaParent(entry))));
        }
        finally { _luaRecordOperations.Remove(entry); }
    }
    private void LuaActivateRecord(CheatTableEntry entry, bool active)
    {
        if (GetRecord(entry).IsConvertingCustom) throw new InvalidOperationException("Cannot change activation during custom conversion.");
        if (_destroyingRecords.Contains(entry)) throw new InvalidOperationException("Cannot activate a MemoryRecord during OnDestroy.");
        if (_boundGeneration != Volatile.Read(ref _generation)) throw new InvalidOperationException("Target changed while running Lua; activation cancelled.");
        var result = GetRecord(entry).SetActive(active, PreviewParent(LuaParent(entry)));
        RequireSuccess(result);
        if (result.Active != active) return;
        if (entry.HasOption(active ? "moActivateChildrenAsWell" : "moDeactivateChildrenAsWell") || entry.HasOption("moBindActivation"))
            foreach (var child in entry.Children.ToArray()) LuaActivateRecord(child, active);
    }
    internal void LuaFreeze(CheatTableEntry entry, int direction)
    {
        if (direction is < -1 or > 1) throw new ArgumentOutOfRangeException(nameof(direction));
        RequireSuccess(GetRecord(entry).SetFreezeMode(direction < 0 ? MemoryFreezeMode.AllowDecrease : direction > 0 ? MemoryFreezeMode.AllowIncrease : MemoryFreezeMode.Frozen));
        LuaActivateRecord(entry, true);
    }
    internal void LuaSetOffset(CheatTableEntry entry, int index, string text)
    {
        if (_destroyingRecords.Contains(entry)) throw new InvalidOperationException("Cannot modify offsets during OnDestroy.");
        if (_addresses!.IsEvaluating(entry) || GetRecord(entry).IsConvertingCustom) throw new InvalidOperationException("Cannot modify offsets while evaluating the same record.");
        var offsets = entry.OffsetDefinitions.ToArray();
        if ((uint)index >= offsets.Length) throw new ArgumentOutOfRangeException(nameof(index));
        offsets[index].Expression = text; offsets[index].Validate();
        entry.SetOffsetDefinitions(offsets); _addresses!.Forget(entry);
    }
    internal int LuaGetOffset(CheatTableEntry entry, int index)
    {
        if ((uint)index >= entry.Offsets.Count) throw new ArgumentOutOfRangeException(nameof(index));
        string text = entry.Offsets[index];
        bool negative = text.StartsWith('-');
        string digits = text.TrimStart('+', '-');
        if (uint.TryParse(digits, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint literal)) return unchecked((int)(negative ? 0U - literal : literal));
        List<PointerResolutionStep> steps = [];
        _addresses!.TryResolveWithSteps(entry, out _, out string error, steps, PreviewParent(LuaParent(entry)));
        return steps.FirstOrDefault(step => step.OffsetIndex == index)?.Offset ?? throw new FormatException(error);
    }
    internal void LuaMoveRecord(CheatTableEntry entry, CheatTableEntry? parent)
    {
        if (_destructionReserved.Contains(entry) || parent is not null && _destructionReserved.Contains(parent))
            throw new InvalidOperationException("Cannot reparent entries being destroyed.");
        if (_luaRecordOperations.Contains(entry) || _luaRecordReads.Contains(entry) || _addresses!.IsEvaluating(entry) || GetRecord(entry).IsConvertingCustom) throw new InvalidOperationException("Cannot reparent a record while evaluating it.");
        if (parent is not null && Descendants(entry).Contains(parent)) throw new ArgumentException("Reparenting would create an address-table cycle.");
        int depth = 0;
        for (var ancestor = parent; ancestor is not null; ancestor = LuaParent(ancestor)) depth++;
        int Height(CheatTableEntry item) => item.Children.Count == 0 ? 0 : 1 + item.Children.Max(Height);
        if (depth + Height(entry) > 128) throw new ArgumentException("Address table hierarchy exceeds 128 levels.");
        (LuaParent(entry)?.Children ?? Document.Entries).Remove(entry);
        (parent?.Children ?? Document.Entries).Add(entry); _addresses!.Forget(entry);
    }
    internal void LuaDeleteRecord(CheatTableEntry entry)
        => RemoveRecordCore(entry);
    internal void LuaReinterpret(CheatTableEntry entry) { _addresses!.Forget(entry); _ = LuaReadRecord(entry); }
    internal void LuaBeginEdit(CheatTableEntry entry)
    {
        int depth = _luaEditDepths.GetValueOrDefault(entry);
        _luaEditDepths[entry] = checked(depth + 1);
    }
    internal void LuaEndEdit(CheatTableEntry entry)
    {
        int depth = _luaEditDepths.GetValueOrDefault(entry);
        if (depth == 0) return;
        if (depth > 1) { _luaEditDepths[entry] = depth - 1; return; }
        _luaEditDepths.Remove(entry);
    }
    internal long LuaGetNumber(CheatTableEntry entry, Span<byte> output)
    {
        var read = LuaReadRecord(entry);
        if (read.Error is not null || read.Address is null) return 0;
        if (entry.IsCustom)
        {
            var custom = _addresses!.GetCustomType(entry.CustomTypeName);
            if (custom.Info.Kind == MemoryCustomValueKind.String) return 0;
            if (custom.Info.Kind == MemoryCustomValueKind.Float)
            {
                double value = entry.IsHexadecimal ? BitConverter.UInt32BitsToSingle(uint.Parse(read.Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture))
                    : double.Parse(read.Value, CultureInfo.InvariantCulture);
                BinaryPrimitives.WriteInt64LittleEndian(output, BitConverter.DoubleToInt64Bits(value)); return 2;
            }
            long customInteger = entry.IsHexadecimal ? uint.Parse(read.Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture)
                : long.Parse(read.Value, CultureInfo.InvariantCulture);
            if (entry.IsHexadecimal && entry.IsSigned) customInteger = unchecked((int)customInteger);
            BinaryPrimitives.WriteInt64LittleEndian(output, customInteger); return 1;
        }
        if (!MemoryRecordValueCodec.SupportsOrderedFreeze(entry))
        {
            if (long.TryParse(read.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out long signed))
            { BinaryPrimitives.WriteInt64LittleEndian(output, signed); return 1; }
            if (ulong.TryParse(read.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out ulong unsigned))
            { BinaryPrimitives.WriteUInt64LittleEndian(output, unsigned); return 1; }
            return 0;
        }
        byte[] bytes = _boundTarget.ReadBytes(read.Address.Value, MemoryRecordValueCodec.ByteCount(entry));
        if (bytes.Length != MemoryRecordValueCodec.ByteCount(entry)) return 0;
        if (entry.VariableType is "Float" or "Double")
        {
            double value = bytes.Length == 4 ? BitConverter.ToSingle(bytes) : BitConverter.ToDouble(bytes);
            BinaryPrimitives.WriteInt64LittleEndian(output, BitConverter.DoubleToInt64Bits(value)); return 2;
        }
        BigInteger integer = new(bytes, !entry.IsSigned, false);
        BinaryPrimitives.WriteUInt64LittleEndian(output, (ulong)(integer & ulong.MaxValue)); return 1;
    }
    internal void LuaSetNumber(CheatTableEntry entry, long kind, long bits)
    {
        string text;
        bool customFloat = entry.IsCustom && _addresses!.GetCustomType(entry.CustomTypeName).Info.Kind == MemoryCustomValueKind.Float;
        if (entry.VariableType is "Float" or "Double" || customFloat)
        {
            double number = kind == 2 ? BitConverter.Int64BitsToDouble(bits) : bits;
            text = entry.IsHexadecimal ? entry.VariableType == "Float" || customFloat ? BitConverter.SingleToUInt32Bits((float)number).ToString("X", CultureInfo.InvariantCulture)
                : BitConverter.DoubleToUInt64Bits(number).ToString("X", CultureInfo.InvariantCulture) : number.ToString("R", CultureInfo.InvariantCulture);
        }
        else
        {
            if (kind == 2)
            {
                double number = BitConverter.Int64BitsToDouble(bits);
                if (!double.IsFinite(number) || number != Math.Truncate(number) || number < long.MinValue || number >= 9223372036854775808d)
                    throw new ArgumentException("Integer NumericalValue requires an exact Int64 value.");
                bits = (long)number;
            }
            text = entry.IsHexadecimal ? unchecked((ulong)bits).ToString("X", CultureInfo.InvariantCulture)
                : entry.IsSigned ? bits.ToString(CultureInfo.InvariantCulture) : unchecked((ulong)bits).ToString(CultureInfo.InvariantCulture);
        }
        LuaWriteRecord(entry, text);
    }
}
