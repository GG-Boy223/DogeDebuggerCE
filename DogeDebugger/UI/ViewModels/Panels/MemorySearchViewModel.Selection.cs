using DogeDebugger.Core.Search;

namespace DogeDebugger.UI.ViewModels.Panels;

public partial class MemorySearchViewModel
{
    private IReadOnlyList<SavedAddressRow> _selectedRows = [];
    private long _selectionRequest, _appliedSelectionRevision = -1;
    private Task _selectionWork = Task.CompletedTask;
    private bool _applyingTableSnapshot, _applyingSelection;
    public bool IsApplyingTableSnapshot => _applyingTableSnapshot;
    public IReadOnlyList<SavedAddressRow> SelectedAddressRows => _selectedRows;
    public int SelectedAddressCount => _selectedRows.Count;
    public bool CanUndoSelectedValues => _selectedRows.Any(row => row.CanUndoValue);
    public string SelectionSummary => _selectedRows.Count > 1 ? $"已选择 {_selectedRows.Count} 项" : "";
    public event Action? AddressSelectionChanged;

    partial void OnSelectedSavedAddressChanged(object? value)
    {
        if (_applyingSelection || _applyingTableSnapshot) return;
        _ = SetAddressSelectionAsync(value is SavedAddressRow row ? [row] : [], value as SavedAddressRow);
    }
    public Task SetAddressSelectionAsync(IEnumerable<SavedAddressRow> rows, SavedAddressRow? focus = null)
    {
        var selected = rows.Distinct().Where(row => _tableRows.GetValueOrDefault(row.Entry) == row).ToArray();
        SetLocalSelection(selected, focus);
        long request = ++_selectionRequest;
        return _selectionWork = CommitSelectionAsync(selected.Select(row => row.Entry).ToArray(),
            (SelectedSavedAddress as SavedAddressRow)?.Entry, request);
    }
    private async Task CommitSelectionAsync(CheatTableEntry[] selected, CheatTableEntry? focus, long request)
    {
        try
        {
            var snapshot = await _addressTable.SetSelectionAsync(selected, focus, request);
            ApplyTableSnapshot(snapshot);
        }
        catch (Exception exception) { if (!_addressTableDisposed) StatusText = exception.Message; }
    }
    public Task FlushAddressSelectionAsync() => _selectionWork;
    public Task SelectAllAddressRecordsAsync() => SetAddressSelectionAsync(_tableRows.Values, SelectedSavedAddress as SavedAddressRow);
    private void SetLocalSelection(IReadOnlyList<SavedAddressRow> rows, SavedAddressRow? focused)
    {
        _applyingSelection = true;
        try
        {
            _selectedRows = rows;
            SelectedSavedAddress = focused is not null && rows.Contains(focused) ? focused : rows.LastOrDefault();
        }
        finally { _applyingSelection = false; }
        OnPropertyChanged(nameof(SelectedAddressRows)); OnPropertyChanged(nameof(SelectedAddressCount)); OnPropertyChanged(nameof(SelectionSummary));
        OnPropertyChanged(nameof(CanUndoSelectedValues));
        if (!_applyingTableSnapshot) AddressSelectionChanged?.Invoke();
    }
    private void ApplySelectionSnapshot(AddressTableSelection selection)
    {
        if (selection.AcknowledgedRequest < _selectionRequest) return;
        var rows = selection.Entries.Select(entry => _tableRows.GetValueOrDefault(entry)).OfType<SavedAddressRow>().ToArray();
        var focused = selection.Focused is null ? null : _tableRows.GetValueOrDefault(selection.Focused);
        if (selection.Revision != _appliedSelectionRevision && selection.RevealFocus && focused is not null)
        {
            for (var parent = focused.Parent; parent is not null; parent = parent.Parent) parent.IsExpanded = true;
            RefreshVisibleRecords();
        }
        _appliedSelectionRevision = selection.Revision;
        SetLocalSelection(rows, focused);
    }
    public Task WriteSelectedRecordsAsync(string value) => WriteRecordsAsync(_selectedRows.ToArray(), value);
    public async Task WriteRecordsAsync(IEnumerable<SavedAddressRow> rows, string value)
    {
        var entries = rows.Select(row => row.Entry).ToArray();
        await FlushAddressSelectionAsync();
        try { ApplyBatchResult(await _addressTable.WriteManyAsync(entries, value), "改值"); }
        catch (Exception exception) { StatusText = exception.Message; }
    }
    public async Task SetSelectedRecordsActiveAsync(bool active, MemoryFreezeMode? mode = null)
    {
        var entries = _selectedRows.Select(row => row.Entry).ToArray();
        await FlushAddressSelectionAsync();
        try { ApplyBatchResult(await _addressTable.SetActiveManyAsync(entries, active, mode), active ? "激活" : "停用"); }
        catch (Exception exception) { StatusText = exception.Message; }
    }
    public async Task UndoSelectedRecordValuesAsync()
    {
        var entries = _selectedRows.Select(row => row.Entry).ToArray();
        await FlushAddressSelectionAsync();
        try { ApplyBatchResult(await _addressTable.UndoManyAsync(entries), "恢复上一次的值"); }
        catch (Exception exception) { StatusText = exception.Message; }
    }
    private void ApplyBatchResult(AddressTableBatchResult result, string action)
    {
        ApplyTableSnapshot(result.Snapshot);
        StatusText = result.Issues.Count == 0 ? $"{action}完成：{result.AffectedCount} 项。"
            : $"{action}完成 {result.AffectedCount} 项，{result.Issues.Count} 项报告问题：" +
              string.Join("；", result.Issues.Select(issue => $"{issue.Entry.Description}: {issue.Error}"));
    }
}
