using System.Buffers.Binary;
using System.Globalization;
using System.Numerics;

namespace DogeDebugger.Debugger.UserMode;

/// <summary>80-bit x87 conversion with integer rational arithmetic; no Double precision loss.</summary>
public static class X87Float80
{
    private static BigInteger RoundedQuotient(BigInteger numerator, BigInteger denominator)
    {
        BigInteger quotient = BigInteger.DivRem(numerator, denominator, out BigInteger remainder);
        int order = (remainder * 2).CompareTo(denominator);
        return order > 0 || order == 0 && !quotient.IsEven ? quotient + 1 : quotient;
    }
    public static byte[] Parse(string text)
    {
        text = text.Trim();
        if (text.Length > 1024) throw new FormatException("Float80 input exceeds 1024 characters.");
        bool negative = text.StartsWith('-');
        if (text.StartsWith('-') || text.StartsWith('+')) text = text[1..];
        ushort sign = negative ? (ushort)0x8000 : (ushort)0;
        if (text.Equals("Infinity", StringComparison.OrdinalIgnoreCase) || text.Equals("Inf", StringComparison.OrdinalIgnoreCase))
            return Pack(1UL << 63, (ushort)(sign | 0x7FFF));
        if (text.Equals("NaN", StringComparison.OrdinalIgnoreCase)) return Pack(0xC000000000000000, (ushort)(sign | 0x7FFF));
        int e = text.IndexOfAny(['e', 'E']);
        int decimalExponent = e >= 0 ? int.Parse(text[(e + 1)..], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture) : 0;
        string digits = e >= 0 ? text[..e] : text;
        int dot = digits.IndexOf('.');
        if (dot >= 0) { decimalExponent = checked(decimalExponent - (digits.Length - dot - 1)); digits = digits.Remove(dot, 1); }
        if (digits.Length == 0 || digits.Any(c => c is < '0' or > '9')) throw new FormatException("Invalid Float80 decimal literal.");
        if (decimalExponent is < -20000 or > 20000) throw new OverflowException("Float80 decimal exponent is outside the supported range.");
        BigInteger numerator = BigInteger.Parse(digits, CultureInfo.InvariantCulture), denominator = 1;
        if (numerator.IsZero) return Pack(0, sign);
        if (decimalExponent >= 0) numerator *= BigInteger.Pow(10, decimalExponent);
        else denominator = BigInteger.Pow(10, -decimalExponent);
        int binaryExponent = checked((int)(numerator.GetBitLength() - denominator.GetBitLength()));
        if (binaryExponent >= 0 ? numerator < (denominator << binaryExponent) : (numerator << -binaryExponent) < denominator) binaryExponent--;
        int scale = 63 - Math.Max(binaryExponent, -16382);
        BigInteger significand = scale >= 0 ? RoundedQuotient(numerator << scale, denominator) : RoundedQuotient(numerator, denominator << -scale);
        if (significand >= (BigInteger.One << 64)) { significand >>= 1; binaryExponent++; }
        if (binaryExponent > 16383) throw new OverflowException("Value exceeds the finite Float80 range.");
        ushort exponent = significand < (BigInteger.One << 63) ? (ushort)0 : (ushort)(Math.Max(binaryExponent, -16382) + 16383);
        return Pack((ulong)significand, (ushort)(sign | exponent));
    }
    public static string Format(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length != 10) throw new ArgumentException("Float80 requires ten bytes.", nameof(bytes));
        ulong significand = BinaryPrimitives.ReadUInt64LittleEndian(bytes);
        ushort signExponent = BinaryPrimitives.ReadUInt16LittleEndian(bytes[8..]);
        string sign = (signExponent & 0x8000) != 0 ? "-" : "";
        int exponent = signExponent & 0x7FFF;
        if (exponent == 0x7FFF) return sign + (significand == 0x8000000000000000 ? "Infinity" : "NaN");
        if (significand == 0 && exponent == 0) return sign + "0";
        if (exponent != 0 && (significand >> 63) == 0) return "Unsupported x87 encoding";
        int shift = (exponent == 0 ? 1 : exponent) - 16383 - 63;
        BigInteger numerator = significand, denominator = 1;
        if (shift >= 0) numerator <<= shift; else denominator <<= -shift;
        int decimalExponent = (int)Math.Floor(BigInteger.Log10(numerator) - BigInteger.Log10(denominator));
        bool Below(int power) => power >= 0 ? numerator < denominator * BigInteger.Pow(10, power) : numerator * BigInteger.Pow(10, -power) < denominator;
        while (Below(decimalExponent)) decimalExponent--;
        while (!Below(decimalExponent + 1)) decimalExponent++;
        const int significantDigits = 21;
        int scale = significantDigits - 1 - decimalExponent;
        BigInteger rounded = scale >= 0 ? RoundedQuotient(numerator * BigInteger.Pow(10, scale), denominator)
            : RoundedQuotient(numerator, denominator * BigInteger.Pow(10, -scale));
        string digits = rounded.ToString(CultureInfo.InvariantCulture);
        if (digits.Length > significantDigits) { digits = digits[..significantDigits]; decimalExponent++; }
        digits = digits.TrimEnd('0');
        string coefficient = digits.Length == 1 ? digits : digits[0] + "." + digits[1..];
        return sign + coefficient + (decimalExponent == 0 ? "" : "E" + decimalExponent.ToString(CultureInfo.InvariantCulture));
    }
    private static byte[] Pack(ulong significand, ushort signExponent)
    {
        byte[] bytes = new byte[10]; BinaryPrimitives.WriteUInt64LittleEndian(bytes, significand);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(8), signExponent); return bytes;
    }
}
