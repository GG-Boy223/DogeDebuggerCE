using System.Collections.Immutable;
using System.IO;

namespace DogeDebugger.Core.Search;

/// <summary>A stable address/type key space. It contains metadata only, never a Lua callback.</summary>
public sealed class MemoryAllScanFormat
{
    public sealed record Entry(MemoryValueKind Kind, MemoryCustomScanFormat? Custom, MemoryScanAddressFilter AddressFilter)
    {
        public int Width => Custom?.Type.ByteSize ?? MemoryValueSample.SizeOf(Kind);
        internal int PayloadSize => Custom is null ? Width : Width + 5;
        internal MemoryValueMatch Match(ulong address, ReadOnlySpan<byte> previous, ReadOnlySpan<byte> current, bool raw)
        {
            if (Custom is not null) return Custom.Match(address, previous, raw, current, raw);
            MemoryValueSample.TryCreate(Kind, current.ToArray(), false, out var now);
            MemoryValueSample.TryCreate(Kind, previous.ToArray(), false, out var before);
            return new() { Address = address, Kind = Kind, PreviousBytes = previous.ToArray(), CurrentBytes = current.ToArray(),
                DisplayValue = now!.ToDisplayString(), PreviousValueText = before!.ToDisplayString() };
        }
        internal void Validate(ReadOnlySpan<byte> payload)
        {
            if (Custom is not null) Custom.ValidatePayload(payload);
            else if (payload.Length != Width) throw new InvalidDataException("Invalid AllTypes numeric payload width.");
        }
    }
    public ImmutableArray<Entry> Entries { get; }
    internal MemoryAllScanFormat(MemoryValueScanOptions options)
    {
        var bindings = !options.IncludeCustomTypes ? [] : options.AllCustomTypeBindings
            ?? throw new InvalidOperationException("AllTypes custom scans must run through their owning address table.");
        var entries = ImmutableArray.CreateBuilder<Entry>();
        foreach (var kind in MemoryScanNumericTypeSelection.GetKinds(options))
            entries.Add(new(kind, null, MemoryScanNumericTypeSelection.FilterFor(options, kind)));
        // CE allCustom does not apply preferredAlignment or the built-in natural
        // type alignment to converters. Only the common address filter applies.
        foreach (var type in bindings)
        {
            if (type.Info.Kind == MemoryCustomValueKind.String) continue;
            entries.Add(new(MemoryValueKind.Custom, new(type.OwnerId, type.Info), MemoryScanAddressFilter.FromOptions(options)));
        }
        Entries = entries.ToImmutable();
    }
    internal bool HasSameTypes(MemoryAllScanFormat? other) => other is not null && Entries.SequenceEqual(other.Entries);
    internal Entry At(int index) => (uint)index < (uint)Entries.Length ? Entries[index] : throw new InvalidDataException("Invalid AllTypes type key.");
}
