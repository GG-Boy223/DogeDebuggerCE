using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DogeDebugger.Core.Search;

namespace DogeDebugger.UI.ViewModels.Panels;

public partial class MemorySearchViewModel
{
    public IReadOnlyList<MemoryCustomTypeInfo> CustomScanTypes { get; private set; } = [];
    private IReadOnlyList<MemoryCustomTypeInfo> _registeredCustomTypes = [];
    [ObservableProperty] private MemoryCustomTypeInfo? _selectedCustomScanType;
    public bool IsCustomScanType => SelectedValueType.Value == MemoryValueKind.Custom;
    private MemoryCustomTypeInfo? CurrentCustomType => HasSearched ? _diskScan?.CustomFormat?.Type ?? SelectedCustomScanType : SelectedCustomScanType;
    public bool IsCustomStringScan => IsCustomScanType && CurrentCustomType?.Kind == MemoryCustomValueKind.String;
    public bool IsCustomFloatScan => IsCustomScanType && CurrentCustomType?.Kind == MemoryCustomValueKind.Float;
    public bool CanStartCustomScan => !IsCustomScanType || SelectedCustomScanType is not null;
    public bool IsCustomDefinitionStale => IsCustomScanType && HasSearched && _diskScan?.CustomFormat is { } format && !_registeredCustomTypes.Contains(format.Type);
    public string CustomScanHint => CurrentCustomType is { } type
        ? $"{type.Name} · {type.ByteSize} 字节 → {CustomKindText(type.Kind)}。扫描使用当前表的 Lua 转换；扫描期间本表的脚本、冻结与刷新会等待。"
        : "请先在“表脚本…”中注册自定义类型，再刷新类型列表。";
    public string CustomScanResultHint => _diskScan?.CustomFormat is { } format
        ? $"当前结果：{format.Type.Name} · 版本 {format.Type.Revision}" + (_diskScan.IsRawSnapshot ? " · 原始未知值基线，复扫时转换" : " · 已捕获转换值") : "";
    private static string CustomKindText(MemoryCustomValueKind kind) => kind switch
    { MemoryCustomValueKind.Integer => "32 位整数", MemoryCustomValueKind.Float => "单精度浮点", _ => "字符串" };
    [RelayCommand]
    public async Task RefreshCustomScanTypesAsync()
    {
        try
        {
            var types = await _addressTable.GetCustomTypesAsync();
            string? selected = SelectedCustomScanType?.Name;
            _registeredCustomTypes = types;
            OnPropertyChanged(nameof(AllCustomTypesHint));
            var captured = HasSearched ? _diskScan?.CustomFormat?.Type : null;
            CustomScanTypes = captured is not null && !types.Contains(captured) ? new[] { captured }.Concat(types).ToArray() : types;
            OnPropertyChanged(nameof(CustomScanTypes));
            SelectedCustomScanType = captured ?? types.FirstOrDefault(type => type.Name.Equals(selected, StringComparison.OrdinalIgnoreCase)) ?? types.FirstOrDefault();
            NotifyCustomScanProperties();
            RebuildResultDisplayChoices();
        }
        catch (Exception exception) { StatusText = exception.Message; }
    }
    partial void OnSelectedCustomScanTypeChanged(MemoryCustomTypeInfo? value)
    {
        if (IsCustomScanType && IsScanScopeEditable && !IsFastScanEnding && value is not null)
            FastScanParameter = value.PreferredAlignment.ToString("X", System.Globalization.CultureInfo.InvariantCulture);
        NotifyCustomScanProperties();
    }
    private void NotifyCustomScanProperties()
    {
        OnPropertyChanged(nameof(IsCustomScanType)); OnPropertyChanged(nameof(IsCustomStringScan)); OnPropertyChanged(nameof(IsCustomFloatScan));
        OnPropertyChanged(nameof(CustomScanHint)); OnPropertyChanged(nameof(CustomScanResultHint));
        OnPropertyChanged(nameof(IsCustomDefinitionStale));
        RefreshScanChoices(); FirstScanCommand.NotifyCanExecuteChanged(); NextScanCommand.NotifyCanExecuteChanged(); PrimaryScanCommand.NotifyCanExecuteChanged();
    }
}
