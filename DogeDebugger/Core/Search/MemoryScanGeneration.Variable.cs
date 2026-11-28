using System.Buffers.Binary;
using System.IO;

namespace DogeDebugger.Core.Search;

// Byte memories are borrowed until the enumerator advances. Consumers must
// copy them only when handing a result to code outside the scan pipeline.
internal readonly record struct StoredByteValue(ulong Address, ReadOnlyMemory<byte> Previous, ReadOnlyMemory<byte> Current, int BitStart = 0, int TypeIndex = -1);

public sealed partial class MemoryScanGeneration
{
    private const int VariableHeaderSize = 24, SparseIndexStride = 256;
    public const int MaximumPagePayloadBytes = 8 * 1024 * 1024;
    private readonly List<long> _variableIndex = [];
    private readonly List<ulong> _variableAddresses = [];
    internal void AppendVariable(ulong address, ReadOnlySpan<byte> previous, ReadOnlySpan<byte> current, int bitStart = 0, int typeIndex = -1)
    {
        if (!HasVariableValues) throw new InvalidOperationException("Not a variable-width generation.");
        if (previous.Length < 1 || previous.Length > MaximumValueBytes || current.Length < 1 || current.Length > MaximumValueBytes)
            throw new ArgumentOutOfRangeException(nameof(current), "Stored value exceeds this generation's payload limit.");
        ValidateBitRecord(bitStart, previous.Length, current.Length);
        if (AllFormat is not null) { AllFormat.At(typeIndex).Validate(previous); AllFormat.At(typeIndex).Validate(current); }
        else if (typeIndex != -1) throw new InvalidOperationException("A type key requires an AllTypes generation.");
        CustomFormat?.ValidatePayload(previous); CustomFormat?.ValidatePayload(current);
        bool shared = previous.SequenceEqual(current);
        int payload = checked(previous.Length + (shared ? 0 : current.Length));
        Reserve(checked(VariableHeaderSize + payload));
        if (Count % SparseIndexStride == 0) { _variableIndex.Add(_file.Position); _variableAddresses.Add(address); }
        if (AllFormat is not null && Count % SparseIndexStride == 0) _allKeys.Add(new(address, typeIndex));
        Span<byte> header = stackalloc byte[VariableHeaderSize]; header.Clear();
        BinaryPrimitives.WriteUInt64LittleEndian(header, address);
        BinaryPrimitives.WriteInt32LittleEndian(header[8..], previous.Length);
        BinaryPrimitives.WriteInt32LittleEndian(header[12..], current.Length);
        BinaryPrimitives.WriteInt32LittleEndian(header[16..], shared ? 1 : 0);
        BinaryPrimitives.WriteInt32LittleEndian(header[20..], AllFormat is null ? bitStart : typeIndex);
        _file.Write(header); _file.Write(previous); if (!shared) _file.Write(current);
        Count = checked(Count + 1);
    }
    private sealed class SequentialReader(MemoryScanGeneration owner, long start)
    {
        private readonly byte[] _buffer = new byte[65536];
        private long _bufferStart = -1;
        private int _length;
        internal long Position { get; set; } = start;
        internal void Read(Span<byte> destination)
        {
            while (!destination.IsEmpty)
            {
                if (Position < _bufferStart || Position >= _bufferStart + _length)
                {
                    if (Position < HeaderSize || Position >= owner.StorageBytes) throw new InvalidDataException("Invalid scan-cache record position.");
                    _bufferStart = Position; _length = (int)Math.Min(_buffer.Length, owner.StorageBytes - Position);
                    owner.ReadExactly(_buffer.AsSpan(0, _length), Position);
                }
                int offset = (int)(Position - _bufferStart), count = Math.Min(destination.Length, _length - offset);
                _buffer.AsSpan(offset, count).CopyTo(destination); destination = destination[count..]; Position += count;
            }
        }
    }
    internal IEnumerable<StoredByteValue> EnumerateVariable(long start, long maximum, CancellationToken token)
    {
        using var lease = Lease(); VerifyHeader();
        if (!HasVariableValues) throw new InvalidOperationException("Not a variable-width generation.");
        if (start < 0 || maximum < 0) throw new ArgumentOutOfRangeException(nameof(start));
        if (start >= Count || maximum == 0) yield break;
        long remaining = Math.Min(maximum, Count - start);
        long anchor = start / SparseIndexStride;
        SequentialReader reader = new(this, _variableIndex[checked((int)anchor)]);
        long skip = start % SparseIndexStride;
        byte[] header = new byte[VariableHeaderSize], previous = [], current = [];
        while (remaining > 0)
        {
            token.ThrowIfCancellationRequested(); reader.Read(header);
            ulong address = BinaryPrimitives.ReadUInt64LittleEndian(header);
            int oldSize = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(8));
            int size = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(12));
            int flags = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(16));
            int tag = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(20));
            int bitStart = AllFormat is null ? tag : 0, typeIndex = AllFormat is null ? -1 : tag;
            if (AllFormat is not null) _ = AllFormat.At(typeIndex);
            if (oldSize < 1 || oldSize > MaximumValueBytes || size < 1 || size > MaximumValueBytes || flags is < 0 or > 1 || flags == 1 && oldSize != size)
                throw new InvalidDataException("Invalid variable-width scan-cache record.");
            ValidateBitRecord(bitStart, oldSize, size);
            long payload = oldSize + (flags == 1 ? 0L : size);
            if (payload > StorageBytes - reader.Position) throw new EndOfStreamException("Variable-width scan-cache payload is incomplete.");
            if (skip > 0) { reader.Position += payload; skip--; continue; }
            if (previous.Length < oldSize) previous = new byte[oldSize];
            reader.Read(previous.AsSpan(0, oldSize));
            CustomFormat?.ValidatePayload(previous.AsSpan(0, oldSize));
            AllFormat?.At(typeIndex).Validate(previous.AsSpan(0, oldSize));
            if (flags == 1) yield return new(address, previous.AsMemory(0, oldSize), previous.AsMemory(0, size), bitStart, typeIndex);
            else
            {
                if (current.Length < size) current = new byte[size];
                reader.Read(current.AsSpan(0, size));
                CustomFormat?.ValidatePayload(current.AsSpan(0, size));
                AllFormat?.At(typeIndex).Validate(current.AsSpan(0, size));
                yield return new(address, previous.AsMemory(0, oldSize), current.AsMemory(0, size), bitStart, typeIndex);
            }
            remaining--;
        }
    }
    private IReadOnlyList<MemoryValueMatch> ReadVariablePage(long start, int count, CancellationToken token)
    {
        List<MemoryValueMatch> page = []; long payload = 0;
        foreach (var row in EnumerateVariable(start, count, token))
        {
            long size = (long)row.Previous.Length + row.Current.Length;
            // A bit string expands each backing byte to eight UTF-16 chars.
            // Bound the materialized page as well as its raw byte payload.
            if (BitFormat is not null) size += 2L * (BitFormat.Length + PreviousBitFormat!.Length);
            if (page.Count > 0 && payload + size > MaximumPagePayloadBytes) break;
            byte[] previous = row.Previous.ToArray(), current = row.Current.ToArray();
            if (BitFormat is { } bitFormat)
            {
                page.Add(MemoryBitScanFormat.Match(row.Address, row.BitStart, bitFormat, current, PreviousBitFormat!, previous));
                payload += size;
                continue;
            }
            if (GroupPattern is { } group)
            {
                page.Add(GroupScanSnapshot.Match(row.Address, group, current, PreviousGroupPattern!, previous));
                payload += size;
                continue;
            }
            string Format(byte[] value) => StringFormat is { } format ? format.DecodeValue(value) : FormatBytes(value);
            page.Add(new() { Address = row.Address, Kind = Options.Kind, StringFormat = StringFormat,
                PreviousBytes = previous, CurrentBytes = current, PreviousValueText = Format(previous), DisplayValue = Format(current) });
            payload += size;
        }
        return page;
    }
    private void ValidateBitRecord(int start, int previousBytes, int currentBytes)
    {
        if (BitFormat is null)
        {
            if (start != 0) throw new InvalidDataException("Unexpected bit offset in a byte-addressed record.");
        }
        else if ((uint)start > 7 || currentBytes != BitFormat.ByteCount(start) || previousBytes != PreviousBitFormat!.ByteCount(start))
            throw new InvalidDataException("Binary scan record has an invalid offset or backing width.");
    }
    private static string FormatBytes(byte[] bytes) => string.Create(checked(bytes.Length * 3 - 1), bytes, static (text, values) =>
    {
        const string digits = "0123456789ABCDEF";
        for (int i = 0; i < values.Length; i++)
        {
            text[i * 3] = digits[values[i] >> 4]; text[i * 3 + 1] = digits[values[i] & 15];
            if (i + 1 < values.Length) text[i * 3 + 2] = ' ';
        }
    });
}
