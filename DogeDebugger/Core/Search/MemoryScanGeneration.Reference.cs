using System.Buffers.Binary;
using System.IO;

namespace DogeDebugger.Core.Search;

public sealed partial class MemoryScanGeneration
{
    private readonly record struct NumericKey(ulong Address, MemoryValueKind Kind) : IComparable<NumericKey>
    {
        public int CompareTo(NumericKey other)
        {
            int address = Address.CompareTo(other.Address);
            return address != 0 ? address : Kind.CompareTo(other.Kind);
        }
    }
    // Producers append in address/type order. Sparse keys find the containing
    // block; a reader caches that block for the usual ascending candidate walk.
    private readonly List<NumericKey> _numericIndex = [];
    internal ReferenceReader OpenReference() => new(this);

    internal sealed class ReferenceReader : IDisposable
    {
        private readonly MemoryScanGeneration _owner;
        private readonly IDisposable _lease;
        private int _cachedBlock = -1, _recordCount;
        private byte[] _buffer = [];
        private SequentialReader? _variableReader;
        private readonly byte[] _variableHeader = new byte[VariableHeaderSize];
        private long _variableNext;
        private ulong _lastVariableAddress;
        private bool _hasVariableAddress, _disposed;

        internal ReferenceReader(MemoryScanGeneration owner)
        {
            // Binary comparison has no historical-reference operation in CE;
            // a byte-only index must never collapse distinct start-bit keys.
            if (owner.BitFormat is not null) throw new NotSupportedException("位扫描按位串重新匹配，不使用保存值比较基线。");
            _owner = owner; _lease = owner.Lease();
            try { owner.VerifyHeader(); }
            catch { _lease.Dispose(); throw; }
        }

        // Returned spans are borrowed until this reader's next lookup.
        internal ReadOnlySpan<byte> Read(ulong address, MemoryValueKind kind, CancellationToken token)
        {
            ObjectDisposedException.ThrowIf(_disposed, this); token.ThrowIfCancellationRequested();
            if (_owner.HasVariableValues)
            {
                if (kind != _owner.Options.Kind) throw Missing(address, kind);
                if (_owner.CustomFormat is not null && _owner.IsRawSnapshot) return ReadRaw(address, kind, _owner.CustomFormat.Type.ByteSize);
                return ReadVariable(address, token);
            }
            int width = MemoryValueSample.SizeOf(kind);
            if (width == 0) throw Missing(address, kind);
            if (_owner.IsRawSnapshot) return ReadRaw(address, kind, width);
            var key = new NumericKey(address, kind);
            int block = Floor(_owner._numericIndex, key);
            if (block < 0) throw Missing(address, kind);
            if (block != _cachedBlock)
            {
                _recordCount = (int)Math.Min(SparseIndexStride, _owner.Count - (long)block * SparseIndexStride);
                if (_buffer.Length < SparseIndexStride * RecordSize) _buffer = new byte[SparseIndexStride * RecordSize];
                _owner.ReadExactly(_buffer.AsSpan(0, _recordCount * RecordSize), HeaderSize + (long)block * SparseIndexStride * RecordSize);
                _cachedBlock = block;
            }
            int low = 0, high = _recordCount;
            while (low < high)
            {
                int mid = low + (high - low) / 2;
                var record = _buffer.AsSpan(mid * RecordSize, RecordSize);
                var found = new NumericKey(BinaryPrimitives.ReadUInt64LittleEndian(record), (MemoryValueKind)BinaryPrimitives.ReadInt32LittleEndian(record[8..]));
                if (found.CompareTo(key) < 0) low = mid + 1; else high = mid;
            }
            if (low == _recordCount) throw Missing(address, kind);
            var value = _buffer.AsSpan(low * RecordSize, RecordSize);
            if (BinaryPrimitives.ReadUInt64LittleEndian(value) != address || BinaryPrimitives.ReadInt32LittleEndian(value[8..]) != (int)kind)
                throw Missing(address, kind);
            if (BinaryPrimitives.ReadInt32LittleEndian(value[12..]) != width) throw new InvalidDataException("Invalid reference scan record width.");
            return value.Slice(24, width);
        }

        private ReadOnlySpan<byte> ReadRaw(ulong address, MemoryValueKind kind, int width)
        {
            int kindIndex = Array.IndexOf(_owner._kinds, kind);
            if (kindIndex < 0 || !_owner._typeFilters[kindIndex].Matches(address)) throw Missing(address, kind);
            int low = 0, high = _owner._blocks.Count;
            while (low < high)
            {
                int mid = low + (high - low) / 2;
                if (_owner._blocks[mid].Address <= address) low = mid + 1; else high = mid;
            }
            int index = low - 1;
            if (index < 0) throw Missing(address, kind);
            var block = _owner._blocks[index];
            ulong offset = address - block.Address;
            if (offset >= (ulong)Math.Min(block.Primary, Math.Max(0, block.Bytes - width + 1))) throw Missing(address, kind);
            if (index != _cachedBlock)
            {
                if (_buffer.Length < block.Bytes) _buffer = new byte[block.Bytes];
                _owner.ReadExactly(_buffer.AsSpan(0, block.Bytes), block.Position); _cachedBlock = index;
            }
            return _buffer.AsSpan((int)offset, width);
        }

        private ReadOnlySpan<byte> ReadVariable(ulong address, CancellationToken token)
        {
            int block = Floor(_owner._variableAddresses, address);
            if (block < 0) throw Missing(address, _owner.Options.Kind);
            if (block != _cachedBlock || _hasVariableAddress && address <= _lastVariableAddress)
            {
                _variableReader ??= new(_owner, _owner._variableIndex[block]);
                _variableReader.Position = _owner._variableIndex[block];
                _variableNext = (long)block * SparseIndexStride; _cachedBlock = block;
            }
            _hasVariableAddress = true; _lastVariableAddress = address;
            long end = Math.Min(_owner.Count, ((long)block + 1) * SparseIndexStride);
            while (_variableNext < end)
            {
                token.ThrowIfCancellationRequested();
                _variableReader!.Read(_variableHeader); _variableNext++;
                ulong found = BinaryPrimitives.ReadUInt64LittleEndian(_variableHeader);
                int previous = BinaryPrimitives.ReadInt32LittleEndian(_variableHeader.AsSpan(8));
                int current = BinaryPrimitives.ReadInt32LittleEndian(_variableHeader.AsSpan(12));
                int flags = BinaryPrimitives.ReadInt32LittleEndian(_variableHeader.AsSpan(16));
                if (previous < 1 || previous > _owner.MaximumValueBytes || current < 1 || current > _owner.MaximumValueBytes || flags is < 0 or > 1 || flags == 1 && previous != current ||
                    BinaryPrimitives.ReadInt32LittleEndian(_variableHeader.AsSpan(20)) != 0)
                    throw new InvalidDataException("Invalid variable-width reference scan record.");
                long payload = previous + (flags == 1 ? 0L : current);
                if (payload > _owner.StorageBytes - _variableReader.Position) throw new EndOfStreamException("Incomplete reference scan payload.");
                if (found > address) throw Missing(address, _owner.Options.Kind);
                if (found < address) { _variableReader.Position += payload; continue; }
                if (flags == 0) _variableReader.Position += previous;
                if (_buffer.Length < current) _buffer = new byte[current];
                _variableReader.Read(_buffer.AsSpan(0, current));
                _owner.CustomFormat?.ValidatePayload(_buffer.AsSpan(0, current));
                return _buffer.AsSpan(0, current);
            }
            throw Missing(address, _owner.Options.Kind);
        }

        private static int Floor<T>(List<T> index, T key) where T : IComparable<T>
        {
            int low = 0, high = index.Count;
            while (low < high) { int mid = low + (high - low) / 2; if (index[mid].CompareTo(key) <= 0) low = mid + 1; else high = mid; }
            return low - 1;
        }
        private static InvalidOperationException Missing(ulong address, MemoryValueKind kind)
            => new($"所选比较基线不包含地址 {address:X} 的 {kind} 值；此次扫描未提交，请选择覆盖当前候选的基线。");
        public void Dispose() { if (_disposed) return; _disposed = true; _lease.Dispose(); }
    }
}
