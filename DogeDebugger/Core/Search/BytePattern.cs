using System.Globalization;
using System.Text;

namespace DogeDebugger.Core.Search;

public sealed class BytePattern
{
    private readonly byte[] _bitMasks;
    private readonly int _anchor;

    private BytePattern(byte[] bytes, bool[] mask, string displayText)
        : this(bytes, mask, displayText, mask.Select(static value => value ? (byte)0xFF : (byte)0).ToArray())
    {
    }

    private BytePattern(byte[] bytes, bool[] mask, string displayText, byte[] bitMasks)
    {
        Bytes = bytes;
        Mask = mask;
        DisplayText = displayText;
        _bitMasks = bitMasks;
        _anchor = Array.FindIndex(bitMasks, static value => value == 0xFF);
    }

    public byte[] Bytes { get; }

    public bool[] Mask { get; }

    public string DisplayText { get; }

    public int Length => Bytes.Length;

    public bool Matches(ReadOnlySpan<byte> candidate)
    {
        if (candidate.Length < Bytes.Length)
        {
            return false;
        }

        for (int index = 0; index < Bytes.Length; index++)
        {
            if ((candidate[index] & _bitMasks[index]) != (Bytes[index] & _bitMasks[index]))
            {
                return false;
            }
        }

        return true;
    }

    public int IndexOf(ReadOnlySpan<byte> data)
    {
        int count = data.Length - Length + 1;
        for (int start = 0; start < count; start++)
        {
            if (_anchor >= 0)
            {
                // Span.IndexOf uses the runtime's SIMD implementation for the
                // fixed-byte anchor; wildcard verification only sees candidates.
                int found = data.Slice(start + _anchor, count - start).IndexOf(Bytes[_anchor]);
                if (found < 0) return -1;
                start += found;
            }
            if (Matches(data[start..])) return start;
        }
        return -1;
    }

    public static bool TryParse(string text, out BytePattern? pattern, out string error)
    {
        pattern = null;
        error = string.Empty;
        if (string.IsNullOrWhiteSpace(text))
        {
            error = "The byte pattern is empty.";
            return false;
        }

        string normalized = text
            .Replace("0x", string.Empty, StringComparison.OrdinalIgnoreCase)
            .Replace("\\x", string.Empty, StringComparison.OrdinalIgnoreCase)
            .Replace(',', ' ')
            .Replace(';', ' ')
            .Replace('\r', ' ')
            .Replace('\n', ' ')
            .Trim();

        if (normalized.StartsWith('[') && normalized.EndsWith(']'))
        {
            normalized = normalized[1..^1];
        }

        string[] tokens = normalized.Split(
            [' ', '\t'],
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        if (tokens.Length == 0)
        {
            error = "The byte pattern does not contain any bytes.";
            return false;
        }

        List<byte> bytes = new(tokens.Length);
        List<bool> mask = new(tokens.Length);
        List<byte> bitMasks = new(tokens.Length);
        StringBuilder display = new();

        foreach (string token in tokens)
        {
            if (token is "?" or "??" or "*" or "xx" or "XX")
            {
                bytes.Add(0);
                mask.Add(false);
                bitMasks.Add(0);
                display.Append("?? ");
                continue;
            }

            string value = token;
            if (value.Length == 2 && value.Any(static c => c is '?' or '*' or 'x' or 'X'))
            {
                int bits = 0, parsedValue = 0;
                for (int nibble = 0; nibble < 2; nibble++)
                {
                    char digit = value[nibble];
                    if (digit is '?' or '*' or 'x' or 'X') continue;
                    if (!byte.TryParse(digit.ToString(), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte n))
                    {
                        error = $"Invalid byte token: {token}";
                        return false;
                    }
                    int shift = nibble == 0 ? 4 : 0;
                    bits |= 0xF << shift;
                    parsedValue |= n << shift;
                }
                bytes.Add((byte)parsedValue);
                bitMasks.Add((byte)bits);
                mask.Add(false);
                display.Append(value.ToUpperInvariant().Replace('*', '?').Replace('X', '?')).Append(' ');
                continue;
            }
            if (value.StartsWith('0') &&
                value.Length > 2 &&
                (value[1] is 'x' or 'X'))
            {
                value = value[2..];
            }

            if (!byte.TryParse(value, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out byte parsed))
            {
                error = $"Invalid byte token: {token}";
                return false;
            }

            bytes.Add(parsed);
            mask.Add(true);
            bitMasks.Add(0xFF);
            display.Append(parsed.ToString("X2", CultureInfo.InvariantCulture)).Append(' ');
        }

        pattern = new BytePattern(bytes.ToArray(), mask.ToArray(), display.ToString().TrimEnd(), bitMasks.ToArray());
        return true;
    }

    public static BytePattern FromMask(ReadOnlySpan<byte> bytes, ReadOnlySpan<byte> fixedMask)
    {
        if (bytes.Length != fixedMask.Length)
        {
            throw new ArgumentException("Byte and mask lengths must match.", nameof(fixedMask));
        }

        byte[] values = bytes.ToArray();
        bool[] mask = new bool[fixedMask.Length];
        StringBuilder display = new();
        for (int index = 0; index < fixedMask.Length; index++)
        {
            mask[index] = fixedMask[index] != 0;
            display.Append(
                mask[index]
                    ? values[index].ToString("X2", CultureInfo.InvariantCulture)
                    : "?");
            display.Append(' ');
        }

        return new BytePattern(values, mask, display.ToString().TrimEnd());
    }

    public int Match(ReadOnlySpan<byte> candidate) => Matches(candidate) ? 0 : -1;
}
