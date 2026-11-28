using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Runtime.InteropServices;
using DogeDebugger.Core.Memory;
using DogeDebugger.Core.Native;

namespace DogeDebugger.Core.Search;

/// <summary>Committed address classifications captured independently of the regions being searched.</summary>
public sealed class GroupPointerMap
{
    private readonly record struct Range(ulong Start, ulong Size, GroupPointerKind Kind);
    private readonly ImmutableArray<Range> _ranges;
    public GroupPointerMap(IEnumerable<MemoryRegionInfo> regions)
    {
        _ranges = regions.Where(region => region.State == NativeMethods.MemCommit).Select(region => new Range(region.BaseAddress, region.Size,
            (region.Type is NativeMethods.MemImage or NativeMethods.MemMapped ? GroupPointerKind.Static : GroupPointerKind.Dynamic) |
            (region.Protect is 0x10 or 0x20 or 0x40 or 0x80 ? GroupPointerKind.Executable : GroupPointerKind.None)))
            .OrderBy(range => range.Start).ToImmutableArray();
    }
    public bool Contains(ulong address, GroupPointerKind kind)
    {
        if (address == 0) return false;
        int low = 0, high = _ranges.Length;
        while (low < high) { int mid = low + (high - low) / 2; if (_ranges[mid].Start <= address) low = mid + 1; else high = mid; }
        return low != 0 && address - _ranges[low - 1].Start < _ranges[low - 1].Size && (_ranges[low - 1].Kind & kind) != 0;
    }
}

public sealed partial class GroupScanPattern
{
    public bool TryMatch(ReadOnlySpan<byte> block, Span<int> offsets, GroupPointerMap? pointers = null, CancellationToken token = default)
    {
        if (offsets.Length < Elements.Length) throw new ArgumentException("One output offset is required per group element.", nameof(offsets));
        if (RequiresPointerMap && pointers is null) throw new ArgumentNullException(nameof(pointers));
        token.ThrowIfCancellationRequested();
        if (block.Length < BlockSize) return false;
        bool anchored = false;
        for (int i = 0; i < Elements.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            var element = Elements[i];
            if (!OutOfOrder)
            {
                offsets[i] = element.OrderedOffset;
                if (!MatchesElement(element, block.Slice(offsets[i], element.Size), pointers)) return false;
                continue;
            }
            // CE chooses the first unused start for each element in command
            // order. Starts must differ; byte ranges are allowed to overlap.
            // This is greedy matching, not a permutation/backtracking search.
            int step = TypeAligned && element.TypeCode is not ("S" or "SU") ? Math.Min(element.Size, 4) : 1;
            bool found = false;
            for (int offset = 0; offset <= BlockSize - element.Size; offset += step)
            {
                if ((offset & 255) == 0) token.ThrowIfCancellationRequested();
                if (offsets[..i].Contains(offset)) continue;
                if (!MatchesElement(element, block.Slice(offset, element.Size), pointers)) continue;
                offsets[i] = offset; found = true; anchored |= offset == 0; break;
            }
            if (!found) return false;
        }
        return !OutOfOrder || anchored;
    }

    private bool MatchesElement(GroupScanElement element, ReadOnlySpan<byte> bytes, GroupPointerMap? pointers)
    {
        if (element.PointerKind != GroupPointerKind.None) return pointers!.Contains(ReadInteger(bytes), element.PointerKind);
        if (element.Wildcard) return true;
        if (element.TypeCode == "SU")
            return MemoryMarshal.Cast<byte, char>(bytes).Equals(element.Value.AsSpan(), StringComparison.OrdinalIgnoreCase);
        if (element.TypeCode == "S")
        {
            var expected = element.Text.AsSpan();
            for (int i = 0; i < expected.Length; i++)
            {
                static byte Upper(byte value) => value is >= (byte)'a' and <= (byte)'z' ? (byte)(value - 32) : value;
                if (Upper(bytes[i]) != Upper(expected[i])) return false;
            }
            return true;
        }
        if (element.Kind is MemoryValueKind.Single or MemoryValueKind.Double)
        {
            double value = element.Kind == MemoryValueKind.Single ? BinaryPrimitives.ReadSingleLittleEndian(bytes) : BinaryPrimitives.ReadDoubleLittleEndian(bytes);
            // The source uses inclusive float endpoints for ordered groups and
            // exclusive endpoints for out-of-order groups, including ranges.
            return OutOfOrder ? value > element.Minimum && value < element.Maximum : value >= element.Minimum && value <= element.Maximum;
        }
        ulong integer = ReadInteger(bytes);
        if (!element.IsRange) return integer == element.IntegerValue;
        if (!element.Signed) return integer >= element.IntegerValue && integer <= element.IntegerSecond;
        long signed = SignedInteger(integer, element.Size);
        return signed >= SignedInteger(element.IntegerValue, element.Size) && signed <= SignedInteger(element.IntegerSecond, element.Size);
    }
    private static ulong ReadInteger(ReadOnlySpan<byte> bytes) => bytes.Length switch
    { 1 => bytes[0], 2 => BinaryPrimitives.ReadUInt16LittleEndian(bytes), 4 => BinaryPrimitives.ReadUInt32LittleEndian(bytes),
        8 => BinaryPrimitives.ReadUInt64LittleEndian(bytes), _ => throw new InvalidOperationException("Invalid group integer width.") };
}
