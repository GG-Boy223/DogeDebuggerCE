using System.Numerics;

namespace DogeDebugger.Core.Search;

/// <summary>
/// An immutable, parsed write. Masks describe owned bits, so replaying a freeze
/// merges with the current pointee instead of restoring unrelated captured data.
/// Record lengths are committed only after the target accepts the write.
/// </summary>
internal sealed class MemoryRecordWritePlan
{
    private readonly byte[] _values;
    private readonly byte[]? _masks;
    private readonly int? _stringLength;
    private readonly int? _arrayLength;
    public int Length => _values.Length;
    public bool NeedsPrevious => _masks is not null;

    public MemoryRecordWritePlan(byte[] values, byte[]? masks = null, int? stringLength = null, int? arrayLength = null)
    {
        if (masks is not null && masks.Length != values.Length)
            throw new ArgumentException("Write values and masks must have identical lengths.", nameof(masks));
        _values = values;
        _masks = masks is not null && masks.Any(mask => mask != byte.MaxValue) ? masks : null;
        _stringLength = stringLength;
        _arrayLength = arrayLength;
    }

    public byte[] Apply(ReadOnlySpan<byte> previous)
    {
        if (_masks is null) return (byte[])_values.Clone();
        if (previous.Length < Length) throw new ArgumentException("Masked writes require every affected backing byte.", nameof(previous));
        byte[] result = new byte[Length];
        int index = 0;
        // Vector<T> selects the available SIMD width. The same bit-select rule
        // handles byte wildcards, nibble wildcards and arbitrary bitfields.
        if (Vector.IsHardwareAccelerated)
            for (; index <= Length - Vector<byte>.Count; index += Vector<byte>.Count)
                Vector.ConditionalSelect(new Vector<byte>(_masks, index), new Vector<byte>(_values, index),
                    new Vector<byte>(previous.Slice(index, Vector<byte>.Count))).CopyTo(result, index);
        for (; index < Length; index++)
            result[index] = (byte)((previous[index] & ~_masks[index]) | (_values[index] & _masks[index]));
        return result;
    }

    public void CommitLength(CheatTableEntry entry)
    {
        if (_stringLength is int characters) entry.Length = characters;
        if (_arrayLength is int bytes) entry.ByteLength = bytes;
    }
}
