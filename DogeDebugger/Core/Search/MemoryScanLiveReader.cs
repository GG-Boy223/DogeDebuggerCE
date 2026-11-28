using System.Globalization;
using System.Text;
using DogeDebugger.Core.Process;

namespace DogeDebugger.Core.Search;

public sealed record ScanResultLiveValue(MemoryValueMatch Source, string Value, string? Error)
{
    public string? ComparisonValue { get; init; }
    public string? ComparisonError { get; init; }
}

/// <summary>Reads display values only. Captured scan bytes and comparison baselines remain immutable.</summary>
internal sealed class MemoryScanLiveReader(ITargetProcess process, Func<MemoryCustomScanFormat, MemoryCustomType> customType,
    MemoryResultDisplayFormat? display = null, Func<MemoryCustomType>? overrideCustomType = null)
{
    private byte[] _bytes = new byte[8], _logical = new byte[4];
    internal IReadOnlyList<ScanResultLiveValue> Read(IReadOnlyList<MemoryValueMatch> rows, CancellationToken token)
    {
        List<ScanResultLiveValue> values = new(rows.Count);
        foreach (var row in rows)
        {
            token.ThrowIfCancellationRequested();
            ScanResultLiveValue current;
            try { current = row.Group is not null && display?.HasTypeOverride != true ? ReadGroup(row, token) : new(row, ReadValue(row), null); }
            catch (Exception exception) when (exception is FormatException or InvalidOperationException or ArgumentException or OverflowException or System.IO.InvalidDataException)
            { current = new(row, row.Kind == MemoryValueKind.Binary && display?.HasTypeOverride != true ? "??" : "???", exception.Message); }
            if (display is not null)
            {
                token.ThrowIfCancellationRequested();
                try { current = current with { ComparisonValue = FormatComparison(row) }; }
                catch (Exception exception) when (exception is FormatException or InvalidOperationException or ArgumentException or OverflowException or System.IO.InvalidDataException)
                { current = current with { ComparisonValue = "???", ComparisonError = exception.Message }; }
            }
            values.Add(current);
        }
        token.ThrowIfCancellationRequested(); return values;
    }
    private ReadOnlySpan<byte> ReadBytes(ulong address, int size)
    {
        if (size is < 1 or > 1024 * 1024 || (ulong)(size - 1) > ulong.MaxValue - address)
            throw new ArgumentException("结果字段的宽度或地址范围无效。");
        if (_bytes.Length < size) _bytes = new byte[size];
        var bytes = _bytes.AsSpan(0, size);
        if (!process.TryReadBytes(address, bytes)) throw new InvalidOperationException($"无法完整读取地址 {address:X} 的 {size} 个字节。");
        return bytes;
    }
    private string ReadValue(MemoryValueMatch row)
    {
        if (display?.HasTypeOverride == true)
        {
            display.ValidateWidth(row);
            return FormatOverride(row.Address, ReadBytes(row.Address, display.OverrideWidth));
        }
        if (row.CustomFormat is { } format)
        {
            var type = customType(format);
            var raw = ReadBytes(row.Address, format.Type.ByteSize);
            int capacity = format.Type.Kind == MemoryCustomValueKind.String ? MemoryCustomScanFormat.MaximumTextBytes : 4;
            if (_logical.Length < capacity) _logical = new byte[capacity];
            int written = type.Decode(raw, row.Address, _logical.AsSpan(0, capacity));
            return display?.Custom(format, _logical.AsSpan(0, written)) ?? format.DisplayLogical(_logical.AsSpan(0, written));
        }
        int width = row.Kind == MemoryValueKind.Binary
            ? (row.BitFormat ?? throw new ArgumentException("位结果缺少捕获的字段格式。")).ByteCount(row.BitStart)
            : MemoryValueSample.SizeOf(row.Kind);
        if (width == 0) width = row.CurrentBytes.Length;
        var bytes = ReadBytes(row.Address, width);
        if (row.BitFormat is { } bit) return bit.Decode(bytes, row.BitStart);
        if (row.StringFormat is { } text) return text.DecodeValue(bytes);
        if (row.Kind == MemoryValueKind.ByteArray)
        {
            if (display is not null) return display.Bytes(bytes);
            return string.Create(checked(bytes.Length * 3 - 1), Convert.ToHexString(bytes), static (output, hex) =>
            {
                for (int i = 0; i < hex.Length / 2; i++)
                { output[i * 3] = hex[i * 2]; output[i * 3 + 1] = hex[i * 2 + 1]; if (i * 3 + 2 < output.Length) output[i * 3 + 2] = ' '; }
            });
        }
        return MemoryResultDisplayFormat.Numeric(row.Kind, bytes, display?.EffectiveHexadecimal == true, display?.IsRadixOverride == true ? false : display?.Signed);
    }
    private string FormatComparison(MemoryValueMatch row)
    {
        if (display?.HasTypeOverride == true && row.ScanKind != MemoryValueKind.AllTypes &&
            (MemoryValueSample.SizeOf(row.ScanKind) > 0 || row.ScanKind == MemoryValueKind.Custom))
        {
            display.ValidateWidth(row);
            if (row.PreviousBytes.Length < display.OverrideWidth) throw new InvalidOperationException("保存的历史字段不足以解释所选显示类型。");
            return FormatOverride(row.Address, row.PreviousBytes.AsSpan(0, display.OverrideWidth), historical: true);
        }
        if (row.Group is not null || row.BitFormat is not null || row.StringFormat is not null) return row.PreviousValueText;
        if (row.CustomFormat is { } format)
        {
            var type = customType(format);
            int capacity = format.Type.Kind == MemoryCustomValueKind.String ? MemoryCustomScanFormat.MaximumTextBytes : 4;
            if (_logical.Length < capacity) _logical = new byte[capacity];
            int written = type.Decode(row.PreviousBytes, row.Address, _logical.AsSpan(0, capacity));
            return display!.Custom(format, _logical.AsSpan(0, written));
        }
        if (row.Kind == MemoryValueKind.ByteArray) return display!.Bytes(row.PreviousBytes, historical: true);
        return MemoryResultDisplayFormat.Numeric(row.Kind, row.PreviousBytes, display!.EffectiveHexadecimal, display.Signed);
    }
    private string FormatOverride(ulong address, ReadOnlySpan<byte> raw, bool historical = false)
    {
        // A type override is mutually exclusive with tag 7 (radix inversion)
        // in CE and always uses decimal interpretation.
        if (display!.TypeOverride is { } kind) return MemoryResultDisplayFormat.Numeric(kind, raw, false, historical ? display.Signed : false);
        var type = overrideCustomType!();
        int capacity = type.Info.Kind == MemoryCustomValueKind.String ? MemoryCustomScanFormat.MaximumTextBytes : 4;
        if (_logical.Length < capacity) _logical = new byte[capacity];
        int written = type.Decode(raw, address, _logical.AsSpan(0, capacity));
        return new MemoryCustomScanFormat(type.OwnerId, type.Info).DisplayLogical(_logical.AsSpan(0, written));
    }
    private ScanResultLiveValue ReadGroup(MemoryValueMatch row, CancellationToken token)
    {
        var group = row.Group!; StringBuilder text = new(); string? error = null;
        for (int i = 0; i < group.Pattern.Elements.Length; i++)
        {
            token.ThrowIfCancellationRequested(); var element = group.Pattern.Elements[i];
            string value;
            try
            {
                var bytes = ReadBytes(checked(row.Address + (uint)group.Offsets[i]), element.Size);
                value = MemoryValueSample.IsString(element.Kind)
                    ? new MemoryStringFormat(element.Kind == MemoryValueKind.Utf16String ? 1200 : 65001, false).DecodeValue(bytes)
                    : MemoryResultDisplayFormat.Numeric(element.Kind, bytes, false, false);
            }
            catch (Exception exception) when (exception is FormatException or InvalidOperationException or ArgumentException or OverflowException)
            { value = "???"; error ??= exception.Message; }
            if (i != 0) text.Append(' ');
            text.Append(element.SourceCommand).Append('[').Append(group.Offsets[i].ToString("X", CultureInfo.InvariantCulture)).Append("]:");
            text.Append(value.AsSpan(0, Math.Min(value.Length, 80)));
            if (value.Length > 80) text.Append('…');
            if (text.Length > 2048) { text.Append(" …"); break; }
        }
        return new(row, text.ToString(), error);
    }
}
