using CommunityToolkit.Mvvm.ComponentModel;
using DogeDebugger.Core.Search;
using DogeDebugger.Core.Settings;

namespace DogeDebugger.UI.ViewModels.Panels;

public partial class MemorySearchViewModel
{
    internal SettingsStore? ScanSettingsStore => _tableSettings;
    public bool CanOpenScanSettings => _tableSettings is not null;
    private void ApplyScanTypePreferences(AllTypesScanSettings preferences)
    {
        SelectedNumericTypes = preferences.NumericTypes;
        ScanAllCustom = preferences.Custom;
    }
    [ObservableProperty] private MemoryScanNumericTypes _selectedNumericTypes = MemoryScanNumericTypes.All;
    private bool _scanAllCustom;
    public bool ScanAllCustom
    {
        get => UsesCapturedAllTypes ? _scanScope!.CustomTypes : _scanAllCustom;
        set { if (SetProperty(ref _scanAllCustom, value)) OnSelectedNumericTypesChanged(SelectedNumericTypes); }
    }
    private bool UsesCapturedAllTypes => _scanScope is not null && _diskScan?.IsRawSnapshot != true;
    private MemoryScanNumericTypes VisibleNumericTypes => UsesCapturedAllTypes ? _scanScope!.NumericTypes : SelectedNumericTypes;
    public bool IsAllTypes => SelectedValueType.Value == MemoryValueKind.AllTypes;
    public bool IsAllTypesSelectionInvalid => IsAllTypes && (SelectedNumericTypes & ~MemoryScanNumericTypes.All) != 0;
    public string AllTypesSelectionText => $"{(UsesCapturedAllTypes ? "当前结果类型" : "参与类型")}（{System.Numerics.BitOperations.PopCount((uint)(VisibleNumericTypes & MemoryScanNumericTypes.All)) + (ScanAllCustom ? 1 : 0)}/7）";
    public string AllTypesSummaryText => string.Join(" · ", new[]
    {
        ScanAllByte ? "单字节" : null, ScanAllInt16 ? "双字节" : null,
        ScanAllInt32 ? "四字节" : null, ScanAllInt64 ? "八字节" : null,
        ScanAllSingle ? "浮点数" : null, ScanAllDouble ? "双精度浮点" : null,
        ScanAllCustom ? "自定义类型" : null
    }.Where(text => text is not null).DefaultIfEmpty("未选择类型"));
    public string AllCustomTypesHint => $"自定义类型：当前表已注册 {_registeredCustomTypes.Count(type => type.Kind != MemoryCustomValueKind.String)} 种数值类型，字符串类型不参与。";
    public string AllTypesAlignmentHint => (_scanScope?.NaturalAlignment ?? IsFastScanEnabled)
        ? "快速扫描：双字节按 2 字节对齐，四/八字节和浮点按 4 字节对齐，同时满足下方的地址条件。"
        : "快速扫描已关闭：所选类型会逐字节检查，包括未对齐地址。";

    public bool ScanAllByte { get => Includes(MemoryScanNumericTypes.Byte); set => Select(MemoryScanNumericTypes.Byte, value); }
    public bool ScanAllInt16 { get => Includes(MemoryScanNumericTypes.Int16); set => Select(MemoryScanNumericTypes.Int16, value); }
    public bool ScanAllInt32 { get => Includes(MemoryScanNumericTypes.Int32); set => Select(MemoryScanNumericTypes.Int32, value); }
    public bool ScanAllInt64 { get => Includes(MemoryScanNumericTypes.Int64); set => Select(MemoryScanNumericTypes.Int64, value); }
    public bool ScanAllSingle { get => Includes(MemoryScanNumericTypes.Single); set => Select(MemoryScanNumericTypes.Single, value); }
    public bool ScanAllDouble { get => Includes(MemoryScanNumericTypes.Double); set => Select(MemoryScanNumericTypes.Double, value); }

    private bool Includes(MemoryScanNumericTypes flag) => (VisibleNumericTypes & flag) != 0;
    private void Select(MemoryScanNumericTypes flag, bool selected)
        => SelectedNumericTypes = selected ? SelectedNumericTypes | flag : SelectedNumericTypes & ~flag;
    partial void OnSelectedNumericTypesChanged(MemoryScanNumericTypes value)
    {
        OnPropertyChanged(nameof(ScanAllByte)); OnPropertyChanged(nameof(ScanAllInt16));
        OnPropertyChanged(nameof(ScanAllInt32)); OnPropertyChanged(nameof(ScanAllInt64));
        OnPropertyChanged(nameof(ScanAllSingle)); OnPropertyChanged(nameof(ScanAllDouble));
        OnPropertyChanged(nameof(ScanAllCustom)); OnPropertyChanged(nameof(AllTypesAlignmentHint));
        OnPropertyChanged(nameof(AllTypesSelectionText)); OnPropertyChanged(nameof(IsAllTypesSelectionInvalid));
        OnPropertyChanged(nameof(AllTypesSummaryText));
        FirstScanCommand.NotifyCanExecuteChanged(); PrimaryScanCommand.NotifyCanExecuteChanged();
    }
}
