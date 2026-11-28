using System.Buffers.Binary;
using System.Collections.Immutable;
using System.IO;
using System.Text;

namespace DogeDebugger.Core.Search;

/// <summary>Concrete offsets and captured values, independent of later expression or target edits.</summary>
public sealed class GroupScanSnapshot
{
    public GroupScanPattern Pattern { get; }
    public ImmutableArray<int> Offsets { get; }
    private readonly ImmutableArray<byte> _payload;
    internal GroupScanSnapshot(GroupScanPattern pattern, ReadOnlySpan<byte> payload)
    {
        if (payload.Length != pattern.PayloadSize) throw new InvalidDataException("分组缓存长度与表达式不一致。");
        Pattern = pattern;
        var offsets = ImmutableArray.CreateBuilder<int>(pattern.Elements.Length);
        for (int i = 0; i < pattern.Elements.Length; i++)
        {
            int offset = BinaryPrimitives.ReadInt32LittleEndian(payload[(i * 4)..]);
            if ((uint)offset > (uint)(pattern.BlockSize - pattern.Elements[i].Size) ||
                (!pattern.OutOfOrder && offset != pattern.Elements[i].OrderedOffset) || (pattern.OutOfOrder && offsets.Contains(offset)))
                throw new InvalidDataException("分组缓存包含无效或重复的元素偏移。");
            offsets.Add(offset);
        }
        if (pattern.OutOfOrder && !offsets.Contains(0)) throw new InvalidDataException("无序分组缓存缺少起点元素。");
        Offsets = offsets.MoveToImmutable(); _payload = ImmutableArray.Create(payload.ToArray());
    }
    internal static void Encode(GroupScanPattern pattern, ReadOnlySpan<int> offsets, ReadOnlySpan<byte> block, Span<byte> destination)
    {
        if (destination.Length != pattern.PayloadSize) throw new ArgumentException("Invalid group payload size.", nameof(destination));
        int position = pattern.Elements.Length * 4;
        for (int i = 0; i < pattern.Elements.Length; i++)
        {
            BinaryPrimitives.WriteInt32LittleEndian(destination[(i * 4)..], offsets[i]);
            int size = pattern.Elements[i].Size;
            block.Slice(offsets[i], size).CopyTo(destination[position..]); position += size;
        }
    }
    public IReadOnlyList<MemoryValueMatch> GetPickedValues(ulong groupAddress)
    {
        List<MemoryValueMatch> values = []; int position = Pattern.Elements.Length * 4;
        for (int i = 0; i < Pattern.Elements.Length; i++)
        {
            var element = Pattern.Elements[i];
            if (element.Picked)
            {
                byte[] bytes = _payload.AsSpan(position, element.Size).ToArray();
                MemoryStringFormat? format = MemoryValueSample.IsString(element.Kind) ? new(element.Kind == MemoryValueKind.Utf16String ? 1200 : 65001, false) : null;
                string text = FormatElement(element, bytes);
                values.Add(new() { Address = checked(groupAddress + (uint)Offsets[i]), Kind = element.Kind, StringFormat = format,
                    PreviousBytes = bytes, CurrentBytes = bytes, DisplayValue = text, PreviousValueText = text });
            }
            position += element.Size;
        }
        return values;
    }
    internal string DisplayValue()
    {
        StringBuilder text = new(); int position = Pattern.Elements.Length * 4;
        for (int i = 0; i < Pattern.Elements.Length; i++)
        {
            var element = Pattern.Elements[i];
            if (i != 0) text.Append(' ');
            string value = element.TypeCode == "W" ? $"<{element.Size} 字节>" : FormatElement(element, _payload.AsSpan(position, element.Size));
            text.Append(element.TypeCode).Append('[').Append(Offsets[i].ToString("X")).Append("]:");
            text.Append(value.AsSpan(0, Math.Min(value.Length, 80)));
            if (value.Length > 80) text.Append('…');
            if (text.Length > 2048) { text.Append(" …"); break; }
            position += element.Size;
        }
        return text.ToString();
    }
    internal static string FormatElement(GroupScanElement element, ReadOnlySpan<byte> bytes)
    {
        if (MemoryValueSample.IsString(element.Kind)) return (element.Kind == MemoryValueKind.Utf16String ? Encoding.Unicode : Encoding.UTF8).GetString(bytes);
        if (!MemoryValueSample.TryCreate(element.Kind, bytes.ToArray(), false, out var sample)) throw new InvalidDataException("Invalid group element value.");
        return sample!.ToDisplayString();
    }
    internal static MemoryValueMatch Match(ulong address, GroupScanPattern pattern, ReadOnlySpan<byte> current,
        GroupScanPattern previousPattern, ReadOnlySpan<byte> previous)
    {
        var snapshot = new GroupScanSnapshot(pattern, current);
        var before = new GroupScanSnapshot(previousPattern, previous);
        return new() { Address = address, Kind = MemoryValueKind.Grouped, Group = snapshot, PreviousGroup = before,
            CurrentBytes = current.ToArray(), PreviousBytes = previous.ToArray(), DisplayValue = snapshot.DisplayValue(), PreviousValueText = before.DisplayValue() };
    }
}
