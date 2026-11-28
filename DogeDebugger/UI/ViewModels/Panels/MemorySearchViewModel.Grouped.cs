using DogeDebugger.Core.Search;

namespace DogeDebugger.UI.ViewModels.Panels;

public partial class MemorySearchViewModel
{
    private string? _groupExpressionError;
    private string _groupExpressionSummary = "";
    public bool IsGroupType => SelectedValueType.Value == MemoryValueKind.Grouped;
    public bool IsGroupExpressionInvalid => IsGroupType && _groupExpressionError is not null;
    public string? GroupExpressionError => _groupExpressionError;
    public string GroupExpressionSummary => _groupExpressionSummary;
    public bool ShowFastScanControls => !IsGroupType;
    public bool ShowFastScanHint => IsFastScanEnabled && !IsGroupType;
    public bool IsGroupBuilderEnabled => !IsScanning;
    public bool ShowGroupResultExpression => IsGroupType && HasSearched;
    public string GroupResultExpression => _diskScan?.GroupPattern?.Source ?? Results.FirstOrDefault()?.Group?.Pattern.Source ?? "";
    public bool IsGroupDraftChanged => ShowGroupResultExpression && SearchValue.Trim() != GroupResultExpression;
    private void NotifyGroupResults()
    {
        OnPropertyChanged(nameof(ShowGroupResultExpression)); OnPropertyChanged(nameof(GroupResultExpression));
        OnPropertyChanged(nameof(IsGroupDraftChanged));
    }
    public string GroupScanHint => "例如 4:100 4:200；无序示例 BA:4 BS:32 OOO:A 4:100 4:200。\n" +
        "BA 控制组起点对齐；复扫可修改表达式，在现有组起点重新匹配。P 标记要加入地址表的元素。";
    private void RefreshGroupPreview()
    {
        _groupExpressionError = null; _groupExpressionSummary = "";
        if (IsGroupType)
        {
            try
            {
                var pattern = GroupScanPattern.Parse(SearchValue, TargetPointerSize);
                _groupExpressionSummary = $"{pattern.Elements.Length} 个元素 · 块大小 {pattern.BlockSize} 字节 · 对齐 {pattern.BlockAlignment} · " +
                    (pattern.OutOfOrder ? pattern.TypeAligned ? "无序，按类型对齐" : "无序，逐字节" : "有序") +
                    $" · 添加 {pattern.Elements.Count(element => element.Picked)} 项";
            }
            catch (Exception exception) when (exception is FormatException or NotSupportedException or OverflowException)
            { _groupExpressionError = exception.Message; }
        }
        OnPropertyChanged(nameof(IsGroupType)); OnPropertyChanged(nameof(IsGroupExpressionInvalid));
        OnPropertyChanged(nameof(GroupExpressionError)); OnPropertyChanged(nameof(GroupExpressionSummary));
        OnPropertyChanged(nameof(ShowFastScanControls));
        OnPropertyChanged(nameof(ShowFastScanHint));
        OnPropertyChanged(nameof(FastScanParameterError)); OnPropertyChanged(nameof(IsFastScanParameterInvalid));
        NotifyGroupResults();
        NotifySavedScanCommands();
    }
    private async void AddGroupMatchToAddressList(MemoryValueMatch match)
    {
        try
        {
            CheatTableDocument transfer = new();
            foreach (var entry in SavedAddressTableCodec.FromGroupMatch(match)) { entry.SignedOverride = null; transfer.Entries.Add(entry); }
            ApplyTableSnapshot(await _addressTable.PasteEntriesAsync(transfer.Serialize(), null, AddressEntryPlacement.RootEnd));
            StatusText = $"已添加 {transfer.Entries.Count} 个分组元素，保留匹配偏移、具体类型和长度。";
        }
        catch (Exception exception) { StatusText = exception.Message; }
    }
}
