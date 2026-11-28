using DogeDebugger.Debugger.Scripting;

namespace DogeDebugger.Core.Search;

public sealed partial class AddressTableRuntime
{
    public DogeDebugger.Core.Scripting.LuaOutputJournal LuaOutput { get; } = new();
    private readonly object _luaCancellationSync = new();
    private CancellationTokenSource? _runningScript;
    private void CancelRunningScript()
    { lock (_luaCancellationSync) _runningScript?.Cancel(); }
    public async Task<LuaScriptExecutionResult> ExecuteTableScriptAsync(string source, CancellationToken token = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            using CancellationTokenSource execution = CancellationTokenSource.CreateLinkedTokenSource(token, _freezeStop.Token);
            lock (_luaCancellationSync) _runningScript = execution;
            try { return await Task.Run(() =>
            {
                BindTarget();
                return _addresses!.ExecuteTableScript(source, execution.Token);
            }, execution.Token).ConfigureAwait(false); }
            finally { lock (_luaCancellationSync) _runningScript = null; }
        }
        finally { _gate.Release(); }
    }
    public async Task<CheatTableDocument> CloneDocumentAsync(CancellationToken token = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return await Task.Run(() =>
            {
                var copy = Document.Clone();
                copy.TrackFileEditSource(Document.DocumentIdentity, Document.FilesRevision);
                return copy;
            }, token).ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }
    public async Task SaveTableScriptAsync(string source, CancellationToken token = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try { ObjectDisposedException.ThrowIf(_disposed, this); Document.SetLuaScript(source); }
        finally { _gate.Release(); }
    }
}
