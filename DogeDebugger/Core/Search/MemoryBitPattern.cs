using System.Buffers.Binary;
using System.Globalization;
using System.Numerics;
using System.Text;

namespace DogeDebugger.Core.Search;

/// <summary>Precompiled masks for all eight bit starts; no allocations while matching candidates.</summary>
public sealed class MemoryBitPattern
{
    private sealed record ShiftedMask(byte[] Mask, byte[] Value, int Anchor);
    private readonly ShiftedMask[] _shifted = [];
    private readonly ulong _scalarMask, _scalarValue;
    private readonly byte[] _value;
    public MemoryBitScanFormat Format { get; }
    public string PatternText { get; }
    public bool HasWildcards { get; }
    public int MinimumBytes => Format.ByteCount(0);
    public int MaximumBytes => Format.ByteCount(7);

    private MemoryBitPattern(string patternText, MemoryBitScanFormat format, byte[] mask, byte[] value, bool wildcards)
    {
        PatternText = patternText; Format = format; _value = value; HasWildcards = wildcards;
        if (format.Length <= 64) { _scalarMask = ReadLow(mask); _scalarValue = ReadLow(value); return; }
        _shifted = new ShiftedMask[8];
        for (int start = 0; start < 8; start++)
        {
            byte[] shiftedMask = new byte[format.ByteCount(start)], shiftedValue = new byte[shiftedMask.Length];
            for (int i = 0; i < mask.Length; i++)
            {
                shiftedMask[i] |= (byte)(mask[i] << start); shiftedValue[i] |= (byte)(value[i] << start);
                if (start != 0 && i + 1 < shiftedMask.Length)
                { shiftedMask[i + 1] |= (byte)(mask[i] >> (8 - start)); shiftedValue[i + 1] |= (byte)(value[i] >> (8 - start)); }
            }
            int anchor = -1, strength = 0;
            for (int i = 0; i < shiftedMask.Length; i++)
            {
                int bits = BitOperations.PopCount(shiftedMask[i]);
                if (bits > strength) { anchor = i; strength = bits; if (bits == 8) break; }
            }
            _shifted[start] = new(shiftedMask, shiftedValue, anchor);
        }
    }
    public static MemoryBitPattern Parse(string text, bool asDecimal = false)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (text.Length > MemoryBitScanFormat.MaximumBitLength * 2 + 16) throw new FormatException("位扫描输入过长。");
        if (asDecimal)
        {
            string input = text.Trim();
            if (input.Length == 0 || input.TrimStart('+').Length == 0 || input.TrimStart('+').Any(c => !char.IsAsciiDigit(c)) ||
                !BigInteger.TryParse(input, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var number) || number.Sign < 0)
                throw new FormatException("十进制位扫描需要非负整数；位串与通配符请使用二进制模式。");
            long bitLength = Math.Max(1, number.GetBitLength());
            if (bitLength > MemoryBitScanFormat.MaximumBitLength) throw new FormatException("位宽超过扫描缓存的 1 MiB 字段限制。");
            var format = new MemoryBitScanFormat((int)bitLength, true);
            byte[] value = number.ToByteArray(true, false), mask = new byte[format.ByteCount(0)];
            Array.Fill(mask, byte.MaxValue);
            if ((bitLength & 7) != 0) mask[^1] = (byte)((1 << (int)(bitLength & 7)) - 1);
            string binary = new MemoryBitScanFormat(format.Length, false).Decode(value, 0);
            return new(binary, format, mask, value, false);
        }
        StringBuilder pattern = new(Math.Min(text.Length, MemoryBitScanFormat.MaximumBitLength));
        bool wildcards = false;
        foreach (char character in text)
        {
            if (char.IsWhiteSpace(character) || character == '\b') continue;
            if (character is not ('0' or '1' or '?' or '*')) throw new FormatException("位串仅接受 0、1、?、* 和空白；? / * 表示任意一位。");
            if (pattern.Length == MemoryBitScanFormat.MaximumBitLength) throw new FormatException("位宽超过扫描缓存的 1 MiB 字段限制。");
            wildcards |= character is '?' or '*'; pattern.Append(character);
        }
        if (pattern.Length == 0) throw new FormatException("请输入至少一位，例如 1010 或 10??01。");
        string normalized = pattern.ToString();
        byte[] expected = new byte[(normalized.Length + 7) / 8], required = new byte[expected.Length];
        for (int bit = 0; bit < normalized.Length; bit++)
        {
            char digit = normalized[normalized.Length - bit - 1];
            if (digit is '?' or '*') continue;
            required[bit / 8] |= (byte)(1 << (bit % 8));
            if (digit == '1') expected[bit / 8] |= (byte)(1 << (bit % 8));
        }
        return new(normalized, new(normalized.Length, false), required, expected, wildcards);
    }
    public string ToDecimalString()
    {
        if (HasWildcards) throw new InvalidOperationException("包含通配符的位串没有唯一十进制值，请先替换 ? / *。");
        return new BigInteger(_value, true, false).ToString(CultureInfo.InvariantCulture);
    }
    public byte MatchingStartBits(ReadOnlySpan<byte> bytes, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested(); byte matches = 0;
        if (Format.Length <= 64)
        {
            // UInt128 includes the ninth byte needed by a 64-bit field at bit 7.
            UInt128 raw = ReadLow(bytes[..Math.Min(8, bytes.Length)]);
            if (bytes.Length > 8) raw |= (UInt128)bytes[8] << 64;
            for (int start = 0; start < 8; start++)
                if (Format.ByteCount(start) <= bytes.Length && ((raw >> start) & _scalarMask) == _scalarValue) matches |= (byte)(1 << start);
            return matches;
        }
        for (int start = 0; start < 8; start++)
            if (MatchesLong(bytes, start, token)) matches |= (byte)(1 << start);
        return matches;
    }
    public bool Matches(ReadOnlySpan<byte> bytes, int startBit, CancellationToken token = default)
    {
        int width = Format.ByteCount(startBit); token.ThrowIfCancellationRequested();
        if (bytes.Length < width) return false;
        return Format.Length <= 64 ? (MatchingStartBits(bytes[..width], token) & (1 << startBit)) != 0 : MatchesLong(bytes, startBit, token);
    }
    private bool MatchesLong(ReadOnlySpan<byte> bytes, int start, CancellationToken token)
    {
        var plan = _shifted[start];
        if (bytes.Length < plan.Mask.Length) return false;
        if (plan.Anchor < 0) return true;
        if ((bytes[plan.Anchor] & plan.Mask[plan.Anchor]) != plan.Value[plan.Anchor]) return false;
        int index = 0;
        if (Vector.IsHardwareAccelerated)
            for (; index <= plan.Mask.Length - Vector<byte>.Count; index += Vector<byte>.Count)
            {
                if ((index & 4095) == 0) token.ThrowIfCancellationRequested();
                if (!Vector.EqualsAll(new Vector<byte>(bytes.Slice(index)) & new Vector<byte>(plan.Mask, index), new Vector<byte>(plan.Value, index))) return false;
            }
        for (; index < plan.Mask.Length; index++)
        {
            if ((index & 4095) == 0) token.ThrowIfCancellationRequested();
            if ((bytes[index] & plan.Mask[index]) != plan.Value[index]) return false;
        }
        return true;
    }
    private static ulong ReadLow(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length == 8) return BinaryPrimitives.ReadUInt64LittleEndian(bytes);
        ulong value = 0;
        for (int i = 0; i < bytes.Length; i++) value |= (ulong)bytes[i] << (i * 8);
        return value;
    }
}
