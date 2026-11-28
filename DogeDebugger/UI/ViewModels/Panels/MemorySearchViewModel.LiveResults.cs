using System.Windows.Threading;
using DogeDebugger.Core.Search;

namespace DogeDebugger.UI.ViewModels.Panels;

public partial class MemorySearchViewModel
{
    private DispatcherTimer? _resultRefreshTimer;
    private object? _resultViewportOwner;
    private Func<IReadOnlyList<MemoryValueMatch>>? _visibleResults;
    private CancellationTokenSource? _resultRefreshCancellation;
    private Task? _resultRefreshTask;
    private long _resultDisplayRevision;
    private Guid _resultTargetIdentity;
    private bool _resultRefreshClosing;
    private bool _resultTargetClosing;

    public void RegisterResultViewport(object owner, Func<IReadOnlyList<MemoryValueMatch>> visibleResults)
    {
        ArgumentNullException.ThrowIfNull(owner); ArgumentNullException.ThrowIfNull(visibleResults);
        if (_addressTableDisposed || _resultRefreshClosing) return;
        if (ReferenceEquals(owner, _resultViewportOwner)) return;
        InvalidateLiveScanValues(); _resultViewportOwner = owner; _visibleResults = visibleResults;
        _resultRefreshTimer ??= new DispatcherTimer(DispatcherPriority.Background, _savedAddressRefreshTimer.Dispatcher);
        _resultRefreshTimer.Tick -= OnResultRefreshTick; _resultRefreshTimer.Tick += OnResultRefreshTick;
        UpdateResultRefreshInterval(); _resultRefreshTimer.Start();
        OnResultRefreshTick(null, EventArgs.Empty);
    }
    public void UnregisterResultViewport(object owner)
    {
        if (!ReferenceEquals(owner, _resultViewportOwner)) return;
        InvalidateLiveScanValues(); _visibleResults = null; _resultViewportOwner = null; _resultRefreshTimer?.Stop();
    }
    public void ResultViewportChanged(object owner)
    {
        if (!ReferenceEquals(owner, _resultViewportOwner)) return;
        InvalidateLiveScanValues(); OnResultRefreshTick(null, EventArgs.Empty);
    }
    private void UpdateResultRefreshInterval()
    {
        if (_resultRefreshTimer is null) return;
        var interval = TimeSpan.FromMilliseconds(_tableSettings?.Current.FoundResultsRefreshIntervalMs ?? 500);
        if (_resultRefreshTimer.Interval == interval) return;
        // A changed interval starts a new cadence. An already queued refresh
        // must not publish a late update immediately after a longer interval.
        InvalidateLiveScanValues(); _resultRefreshTimer.Stop(); _resultRefreshTimer.Interval = interval;
        if (_visibleResults is not null && !_resultRefreshClosing) _resultRefreshTimer.Start();
    }
    private void InvalidateLiveScanValues()
    { _resultDisplayRevision++; _resultRefreshCancellation?.Cancel(); }
    private async void OnResultRefreshTick(object? sender, EventArgs args)
    {
        // Only one queued/in-flight refresh per view; a slow converter cannot
        // accumulate timer work ahead of freeze or user commands.
        if (_resultRefreshTask is { IsCompleted: false } || _visibleResults is null || IsScanning || IsScanPageLoading ||
            _addressTableDisposed || _resultRefreshClosing || _resultTargetClosing || !_session.Target.IsOpen ||
            _session.Target.SessionIdentity != _resultTargetIdentity || !HasSearched || Results.Count == 0) return;
        var rows = _visibleResults().Where(Results.Contains).Distinct().ToArray();
        if (rows.Length == 0) return;
        _resultRefreshTask = RefreshLiveScanValuesCoreAsync(rows);
        await _resultRefreshTask;
    }
    private async Task RefreshLiveScanValuesCoreAsync(MemoryValueMatch[] rows)
    {
        var cancellation = new CancellationTokenSource(); _resultRefreshCancellation = cancellation;
        long revision = _resultDisplayRevision; Guid identity = _resultTargetIdentity;
        bool IsCurrent() => revision == _resultDisplayRevision && identity == _resultTargetIdentity &&
            _session.Target.IsOpen && _session.Target.SessionIdentity == identity && !_addressTableDisposed && !_resultRefreshClosing;
        try
        {
            var values = await _addressTable.ReadScanResultPresentationAsync(identity, rows, ResultDisplayFormat, cancellation.Token);
            if (!IsCurrent() || cancellation.IsCancellationRequested) return;
            foreach (var value in values) value.Source.ApplyLivePresentation(value);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception exception)
        {
            if (!IsCurrent()) return;
            foreach (var row in rows) row.ApplyLiveValue("???", exception.Message);
        }
        finally
        {
            if (ReferenceEquals(_resultRefreshCancellation, cancellation)) _resultRefreshCancellation = null;
            cancellation.Dispose();
        }
    }
    private async Task StopLiveScanValuesAsync()
    {
        _resultRefreshClosing = true; _resultRefreshTimer?.Stop(); InvalidateLiveScanValues();
        if (_resultRefreshTask is { } pending) await pending;
    }
}
