namespace DogeDebugger.Core.Search;

internal readonly record struct StoredAllValue(ulong Address, int TypeIndex, ReadOnlyMemory<byte> Previous, ReadOnlyMemory<byte> Current, bool Raw);

public sealed partial class MemoryScanGeneration
{
    private readonly record struct AllKey(ulong Address, int TypeIndex) : IComparable<AllKey>
    {
        public int CompareTo(AllKey other)
        { int order = Address.CompareTo(other.Address); return order != 0 ? order : TypeIndex.CompareTo(other.TypeIndex); }
    }
    private readonly List<AllKey> _allKeys = [];
    internal IEnumerable<StoredAllValue> EnumerateAll(long start, long maximum, CancellationToken token)
    {
        if (AllFormat is null) throw new InvalidOperationException("Not a mixed AllTypes generation.");
        if (!IsRawSnapshot)
        {
            foreach (var value in EnumerateVariable(start, maximum, token))
                yield return new(value.Address, value.TypeIndex, value.Previous, value.Current, false);
            yield break;
        }
        using var lease = Lease(); VerifyHeader();
        if (start < 0 || maximum < 0) throw new ArgumentOutOfRangeException(nameof(start));
        if (start >= Count || maximum == 0) yield break;
        long remaining = Math.Min(maximum, Count - start);
        int low = 0, high = _blocks.Count;
        while (low < high) { int mid = low + (high - low) / 2; if (_blocks[mid].First + _blocks[mid].Count <= start) low = mid + 1; else high = mid; }
        byte[] buffer = new byte[1024 * 1024 + AllFormat.Entries.Max(entry => entry.Width)];
        long skip = start - _blocks[low].First;
        for (int index = low; index < _blocks.Count && remaining > 0; index++)
        {
            token.ThrowIfCancellationRequested(); var block = _blocks[index];
            if (buffer.Length < block.Bytes) buffer = new byte[block.Bytes];
            ReadExactly(buffer.AsSpan(0, block.Bytes), block.Position);
            int candidates = Math.Min(block.Primary, block.Bytes - _smallestWidth + 1);
            int first = FindRawCandidateOffset(block, candidates, skip);
            skip -= CountRawCandidatesBefore(block.Address, block.Bytes, first);
            for (int offset = _filter.FirstOffset(block.Address, candidates, first); offset < candidates; offset = _filter.NextOffset(offset, candidates))
            {
                token.ThrowIfCancellationRequested();
                for (int type = 0; type < AllFormat.Entries.Length; type++)
                {
                    var entry = AllFormat.Entries[type];
                    if (entry.Width > block.Bytes - offset || !entry.AddressFilter.Matches(block.Address + (uint)offset)) continue;
                    if (skip > 0) { skip--; continue; }
                    var bytes = buffer.AsMemory(offset, entry.Width);
                    yield return new(block.Address + (uint)offset, type, bytes, bytes, true);
                    if (--remaining == 0) yield break;
                }
            }
        }
    }
    private IReadOnlyList<MemoryValueMatch> ReadAllPage(long start, int count, CancellationToken token)
    {
        List<MemoryValueMatch> page = []; long used = 0;
        foreach (var value in EnumerateAll(start, count, token))
        {
            long size = 2L * (value.Previous.Length + value.Current.Length);
            if (page.Count > 0 && used + size > MaximumPagePayloadBytes) break;
            page.Add(AllFormat!.At(value.TypeIndex).Match(value.Address, value.Previous.Span, value.Current.Span, value.Raw)); used += size;
        }
        return page;
    }

    internal AllReferenceReader OpenAllReference() => new(this);
    internal sealed class AllReferenceReader : IDisposable
    {
        private readonly MemoryScanGeneration _owner;
        private readonly IDisposable _lease;
        private IEnumerator<StoredAllValue>? _values;
        private bool _hasCurrent, _disposed;
        private AllKey? _lastRequest;
        private int _materializedBlock = -1;
        private int _rawIndex = -1;
        private byte[] _buffer = [];
        internal AllReferenceReader(MemoryScanGeneration owner)
        {
            if (owner.AllFormat is null) throw new InvalidOperationException("AllTypes reference requires captured type identities.");
            _owner = owner; _lease = owner.Lease();
            try { owner.VerifyHeader(); } catch { _lease.Dispose(); throw; }
        }
        internal StoredAllValue Read(ulong address, int type, CancellationToken token)
        {
            ObjectDisposedException.ThrowIf(_disposed, this); token.ThrowIfCancellationRequested();
            var entry = _owner.AllFormat!.At(type); var key = new AllKey(address, type);
            if (_owner.IsRawSnapshot)
            {
                int low = 0, high = _owner._blocks.Count;
                while (low < high) { int mid = low + (high - low) / 2; if (_owner._blocks[mid].Address <= address) low = mid + 1; else high = mid; }
                int index = low - 1;
                if (index < 0 || !entry.AddressFilter.Matches(address)) throw Missing(key);
                var block = _owner._blocks[index]; ulong offset = address - block.Address;
                if (offset >= (ulong)Math.Min(block.Primary, Math.Max(0, block.Bytes - entry.Width + 1))) throw Missing(key);
                if (_rawIndex != index)
                {
                    if (_buffer.Length < block.Bytes) _buffer = new byte[block.Bytes];
                    _owner.ReadExactly(_buffer.AsSpan(0, block.Bytes), block.Position); _rawIndex = index;
                }
                var bytes = _buffer.AsMemory((int)offset, entry.Width);
                return new(address, type, bytes, bytes, true);
            }
            int lower = 0, upper = _owner._allKeys.Count;
            while (lower < upper) { int mid = lower + (upper - lower) / 2; if (_owner._allKeys[mid].CompareTo(key) <= 0) lower = mid + 1; else upper = mid; }
            int targetBlock = lower - 1;
            if (targetBlock < 0) throw Missing(key);
            if (_values is null || targetBlock != _materializedBlock || _lastRequest is { } last && key.CompareTo(last) <= 0)
            {
                _values?.Dispose();
                _values = _owner.EnumerateAll((long)targetBlock * SparseIndexStride, SparseIndexStride, token).GetEnumerator();
                _materializedBlock = targetBlock;
                _hasCurrent = _values.MoveNext();
            }
            _lastRequest = key;
            while (_hasCurrent)
            {
                token.ThrowIfCancellationRequested(); var current = _values!.Current;
                int order = new AllKey(current.Address, current.TypeIndex).CompareTo(key);
                if (order == 0) return current;
                if (order > 0) throw Missing(key);
                _hasCurrent = _values.MoveNext();
            }
            throw Missing(key);
        }
        private static InvalidOperationException Missing(AllKey key)
            => new($"比较基线不包含地址 {key.Address:X} 的类型项 {key.TypeIndex}；此次扫描未提交。");
        public void Dispose() { if (_disposed) return; _disposed = true; _values?.Dispose(); _lease.Dispose(); }
    }
}
