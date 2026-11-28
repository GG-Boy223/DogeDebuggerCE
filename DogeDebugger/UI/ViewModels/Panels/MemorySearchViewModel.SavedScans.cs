using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DogeDebugger.Core.Search;

namespace DogeDebugger.UI.ViewModels.Panels;

public sealed record ScanReferenceOption(string? Name, string DisplayName, bool IsFirst = false);

public partial class MemorySearchViewModel
{
    private static readonly ScanReferenceOption PreviousScanReference = new(null, "上次扫描");
    private readonly SavedScanCatalog _savedScans = new();
    public IReadOnlyList<ScanReferenceOption> ScanReferences { get; private set; } = [PreviousScanReference];
    [ObservableProperty] private ScanReferenceOption? _selectedScanReference = PreviousScanReference;
    [ObservableProperty] private string _savedScanName = "";
    [ObservableProperty] private string _scanComparisonText = "";
    private string _undoComparisonText = "";
    public bool ShowSavedScanControls => HasDiskScan && !IsGroupType && !IsBinaryType;
    public bool CanChooseScanReference => ShowSavedScanControls && !IsScanning;
    public string SavedScanHint => "保存当前完整结果的扫描时值；名称仅在本次搜索中有效。重置搜索会清除全部基线。";

    private bool CanSaveScan() => CanChooseScanReference && !string.IsNullOrWhiteSpace(SavedScanName);
    private bool CanManageSavedScan() => CanChooseScanReference && SelectedScanReference is { Name: not null, IsFirst: false };
    [RelayCommand(CanExecute = nameof(CanSaveScan))]
    private void SaveScan()
    {
        if (!CanSaveScan()) return;
        try
        {
            _savedScans.Save(SavedScanName, _diskScan!);
            RefreshSavedScanChoices();
            StatusText = $"已保存基线“{SavedScanName.Trim()}”，共 {_diskScan!.Count:N0} 项。";
        }
        catch (Exception exception) { StatusText = exception.Message; }
    }
    [RelayCommand(CanExecute = nameof(CanManageSavedScan))]
    private void RenameSavedScan()
    {
        if (!CanManageSavedScan()) return;
        try
        {
            _savedScans.Rename(SelectedScanReference!.Name!, SavedScanName);
            RefreshSavedScanChoices(SavedScanName.Trim());
            StatusText = $"已重命名基线为“{SavedScanName.Trim()}”。";
        }
        catch (Exception exception) { StatusText = exception.Message; }
    }
    [RelayCommand(CanExecute = nameof(CanManageSavedScan))]
    private void DeleteSavedScan()
    {
        if (!CanManageSavedScan()) return;
        string name = SelectedScanReference!.Name!;
        _savedScans.Remove(name); RefreshSavedScanChoices();
        StatusText = $"已删除基线“{name}”，后续比较使用上次扫描。";
    }
    partial void OnSelectedScanReferenceChanged(ScanReferenceOption? value)
    {
        if (value is { Name: not null, IsFirst: false }) SavedScanName = value.Name;
        NotifySavedScanCommands();
    }
    partial void OnSavedScanNameChanged(string value) => SaveScanCommand.NotifyCanExecuteChanged();
    private void RefreshSavedScanChoices(string? selectedName = null)
    {
        selectedName ??= SelectedScanReference?.Name;
        ScanReferences = new[] { PreviousScanReference }.Concat(_savedScans.Items.Select(item => new ScanReferenceOption(item.Name,
            item.IsFirst ? $"首次扫描 · {item.Count:N0} 项" : $"{item.Name} · {item.Count:N0} 项", item.IsFirst))).ToArray();
        OnPropertyChanged(nameof(ScanReferences));
        SelectedScanReference = ScanReferences.FirstOrDefault(item => string.Equals(item.Name, selectedName, StringComparison.OrdinalIgnoreCase)) ?? PreviousScanReference;
        NotifySavedScanCommands();
    }
    private void NotifySavedScanCommands()
    {
        OnPropertyChanged(nameof(CanChooseScanReference));
        OnPropertyChanged(nameof(ShowSavedScanControls));
        SaveScanCommand.NotifyCanExecuteChanged(); RenameSavedScanCommand.NotifyCanExecuteChanged(); DeleteSavedScanCommand.NotifyCanExecuteChanged();
    }
}
