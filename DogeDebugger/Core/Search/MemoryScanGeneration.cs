using System.Buffers.Binary;
using System.Globalization;
using System.IO;

namespace DogeDebugger.Core.Search;

public sealed record MemoryScanProgress(string Phase, ulong Completed, ulong Total, long Matches);
public sealed record DiskScanSettings(string? Directory = null, long MaximumBytes = 64L * 1024 * 1024 * 1024);
internal readonly record struct StoredNumericValue(ulong Address, MemoryValueKind Kind, ulong Previous, ulong Current);

/// <summary>Immutable, process-bound scan generation. Readers lease the backing file across reset/disposal.</summary>
public sealed partial class MemoryScanGeneration : IDisposable
{
    private sealed record RawBlock(ulong Address, long Position, int Bytes, int Primary, long First, long Count);
    private readonly object _sync = new();
    private readonly FileStream _file;
    private readonly SharedScanStorage _storage;
    private readonly List<RawBlock> _blocks = [];
    private readonly MemoryValueKind[] _kinds;
    private readonly MemoryScanAddressFilter _filter;
    private readonly MemoryScanAddressFilter[] _typeFilters;
    private readonly long _maximumBytes;
    private readonly int _smallestWidth;
    private bool _sealed, _disposed;
    private int _readers;
    internal MemoryValueScanOptions Options { get; }
    public Guid TargetIdentity { get; }
    public int ProcessId { get; }
    public bool IsRawSnapshot { get; }
    public bool HasVariableValues { get; }
    public MemoryStringFormat? StringFormat { get; }
    public GroupScanPattern? GroupPattern { get; }
    internal GroupScanPattern? PreviousGroupPattern { get; }
    public MemoryBitScanFormat? BitFormat { get; }
    internal MemoryBitScanFormat? PreviousBitFormat { get; }
    public MemoryCustomScanFormat? CustomFormat { get; }
    public MemoryAllScanFormat? AllFormat { get; }
    private int MaximumValueBytes => AllFormat is not null ? AllFormat.Entries.Select(entry => entry.PayloadSize).DefaultIfEmpty(8).Max()
        : CustomFormat is not null ? CustomFormat.Type.ByteSize + 1 + MemoryCustomScanFormat.MaximumTextBytes
        : GroupPattern is null ? 1024 * 1024 : GroupScanPattern.MaximumPayloadSize;
    private int StorageKind => AllFormat is not null ? IsRawSnapshot ? 5 : 6 : CustomFormat is not null ? IsRawSnapshot ? 3 : 4 : HasVariableValues ? 2 : IsRawSnapshot ? 1 : 0;
    public long Count { get; private set; }
    public ulong ScannedBytes { get; internal set; }
    public long StorageBytes { get; private set; }
    public string StoragePath { get; }
    private const int HeaderSize = 32, RecordSize = 32;
    internal MemoryScanGeneration(MemoryValueScanOptions options, Guid targetIdentity, int processId, bool raw, DiskScanSettings settings,
        GroupScanPattern? groupPattern = null, GroupScanPattern? previousGroupPattern = null,
        MemoryBitScanFormat? bitFormat = null, MemoryBitScanFormat? previousBitFormat = null)
    {
        if (settings.MaximumBytes < HeaderSize) throw new ArgumentOutOfRangeException(nameof(settings), "Scan storage budget is smaller than its header.");
        Options = options.Snapshot(); TargetIdentity = targetIdentity; ProcessId = processId; IsRawSnapshot = raw;
        if (options.Kind == MemoryValueKind.Custom)
        {
            var type = options.CustomTypeBinding ?? throw new ArgumentException("A custom generation requires its type binding.");
            CustomFormat = new(type.OwnerId, type.Info);
        }
        Options.CustomTypeBinding = null; // Storage must not root a closed table's Lua VM.
        if (options.Kind == MemoryValueKind.AllTypes && options.IncludeCustomTypes) AllFormat = new(options);
        Options.AllCustomTypeBindings = null;
        if ((options.Kind == MemoryValueKind.Grouped) != (groupPattern is not null)) throw new ArgumentException("A grouped generation requires its compiled expression.");
        GroupPattern = groupPattern; PreviousGroupPattern = previousGroupPattern ?? groupPattern;
        if ((options.Kind == MemoryValueKind.Binary) != (bitFormat is not null)) throw new ArgumentException("A binary generation requires its captured field format.");
        BitFormat = bitFormat; PreviousBitFormat = previousBitFormat ?? bitFormat;
        HasVariableValues = AllFormat is not null || options.Kind is MemoryValueKind.ByteArray or MemoryValueKind.Grouped or MemoryValueKind.Binary or MemoryValueKind.Custom || MemoryValueSample.IsString(options.Kind);
        if (HasVariableValues && raw && CustomFormat is null && AllFormat is null) throw new ArgumentException("Variable-width scans require a defined initial pattern.");
        StringFormat = MemoryValueSample.IsString(options.Kind) ? MemoryStringFormat.FromOptions(options) : null;
        _kinds = MemoryScanNumericTypeSelection.GetKinds(options);
        _typeFilters = _kinds.Select(kind => MemoryScanNumericTypeSelection.FilterFor(options, kind)).ToArray();
        _filter = MemoryScanAddressFilter.FromOptions(options); _maximumBytes = settings.MaximumBytes;
        _smallestWidth = AllFormat?.Entries.Select(entry => entry.Width).DefaultIfEmpty(1).Min() ?? CustomFormat?.Type.ByteSize ?? _kinds.Select(MemoryValueSample.SizeOf).DefaultIfEmpty(1).Min();
        string folder = settings.Directory ?? Path.Combine(Path.GetTempPath(), "DogeDebuggerCE", "scans");
        System.IO.Directory.CreateDirectory(folder);
        StoragePath = Path.Combine(folder, Guid.NewGuid().ToString("N") + ".scan");
        _file = new(StoragePath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read | FileShare.Delete, 65536,
            FileOptions.DeleteOnClose | FileOptions.RandomAccess);
        _storage = new(_file);
        try { _file.Write(new byte[HeaderSize]); }
        catch { _storage.Release(); throw; }
    }
    private void Reserve(int bytes)
    {
        if (_sealed || _disposed) throw new InvalidOperationException("The scan generation is no longer writable.");
        if (bytes > _maximumBytes - _file.Position) throw new IOException("扫描缓存达到磁盘预算；此次扫描未提交，上一代结果保持可用。");
    }
    internal void AppendRaw(ulong address, ReadOnlySpan<byte> bytes, int primary)
    {
        long count = CustomFormat is not null ? _filter.CountCandidates(address, Math.Min(primary, Math.Max(0, bytes.Length - CustomFormat.Type.ByteSize + 1)))
            : CountRawCandidatesBefore(address, bytes.Length, primary);
        if (count == 0 && Options.Kind != MemoryValueKind.AllTypes || bytes.IsEmpty) return;
        Reserve(bytes.Length);
        _blocks.Add(new(address, _file.Position, bytes.Length, primary, Count, count));
        _file.Write(bytes); Count = checked(Count + count);
    }
    internal void Append(ulong address, MemoryValueKind kind, ReadOnlySpan<byte> previous, ReadOnlySpan<byte> current)
    {
        Reserve(RecordSize);
        if (Count % SparseIndexStride == 0) _numericIndex.Add(new(address, kind));
        Span<byte> record = stackalloc byte[RecordSize]; record.Clear();
        BinaryPrimitives.WriteUInt64LittleEndian(record, address);
        BinaryPrimitives.WriteInt32LittleEndian(record[8..], (int)kind);
        BinaryPrimitives.WriteInt32LittleEndian(record[12..], current.Length);
        previous.CopyTo(record[16..24]); current.CopyTo(record[24..32]);
        _file.Write(record); Count = checked(Count + 1);
    }
    internal void Seal()
    {
        StorageBytes = _file.Length;
        Span<byte> header = stackalloc byte[HeaderSize]; header.Clear();
        "DOGESCN1"u8.CopyTo(header); BinaryPrimitives.WriteInt64LittleEndian(header[8..], Count);
        BinaryPrimitives.WriteInt64LittleEndian(header[16..], StorageBytes);
        BinaryPrimitives.WriteInt32LittleEndian(header[24..], StorageKind);
        _file.Position = 0; _file.Write(header); _file.Flush(); _sealed = true;
    }
    private IDisposable Lease()
    {
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_sealed) throw new InvalidOperationException("Uncommitted scan generation.");
            _readers++; return new ReadLease(this);
        }
    }
    private sealed class ReadLease(MemoryScanGeneration owner) : IDisposable
    {
        private bool _released;
        public void Dispose()
        {
            lock (owner._sync)
            {
                if (_released) return; _released = true;
                owner._readers--; if (owner._disposed && owner._readers == 0) owner._storage.Release();
            }
        }
    }
    private void ReadExactly(Span<byte> bytes, long offset)
    {
        while (!bytes.IsEmpty)
        {
            int read = RandomAccess.Read(_file.SafeFileHandle, bytes, offset);
            if (read == 0) throw new EndOfStreamException("扫描缓存被截断，不能继续使用此基线。");
            offset += read; bytes = bytes[read..];
        }
    }
    internal IEnumerable<StoredNumericValue> Enumerate(long start, long maximum, CancellationToken token)
    {
        if (HasVariableValues) throw new InvalidOperationException("Variable-width records require their byte-stream reader.");
        using var lease = Lease();
        VerifyHeader();
        if (start < 0 || maximum < 0) throw new ArgumentOutOfRangeException(nameof(start));
        if (start >= Count || maximum == 0) yield break;
        long remaining = Math.Min(maximum, Count - start);
        if (!IsRawSnapshot)
        {
            byte[] buffer = new byte[RecordSize * 4096];
            long index = start;
            while (remaining > 0)
            {
                token.ThrowIfCancellationRequested();
                int batch = (int)Math.Min(remaining, 4096);
                ReadExactly(buffer.AsSpan(0, batch * RecordSize), checked(HeaderSize + index * RecordSize));
                for (int i = 0; i < batch; i++)
                {
                    int offset = i * RecordSize;
                    var kind = (MemoryValueKind)BinaryPrimitives.ReadInt32LittleEndian(buffer.AsSpan(offset + 8));
                    if (MemoryValueSample.SizeOf(kind) != BinaryPrimitives.ReadInt32LittleEndian(buffer.AsSpan(offset + 12)) || MemoryValueSample.SizeOf(kind) == 0)
                        throw new InvalidDataException("Invalid numeric record in scan cache.");
                    yield return new(BinaryPrimitives.ReadUInt64LittleEndian(buffer.AsSpan(offset)), kind,
                        BinaryPrimitives.ReadUInt64LittleEndian(buffer.AsSpan(offset + 16)), BinaryPrimitives.ReadUInt64LittleEndian(buffer.AsSpan(offset + 24)));
                }
                index += batch; remaining -= batch;
            }
            yield break;
        }
        int low = 0, high = _blocks.Count;
        while (low < high) { int mid = low + (high - low) / 2; if (_blocks[mid].First + _blocks[mid].Count <= start) low = mid + 1; else high = mid; }
        byte[] raw = new byte[1024 * 1024 + 8];
        long skip = start - _blocks[low].First;
        for (int blockIndex = low; blockIndex < _blocks.Count && remaining > 0; blockIndex++)
        {
            token.ThrowIfCancellationRequested();
            var block = _blocks[blockIndex];
            if (raw.Length < block.Bytes) raw = new byte[block.Bytes];
            ReadExactly(raw.AsSpan(0, block.Bytes), block.Position);
            int candidates = Math.Min(block.Primary, block.Bytes - _smallestWidth + 1), iterations = 0;
            int firstOffset = FindRawCandidateOffset(block, candidates, skip);
            skip -= CountRawCandidatesBefore(block.Address, block.Bytes, firstOffset);
            for (int offset = _filter.FirstOffset(block.Address, candidates, firstOffset); offset < candidates; offset = _filter.NextOffset(offset, candidates))
            {
                if ((iterations++ & 1023) == 0) token.ThrowIfCancellationRequested();
                for (int kindIndex = 0; kindIndex < _kinds.Length; kindIndex++)
                {
                    var kind = _kinds[kindIndex];
                    int width = MemoryValueSample.SizeOf(kind);
                    if (width > block.Bytes - offset || !_typeFilters[kindIndex].Matches(block.Address + (uint)offset)) continue;
                    if (skip > 0) { skip--; continue; }
                    ulong bits = width switch { 1 => raw[offset], 2 => BinaryPrimitives.ReadUInt16LittleEndian(raw.AsSpan(offset)),
                        4 => BinaryPrimitives.ReadUInt32LittleEndian(raw.AsSpan(offset)), _ => BinaryPrimitives.ReadUInt64LittleEndian(raw.AsSpan(offset)) };
                    yield return new(block.Address + (uint)offset, kind, bits, bits);
                    if (--remaining == 0) yield break;
                }
            }
        }
    }
    private long CountRawCandidatesBefore(ulong address, int bytes, int exclusiveOffset)
    {
        long count = 0;
        if (AllFormat is not null)
        {
            foreach (var entry in AllFormat.Entries)
                count = checked(count + entry.AddressFilter.CountCandidates(address, Math.Min(exclusiveOffset, Math.Max(0, bytes - entry.Width + 1))));
            return count;
        }
        for (int index = 0; index < _kinds.Length; index++)
            count = checked(count + _typeFilters[index].CountCandidates(address,
                Math.Min(exclusiveOffset, Math.Max(0, bytes - MemoryValueSample.SizeOf(_kinds[index]) + 1))));
        return count;
    }
    private int FindRawCandidateOffset(RawBlock block, int candidates, long rank)
    {
        // Prefix counts are arithmetic progressions, so a deep page can seek
        // in O(types * log(block bytes)) without walking earlier candidates.
        int low = 0, high = candidates;
        while (low < high)
        {
            int mid = low + (high - low) / 2;
            if (CountRawCandidatesBefore(block.Address, block.Bytes, mid + 1) <= rank) low = mid + 1;
            else high = mid;
        }
        return low;
    }
    public IReadOnlyList<MemoryValueMatch> ReadPage(long start, int count, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (count is < 1 or > 10000) throw new ArgumentOutOfRangeException(nameof(count), "Page size must be 1–10000.");
        IReadOnlyList<MemoryValueMatch> AttachContext(IReadOnlyList<MemoryValueMatch> rows)
        {
            int allWidth = Options.ResultDisplayByteSize ?? AllFormat?.Entries.Select(entry => entry.Width).DefaultIfEmpty(8).Max() ?? 8;
            foreach (var row in rows) row.SetDisplayContext(Options.Kind, MemoryScanDisplayContext.Width(Options, row, allWidth));
            return rows;
        }
        if (AllFormat is not null) return AttachContext(ReadAllPage(start, count, token));
        if (CustomFormat is not null) return AttachContext(ReadCustomPage(start, count, token));
        if (HasVariableValues) return AttachContext(ReadVariablePage(start, count, token));
        List<MemoryValueMatch> matches = [];
        foreach (var value in Enumerate(start, count, token))
        {
            int size = MemoryValueSample.SizeOf(value.Kind);
            byte[] current = BitConverter.GetBytes(value.Current)[..size], previous = BitConverter.GetBytes(value.Previous)[..size];
            MemoryValueSample.TryCreate(value.Kind, current, false, out var now);
            MemoryValueSample.TryCreate(value.Kind, previous, false, out var old);
            matches.Add(new() { Address = value.Address, Kind = value.Kind, CurrentBytes = current, PreviousBytes = previous,
                DisplayValue = now!.ToDisplayString(), PreviousValueText = old!.ToDisplayString() });
        }
        return AttachContext(matches);
    }
    private void VerifyHeader()
    {
        if (_file.Length != StorageBytes) throw new InvalidDataException("Scan cache length no longer matches its committed generation.");
        Span<byte> header = stackalloc byte[HeaderSize]; ReadExactly(header, 0);
        if (!header[..8].SequenceEqual("DOGESCN1"u8) || BinaryPrimitives.ReadInt64LittleEndian(header[8..]) != Count ||
            BinaryPrimitives.ReadInt64LittleEndian(header[16..]) != StorageBytes || BinaryPrimitives.ReadInt32LittleEndian(header[24..]) != StorageKind)
            throw new InvalidDataException("Scan cache header is invalid.");
    }
    public void Dispose()
    {
        lock (_sync) { if (_disposed) return; _disposed = true; if (_readers == 0) _storage.Release(); }
    }
}
