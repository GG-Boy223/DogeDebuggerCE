using System.Collections.ObjectModel;
using System.Windows;
using System.Globalization;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using DogeDebugger.Core.Search;

namespace DogeDebugger.UI.ViewModels.Panels;

public sealed partial class SavedAddressRow : ObservableObject
{
    private CheatTableEntry _entry = new();
    private ulong? _resolvedAddress;
    private bool _hasSnapshot;
    [ObservableProperty] private bool _isFrozen;
    [ObservableProperty] private string _value = string.Empty;
    [ObservableProperty] private string _displayValue = string.Empty;
    [ObservableProperty] private MemoryFreezeMode _freezeMode;
    [ObservableProperty] private bool _canUndoValue;
    [ObservableProperty] private string? _frozenExpression;
    [ObservableProperty] private string? _error;
    [ObservableProperty] private bool _isBeingEdited;
    [ObservableProperty] private bool _isExpanded = true;
    public CheatTableEntry Entry { get => _entry; init => _entry = value; }
    public SavedAddressRow? Parent { get; init; }
    public int Depth { get; init; }
    public ObservableCollection<SavedAddressRow> Children { get; } = [];
    public SavedAddressRow() => Children.CollectionChanged += (_, _) =>
    {
        OnPropertyChanged(nameof(ExpandGlyph));
        OnPropertyChanged(nameof(CanToggleExpanded));
    };
    public Thickness Indent => new(Depth * 16, 0, 0, 0);
    public string ExpandGlyph => Children.Count == 0 ? string.Empty : IsExpanded ? "▾" : "▸";
    public bool CanToggleExpanded => Children.Count > 0 && (IsExpanded
        ? Entry.HasOption("moHideChildren") && !IsFrozen || Entry.HasOption("moManualExpandCollapse") ||
          Entry.HasOption("moAllowManualCollapseAndExpand") || Entry.HasOption("moAlwaysHideChildren")
        : !Entry.HasOption("moHideChildren") || IsFrozen || Entry.HasOption("moAllowManualCollapseAndExpand"));
    public string Description { get => Entry.Description; set { Entry.Description = value; OnPropertyChanged(); } }
    public Brush? DescriptionBrush
    {
        get
        {
            if (!uint.TryParse(Entry.Color, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint color) || color == 0 || (color & 0xFF000000) != 0) return null;
            SolidColorBrush brush = new(Color.FromRgb((byte)color, (byte)(color >> 8), (byte)(color >> 16)));
            brush.Freeze(); return brush;
        }
    }
    public bool IsHexadecimal { get => Entry.IsHexadecimal; set { Entry.IsHexadecimal = value; OnPropertyChanged(); } }
    public bool IsSigned { get => Entry.IsSigned; set { Entry.IsSigned = value; OnPropertyChanged(); } }
    public ulong Address
    {
        get => _resolvedAddress ?? 0;
        init { _resolvedAddress = value; Entry.AddressExpression = $"{value:X}"; }
    }
    public MemoryValueKind ValueKind
    {
        get => Entry.IsUnicode ? MemoryValueKind.Utf16String : SavedAddressTableCodec.ParseVariableType(Entry.VariableType);
        init { Entry.VariableType = SavedAddressTableCodec.GetVariableType(value); Entry.IsUnicode = value == MemoryValueKind.Utf16String; }
    }
    public bool CanNavigate => _resolvedAddress is > 0 && !Entry.IsScript;
    public bool HasFrozenExpression => !string.IsNullOrEmpty(FrozenExpression);
    public string? ValueToolTip => Error ?? (HasFrozenExpression ? $"冻结表达式：{FrozenExpression}" : null);
    public string AddressText => Entry.IsScript || Entry.IsGroup && !Entry.IsAddressGroup ? string.Empty
        : _resolvedAddress is { } address ? $"{(Entry.Offsets.Count > 0 ? "P→" : "")}0x{address:X}" +
            (ValueKind == MemoryValueKind.Binary ? $"^{Entry.BitStart}" : "") : Entry.AddressExpression;
    public string TypeText => Entry.IsGroup ? "分组" : Entry.IsScript ? "脚本" : Entry.IsCustom ? $"自定义 · {Entry.CustomTypeName}" : Entry.IsString ? StringTypeText
        : Entry.VariableType.ToUpperInvariant() switch
        {
            "ARRAY OF BYTE" or "ARRAY OF BYTES" => $"字节数组 [{Entry.ByteLength}]",
            "BINARY" => $"位域 [{Entry.BitLength}]",
            _ => Entry.VariableType
        };
    private string StringTypeText
    {
        get
        {
            try { return $"{MemoryStringFormat.FromEntry(Entry).DisplayName} [{Entry.Length}]"; }
            catch (Exception exception) when (exception is FormatException or OverflowException) { return "字符串（无效编码）"; }
        }
    }
    public void Apply(MemoryRecordSnapshot snapshot)
    {
        if (!_hasSnapshot || IsFrozen != snapshot.Active)
            IsExpanded = !Entry.HasOption("moAlwaysHideChildren") && (!Entry.HasOption("moHideChildren") || snapshot.Active);
        _hasSnapshot = true;
        _resolvedAddress = snapshot.Address;
        Value = snapshot.Value;
        DisplayValue = snapshot.DisplayValue;
        FreezeMode = snapshot.FreezeMode;
        CanUndoValue = snapshot.CanUndoValue;
        FrozenExpression = snapshot.FrozenExpression;
        IsFrozen = snapshot.Active;
        Error = snapshot.Error;
        IsBeingEdited = snapshot.IsBeingEdited;
        OnPropertyChanged(nameof(Description));
        OnPropertyChanged(nameof(DescriptionBrush));
        OnPropertyChanged(nameof(IsHexadecimal));
        OnPropertyChanged(nameof(IsSigned));
        OnPropertyChanged(nameof(Address));
        OnPropertyChanged(nameof(AddressText));
        OnPropertyChanged(nameof(CanNavigate));
        OnPropertyChanged(nameof(TypeText));
        OnPropertyChanged(nameof(CanToggleExpanded));
        OnPropertyChanged(nameof(HasFrozenExpression));
        OnPropertyChanged(nameof(ValueToolTip));
    }
    partial void OnIsExpandedChanged(bool value)
    {
        OnPropertyChanged(nameof(ExpandGlyph));
        OnPropertyChanged(nameof(CanToggleExpanded));
    }
}
