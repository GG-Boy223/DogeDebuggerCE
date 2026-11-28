using CommunityToolkit.Mvvm.ComponentModel;

namespace DogeDebugger.Core.Search;

public sealed class MemoryValueMatch : ObservableObject
{
    public required ulong Address { get; init; }

    public MemoryValueKind Kind { get; init; } = MemoryValueKind.Int32;
    public MemoryStringFormat? StringFormat { get; init; }
    public GroupScanSnapshot? Group { get; init; }
    public GroupScanSnapshot? PreviousGroup { get; init; }
    public int BitStart { get; init; }
    public MemoryBitScanFormat? BitFormat { get; init; }
    public MemoryBitScanFormat? PreviousBitFormat { get; init; }
    public MemoryCustomScanFormat? CustomFormat { get; init; }
    private MemoryValueKind? _scanKind;
    private int? _displayByteSize;
    public MemoryValueKind ScanKind => _scanKind ?? Kind;
    public int DisplayByteSize => _displayByteSize ?? (Group is not null ? 1 : BitFormat is { } bit ? bit.Length / 8 : CurrentBytes.Length);
    internal void SetDisplayContext(MemoryValueKind scanKind, int bytes)
    {
        if (bytes < 0) throw new ArgumentOutOfRangeException(nameof(bytes));
        _scanKind = scanKind; _displayByteSize = bytes;
    }
    // Preserve captured logical bytes for an in-memory rescan without reparsing
    // display text or executing an old converter merely to reconstruct history.
    internal byte[]? CustomPayload { get; init; }

    public required byte[] PreviousBytes { get; init; }

    public required byte[] CurrentBytes { get; init; }

    public required string DisplayValue { get; init; }

    public string Description { get; init; } = string.Empty;

    public string AddressText => $"0x{Address:X}" + BitAddressSuffix;
    public string BitAddressSuffix => Kind == MemoryValueKind.Binary ? $"^{BitStart}" : "";

    public string CurrentValue => DisplayValue;

    public string TypeText => Kind switch
    {
        MemoryValueKind.Byte => "单字节",
        MemoryValueKind.Int16 => "双字节",
        MemoryValueKind.Int32 => "四字节",
        MemoryValueKind.Int64 => "八字节",
        MemoryValueKind.Single => "浮点数",
        MemoryValueKind.Double => "双精度浮点",
        MemoryValueKind.ByteArray => "字节数组",
        MemoryValueKind.Grouped => "分组",
        MemoryValueKind.Binary => $"位域 [{BitFormat?.Length}]",
        MemoryValueKind.Custom => $"自定义 · {CustomFormat?.Type.Name}",
        MemoryValueKind.Utf8String or MemoryValueKind.Utf16String => StringFormat?.DisplayName ?? "字符串",
        _ => Kind.ToString()
    };

    public string PreviousValue => PreviousValueText;

    public string DisplayAddress { get; set; } = string.Empty;

    public string PreviousValueText { get; set; } = string.Empty;
    public bool HasCapturedComparisonValue { get; init; } = true;

    private bool _isValueChanged;
    public bool IsValueChanged { get => _isValueChanged; set => SetProperty(ref _isValueChanged, value); }
    private string? _liveValue, _liveError, _liveComparison, _comparisonError;
    public string LiveValue => _liveValue ?? DisplayValue;
    public string? LiveError => _liveError;
    public bool IsLiveUnavailable => _liveError is not null;
    public string LiveValueToolTip => _liveError ?? LiveValue;
    public bool HasLiveValue => _liveValue is not null;
    public string LiveComparisonValue => _liveComparison ?? PreviousValueText;
    public string ComparisonValueToolTip => _comparisonError ?? LiveComparisonValue;
    public bool IsComparisonUnavailable => _comparisonError is not null;
    public void ApplyLivePresentation(ScanResultLiveValue value)
    {
        if (!ReferenceEquals(value.Source, this)) throw new ArgumentException("显示结果属于另一个扫描条目。", nameof(value));
        _liveComparison = value.ComparisonValue; _comparisonError = value.ComparisonError;
        OnPropertyChanged(nameof(LiveComparisonValue)); OnPropertyChanged(nameof(ComparisonValueToolTip)); OnPropertyChanged(nameof(IsComparisonUnavailable));
        ApplyLiveValue(value.Value, value.Error);
    }
    public void ApplyLiveValue(string value, string? error)
    {
        bool changed = _liveValue != value || _liveError != error;
        _liveValue = value; _liveError = error;
        if (changed)
        {
            OnPropertyChanged(nameof(LiveValue)); OnPropertyChanged(nameof(LiveError)); OnPropertyChanged(nameof(IsLiveUnavailable));
            OnPropertyChanged(nameof(LiveValueToolTip)); OnPropertyChanged(nameof(HasLiveValue));
        }
        IsValueChanged = error is null && _comparisonError is null && (HasCapturedComparisonValue || _liveComparison is not null) && value != LiveComparisonValue;
    }
}
