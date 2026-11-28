namespace DogeDebugger.Core.Search;

public sealed partial class MemoryScanGeneration
{
    internal IEnumerable<StoredByteValue> EnumerateCustom(long start, long maximum, CancellationToken token)
    {
        if (CustomFormat is null) throw new InvalidOperationException("Not a custom scan generation.");
        if (!IsRawSnapshot)
        {
            foreach (var value in EnumerateVariable(start, maximum, token)) yield return value;
            yield break;
        }
        using var lease = Lease(); VerifyHeader();
        if (start < 0 || maximum < 0) throw new ArgumentOutOfRangeException(nameof(start));
        if (start >= Count || maximum == 0) yield break;
        long remaining = Math.Min(maximum, Count - start);
        int low = 0, high = _blocks.Count, width = CustomFormat.Type.ByteSize;
        while (low < high) { int mid = low + (high - low) / 2; if (_blocks[mid].First + _blocks[mid].Count <= start) low = mid + 1; else high = mid; }
        byte[] buffer = new byte[1024 * 1024 + width];
        long skip = start - _blocks[low].First;
        for (int index = low; index < _blocks.Count && remaining > 0; index++)
        {
            token.ThrowIfCancellationRequested(); var block = _blocks[index];
            ReadExactly(buffer.AsSpan(0, block.Bytes), block.Position);
            int candidates = Math.Min(block.Primary, block.Bytes - width + 1);
            int lower = 0, upper = candidates;
            while (lower < upper)
            { int mid = lower + (upper - lower) / 2; if (_filter.CountCandidates(block.Address, mid + 1) <= skip) lower = mid + 1; else upper = mid; }
            for (int offset = _filter.FirstOffset(block.Address, candidates, lower); offset < candidates; offset = _filter.NextOffset(offset, candidates))
            {
                token.ThrowIfCancellationRequested(); var bytes = buffer.AsMemory(offset, width);
                yield return new(block.Address + (uint)offset, bytes, bytes);
                if (--remaining == 0) yield break;
            }
            skip = 0;
        }
    }
    private IReadOnlyList<MemoryValueMatch> ReadCustomPage(long start, int count, CancellationToken token)
    {
        List<MemoryValueMatch> page = []; long used = 0;
        foreach (var value in EnumerateCustom(start, count, token))
        {
            long size = 3L * (value.Previous.Length + value.Current.Length);
            if (page.Count > 0 && used + size > MaximumPagePayloadBytes) break;
            page.Add(CustomFormat!.Match(value.Address, value.Previous.Span, IsRawSnapshot, value.Current.Span, IsRawSnapshot)); used += size;
        }
        return page;
    }
}
