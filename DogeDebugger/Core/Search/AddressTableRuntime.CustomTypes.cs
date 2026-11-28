namespace DogeDebugger.Core.Search;

public sealed partial class AddressTableRuntime
{
    /// <summary>Custom callbacks execute under the owning table gate, using the normal session's owned scan handle and suspension path.</summary>
    public async Task<MemoryScanGeneration> ScanCustomValuesToDiskAsync(DogeDebugger.Debugger.Session.DebuggerSession session,
        MemoryValueScanOptions request, MemoryScanGeneration? previous = null, MemoryScanGeneration? reference = null,
        DiskScanSettings? settings = null, IProgress<MemoryScanProgress>? progress = null, CancellationToken token = default)
    {
        using var retained = previous?.Retain(); using var retainedReference = reference?.Retain();
        if (reference is not null && previous is null) throw new ArgumentException("A reference comparison requires previous candidates.");
        return await RunCustomScanAsync(session, request, (options, cancellation) => retained is null
            ? session.ScanValuesToDisk(options, settings, progress, cancellation)
            : retainedReference is null ? session.RefineDiskValues(retained, options, settings, progress, cancellation)
            : session.RefineDiskValuesAgainst(retained, retainedReference, options, settings, progress, cancellation), token).ConfigureAwait(false);
    }
    public Task<MemoryValueScanResult> ScanCustomValuesAsync(DogeDebugger.Debugger.Session.DebuggerSession session,
        MemoryValueScanOptions request, IReadOnlyList<MemoryValueMatch>? previous = null, CancellationToken token = default)
        => RunCustomScanAsync(session, request, (options, cancellation) => previous is null ? session.ScanValues(options, cancellation) : session.RefineValues(previous, options, cancellation), token);

    private async Task<T> RunCustomScanAsync<T>(DogeDebugger.Debugger.Session.DebuggerSession session, MemoryValueScanOptions request,
        Func<MemoryValueScanOptions, CancellationToken, T> scan, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(session); ArgumentNullException.ThrowIfNull(request);
        if (!ReferenceEquals(session.Target, _target)) throw new InvalidOperationException("Custom scan must use the address table's target session.");
        if (request.Kind != MemoryValueKind.Custom && !(request.Kind == MemoryValueKind.AllTypes && request.IncludeCustomTypes))
            throw new ArgumentException("Select Custom or AllTypes with custom types enabled.");
        var options = request.Snapshot();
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
                    execution.Token.ThrowIfCancellationRequested(); BindTarget();
                    var addresses = _addresses!;
                    var registered = options.Kind == MemoryValueKind.AllTypes ? addresses.GetCustomTypes() : [];
                    if (options.Kind == MemoryValueKind.AllTypes)
                        options.ResultDisplayByteSize = Math.Max(8, registered.Select(info => info.ByteSize).DefaultIfEmpty(8).Max());
                    var types = options.Kind == MemoryValueKind.Custom
                        ? new[] { addresses.GetCustomType(options.CustomTypeName) }
                        : registered.Where(info => info.Kind != MemoryCustomValueKind.String)
                            .Select(info => addresses.GetCustomType(info.Name)).ToArray();
                    if (options.Kind == MemoryValueKind.Custom) options.CustomTypeBinding = types[0];
                    else options.AllCustomTypeBindings = types;
                    // Nested pins restore the cancellation scope in reverse order,
                    // including partial acquisition failure and Lua cancellation.
                    List<IDisposable> leases = [];
                    try
                    {
                        foreach (var type in types) leases.Add(addresses.PinCustomScan(type, execution.Token));
                        return scan(options, execution.Token);
                    }
                    finally { for (int i = leases.Count - 1; i >= 0; i--) leases[i].Dispose(); }
                }, execution.Token).ConfigureAwait(false);
            }
            finally { lock (_luaCancellationSync) _runningScript = null; }
        }
        finally { _gate.Release(); }
    }
    public async Task<IReadOnlyList<MemoryCustomTypeInfo>> GetCustomTypesAsync(CancellationToken token = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return await Task.Run(() => { BindTarget(); return _addresses!.GetCustomTypes(); }, token).ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }
}
