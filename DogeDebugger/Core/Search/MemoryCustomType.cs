using System.Buffers.Binary;
using System.Globalization;
using System.Numerics;
using System.Text;

namespace DogeDebugger.Core.Search;

public enum MemoryCustomValueKind { Integer, Float, String }
public sealed record MemoryCustomTypeInfo(long Id, long Revision, string Name, int ByteSize, MemoryCustomValueKind Kind, int PreferredAlignment);

internal delegate int CustomValueDecoder(ReadOnlySpan<byte> bytes, ulong address, Span<byte> output);
internal sealed class MemoryCustomType(Guid ownerId, MemoryCustomTypeInfo info,
    CustomValueDecoder decode, Func<ReadOnlyMemory<byte>, ulong, byte[]> encode)
{
    public Guid OwnerId { get; } = ownerId;
    public MemoryCustomTypeInfo Info { get; } = info;
    internal int Decode(ReadOnlySpan<byte> bytes, ulong address, Span<byte> output) => decode(bytes, address, output);
    private static readonly UTF8Encoding Utf8 = new(false, true);
    internal string Read(ReadOnlyMemory<byte> bytes, ulong address, CheatTableEntry entry)
    {
        if (bytes.Length != Info.ByteSize) throw new FormatException("Incomplete custom value backing bytes.");
        byte[] buffer = new byte[Info.Kind == MemoryCustomValueKind.String ? 1024 * 1024 : 4];
        ReadOnlySpan<byte> value = buffer.AsSpan(0, decode(bytes.Span, address, buffer));
        if (Info.Kind == MemoryCustomValueKind.String) return Utf8.GetString(value);
        if (value.Length != 4) throw new FormatException("Invalid custom numeric value width.");
        uint bits = BinaryPrimitives.ReadUInt32LittleEndian(value);
        if (entry.IsHexadecimal) return bits.ToString("X8", CultureInfo.InvariantCulture);
        if (Info.Kind == MemoryCustomValueKind.Float) return BitConverter.UInt32BitsToSingle(bits).ToString("R", CultureInfo.InvariantCulture);
        return entry.IsSigned ? unchecked((int)bits).ToString(CultureInfo.InvariantCulture) : bits.ToString(CultureInfo.InvariantCulture);
    }
    internal MemoryRecordWritePlan Write(string text, ulong address, CheatTableEntry entry)
    {
        byte[] input;
        if (Info.Kind == MemoryCustomValueKind.String) input = Utf8.GetBytes(text);
        else
        {
            // Use the same literal semantics as ordinary CE integer/Single
            // records, including low-bit truncation and hexadecimal bit patterns.
            CheatTableEntry logical = new() { VariableType = Info.Kind == MemoryCustomValueKind.Float ? "Float" : "4 Bytes",
                IsHexadecimal = entry.IsHexadecimal, IsSigned = entry.IsSigned };
            input = MemoryRecordValueCodec.Encode(logical, text, new byte[4]);
        }
        if (input.Length > 1024 * 1024) throw new FormatException("Custom text exceeds 1 MiB.");
        byte[] output = encode(input, address);
        if (output.Length != Info.ByteSize) throw new FormatException("Custom reverse conversion returned an incomplete value.");
        return new(output);
    }
    internal int? Compare(string current, string bound, CheatTableEntry entry)
    {
        if (Info.Kind == MemoryCustomValueKind.String) throw new NotSupportedException("Ordered freezing requires a numeric custom type.");
        CheatTableEntry logical = new() { VariableType = Info.Kind == MemoryCustomValueKind.Float ? "Float" : "4 Bytes",
            IsHexadecimal = entry.IsHexadecimal, IsSigned = entry.IsSigned };
        byte[] first = MemoryRecordValueCodec.Encode(logical, current, new byte[4]);
        byte[] second = MemoryRecordValueCodec.Encode(logical, bound, new byte[4]);
        return MemoryRecordValueCodec.CompareNumeric(logical, first, second);
    }
}
