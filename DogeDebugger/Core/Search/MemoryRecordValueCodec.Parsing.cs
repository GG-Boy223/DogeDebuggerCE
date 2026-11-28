using System.Globalization;
using System.Numerics;

namespace DogeDebugger.Core.Search;

public static partial class MemoryRecordValueCodec
{
    private static BigInteger ParseInteger(string text, bool hexadecimal)
    {
        text = text.Trim();
        if (TryIntegerLiteral(text, hexadecimal, out BigInteger integer))
        {
            if (integer < long.MinValue || integer > ulong.MaxValue)
                throw new OverflowException("Integer input exceeds CE's signed/unsigned 64-bit parser range.");
            return integer;
        }
        if (hexadecimal) throw new FormatException("Invalid hexadecimal integer.");
        // StrToQWordEx falls back to StrToFloatEx and truncates toward zero.
        double floating = ParseFloat(text);
        if (!double.IsFinite(floating) || floating < long.MinValue || floating >= 9223372036854775808d)
            throw new OverflowException("Floating integer input is outside the Int64 truncation range.");
        return new BigInteger(floating);
    }

    private static bool TryIntegerLiteral(string text, bool hexadecimal, out BigInteger value)
    {
        value = 0;
        ReadOnlySpan<char> digits = text.AsSpan().Trim();
        bool negative = !digits.IsEmpty && digits[0] == '-';
        if (!digits.IsEmpty && digits[0] is '+' or '-') digits = digits[1..];
        int radix = hexadecimal ? 16 : 10;
        if (digits.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) { radix = 16; digits = digits[2..]; }
        else if (!digits.IsEmpty && digits[0] == '$') { radix = 16; digits = digits[1..]; }
        else if (!hexadecimal && !digits.IsEmpty && digits[0] == '%') { radix = 2; digits = digits[1..]; }
        else if (!hexadecimal && !digits.IsEmpty && digits[0] == '&') { radix = 8; digits = digits[1..]; }
        if (digits.IsEmpty) return false;
        if (radix == 10)
        {
            if (!BigInteger.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out value)) return false;
        }
        else
        {
            foreach (char digit in digits)
            {
                int decoded = HexDigit(digit);
                if (decoded < 0 || decoded >= radix) return false;
                value = value * radix + decoded;
            }
        }
        if (negative) value = -value;
        return true;
    }

    private static double ParseFloat(string text)
    {
        NumberFormatInfo primary = CultureInfo.CurrentCulture.NumberFormat;
        if (double.TryParse(text, NumberStyles.Float, primary, out double value)) return value;
        NumberFormatInfo alternate = (NumberFormatInfo)primary.Clone();
        alternate.NumberDecimalSeparator = primary.NumberDecimalSeparator == "." ? "," : ".";
        if (double.TryParse(text, NumberStyles.Float, alternate, out value) ||
            double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value)) return value;
        throw new FormatException("Invalid numeric value.");
    }

    private static MemoryRecordWritePlan ParseByteArray(CheatTableEntry entry, string text)
    {
        List<byte> values = [];
        List<byte> masks = [];
        void Add(byte value, byte mask)
        {
            if (values.Count == MaximumValueBytes) throw new ArgumentOutOfRangeException(nameof(text), "Byte array exceeds the 1 MiB record limit.");
            values.Add(value);
            masks.Add(mask);
        }
        // Match parsers.pas: space/comma/hyphen delimit tokens; hexadecimal
        // tokens may contain several consecutive byte pairs. An unparseable
        // byte denotes a wildcard in CE, not an implicit numeric zero.
        foreach (string token in text.Trim().Split([' ', ',', '-'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (!entry.IsHexadecimal)
            {
                if (TryIntegerLiteral(token, false, out BigInteger value) && value >= 0 && value <= int.MaxValue)
                    Add((byte)(value & 255), 255);
                else Add(0, 0);
                continue;
            }
            for (int i = 0; i < token.Length; i += 2)
            {
                int first = HexDigit(token[i]);
                if (i + 1 == token.Length)
                {
                    Add(first < 0 ? (byte)0 : (byte)first, first < 0 ? (byte)0 : (byte)255);
                    continue;
                }
                int second = HexDigit(token[i + 1]);
                byte mask = (byte)((first >= 0 ? 0xF0 : 0) | (second >= 0 ? 0x0F : 0));
                Add((byte)((Math.Max(first, 0) << 4) | Math.Max(second, 0)), mask);
            }
        }
        // MemoryRecordUnit.SetValue uses a four-byte padded backing buffer.
        // Its metadata grows only when the input exceeds that buffer, even
        // though all requested bytes are written for smaller extensions too.
        return new(values.ToArray(), masks.ToArray(), arrayLength: values.Count > (long)entry.ByteLength + 4 ? values.Count : null);
    }

    private static int HexDigit(char digit) => digit switch
    {
        >= '0' and <= '9' => digit - '0',
        >= 'a' and <= 'f' => digit - 'a' + 10,
        >= 'A' and <= 'F' => digit - 'A' + 10,
        _ => -1
    };
}
