namespace DogeDebugger.Core.Search;

/// <summary>
/// A window owns candidate starts in [0, PrimaryLength). Look-ahead bytes
/// complete values crossing a chunk boundary, but never create duplicate starts.
/// EndAddress is exclusive and every read remains inside it.
/// </summary>
internal readonly record struct MemoryScanWindow(int PrimaryLength, int ReadLength)
{
    internal static MemoryScanWindow Create(ulong remaining, int chunkSize, int valueSize)
    {
        int primary = (int)Math.Min((ulong)chunkSize, remaining);
        int read = (int)Math.Min((ulong)primary + (uint)(valueSize - 1), remaining);
        return new(primary, read);
    }

    internal int CandidateCount(int read, int valueSize) =>
        Math.Min(PrimaryLength, Math.Max(0, read - valueSize + 1));

    internal int Advance(int read, int valueSize)
    {
        int candidates = CandidateCount(read, valueSize);
        // A short read may end at an inaccessible page. Retry the tail once;
        // when even one complete value is unreadable, advance to the next page.
        return candidates > 0 ? candidates : Math.Min(PrimaryLength, Environment.SystemPageSize);
    }

    internal int Advance(int read, int valueSize, ulong address)
    {
        int candidates = CandidateCount(read, valueSize);
        int pageRemaining = Environment.SystemPageSize - (int)(address % (uint)Environment.SystemPageSize);
        return candidates > 0 ? candidates : Math.Min(PrimaryLength, pageRemaining);
    }

    internal static int AlignmentOffset(ulong address, int alignment) =>
        (int)(((ulong)alignment - address % (uint)alignment) % (uint)alignment);
}
