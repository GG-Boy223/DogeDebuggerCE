using System.Globalization;
using System.Numerics;
using System.Text;

namespace DogeDebugger.Core.Search;

/// <summary>Target bytes and displayed values have separate ownership; a failed read is never a zero value.</summary>
public static partial class MemoryRecordValueCodec
{
    private const int MaximumValueBytes = 1024 * 1024;
    static MemoryRecordValueCodec() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

    public static int ByteCount(CheatTableEntry entry)
    {
        int size = entry.VariableType.ToUpperInvariant() switch
        {
            "BYTE" => 1,
            "2 BYTES" => 2,
            "4 BYTES" or "FLOAT" => 4,
            "8 BYTES" or "DOUBLE" => 8,
            "STRING" or "UNICODE STRING" or "CODEPAGE STRING" => checked(entry.Length * MemoryStringFormat.FromEntry(entry).CodeUnitSize),
            "ARRAY OF BYTE" or "ARRAY OF BYTES" => entry.ByteLength,
            "BINARY" when entry.BitStart is >= 0 and < 8 && entry.BitLength > 0 => checked((entry.BitStart + entry.BitLength + 7) / 8),
            _ => throw new NotSupportedException($"Unsupported memory record type: {entry.VariableType}.")
        };
        if (size < 0 || size > MaximumValueBytes) throw new ArgumentOutOfRangeException(nameof(entry), "Value length must be between 0 bytes and 1 MiB.");
        return size;
    }

    public static string Decode(CheatTableEntry entry, ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length != ByteCount(entry)) throw new ArgumentException("Incomplete memory value.", nameof(bytes));
        string type = entry.VariableType.ToUpperInvariant();
        if (entry.IsString)
        {
            return MemoryStringFormat.FromEntry(entry).DecodeValue(bytes);
        }
        if (type is "ARRAY OF BYTE" or "ARRAY OF BYTES")
            return string.Join(' ', bytes.ToArray().Select(b => b.ToString(entry.IsHexadecimal ? "X2" : "D", CultureInfo.InvariantCulture)));
        if (type == "BINARY")
        {
            if (!entry.ShowAsBinary)
            {
                BigInteger value = (new BigInteger(bytes, true, false) >> entry.BitStart) & ((BigInteger.One << entry.BitLength) - 1);
                return value.ToString(CultureInfo.InvariantCulture);
            }
            char[] bits = new char[entry.BitLength];
            for (int i = 0; i < bits.Length; i++)
            {
                int physical = entry.BitStart + i;
                bits[bits.Length - 1 - i] = ((bytes[physical / 8] >> (physical % 8)) & 1) == 0 ? '0' : '1';
            }
            return new string(bits).TrimStart('0');
        }
        if (entry.IsHexadecimal) return Convert.ToHexString(bytes.ToArray().Reverse().ToArray());
        if (type == "FLOAT") return BitConverter.ToSingle(bytes).ToString("R", CultureInfo.InvariantCulture);
        if (type == "DOUBLE") return BitConverter.ToDouble(bytes).ToString("R", CultureInfo.InvariantCulture);
        return new BigInteger(bytes, !entry.IsSigned, false).ToString(CultureInfo.InvariantCulture);
    }

    public static byte[] Encode(CheatTableEntry entry, string value, ReadOnlySpan<byte> previous)
        => PrepareWrite(entry, value).Apply(previous);

    internal static MemoryRecordWritePlan PrepareWrite(CheatTableEntry entry, string value)
    {
        int size = ByteCount(entry);
        string type = entry.VariableType.ToUpperInvariant();
        if (entry.IsString)
        {
            MemoryStringFormat format = MemoryStringFormat.FromEntry(entry);
            byte[] bytes = format.Encode(value);
            // CE updates Length from its UTF-8 input string before converting
            // the payload to UTF-16 or the system code page.
            int required = entry.StringCodePage is null ? Encoding.UTF8.GetByteCount(value) : bytes.Length / format.CodeUnitSize;
            int length = Math.Max(entry.Length, required);
            if ((long)length * format.CodeUnitSize > MaximumValueBytes || bytes.Length > MaximumValueBytes)
                throw new ArgumentOutOfRangeException(nameof(value), "String exceeds the 1 MiB record limit.");
            byte[] payload = entry.ZeroTerminate ? [.. bytes, .. new byte[format.CodeUnitSize]] : bytes;
            return new(payload, stringLength: length > entry.Length ? length : null);
        }
        if (type is "ARRAY OF BYTE" or "ARRAY OF BYTES")
        {
            return ParseByteArray(entry, value);
        }
        if (type == "BINARY")
        {
            byte[] bytes = new byte[size], masks = new byte[size];
            Array.Fill(masks, byte.MaxValue);
            masks[0] &= (byte)(byte.MaxValue << entry.BitStart);
            int endBit = (entry.BitStart + entry.BitLength) % 8;
            if (endBit != 0) masks[^1] &= (byte)((1 << endBit) - 1);
            if (entry.ShowAsBinary)
            {
                ReadOnlySpan<char> digits = value.AsSpan().Trim();
                foreach (char bit in digits)
                {
                    if (bit is not ('0' or '1')) throw new FormatException("Binary values contain only 0 and 1.");
                }
                // CE truncates excess high digits. Walk the selected low bits
                // directly instead of allocating a new BigInteger per digit.
                int count = Math.Min(entry.BitLength, digits.Length);
                for (int i = 0; i < count; i++)
                    if (digits[digits.Length - i - 1] == '1')
                    {
                        int physical = entry.BitStart + i;
                        bytes[physical / 8] |= (byte)(1 << (physical % 8));
                    }
            }
            else
            {
                BigInteger bits = ParseInteger(value, entry.IsHexadecimal);
                BigInteger selected = (bits & ((BigInteger.One << entry.BitLength) - 1)) << entry.BitStart;
                if (!selected.TryWriteBytes(bytes, out _, true, false)) throw new OverflowException("Bitfield storage overflow.");
            }
            return new(bytes, masks);
        }
        if (type is "FLOAT" or "DOUBLE")
        {
            if (entry.IsHexadecimal && TryIntegerLiteral(value.Trim(), true, out BigInteger raw) && raw >= 0 && raw < (BigInteger.One << (size * 8)))
                return new(IntegerBytes(raw, size));
            double floating = ParseFloat(value);
            return new(size == 4 ? BitConverter.GetBytes((float)floating) : BitConverter.GetBytes(floating));
        }
        return new(IntegerBytes(ParseInteger(value, entry.IsHexadecimal), size));
    }

    private static byte[] IntegerBytes(BigInteger number, int size)
    {
        // Display signedness does not constrain CE writes. Parsing establishes
        // the 64-bit input domain; the selected target type keeps its low bits.
        number &= (BigInteger.One << (size * 8)) - 1;
        byte[] result = new byte[size];
        if (!number.TryWriteBytes(result, out _, true, false)) throw new OverflowException("Value encoding overflow.");
        return result;
    }

    public static bool SupportsOrderedFreeze(CheatTableEntry entry) => !entry.IsGroup && !entry.IsScript &&
        entry.VariableType.ToUpperInvariant() is "BYTE" or "2 BYTES" or "4 BYTES" or "8 BYTES" or "FLOAT" or "DOUBLE";

    public static int? CompareNumeric(CheatTableEntry entry, ReadOnlySpan<byte> left, ReadOnlySpan<byte> right)
    {
        if (!SupportsOrderedFreeze(entry)) throw new NotSupportedException("Ordered freezing requires a numeric memory record.");
        int size = ByteCount(entry);
        if (left.Length != size || right.Length != size) throw new ArgumentException("Incomplete numeric value.");
        if (!entry.IsHexadecimal && entry.VariableType.ToUpperInvariant() is "FLOAT" or "DOUBLE")
        {
            double a = size == 4 ? BitConverter.ToSingle(left) : BitConverter.ToDouble(left);
            double b = size == 4 ? BitConverter.ToSingle(right) : BitConverter.ToDouble(right);
            // IEEE NaN is unordered. It must not replace a captured bound.
            return double.IsNaN(a) || double.IsNaN(b) ? null : a > b ? 1 : a < b ? -1 : 0;
        }
        bool signed = entry.IsSigned && (!entry.IsHexadecimal || size == 8);
        return new BigInteger(left, !signed, false).CompareTo(new BigInteger(right, !signed, false));
    }

    public static string AdjustNumeric(CheatTableEntry entry, string current, string delta, bool decrease)
    {
        if (!SupportsOrderedFreeze(entry)) throw new NotSupportedException("Increase/decrease requires a numeric memory record.");
        if (!entry.IsHexadecimal && entry.VariableType.ToUpperInvariant() is "FLOAT" or "DOUBLE")
        {
            double value = ParseFloat(current);
            double step = ParseFloat(delta);
            return (decrease ? value - step : value + step).ToString("R", CultureInfo.InvariantCulture);
        }
        BigInteger adjusted = decrease ? ParseInteger(current, entry.IsHexadecimal) - ParseInteger(delta, entry.IsHexadecimal)
            : ParseInteger(current, entry.IsHexadecimal) + ParseInteger(delta, entry.IsHexadecimal);
        // CE's integer hotkey arithmetic writes the low bits of the target
        // type. BigInteger keeps UInt64 operations exact before narrowing.
        int bits = ByteCount(entry) * 8;
        BigInteger modulo = BigInteger.One << bits;
        adjusted = (adjusted % modulo + modulo) % modulo;
        if (entry.IsHexadecimal) return adjusted.ToString("X", CultureInfo.InvariantCulture);
        if (entry.IsSigned && adjusted >= modulo / 2) adjusted -= modulo;
        return adjusted.ToString(CultureInfo.InvariantCulture);
    }

}
