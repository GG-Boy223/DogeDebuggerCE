using System.Buffers.Binary;
using System.Globalization;
using System.IO;
using System.Text;

namespace DogeDebugger.Core.Search;

/// <summary>Scan identity and interpretation without retaining a live Lua state.</summary>
public sealed record MemoryCustomScanFormat(Guid OwnerId, MemoryCustomTypeInfo Type)
{
    internal const int MaximumTextBytes = 1024 * 1024;
    internal static readonly UTF8Encoding Utf8 = new(false, true);
    internal ReadOnlySpan<byte> Raw(ReadOnlySpan<byte> payload)
    {
        if (payload.Length < Type.ByteSize) throw new InvalidDataException("Incomplete custom scan backing bytes.");
        return payload[..Type.ByteSize];
    }
    internal string Display(ReadOnlySpan<byte> payload, bool raw)
    {
        _ = Raw(payload);
        if (raw) return "原始快照 · 未转换";
        ValidatePayload(payload);
        if (payload[Type.ByteSize] == 0) return "原始快照 · 未转换";
        return DisplayLogical(payload[(Type.ByteSize + 1)..]);
    }
    internal string DisplayLogical(ReadOnlySpan<byte> value)
    {
        if (Type.Kind == MemoryCustomValueKind.String) return Utf8.GetString(value);
        if (value.Length != 4) throw new InvalidDataException("Invalid custom scan logical value width.");
        return Type.Kind == MemoryCustomValueKind.Float ? BinaryPrimitives.ReadSingleLittleEndian(value).ToString("R", CultureInfo.InvariantCulture)
            : BinaryPrimitives.ReadInt32LittleEndian(value).ToString(CultureInfo.InvariantCulture);
    }
    internal void ValidatePayload(ReadOnlySpan<byte> payload)
    {
        if (payload.Length <= Type.ByteSize || payload[Type.ByteSize] > 1) throw new InvalidDataException("Invalid custom scan conversion marker.");
        int logicalLength = payload.Length - Type.ByteSize - 1;
        if (payload[Type.ByteSize] == 0 ? logicalLength != 0 : Type.Kind == MemoryCustomValueKind.String ? logicalLength > MaximumTextBytes : logicalLength != 4)
            throw new InvalidDataException("Custom scan payload does not match its captured logical type.");
    }
    internal int Pack(ReadOnlySpan<byte> raw, ReadOnlySpan<byte> logical, bool converted, Span<byte> output)
    {
        if (raw.Length != Type.ByteSize) throw new ArgumentException("Invalid custom backing width.");
        raw.CopyTo(output); output[Type.ByteSize] = converted ? (byte)1 : (byte)0;
        logical.CopyTo(output[(Type.ByteSize + 1)..]); return Type.ByteSize + 1 + logical.Length;
    }
    internal MemoryValueMatch Match(ulong address, ReadOnlySpan<byte> before, bool previousRaw, ReadOnlySpan<byte> current, bool currentRaw)
        => new() { Address = address, Kind = MemoryValueKind.Custom, CustomFormat = this,
            HasCapturedComparisonValue = !previousRaw && before.Length > Type.ByteSize && before[Type.ByteSize] == 1,
            CustomPayload = currentRaw ? null : current.ToArray(),
            PreviousBytes = Raw(before).ToArray(), CurrentBytes = Raw(current).ToArray(),
            PreviousValueText = Display(before, previousRaw), DisplayValue = Display(current, currentRaw) };
}
