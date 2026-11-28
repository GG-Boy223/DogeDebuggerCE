namespace DogeDebugger.Core.Search;

public sealed partial class AddressTableRuntime
{
    /// <summary>Refreshes a visible result batch using the table's owned process handle and serialized Lua state.</summary>
    public Task<IReadOnlyList<ScanResultLiveValue>> ReadScanResultsAsync(Guid targetIdentity,
        IReadOnlyList<MemoryValueMatch> matches, CancellationToken token = default)
        => ReadScanResultsCoreAsync(targetIdentity, matches, null, token);
    public Task<IReadOnlyList<ScanResultLiveValue>> ReadScanResultPresentationAsync(Guid targetIdentity,
        IReadOnlyList<MemoryValueMatch> matches, MemoryResultDisplayFormat display, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(display);
        display.Validate();
        return ReadScanResultsCoreAsync(targetIdentity, matches, display, token);
    }
    private async Task<IReadOnlyList<ScanResultLiveValue>> ReadScanResultsCoreAsync(Guid targetIdentity,
        IReadOnlyList<MemoryValueMatch> matches, MemoryResultDisplayFormat? display, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(matches);
        if (matches.Count > 10000) throw new ArgumentOutOfRangeException(nameof(matches), "A display batch is limited to one result page.");
        var rows = matches.ToArray();
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            using var execution = CancellationTokenSource.CreateLinkedTokenSource(token, _freezeStop.Token);
            lock (_luaCancellationSync) _runningScript = execution;
            try
            {
                return await Task.Run(() =>
                {
                    void CheckTarget()
                    {
                        execution.Token.ThrowIfCancellationRequested();
                        if (!_target.IsOpen || _target.SessionIdentity != targetIdentity)
                            throw new InvalidOperationException("结果所属的目标会话已关闭或改变。");
                    }
                    CheckTarget(); BindTarget(); CheckTarget();
                    var types = new Dictionary<MemoryCustomScanFormat, MemoryCustomType>();
                    var errors = new Dictionary<MemoryCustomScanFormat, string>();
                    MemoryCustomType? overrideType = null; string? overrideError = null;
                    List<IDisposable> leases = [];
                    try
                    {
                        if (display?.CustomTypeOverride is { } selected)
                        {
                            try
                            {
                                overrideType = _addresses!.GetCustomType(selected.Name);
                                if (overrideType.Info != selected) throw new InvalidOperationException("所选显示类型已修改或移除，请重新选择显示类型。");
                                leases.Add(_addresses.PinCustomScan(overrideType, execution.Token));
                            }
                            catch (Exception exception) when (exception is FormatException or InvalidOperationException)
                            { overrideType = null; overrideError = exception.Message; }
                        }
                        foreach (var format in rows.Select(row => row.CustomFormat).OfType<MemoryCustomScanFormat>().Distinct())
                        {
                            CheckTarget();
                            try
                            {
                                var type = _addresses!.GetCustomType(format.Type.Name);
                                if (type.OwnerId != format.OwnerId || type.Info != format.Type)
                                    throw new InvalidOperationException("自定义类型的所属表或定义版本已改变，请开始新的搜索。");
                                leases.Add(_addresses.PinCustomScan(type, execution.Token)); types.Add(format, type);
                            }
                            catch (Exception exception) when (exception is FormatException or InvalidOperationException)
                            { errors.Add(format, exception.Message); }
                        }
                        var reader = new MemoryScanLiveReader(_boundTarget, format =>
                        {
                            CheckTarget();
                            return types.TryGetValue(format, out var type) ? type : throw new InvalidOperationException(errors[format]);
                        }, display, () => overrideType ?? throw new InvalidOperationException(overrideError ?? "没有选择自定义显示类型。"));
                        var values = reader.Read(rows, execution.Token);
                        CheckTarget(); return values;
                    }
                    finally { for (int i = leases.Count - 1; i >= 0; i--) leases[i].Dispose(); }
                }, execution.Token).ConfigureAwait(false);
            }
            finally { lock (_luaCancellationSync) _runningScript = null; }
        }
        finally { _gate.Release(); }
    }
}
