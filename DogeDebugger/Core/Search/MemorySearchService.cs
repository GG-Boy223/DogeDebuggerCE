using DogeDebugger.Core.Memory;
using DogeDebugger.Core.Native;
using DogeDebugger.Core.Process;

namespace DogeDebugger.Core.Search;

public sealed class MemorySearchService
{
    private const int ChunkSize = 1024 * 1024;

    private readonly MemoryRegionCatalog _regions;

    public MemorySearchService(MemoryRegionCatalog regions)
    {
        _regions = regions;
    }

    public SearchResult Search(
        ITargetProcess process,
        SearchRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(process);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(request.MaximumResults);

        if (!BytePattern.TryParse(request.Pattern, out BytePattern? pattern, out string error) ||
            pattern is null)
        {
            throw new FormatException(error);
        }

        List<SearchMatch> matches = [];
        ulong scanned = 0;
        bool truncated = false;
        int overlap = Math.Max(0, pattern.Length - 1);
        byte[] buffer = new byte[ChunkSize + overlap];

        foreach (MemoryRegionInfo region in _regions.Enumerate(process))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!ShouldSearch(region, request) || !region.IsReadable)
            {
                continue;
            }

            ulong regionStart = Math.Max(region.BaseAddress, request.StartAddress);
            ulong regionEnd = Math.Min(region.BaseAddress + region.Size, request.EndAddress);
            if (regionEnd <= regionStart)
            {
                continue;
            }

            ulong cursor = regionStart;
            while (cursor < regionEnd)
            {
                cancellationToken.ThrowIfCancellationRequested();
                MemoryScanWindow window = MemoryScanWindow.Create(regionEnd - cursor, ChunkSize, pattern.Length);
                Span<byte> readBuffer = buffer.AsSpan(0, window.ReadLength);
                int read = process.ReadBytesPartial(cursor, readBuffer);
                scanned += (ulong)read;
                int searchableLength = window.CandidateCount(read, pattern.Length);
                for (int index = 0; index < searchableLength; index++)
                {
                    int found = pattern.IndexOf(readBuffer.Slice(index, searchableLength - index + overlap));
                    if (found < 0) break;
                    index += found;

                    matches.Add(new SearchMatch
                    {
                        Address = cursor + (ulong)index,
                        Bytes = readBuffer.Slice(index, pattern.Length).ToArray()
                    });

                    if (matches.Count >= request.MaximumResults)
                    {
                        truncated = true;
                        return new SearchResult
                        {
                            Truncated = truncated,
                            ScannedBytes = scanned,
                            Matches = matches
                        };
                    }
                }

                cursor += (uint)window.Advance(read, pattern.Length);
            }
        }

        return new SearchResult
        {
            Truncated = truncated,
            ScannedBytes = scanned,
            Matches = matches
        };
    }

    private static bool ShouldSearch(MemoryRegionInfo region, SearchRequest request)
    {
        return region.State switch
        {
            NativeMethods.MemCommit when region.Type == NativeMethods.MemPrivate =>
                request.SearchPrivateMemory,
            NativeMethods.MemCommit when region.Type == NativeMethods.MemImage =>
                request.SearchImageMemory,
            NativeMethods.MemCommit when region.Type == NativeMethods.MemMapped =>
                request.SearchMappedMemory,
            _ => false
        };
    }
}
