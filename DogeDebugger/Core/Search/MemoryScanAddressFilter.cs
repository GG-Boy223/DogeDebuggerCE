using System.Globalization;

namespace DogeDebugger.Core.Search;

/// <summary>Immutable absolute-address predicate with overflow-safe candidate stepping.</summary>
public readonly struct MemoryScanAddressFilter
{
    private readonly ulong _stride, _residue;
    private readonly bool _empty;
    private MemoryScanAddressFilter(ulong stride, ulong residue, bool empty = false)
    { _stride = stride; _residue = residue; _empty = empty; }
    public static MemoryScanAddressFilter Aligned(ulong alignment)
    {
        if (alignment == 0) throw new ArgumentOutOfRangeException(nameof(alignment));
        return new(alignment, 0);
    }
    public static MemoryScanAddressFilter EndingWith(string digits)
    {
        ArgumentNullException.ThrowIfNull(digits);
        digits = digits.Trim();
        if (digits.Length is < 1 or > 16 || digits.Any(c => !char.IsAsciiHexDigit(c)))
            throw new FormatException("地址末位需填写 1–16 位十六进制数字；前导零参与匹配。");
        ulong residue = ulong.Parse(digits, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture);
        // Zero stride represents one exact 64-bit address; never shift by 64.
        return new(digits.Length == 16 ? 0 : 1UL << (digits.Length * 4), residue);
    }
    public bool Matches(ulong address) => !_empty && (_stride == 0 ? address == _residue : address % _stride == _residue);
    internal MemoryScanAddressFilter IntersectTypeAlignment(uint alignment)
    {
        if (alignment is not (1 or 2 or 4)) throw new ArgumentOutOfRangeException(nameof(alignment));
        if (_empty || alignment == 1) return this;
        if (_stride == 0) return _residue % alignment == 0 ? this : new(1, 0, true);
        ulong divisor = alignment;
        while (_stride % divisor != 0) divisor /= 2;
        if (_residue % divisor != 0) return new(1, 0, true);
        ulong period = alignment / divisor;
        for (ulong index = 0; index < period; index++)
        {
            // UInt128 keeps the intersection correct at the 64-bit boundary.
            UInt128 first = (UInt128)_residue + (UInt128)index * _stride;
            if (first % alignment != 0) continue;
            if (first > ulong.MaxValue) return new(1, 0, true);
            UInt128 stride = (UInt128)_stride * period;
            return new(stride > ulong.MaxValue ? 0 : (ulong)stride, (ulong)first);
        }
        throw new InvalidOperationException("An intersecting address progression must have a residue.");
    }
    public bool TryNext(ulong minimum, ulong exclusiveEnd, out ulong address)
    {
        address = 0;
        if (_empty || minimum >= exclusiveEnd) return false;
        if (_stride == 0)
        {
            if (_residue < minimum || _residue >= exclusiveEnd) return false;
            address = _residue; return true;
        }
        ulong remainder = minimum % _stride;
        ulong distance = remainder <= _residue ? _residue - remainder : _stride - remainder + _residue;
        if (distance > ulong.MaxValue - minimum) return false;
        address = minimum + distance;
        return address < exclusiveEnd;
    }
    internal int FirstOffset(ulong start, int count, int minimumOffset = 0)
    {
        if (minimumOffset >= count) return count;
        ulong minimum = start + (uint)minimumOffset;
        ulong exclusiveEnd = start > ulong.MaxValue - (uint)count ? ulong.MaxValue : start + (uint)count;
        return TryNext(minimum, exclusiveEnd, out ulong found) ? checked((int)(found - start)) : count;
    }
    internal int NextOffset(int offset, int count) => _stride == 0 || _stride >= (ulong)(count - offset) ? count : offset + (int)_stride;
    internal long CountCandidates(ulong start, int count)
    {
        int first = FirstOffset(start, count);
        return first >= count ? 0 : _stride == 0 ? 1 : checked((long)(1 + (ulong)(count - first - 1) / _stride));
    }
    internal static MemoryScanAddressFilter FromOptions(MemoryValueScanOptions options) => options.AddressSuffix is not null
        ? EndingWith(options.AddressSuffix) : Aligned(checked((ulong)options.Alignment));
}
