using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DogeDebugger.Core.Search;

namespace DogeDebugger.UI.ViewModels.Panels;

public partial class MemorySearchViewModel
{
    private MemoryScanGeneration? _diskScan, _undoDiskScan;
    private long _pageOffset;
    private long _undoPageOffset;
    private readonly List<long> _pageHistory = [];
    private long[] _undoPageHistory = [];
    private const int ScanPageSize = 1000;
    private CancellationTokenSource? _pageCancellation;
    [ObservableProperty] private bool _isScanPageLoading;
    [ObservableProperty] private string _scanProgressText = "";
    [ObservableProperty] private string _scanResultPosition = "1";
    public bool HasDiskScan => _diskScan is not null;
    public string ScanPageText => _diskScan is { } scan ? scan.Count == 0 ? "0 项" : $"{_pageOffset + 1:N0}–{Math.Min(_pageOffset + Results.Count, scan.Count):N0} / {scan.Count:N0}" : "";
    private bool CanPreviousScanPage() => _diskScan is not null && _pageOffset > 0 && !IsScanning && !IsScanPageLoading;
    private bool CanNextScanPage() => _diskScan is { } scan && Results.Count > 0 && _pageOffset + Results.Count < scan.Count && !IsScanning && !IsScanPageLoading;
    [RelayCommand(CanExecute = nameof(CanPreviousScanPage))]
    private Task PreviousScanPageAsync() => ReadScanPageAsync(_pageHistory.Count > 0 ? _pageHistory[^1] : Math.Max(0, _pageOffset - ScanPageSize), previous: true);
    [RelayCommand(CanExecute = nameof(CanNextScanPage))]
    private Task NextScanPageAsync() => ShowScanPageAsync(_pageOffset + Results.Count);
    private bool CanGoToScanResult() => _diskScan is { Count: > 0 } && !IsScanning && !IsScanPageLoading;
    [RelayCommand(CanExecute = nameof(CanGoToScanResult))]
    private Task GoToScanResultAsync()
    {
        if (!long.TryParse(ScanResultPosition, out long position) || position < 1 || position > _diskScan!.Count)
        { StatusText = "请输入范围内的结果序号。"; return Task.CompletedTask; }
        return ShowScanPageAsync(position - 1);
    }
    public Task ShowScanPageAsync(long start) => ReadScanPageAsync(start, previous: false);
    private async Task ReadScanPageAsync(long start, bool previous)
    {
        var scan = _diskScan;
        if (scan is null || IsScanning) return;
        if (start < 0 || start > scan.Count) { StatusText = "页起点超出扫描结果范围。"; return; }
        InvalidateLiveScanValues();
        _pageCancellation?.Cancel();
        _pageCancellation = new(); var cancellation = _pageCancellation;
        var pageToken = cancellation.Token;
        IsScanPageLoading = true;
        try
        {
            var page = await Task.Run(() => scan.ReadPage(start, ScanPageSize, pageToken));
            if (cancellation.IsCancellationRequested || !ReferenceEquals(scan, _diskScan)) return;
            if (previous && _pageHistory.Count > 0 && _pageHistory[^1] == start) _pageHistory.RemoveAt(_pageHistory.Count - 1);
            else if (!previous && start != _pageOffset)
            {
                if (_pageHistory.Count == 512) _pageHistory.RemoveAt(0);
                _pageHistory.Add(_pageOffset);
            }
            _pageOffset = start; DisplayScanPage(page); NotifyScanPages();
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception exception) { if (ReferenceEquals(scan, _diskScan)) StatusText = exception.Message; }
        finally
        {
            if (ReferenceEquals(cancellation, _pageCancellation)) { _pageCancellation = null; IsScanPageLoading = false; }
            cancellation.Dispose();
        }
    }
    private void DisplayScanPage(IReadOnlyList<MemoryValueMatch> page)
    {
        InvalidateLiveScanValues();
        _resultTargetIdentity = _diskScan?.TargetIdentity ?? _session.Target.SessionIdentity;
        _resultDefaultHexadecimal = _diskScan?.Options.ResultHexadecimal ?? (IsByteArrayType || IsHexValue && CanUseHexInput);
        var modules = _session.Target.IsOpen ? _session.EnumerateModules() : [];
        Results.Clear();
        foreach (var match in page) { match.DisplayAddress = FormatDisplayAddress(match.Address, modules) + match.BitAddressSuffix; Results.Add(match); }
        SelectedResult = Results.FirstOrDefault(); OnPropertyChanged(nameof(ResultStringEncodingText));
    }
    private void NotifyScanPages()
    {
        NotifyResultDisplay();
        OnSelectedNumericTypesChanged(SelectedNumericTypes);
        NotifyGroupResults();
        OnPropertyChanged(nameof(BitResultSummary));
        NotifyCustomScanProperties();
        OnPropertyChanged(nameof(HasDiskScan)); OnPropertyChanged(nameof(ScanPageText));
        ScanResultPosition = (_pageOffset + 1).ToString(System.Globalization.CultureInfo.InvariantCulture);
        PreviousScanPageCommand.NotifyCanExecuteChanged(); NextScanPageCommand.NotifyCanExecuteChanged();
        GoToScanResultCommand.NotifyCanExecuteChanged();
        NotifySavedScanCommands();
    }
    partial void OnIsScanPageLoadingChanged(bool value) => NotifyScanPages();
    private void ReleaseScanStorage()
    {
        InvalidateLiveScanValues();
        _pageCancellation?.Cancel(); _pageCancellation = null; IsScanPageLoading = false;
        _diskScan?.Dispose(); _undoDiskScan?.Dispose();
        _diskScan = _undoDiskScan = null; _pageOffset = 0; ScanProgressText = ""; NotifyScanPages();
        _pageHistory.Clear(); _undoPageHistory = [];
        _savedScans.Clear(); RefreshSavedScanChoices(); SavedScanName = "";
        ScanComparisonText = _undoComparisonText = "";
    }
    private IProgress<MemoryScanProgress> ProgressFor(long generation) => new Progress<MemoryScanProgress>(progress =>
    {
        if (generation != _scanGeneration || !IsScanning) return;
        double percent = progress.Total == 0 ? 100 : (double)progress.Completed / progress.Total * 100;
        ScanProgressText = $"{progress.Phase} · {percent:F1}% · {progress.Matches:N0} 项";
    });
    private async Task<bool> ExecuteDiskScanAsync(MemoryValueScanOptions options, bool first, long generation, CancellationToken token)
    {
        if (!MemoryValueScanner.SupportsDiskScan(options.Kind)) return false;
        MemoryScanGeneration? result = null;
        try
        {
            var previous = _diskScan;
            if (!first && previous is null) throw new InvalidOperationException("扫描基线不可用，请开始新的搜索。");
            string? referenceName = first || options.Kind is MemoryValueKind.Grouped or MemoryValueKind.Binary ? null : SelectedScanReference?.Name;
            using var reference = referenceName is null ? null : _savedScans.Acquire(referenceName);
            var progress = ProgressFor(generation);
            result = options.Kind == MemoryValueKind.Custom || options.Kind == MemoryValueKind.AllTypes && options.IncludeCustomTypes
                ? await _addressTable.ScanCustomValuesToDiskAsync(_session, options, first ? null : previous, reference, progress: progress, token: token)
                : await Task.Run(() => first ? _session.ScanValuesToDisk(options, progress: progress, token: token)
                : reference is null ? _session.RefineDiskValues(previous!, options, progress: progress, token: token)
                : _session.RefineDiskValuesAgainst(previous!, reference, options, progress: progress, token: token), token);
            var page = await Task.Run(() => result.ReadPage(0, ScanPageSize, token), token);
            if (generation != _scanGeneration || token.IsCancellationRequested) return true;
            if (first) _savedScans.SetFirst(result);
            _pageCancellation?.Cancel(); _pageCancellation = null; IsScanPageLoading = false;
            _undoDiskScan?.Dispose(); _undoDiskScan = _diskScan; _diskScan = result; result = null;
            _undoSnapshot = Results.ToArray(); _undoHasSearched = HasSearched; _undoTruncated = IsResultTruncated; _undoScanScope = _scanScope; _undoPageOffset = _pageOffset;
            _undoPageHistory = _pageHistory.ToArray(); _pageHistory.Clear();
            _undoComparisonText = ScanComparisonText;
            _resultSigned = _tableSettings?.Current.ShowValuesAsSigned ?? false;
            ScanComparisonText = first ? "比较值：首次扫描时的值" : referenceName is null ? "比较值：上次扫描时的值" :
                referenceName == SavedScanCatalog.FirstName ? "比较值：首次扫描时的值" : $"比较值：基线“{referenceName}”";
            _scanScope = new(options);
            _resultTargetClosing = false;
            _pageOffset = 0; DisplayScanPage(page); ResultCount = _diskScan.Count;
            HasSearched = true; IsNextScanAvailable = ResultCount > 0 || _diskScan is { IsRawSnapshot: true, StorageBytes: > 32 }; IsResultTruncated = false;
            ScanProgressText = "";
            StatusText = $"{(first ? "首次扫描完成" : "再次扫描完成")}，共 {ResultCount:N0} 项；完整基线已保存，当前显示 {Results.Count:N0} 项。";
            RefreshSavedScanChoices(); NotifyScanPages(); return true;
        }
        finally { result?.Dispose(); }
    }
}
