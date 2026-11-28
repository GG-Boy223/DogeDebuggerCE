using CommunityToolkit.Mvvm.ComponentModel;
using DogeDebugger.Core.Search;

namespace DogeDebugger.UI.ViewModels.Panels;

public sealed record FloatScanModeOption(string DisplayName, MemoryFloatScanMode Value);

public partial class MemorySearchViewModel
{
    public IReadOnlyList<FloatScanModeOption> FloatScanModes { get; } =
    [new("四舍六入五成双", MemoryFloatScanMode.Rounded), new("极端舍入", MemoryFloatScanMode.ExtremeRounded),
     new("截断", MemoryFloatScanMode.Truncated), new("精确二进制值", MemoryFloatScanMode.Exact)];
    [ObservableProperty] private MemoryFloatScanMode _floatScanMode = MemoryFloatScanMode.Rounded;
    [ObservableProperty] private bool _scanPercentage;
    public bool IsFloatScanModeVisible => IsFloatType || SelectedValueType.Value == MemoryValueKind.AllTypes || IsCustomFloatScan;
    public bool CanUsePercentage => HasSearched && !IsStringType && !IsByteArrayType && !IsGroupType && !IsBinaryType && !IsCustomStringScan &&
        SelectedScanType.Value is MemoryScanType.ValueBetween or MemoryScanType.IncreasedValueBy or MemoryScanType.DecreasedValueBy;
    public bool IsValueTypeEditable => !IsScanning && !HasSearched;
    public bool IsFloatModeEnabled => IsFloatScanModeVisible && !ScanPercentage;
    public bool CanUseHexInput => !IsFloatType && !ScanPercentage && !IsGroupType && !IsBinaryType && !IsCustomStringScan && !IsCustomFloatScan;
    public string PercentageHint => "百分比上下限；增减量不包含两端，区间包含上限。";
    public IReadOnlyList<ScanTypeOption> AvailableScanTypes => ScanTypes.Where(option =>
        IsGroupType || IsBinaryType || IsCustomStringScan ? option.Value == MemoryScanType.ExactValue :
        IsByteArrayType ? option.Value == MemoryScanType.ExactValue || HasSearched && option.Value is MemoryScanType.ChangedValue or MemoryScanType.UnchangedValue :
        IsStringType ? option.Value == MemoryScanType.ExactValue || HasSearched && option.Value is MemoryScanType.ChangedValue or MemoryScanType.UnchangedValue :
        HasSearched || option.Value is MemoryScanType.ExactValue or MemoryScanType.BiggerThan or MemoryScanType.SmallerThan or MemoryScanType.ValueBetween or MemoryScanType.UnknownInitialValue).ToArray();
    private void RefreshScanChoices()
    {
        OnPropertyChanged(nameof(AvailableScanTypes));
        OnPropertyChanged(nameof(IsFloatScanModeVisible));
        OnPropertyChanged(nameof(IsFloatModeEnabled));
        OnPropertyChanged(nameof(CanUseHexInput));
        OnPropertyChanged(nameof(CanUsePercentage));
        OnPropertyChanged(nameof(IsValueTypeEditable));
        if (!CanUsePercentage) ScanPercentage = false;
        if (!AvailableScanTypes.Contains(SelectedScanType)) SelectedScanType = AvailableScanTypes[0];
    }
    partial void OnScanPercentageChanged(bool value)
    {
        OnPropertyChanged(nameof(IsSecondValueEnabled)); OnPropertyChanged(nameof(IsFloatModeEnabled)); OnPropertyChanged(nameof(CanUseHexInput));
    }
    partial void OnHasSearchedChanged(bool value) { RefreshScanChoices(); NotifyFastScanProperties(); NotifyGroupResults(); NotifyResultDisplay(); }
}
