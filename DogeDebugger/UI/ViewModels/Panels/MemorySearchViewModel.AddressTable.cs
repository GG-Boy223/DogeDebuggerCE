using System.Windows;
using DogeDebugger.Core.Search;
using DogeDebugger.Core.Settings;

namespace DogeDebugger.UI.ViewModels.Panels;

public partial class MemorySearchViewModel
{
    private IReadOnlyList<SavedAddressRow> _tableRootRows = [];
    private long _tableRevision;
    private async void OnHotkeyFeedback(MemoryRecordHotkeyFeedback feedback)
    {
        try { await _hotkeyFeedback.PlayAsync(feedback); }
        catch (Exception exception)
        {
            await _savedAddressRefreshTimer.Dispatcher.InvokeAsync(() => StatusText = $"热键声音失败：{exception.Message}");
        }
    }
    private async void OnAddressTableSettingsChanged(AppSettings settings)
    {
        try
        {
            await _savedAddressRefreshTimer.Dispatcher.InvokeAsync(() =>
            {
                if (!_addressTableDisposed)
                {
                    _savedAddressRefreshTimer.Interval = TimeSpan.FromMilliseconds(settings.SavedAddressRefreshIntervalMs);
                    ApplyScanTypePreferences((_tableSettings?.Current ?? settings).ScanAllTypes);
                    UpdateResultRefreshInterval();
                }
            });
            if (!_addressTableDisposed) await _addressTable.SetFreezeIntervalAsync(TimeSpan.FromMilliseconds(settings.ValueLockIntervalMs));
            if (!_addressTableDisposed)
            {
                var snapshot = await _addressTable.SetDefaultSignedAsync((_tableSettings?.Current ?? settings).ShowValuesAsSigned);
                await _savedAddressRefreshTimer.Dispatcher.InvokeAsync(() => { if (!_addressTableDisposed) ApplyTableSnapshot(snapshot); });
            }
        }
        catch (ObjectDisposedException) when (_addressTableDisposed) { }
    }
    public bool AddressTableHotkeysEnabled
    {
        get => _addressTable.HotkeysEnabled;
        set { _addressTable.HotkeysEnabled = value; OnPropertyChanged(); }
    }
    public MemoryRecordDropDown GetRecordDropDown(SavedAddressRow row) => MemoryRecordDropDown.Resolve(_addressTable.Document, row.Entry);
    private string _lastManualAddress = "0";
    private string _lastManualType = "4 Bytes";
    private string _lastManualCustomType = "";
    public int TargetPointerSize => _session.Target.Is64Bit ? 8 : 4;
    public CheatTableEntry CreateManualAddressDraft() => new()
    {
        Description = "无描述", AddressExpression = _lastManualAddress, VariableType = _lastManualType, CustomTypeName = _lastManualCustomType,
        InheritedSigned = _tableSettings?.Current.ShowValuesAsSigned ?? false
    };
    public Task<AddressRecordPreview> PreviewAddressAsync(CheatTableEntry draft, CheatTableEntry? parent = null, CancellationToken token = default)
        => _addressTable.PreviewAsync(draft, parent, token);
    public async Task AddManualAddressAsync(CheatTableEntry entry)
    {
        ApplyTableSnapshot(await _addressTable.AddAsync(entry));
        _lastManualAddress = entry.AddressExpression;
        _lastManualType = entry.VariableType;
        _lastManualCustomType = entry.CustomTypeName;
        SelectedSavedAddress = _tableRows.GetValueOrDefault(entry);
        StatusText = "地址已添加。";
    }
    public async Task ReplaceTableFilesAsync(CheatTableDocument source)
    {
        ApplyTableSnapshot(await _addressTable.ReplaceFilesAsync(source));
        StatusText = $"已保存 {source.Files.Count} 个表内文件。";
    }
    public Task<CheatTableDocument> CloneTableDocumentAsync() => _addressTable.CloneDocumentAsync();
    public Task<IReadOnlyList<MemoryCustomTypeInfo>> GetCustomTypesAsync() => _addressTable.GetCustomTypesAsync();
    public Task SaveTableScriptAsync(string source) => _addressTable.SaveTableScriptAsync(source);
    public DogeDebugger.Core.Scripting.LuaOutputJournal TableLuaOutput => _addressTable.LuaOutput;
    public async Task<DogeDebugger.Debugger.Scripting.LuaScriptExecutionResult> ExecuteTableScriptAsync(string source, CancellationToken token = default)
    {
        await FlushAddressSelectionAsync();
        var result = await _addressTable.ExecuteTableScriptAsync(source, token);
        ApplyTableSnapshot(await _addressTable.ReadValuesAsync());
        await RefreshCustomScanTypesAsync();
        return result;
    }
    public async Task PreviewHotkeySoundAsync(CheatTableEntry entry, MemoryRecordHotkey key, bool activate)
    {
        var document = await CloneTableDocumentAsync();
        string sound = activate ? key.ActivateSound : key.DeactivateSound;
        if (sound.Length == 0) throw new InvalidOperationException("请先填写声音文件名或朗读文本。");
        await _hotkeyFeedback.PlayAsync(new(entry.Description, key.Description, _tableRows.GetValueOrDefault(entry)?.Value ?? entry.StoredValue,
            key.Value, sound, activate ? key.ActivateSpeech : key.DeactivateSpeech) { TableFile = document.FindFile(sound) });
    }
    public async Task ReinterpretAddressTableAsync()
    {
        try
        {
            var snapshot = await _addressTable.ReinterpretAddressesAsync();
            ApplyTableSnapshot(snapshot);
            int errors = snapshot.Records.Values.Count(record => record.Error is not null);
            StatusText = errors == 0 ? "地址表已完整刷新。" : $"地址表已刷新；{errors} 个条目未解析，悬停查看原因。";
        }
        catch (Exception exception) { StatusText = exception.Message; }
    }

    public async Task SetRecordFreezeModeAsync(SavedAddressRow row, MemoryFreezeMode mode)
    {
        try
        {
            var snapshot = await _addressTable.SetFreezeModeAsync(row.Entry, mode);
            ApplyTableSnapshot(snapshot);
            string? error = snapshot.Records.GetValueOrDefault(row.Entry)?.Error;
            if (error is not null) { StatusText = error; return; }
            if (!row.IsFrozen) await ToggleRecordAsync(row);
        }
        catch (Exception exception) { StatusText = exception.Message; }
    }
    public async Task ImportTableXmlAsync(string xml)
    {
        CheatTableDocument document = await Task.Run(() => CheatTableDocument.Parse(xml));
        ApplyTableSnapshot(await _addressTable.AppendAsync(document));
        StatusText = $"已导入 {document.EnumerateEntries().Count():N0} 个条目；热键已注册，表级 Lua 仅保留。";
    }

    public Task<string> ExportTableXmlAsync() => _addressTable.ExportAsync();

    public async Task AddChildRecordAsync(SavedAddressRow parent, CheatTableEntry child)
    {
        try
        {
            parent.IsExpanded = true;
            ApplyTableSnapshot(await _addressTable.AddChildAsync(parent.Entry, child));
            StatusText = "已添加子条目";
        }
        catch (Exception exception) { StatusText = exception.Message; }
    }
    public async Task EditRecordAsync(SavedAddressRow row, CheatTableEntry replacement)
    {
        try
        {
            bool selected = ReferenceEquals(SelectedSavedAddress, row);
            ApplyTableSnapshot(await _addressTable.UpdateAsync(row.Entry, replacement));
            if (selected && _tableRows.TryGetValue(replacement, out var updated)) SelectedSavedAddress = updated;
            StatusText = "条目已更新";
        }
        catch (Exception exception) { StatusText = exception.Message; }
    }

    private async void AddTableEntry(SavedAddressRow row)
    {
        try
        {
            ApplyTableSnapshot(await _addressTable.AddAsync(row.Entry));
            StatusText = "已添加地址表条目";
        }
        catch (Exception exception) { StatusText = exception.Message; }
    }

    public async Task ToggleRecordAsync(SavedAddressRow row)
    {
        try
        {
            var snapshot = await _addressTable.SetActiveAsync(row.Entry, !row.IsFrozen);
            ApplyTableSnapshot(snapshot);
            StatusText = snapshot.Records.GetValueOrDefault(row.Entry)?.Error ??
                (row.IsFrozen ? "条目已激活；数值条目持续写回，脚本条目执行 ENABLE。" : "条目已停用。");
        }
        catch (Exception exception) { StatusText = exception.Message; }
    }

    public async Task WriteRecordValueAsync(SavedAddressRow row, string value)
    {
        try
        {
            var snapshot = await _addressTable.WriteAsync(row.Entry, value);
            ApplyTableSnapshot(snapshot);
            StatusText = snapshot.Records.GetValueOrDefault(row.Entry)?.Error ?? "目标值已写入";
        }
        catch (Exception exception) { StatusText = exception.Message; }
    }

    public void ToggleRecordExpanded(SavedAddressRow row)
    {
        if (!row.CanToggleExpanded) return;
        row.IsExpanded = !row.IsExpanded;
        RefreshVisibleRecords();
    }

    public async Task UndoRecordValueAsync(SavedAddressRow row)
    {
        try
        {
            var snapshot = await _addressTable.UndoValueAsync(row.Entry);
            ApplyTableSnapshot(snapshot);
            StatusText = snapshot.Records.GetValueOrDefault(row.Entry)?.Error ?? "已恢复上一次的值；再次执行可切回。";
        }
        catch (Exception exception) { StatusText = exception.Message; }
    }

    private void ApplyTableSnapshot(AddressTableSnapshot snapshot)
    {
        if (snapshot.Revision < _tableRevision) return;
        _applyingTableSnapshot = true;
        try
        {
        _tableRevision = snapshot.Revision;
        var live = snapshot.Records.Keys.ToHashSet();
        foreach (var entry in _tableRows.Keys.Where(e => !live.Contains(e)).ToArray()) _tableRows.Remove(entry);
        void Materialize(AddressTableNode node, SavedAddressRow? parent, int depth)
        {
            CheatTableEntry entry = node.Entry;
            if (!_tableRows.TryGetValue(entry, out var row) || !ReferenceEquals(row.Parent, parent))
            {
                bool? expanded = row?.IsExpanded;
                row = new SavedAddressRow { Entry = entry, Parent = parent, Depth = depth };
                _tableRows[entry] = row;
                if (expanded is { } previous) row.IsExpanded = previous;
            }
            foreach (var child in node.Children) Materialize(child, row, depth + 1);
            if (!row.Children.Select(c => c.Entry).SequenceEqual(node.Children.Select(c => c.Entry)))
            {
                row.Children.Clear();
                foreach (var child in node.Children) row.Children.Add(_tableRows[child.Entry]);
            }
            if (snapshot.Records.TryGetValue(entry, out var value)) row.Apply(value);
        }
        foreach (var node in snapshot.Roots) Materialize(node, null, 0);
        _tableRootRows = snapshot.Roots.Select(node => _tableRows[node.Entry]).ToArray();
        RefreshVisibleRecords();
        ApplySelectionSnapshot(snapshot.Selection);
        }
        finally { _applyingTableSnapshot = false; AddressSelectionChanged?.Invoke(); }
    }

    private void RefreshVisibleRecords()
    {
        List<SavedAddressRow> visible = [];
        void Add(SavedAddressRow row)
        {
            visible.Add(row);
            if (!row.IsExpanded) return;
            foreach (var child in row.Children) Add(child);
        }
        foreach (var row in _tableRootRows) Add(row);
        // Preserve row selection and virtualization containers on value refresh.
        if (SavedAddresses.SequenceEqual(visible)) return;
        bool applying = _applyingTableSnapshot;
        _applyingTableSnapshot = true;
        try
        {
            SavedAddresses.Clear();
            foreach (var row in visible) SavedAddresses.Add(row);
        }
        finally { _applyingTableSnapshot = applying; }
        if (!applying) AddressSelectionChanged?.Invoke();
    }

    public async ValueTask DisposeAddressTableAsync()
    {
        if (_addressTableDisposed) return;
        await StopLiveScanValuesAsync();
        await _addressTable.DisposeAsync();
        _scanGeneration++; _scanCancellation?.Cancel(); ReleaseScanStorage();
        _savedAddressRefreshTimer.Stop();
        _addressTable.HotkeyFeedback -= OnHotkeyFeedback;
        await _hotkeyFeedback.DisposeAsync();
        _addressTableDisposed = true;
        if (_tableSettings is not null) _tableSettings.Changed -= OnAddressTableSettingsChanged;
        _session.TargetClosing -= PrepareAddressTableForTargetCloseAsync;
    }

    private async ValueTask PrepareAddressTableForTargetCloseAsync()
    {
        await _savedAddressRefreshTimer.Dispatcher.InvokeAsync(() => { _resultTargetClosing = true; InvalidateLiveScanValues(); });
        if (_resultRefreshTask is { } pending) await pending.ConfigureAwait(false);
        AddressTableSnapshot snapshot = await _addressTable.DeactivateAsync().ConfigureAwait(false);
        await _hotkeyFeedback.StopAsync().ConfigureAwait(false);
        await _savedAddressRefreshTimer.Dispatcher.InvokeAsync(() => ApplyTableSnapshot(snapshot));
    }
}
