using System.Globalization;
using System.Numerics;

namespace DogeDebugger.Core.Search;

/// <summary>Captured field width and display mode. The start bit belongs to each candidate.</summary>
public sealed record MemoryBitScanFormat
{
    // Every possible start (0..7) must fit the existing one-MiB value limit.
    public const int MaximumBitLength = 1024 * 1024 * 8 - 7;
    public int Length { get; }
    public bool AsDecimal { get; }
    public MemoryBitScanFormat(int length, bool asDecimal)
    {
        if (length is < 1 or > MaximumBitLength) throw new ArgumentOutOfRangeException(nameof(length));
        Length = length; AsDecimal = asDecimal;
    }
    public int ByteCount(int startBit)
    {
        if ((uint)startBit > 7) throw new ArgumentOutOfRangeException(nameof(startBit));
        return (startBit + Length + 7) / 8;
    }
    public string Decode(ReadOnlySpan<byte> bytes, int startBit)
    {
        if (bytes.Length != ByteCount(startBit)) throw new ArgumentException("Incomplete bit-field value.", nameof(bytes));
        if (AsDecimal)
        {
            BigInteger value = (new BigInteger(bytes, true, false) >> startBit) & ((BigInteger.One << Length) - 1);
            return value.ToString(CultureInfo.InvariantCulture);
        }
        // Found-list bit strings retain their declared width and leading zeros.
        // CE address-table Binary display has separate, unpadded semantics.
        char[] bits = new char[Length];
        for (int index = 0; index < Length; index++)
        {
            int physical = startBit + index;
            bits[Length - index - 1] = ((bytes[physical / 8] >> (physical % 8)) & 1) == 0 ? '0' : '1';
        }
        return new string(bits);
    }
    internal static MemoryValueMatch Match(ulong address, int startBit, MemoryBitScanFormat format, ReadOnlySpan<byte> current,
        MemoryBitScanFormat previousFormat, ReadOnlySpan<byte> previous)
        => new() { Address = address, Kind = MemoryValueKind.Binary, BitStart = startBit,
            BitFormat = format, PreviousBitFormat = previousFormat, CurrentBytes = current.ToArray(), PreviousBytes = previous.ToArray(),
            DisplayValue = format.Decode(current, startBit), PreviousValueText = previousFormat.Decode(previous, startBit) };
}
