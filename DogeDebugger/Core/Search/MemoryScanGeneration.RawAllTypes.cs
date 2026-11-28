using System.Buffers.Binary;

namespace DogeDebugger.Core.Search;

public sealed partial class MemoryScanGeneration
{
    internal void ValidateRawAllTypes(MemoryAllScanFormat requested)
    {
        if (!IsRawSnapshot || Options.Kind != MemoryValueKind.AllTypes) throw new InvalidOperationException("An AllTypes raw snapshot is required.");
        // Raw memory can acquire a new interpretation, but an existing captured
        // custom definition must never silently change owner or revision.
        if (AllFormat is null) return;
        foreach (var entry in requested.Entries)
        {
            if (entry.Custom is null) continue;
            var original = AllFormat.Entries.FirstOrDefault(item => item.Custom?.Type.Name.Equals(entry.Custom.Type.Name, StringComparison.OrdinalIgnoreCase) == true);
            if (original is not null && original.Custom != entry.Custom)
                throw new InvalidOperationException("全部类型的自定义类型所属表或定义版本已改变，请开始新的搜索。");
        }
    }

    // A new interpretation can be wider than the original search. Stitch only
    // contiguous captured ranges, discarding overlapping window tails. Never
    // reread the target to invent missing historical bytes.
    private int RawCoverage(int index, int capacity)
    {
        var block = _blocks[index]; int covered = Math.Min(block.Bytes, capacity);
        for (int next = index + 1; covered < capacity && next < _blocks.Count; next++)
        {
            var following = _blocks[next]; ulong offset = following.Address - block.Address;
            if (offset > (uint)covered) break;
            covered = (int)Math.Min((ulong)capacity, Math.Max((ulong)covered, offset + (uint)following.Bytes));
        }
        return covered;
    }
    private int ReadRawWindow(int index, Span<byte> destination, CancellationToken token)
    {
        var block = _blocks[index]; int covered = Math.Min(block.Bytes, destination.Length);
        ReadExactly(destination[..covered], block.Position);
        for (int next = index + 1; covered < destination.Length && next < _blocks.Count; next++)
        {
            token.ThrowIfCancellationRequested();
            var following = _blocks[next]; ulong offset = following.Address - block.Address;
            if (offset > (uint)covered) break;
            int skip = covered - (int)offset;
            int take = Math.Min(following.Bytes - skip, destination.Length - covered);
            if (take <= 0) continue;
            ReadExactly(destination.Slice(covered, take), following.Position + skip); covered += take;
        }
        return covered;
    }
    internal long CountRawAll(MemoryAllScanFormat format, CancellationToken token)
    {
        using var lease = Lease(); VerifyHeader(); ValidateRawAllTypes(format);
        int largest = format.Entries.Select(entry => entry.Width).DefaultIfEmpty(1).Max(); long total = 0;
        for (int index = 0; index < _blocks.Count; index++)
        {
            token.ThrowIfCancellationRequested(); var block = _blocks[index];
            int bytes = RawCoverage(index, checked(block.Primary + largest - 1));
            foreach (var entry in format.Entries)
                total = checked(total + entry.AddressFilter.CountCandidates(block.Address, Math.Min(block.Primary, Math.Max(0, bytes - entry.Width + 1))));
        }
        return total;
    }
    internal IEnumerable<StoredAllValue> EnumerateRawAll(MemoryAllScanFormat format, CancellationToken token)
    {
        using var lease = Lease(); VerifyHeader(); ValidateRawAllTypes(format);
        if (format.Entries.IsEmpty) yield break;
        int largest = format.Entries.Max(entry => entry.Width), smallest = format.Entries.Min(entry => entry.Width);
        byte[] buffer = [];
        for (int index = 0; index < _blocks.Count; index++)
        {
            token.ThrowIfCancellationRequested(); var block = _blocks[index];
            int capacity = checked(block.Primary + largest - 1);
            if (buffer.Length < capacity) buffer = new byte[capacity];
            int bytes = ReadRawWindow(index, buffer.AsSpan(0, capacity), token);
            int candidates = Math.Min(block.Primary, Math.Max(0, bytes - smallest + 1));
            for (int offset = _filter.FirstOffset(block.Address, candidates); offset < candidates; offset = _filter.NextOffset(offset, candidates))
            {
                token.ThrowIfCancellationRequested();
                for (int type = 0; type < format.Entries.Length; type++)
                {
                    var entry = format.Entries[type];
                    if (entry.Width > bytes - offset || !entry.AddressFilter.Matches(block.Address + (uint)offset)) continue;
                    var value = buffer.AsMemory(offset, entry.Width);
                    yield return new(block.Address + (uint)offset, type, value, value, true);
                }
            }
        }
    }
    internal IEnumerable<StoredAllValue> EnumerateMaterializedAll(MemoryAllScanFormat format, CancellationToken token)
    {
        if (AllFormat is not null)
        {
            foreach (var value in EnumerateAll(0, long.MaxValue, token)) yield return value;
            yield break;
        }
        byte[] previous = new byte[8], current = new byte[8];
        var indices = format.Entries.Select((entry, index) => (entry.Kind, index)).ToDictionary(item => item.Kind, item => item.index);
        foreach (var value in Enumerate(0, long.MaxValue, token))
        {
            int type = indices[value.Kind], width = format.At(type).Width;
            BinaryPrimitives.WriteUInt64LittleEndian(previous, value.Previous); BinaryPrimitives.WriteUInt64LittleEndian(current, value.Current);
            yield return new(value.Address, type, previous.AsMemory(0, width), current.AsMemory(0, width), false);
        }
    }

    internal sealed class AllComparisonReader : IDisposable
    {
        private readonly MemoryScanGeneration _owner;
        private readonly MemoryAllScanFormat _format;
        private readonly IDisposable? _rawLease;
        private readonly AllReferenceReader? _mixed;
        private readonly ReferenceReader? _numeric;
        private readonly int[] _typeMap;
        private int _rawIndex = -1, _rawBytes;
        private byte[] _buffer = new byte[8];
        private bool _disposed;
        internal AllComparisonReader(MemoryScanGeneration owner, MemoryAllScanFormat format)
        {
            _owner = owner; _format = format;
            _typeMap = format.Entries.Select(entry => owner.AllFormat?.Entries.IndexOf(entry) ?? -1).ToArray();
            if (owner.IsRawSnapshot)
            {
                owner.ValidateRawAllTypes(format); _rawLease = owner.Lease();
                try { owner.VerifyHeader(); } catch { _rawLease.Dispose(); throw; }
            }
            else if (owner.AllFormat is not null) _mixed = owner.OpenAllReference();
            else _numeric = owner.OpenReference();
        }
        internal StoredAllValue Read(ulong address, int type, CancellationToken token)
        {
            ObjectDisposedException.ThrowIf(_disposed, this); token.ThrowIfCancellationRequested();
            var entry = _format.At(type);
            if (_rawLease is not null)
            {
                int low = 0, high = _owner._blocks.Count;
                while (low < high) { int mid = low + (high - low) / 2; if (_owner._blocks[mid].Address <= address) low = mid + 1; else high = mid; }
                int index = low - 1;
                if (index < 0 || !entry.AddressFilter.Matches(address)) throw Missing(address, entry);
                var block = _owner._blocks[index]; ulong offset = address - block.Address;
                if (offset >= (uint)block.Primary) throw Missing(address, entry);
                if (_rawIndex != index)
                {
                    int capacity = checked(block.Primary + _format.Entries.Max(item => item.Width) - 1);
                    if (_buffer.Length < capacity) _buffer = new byte[capacity];
                    _rawBytes = _owner.ReadRawWindow(index, _buffer.AsSpan(0, capacity), token); _rawIndex = index;
                }
                if (offset > (uint)_rawBytes || (uint)entry.Width > (uint)_rawBytes - offset) throw Missing(address, entry);
                var value = _buffer.AsMemory((int)offset, entry.Width);
                return new(address, type, value, value, true);
            }
            if (_mixed is not null)
            {
                if (_typeMap[type] < 0) throw Missing(address, entry);
                return _mixed.Read(address, _typeMap[type], token) with { TypeIndex = type };
            }
            if (entry.Custom is not null) throw Missing(address, entry);
            _numeric!.Read(address, entry.Kind, token).CopyTo(_buffer);
            return new(address, type, _buffer.AsMemory(0, entry.Width), _buffer.AsMemory(0, entry.Width), false);
        }
        private static InvalidOperationException Missing(ulong address, MemoryAllScanFormat.Entry entry)
            => new($"比较基线不包含地址 {address:X} 的 {entry.Custom?.Type.Name ?? entry.Kind.ToString()} 值；此次扫描未提交。");
        public void Dispose()
        { if (_disposed) return; _disposed = true; _mixed?.Dispose(); _numeric?.Dispose(); _rawLease?.Dispose(); }
    }
}
