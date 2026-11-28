using DogeDebugger.Core.Search;
using CommunityToolkit.Mvvm.ComponentModel;

namespace DogeDebugger.UI.ViewModels.Panels;

public sealed class ResultDisplayTypeChoice(string name, MemoryValueKind? kind, MemoryCustomTypeInfo? custom) : ObservableObject
{
    public string Name { get; } = name;
    public MemoryValueKind? Kind { get; } = kind;
    public MemoryCustomTypeInfo? Custom { get; } = custom;
    private bool _selected;
    public bool IsSelected { get => _selected; internal set => SetProperty(ref _selected, value); }
}

public partial class MemorySearchViewModel
{
    private bool _resultInverseRadix;
    private bool _resultDefaultHexadecimal;
    private bool _resultSigned;
    private MemoryValueKind? _resultDisplayKind;
    private MemoryCustomTypeInfo? _resultDisplayCustom;
    private static readonly (MemoryValueKind Kind, string Name, int Size)[] ResultDisplayKinds =
    [(MemoryValueKind.Byte,"单字节",1),(MemoryValueKind.UInt16,"双字节",2),(MemoryValueKind.UInt32,"四字节",4),
     (MemoryValueKind.UInt64,"八字节",8),(MemoryValueKind.Single,"浮点数",4),(MemoryValueKind.Double,"双精度浮点",8)];
    public IReadOnlyList<ResultDisplayTypeChoice> ResultDisplayTypeChoices { get; private set; } = [];
    public bool IsDefaultResultDisplay => !_resultInverseRadix && _resultDisplayKind is null && _resultDisplayCustom is null;
    public bool IsOppositeResultRadix => _resultInverseRadix;
    public string OppositeResultRadixText => _resultDefaultHexadecimal ? "十进制" : "十六进制";
    public bool CanChangeResultDisplay => HasSearched && !IsScanning && ResultDisplayWidth >= 1;
    public bool HasResultTypeOverride => _resultDisplayKind is not null || _resultDisplayCustom is not null;
    public string ResultTypeOverrideText => _resultDisplayCustom is { } custom ? $"显示为：{custom.Name}" :
        _resultDisplayKind is { } kind ? $"显示为：{ResultDisplayKinds.Single(item => item.Kind == kind).Name}" : "";
    private int ResultDisplayWidth => Results.FirstOrDefault()?.DisplayByteSize ?? 0;
    private MemoryResultDisplayFormat ResultDisplayFormat => new(_resultDefaultHexadecimal ^ _resultInverseRadix)
    { TypeOverride = _resultDisplayKind, CustomTypeOverride = _resultDisplayCustom, Signed = _resultSigned, IsRadixOverride = _resultInverseRadix };
    public void SetResultDisplayRadix(bool opposite)
    {
        if (!CanChangeResultDisplay) return;
        _resultInverseRadix = opposite;
        _resultDisplayKind = null; _resultDisplayCustom = null;
        InvalidateLiveScanValues(); NotifyResultDisplay(); OnResultRefreshTick(null, EventArgs.Empty);
    }
    public void SelectResultDisplayType(ResultDisplayTypeChoice choice)
    {
        ArgumentNullException.ThrowIfNull(choice);
        if (!CanChangeResultDisplay || !ResultDisplayTypeChoices.Contains(choice)) return;
        _resultInverseRadix = false; _resultDisplayKind = choice.Kind; _resultDisplayCustom = choice.Custom;
        InvalidateLiveScanValues(); NotifyResultDisplay(); OnResultRefreshTick(null, EventArgs.Empty);
    }
    public async Task RefreshResultDisplayChoicesAsync()
    {
        if (!HasSearched || IsScanning) return;
        await RefreshCustomScanTypesAsync();
        RebuildResultDisplayChoices();
    }
    private void RebuildResultDisplayChoices()
    {
        int width = ResultDisplayWidth;
        var choices = ResultDisplayKinds.Where(item => item.Size <= width)
            .Select(item => new ResultDisplayTypeChoice(item.Name, item.Kind, null))
            .Concat(_registeredCustomTypes.Where(info => info.ByteSize <= width)
                .Select(info => new ResultDisplayTypeChoice(info.Name, null, info))).ToArray();
        bool replaced = !choices.Select(item => (item.Name, item.Kind, item.Custom))
            .SequenceEqual(ResultDisplayTypeChoices.Select(item => (item.Name, item.Kind, item.Custom)));
        if (replaced) ResultDisplayTypeChoices = choices;
        foreach (var item in ResultDisplayTypeChoices)
            item.IsSelected = item.Kind is not null ? item.Kind == _resultDisplayKind : item.Custom == _resultDisplayCustom;
        if (replaced) OnPropertyChanged(nameof(ResultDisplayTypeChoices));
    }
    private void NotifyResultDisplay()
    {
        OnPropertyChanged(nameof(IsDefaultResultDisplay)); OnPropertyChanged(nameof(IsOppositeResultRadix));
        OnPropertyChanged(nameof(OppositeResultRadixText)); OnPropertyChanged(nameof(CanChangeResultDisplay));
        OnPropertyChanged(nameof(HasResultTypeOverride)); OnPropertyChanged(nameof(ResultTypeOverrideText));
        RebuildResultDisplayChoices();
    }
}
