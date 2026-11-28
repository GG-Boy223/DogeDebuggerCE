using System.Globalization;
using System.Xml.Linq;
using DogeDebugger.Core.Modules;

namespace DogeDebugger.Core.Search;

public static class SavedAddressTableCodec
{
    public static CheatTableEntry FromMatch(MemoryValueMatch match, bool hexadecimal = false)
    {
        if (match.Kind == MemoryValueKind.Grouped) throw new InvalidOperationException("Use FromGroupMatch to retain the picked group elements and their concrete types.");
        if (match.Kind == MemoryValueKind.Custom)
        {
            var custom = match.CustomFormat ?? throw new ArgumentException("Custom result is missing its captured type.", nameof(match));
            return new() { VariableType = "Custom", CustomTypeName = custom.Type.Name, AddressExpression = $"{match.Address:X}",
                IsSigned = true, IsHexadecimal = hexadecimal && custom.Type.Kind != MemoryCustomValueKind.String };
        }
        if (match.Kind == MemoryValueKind.Binary)
        {
            var format = match.BitFormat ?? throw new ArgumentException("A binary result requires its captured width and display mode.", nameof(match));
            if (match.CurrentBytes.Length != format.ByteCount(match.BitStart)) throw new ArgumentException("Incomplete bit-field result.", nameof(match));
            return new() { AddressExpression = $"{match.Address:X}", VariableType = "Binary", BitStart = match.BitStart,
                BitLength = format.Length, ShowAsBinary = !format.AsDecimal, StoredValue = match.DisplayValue };
        }
        MemoryValueKind kind = match.Kind == MemoryValueKind.AllTypes ? MemoryValueKind.Int32 : match.Kind;
        CheatTableEntry entry = new()
        {
            AddressExpression = $"{match.Address:X}", VariableType = GetVariableType(kind), StoredValue = match.DisplayValue,
            IsSigned = kind is MemoryValueKind.SByte or MemoryValueKind.Int16 or MemoryValueKind.Int32 or MemoryValueKind.Int64,
            IsHexadecimal = kind == MemoryValueKind.ByteArray || hexadecimal
        };
        if (kind == MemoryValueKind.ByteArray) entry.ByteLength = match.CurrentBytes.Length;
        if (kind is MemoryValueKind.Utf8String or MemoryValueKind.Utf16String)
        {
            var format = match.StringFormat ?? new MemoryStringFormat(kind == MemoryValueKind.Utf16String ? 1200 : 65001, true);
            format.ApplyTo(entry);
            entry.Length = format.ContentByteCount(match.CurrentBytes) / format.CodeUnitSize;
        }
        return entry;
    }
    public static IReadOnlyList<CheatTableEntry> FromGroupMatch(MemoryValueMatch match)
    {
        if (match.Kind != MemoryValueKind.Grouped || match.Group is null) throw new ArgumentException("A grouped match with captured offsets is required.", nameof(match));
        return match.Group.GetPickedValues(match.Address).Select(value =>
        {
            var entry = FromMatch(value);
            entry.AddressExpression = $"{match.Address:X}+{value.Address - match.Address:X}";
            // CE transfers definitions, then reads live values. In particular,
            // a W gap may contain NUL/control bytes that are not XML text.
            entry.StoredValue = string.Empty;
            // Group strings/gaps have a declared fixed width. An embedded NUL
            // must not shorten the transferred field as a normal string scan would.
            if (value.StringFormat is { } format) entry.Length = value.CurrentBytes.Length / format.CodeUnitSize;
            return entry;
        }).ToArray();
    }
    public static string Serialize(IEnumerable<SavedAddressRowSource> rows)
    {
        ArgumentNullException.ThrowIfNull(rows);
        SavedAddressRowSource[] materialized = rows.ToArray();
        CheatTableDocument? source = materialized.FirstOrDefault(row => row.SourceDocument is not null)?.SourceDocument;
        if (materialized.Any(row => row.SourceDocument is not null && !ReferenceEquals(row.SourceDocument, source)))
            throw new InvalidOperationException("Use CheatTableDocument.Append to merge tables with separate metadata.");
        CheatTableDocument document = source is null ? new() : CheatTableDocument.Parse(source.Serialize());
        document.Entries.Clear();
        foreach (var row in materialized) document.Entries.Add(FromSource(row));
        return document.Serialize();
    }

    public static CheatTableEntry FromSource(SavedAddressRowSource row)
    {
        if (row.TableEntry is not null) return row.TableEntry.Clone();
        return new CheatTableEntry
        {
            Description = row.Description,
            AddressExpression = $"{row.Address:X}",
            VariableType = GetVariableType(row.ValueKind),
            StoredValue = row.Value,
            IsHexadecimal = row.IsHexadecimal,
            IsSigned = row.IsSigned,
            IsUnicode = row.ValueKind == MemoryValueKind.Utf16String
        };
    }

    public static IReadOnlyList<SavedAddressRowSource> Deserialize(string xml, IReadOnlyList<ModuleDescriptor> modules)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(xml);
        ArgumentNullException.ThrowIfNull(modules);
        CheatTableDocument document = CheatTableDocument.Parse(xml);
        return document.Entries.Select(entry =>
        {
            TryResolveAddress(entry.AddressExpression, modules, out ulong address);
            return new SavedAddressRowSource
            {
                Address = address,
                Description = entry.Description,
                ValueKind = entry.IsUnicode ? MemoryValueKind.Utf16String : ParseVariableType(entry.VariableType),
                Value = entry.StoredValue,
                IsHexadecimal = entry.IsHexadecimal,
                IsSigned = entry.IsSigned,
                TableEntry = entry,
                SourceDocument = document
            };
        }).ToArray();
    }

    public static string GetVariableType(MemoryValueKind kind) => kind switch
    {
        MemoryValueKind.Byte or MemoryValueKind.SByte => "Byte",
        MemoryValueKind.Int16 or MemoryValueKind.UInt16 => "2 Bytes",
        MemoryValueKind.Int32 or MemoryValueKind.UInt32 => "4 Bytes",
        MemoryValueKind.Int64 or MemoryValueKind.UInt64 => "8 Bytes",
        MemoryValueKind.Single => "Float",
        MemoryValueKind.Double => "Double",
        MemoryValueKind.Utf8String => "String",
        MemoryValueKind.Utf16String => "String",
        MemoryValueKind.ByteArray => "Array of byte",
        MemoryValueKind.Binary => "Binary",
        MemoryValueKind.Custom => "Custom",
        _ => "4 Bytes"
    };

    public static MemoryValueKind ParseVariableType(string value)
    {
        string normalized = value.Trim();
        return normalized.ToUpperInvariant() switch
        {
            "BYTE" => MemoryValueKind.Byte,
            "2 BYTES" => MemoryValueKind.Int16,
            "4 BYTES" => MemoryValueKind.Int32,
            "8 BYTES" => MemoryValueKind.Int64,
            "FLOAT" => MemoryValueKind.Single,
            "DOUBLE" => MemoryValueKind.Double,
            "STRING" or "CODEPAGE STRING" => MemoryValueKind.Utf8String,
            "UNICODE STRING" => MemoryValueKind.Utf16String,
            "ARRAY OF BYTE" or "ARRAY OF BYTES" => MemoryValueKind.ByteArray,
            "BINARY" => MemoryValueKind.Binary,
            "CUSTOM" => MemoryValueKind.Custom,
            _ => MemoryValueKind.Int32
        };
    }

    private static bool TryResolveAddress(
        string text,
        IReadOnlyList<ModuleDescriptor> modules,
        out ulong address)
    {
        address = 0;
        string value = text.Trim().Trim('"');
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        int plusIndex = value.LastIndexOf('+');
        if (plusIndex > 0)
        {
            string moduleName = value[..plusIndex].Trim().Trim('"');
            string offsetText = value[(plusIndex + 1)..].Trim();
            ModuleDescriptor? module = modules.FirstOrDefault(
                candidate => string.Equals(
                    candidate.Name,
                    moduleName,
                    StringComparison.OrdinalIgnoreCase));
            if (module is not null &&
                TryParseInteger(offsetText, out ulong offset))
            {
                address = module.BaseAddress + offset;
                return true;
            }
        }

        return TryParseInteger(value, out address);
    }

    public static bool TryParseAddress(string text, out ulong address) =>
        TryParseInteger(text, out address);

    private static bool TryParseInteger(string text, out ulong value)
    {
        string normalized = text.Trim();
        if (normalized.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            normalized = normalized[2..];
            return ulong.TryParse(
                normalized,
                NumberStyles.AllowHexSpecifier,
                CultureInfo.InvariantCulture,
                out value);
        }

        return ulong.TryParse(
                   normalized,
                   NumberStyles.Integer,
                   CultureInfo.InvariantCulture,
                   out value) ||
               ulong.TryParse(
                   normalized,
                   NumberStyles.AllowHexSpecifier,
                   CultureInfo.InvariantCulture,
                   out value);
    }
}

public sealed class SavedAddressRowSource
{
    internal CheatTableDocument? SourceDocument { get; init; }
    public CheatTableEntry? TableEntry { get; init; }
    public required ulong Address { get; init; }

    public string Description { get; init; } = string.Empty;

    public MemoryValueKind ValueKind { get; init; } = MemoryValueKind.Int32;

    public string Value { get; init; } = string.Empty;

    public bool IsHexadecimal { get; init; }

    public bool IsSigned { get; init; }
}
