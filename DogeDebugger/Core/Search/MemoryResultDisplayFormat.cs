using System.Buffers.Binary;
using System.Globalization;
using System.Text;

namespace DogeDebugger.Core.Search;

/// <summary>CE found-list radix is a presentation choice, independent of the scan predicate.</summary>
public sealed record MemoryResultDisplayFormat(bool Hexadecimal)
{
    // Null preserves the original API's interpretation encoded in Kind.
    // The CE UI supplies the global flag captured by its found-list instance.
    public bool? Signed { get; init; }
    public bool IsRadixOverride { get; init; }
    public MemoryValueKind? TypeOverride { get; init; }
    public MemoryCustomTypeInfo? CustomTypeOverride { get; init; }
    public bool HasTypeOverride => TypeOverride is not null || CustomTypeOverride is not null;
    internal bool EffectiveHexadecimal => Hexadecimal && !HasTypeOverride;
    internal int OverrideWidth => CustomTypeOverride?.ByteSize ?? (TypeOverride is { } kind ? MemoryValueSample.SizeOf(kind) : 0);
    internal void Validate()
    {
        if (TypeOverride is not null && CustomTypeOverride is not null) throw new ArgumentException("一次只能选择一种显示覆盖。");
        if (TypeOverride is not null && TypeOverride is not (MemoryValueKind.Byte or MemoryValueKind.UInt16 or MemoryValueKind.UInt32 or MemoryValueKind.UInt64 or MemoryValueKind.Single or MemoryValueKind.Double))
            throw new ArgumentException("显示覆盖只接受 CE 菜单中的标准数值类型。");
        if (CustomTypeOverride is { } custom && (custom.ByteSize is < 1 or > 65536 || !Enum.IsDefined(custom.Kind)))
            throw new ArgumentException("自定义显示类型的元数据无效。");
    }
    internal void ValidateWidth(MemoryValueMatch row)
    {
        if (OverrideWidth > row.DisplayByteSize) throw new InvalidOperationException("显示类型的字段宽度超过当前扫描格式。");
    }
    internal static string Numeric(MemoryValueKind kind, ReadOnlySpan<byte> bytes, bool hexadecimal, bool? signed = null)
    {
        int width = MemoryValueSample.SizeOf(kind);
        if (width == 0 || bytes.Length != width) throw new ArgumentException("数值显示的字段宽度不正确。");
        if (!hexadecimal)
        {
            if (signed is { } sign && kind is not (MemoryValueKind.Single or MemoryValueKind.Double))
                kind = (width, sign) switch
                { (1,true)=>MemoryValueKind.SByte,(1,false)=>MemoryValueKind.Byte,(2,true)=>MemoryValueKind.Int16,(2,false)=>MemoryValueKind.UInt16,
                  (4,true)=>MemoryValueKind.Int32,(4,false)=>MemoryValueKind.UInt32,(8,true)=>MemoryValueKind.Int64,_=>MemoryValueKind.UInt64 };
            if (!MemoryValueSample.TryCreate(kind, bytes, false, out var value)) throw new ArgumentException("不支持的数值显示类型。");
            return value!.ToDisplayString();
        }
        ulong bits = width switch { 1 => bytes[0], 2 => BinaryPrimitives.ReadUInt16LittleEndian(bytes),
            4 => BinaryPrimitives.ReadUInt32LittleEndian(bytes), _ => BinaryPrimitives.ReadUInt64LittleEndian(bytes) };
        // CE byteinterpreter uses a minimum of eight digits for Qword,
        // while Double always requests sixteen hexadecimal digits.
        int digits = width == 8 && kind != MemoryValueKind.Double ? 8 : width * 2;
        return bits.ToString("X" + digits, CultureInfo.InvariantCulture);
    }
    internal string Custom(MemoryCustomScanFormat format, ReadOnlySpan<byte> logical)
    {
        // CE custom Float and String ignore the hexadecimal display flag.
        return EffectiveHexadecimal && format.Type.Kind == MemoryCustomValueKind.Integer
            ? Numeric(MemoryValueKind.Int32, logical, true) : format.DisplayLogical(logical);
    }
    internal string Bytes(ReadOnlySpan<byte> bytes, bool historical = false)
    {
        StringBuilder text = new(bytes.Length * (Hexadecimal ? 3 : 4));
        foreach (byte value in bytes)
            text.Append(Hexadecimal ? value.ToString("X2", CultureInfo.InvariantCulture) : Signed == true && (historical || !IsRadixOverride)
                ? unchecked((sbyte)value).ToString(CultureInfo.InvariantCulture) : value.ToString(CultureInfo.InvariantCulture)).Append(' ');
        return text.ToString();
    }
}
