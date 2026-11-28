namespace DogeDebugger.Core.Search;

public sealed record AddressTableSelection(IReadOnlyList<CheatTableEntry> Entries, CheatTableEntry? Focused,
    long Revision, long AcknowledgedRequest)
{
    public bool RevealFocus { get; init; }
}
public sealed record AddressTableBatchIssue(CheatTableEntry Entry, string Error, bool Completed = false);
public sealed record AddressTableBatchResult(AddressTableSnapshot Snapshot, int AffectedCount, IReadOnlyList<AddressTableBatchIssue> Issues);

public sealed partial class AddressTableRuntime
{
    private readonly HashSet<CheatTableEntry> _selection = [];
    private CheatTableEntry? _selectionFocus;
    private long _selectionRevision, _selectionRequest;
    private bool _revealSelectionFocus;
    public Task<AddressTableSnapshot> SetSelectionAsync(IEnumerable<CheatTableEntry> entries, CheatTableEntry? focused = null,
        long request = 0, CancellationToken token = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(request);
        CheatTableEntry[] proposed = entries.Distinct().ToArray();
        return RunAsync(() =>
        {
            if (request != 0 && request <= _selectionRequest) return Snapshot();
            SetSelectionCore(proposed, focused);
            _selectionRequest = Math.Max(_selectionRequest, request);
            return Snapshot();
        }, token);
    }
    private void SetSelectionCore(IEnumerable<CheatTableEntry> entries, CheatTableEntry? focused, bool reveal = false)
    {
        HashSet<CheatTableEntry> live = Document.EnumerateEntries().ToHashSet();
        HashSet<CheatTableEntry> selected = entries.Where(live.Contains).ToHashSet();
        CheatTableEntry? focus = focused is not null && selected.Contains(focused) ? focused
            : Document.EnumerateEntries().LastOrDefault(selected.Contains);
        if (!_selection.SetEquals(selected) || !ReferenceEquals(_selectionFocus, focus) || reveal)
        { _selection.Clear(); _selection.UnionWith(selected); _selectionFocus = focus; _selectionRevision++; _revealSelectionFocus = reveal; }
    }
    private AddressTableSelection SelectionSnapshot()
    {
        SetSelectionCore(_selection, _selectionFocus);
        return new(Document.EnumerateEntries().Where(_selection.Contains).ToArray(), _selectionFocus, _selectionRevision, _selectionRequest)
        { RevealFocus = _revealSelectionFocus };
    }
    internal CheatTableEntry? LuaSelectedRecord => SelectionSnapshot().Focused;
    internal bool LuaIsSelected(CheatTableEntry entry) => _selection.Contains(entry);
    internal void LuaSelectRecord(CheatTableEntry? entry)
    {
        if (entry is not null) RequireEntry(entry);
        SetSelectionCore(entry is null ? [] : [entry], entry, reveal: entry is not null);
    }
    private void TransferSelection(CheatTableEntry previous, CheatTableEntry replacement)
    {
        if (_selection.Remove(previous)) { _selection.Add(replacement); _selectionRevision++; }
        if (ReferenceEquals(_selectionFocus, previous)) _selectionFocus = replacement;
    }
    private CheatTableEntry[] OrderBatch(IEnumerable<CheatTableEntry> entries)
    {
        var requested = entries.ToHashSet();
        var live = Document.EnumerateEntries().ToArray();
        // Removed objects are retained at the end so their failure is visible.
        return live.Where(requested.Contains).Concat(requested.Except(live)).ToArray();
    }
    private async Task<AddressTableBatchResult> BatchAsync(CheatTableEntry[] entries, Func<CheatTableEntry, int> action,
        CancellationToken token)
    {
        List<AddressTableBatchIssue> issues = [];
        int affected = 0;
        var snapshot = await RunAsync(() =>
        {
            foreach (var entry in OrderBatch(entries))
            {
                token.ThrowIfCancellationRequested();
                try { RequireEntry(entry); affected += action(entry); }
                catch (MemoryRecordDestructionException exception)
                { affected += exception.RemovedCount; issues.Add(new(entry, exception.Message, true)); }
                catch (Exception exception) when (exception is FormatException or InvalidOperationException or ArgumentException or OverflowException or NotSupportedException)
                { issues.Add(new(entry, exception.Message)); }
            }
            return Refresh(false);
        }, token);
        return new(snapshot, affected, issues);
    }
    public Task<AddressTableBatchResult> WriteManyAsync(IEnumerable<CheatTableEntry> entries, string value, CancellationToken token = default)
        => BatchAsync(entries.Distinct().ToArray(), entry =>
        {
            if (_luaEditDepths.GetValueOrDefault(entry) > 0) throw new InvalidOperationException("This record is being edited by Lua; wait for endEdit.");
            LuaWriteRecord(entry, value);
            RequireSuccess(GetRecord(entry).Snapshot);
            return 1;
        }, token);
    public Task<AddressTableBatchResult> SetActiveManyAsync(IEnumerable<CheatTableEntry> entries, bool active,
        MemoryFreezeMode? mode = null, CancellationToken token = default)
        => BatchAsync(entries.Distinct().ToArray(), entry =>
        {
            if (active && mode.HasValue) RequireSuccess(GetRecord(entry).SetFreezeMode(mode.Value));
            LuaActivateRecord(entry, active);
            var result = GetRecord(entry).Snapshot;
            RequireSuccess(result);
            if (result.Active != active) throw new InvalidOperationException("A callback prevented the requested activation change.");
            return 1;
        }, token);
    public Task<AddressTableBatchResult> UndoManyAsync(IEnumerable<CheatTableEntry> entries, CancellationToken token = default)
        => BatchAsync(entries.Distinct().ToArray(), entry =>
        {
            if (_luaEditDepths.GetValueOrDefault(entry) > 0) throw new InvalidOperationException("This record is being edited by Lua; wait for endEdit.");
            string previous = GetRecord(entry).UndoValue ?? throw new InvalidOperationException("This record has no previous value to restore.");
            LuaWriteRecord(entry, previous);
            return 1;
        }, token);
    public async Task<AddressTableBatchResult> RemoveManyAsync(IEnumerable<CheatTableEntry> entries, CancellationToken token = default)
    {
        CheatTableEntry[] requested = entries.Distinct().ToArray();
        List<AddressTableBatchIssue> issues = []; int affected = 0;
        var snapshot = await RunAsync(() =>
        {
            var all = Document.EnumerateEntries().ToArray();
            int anchor = Array.IndexOf(all, _selectionFocus);
            HashSet<CheatTableEntry> processed = [];
            foreach (var entry in OrderBatch(requested))
            {
                if (processed.Contains(entry)) continue;
                var subtree = Descendants(entry).ToArray();
                processed.UnionWith(subtree);
                token.ThrowIfCancellationRequested();
                try
                {
                    RequireEntry(entry);
                    if (subtree.Any(item => _luaEditDepths.GetValueOrDefault(item) > 0))
                        throw new InvalidOperationException("This record or a child is being edited by Lua; wait for endEdit.");
                    RemoveRecordCore(entry); affected += subtree.Length;
                }
                catch (MemoryRecordDestructionException exception)
                { affected += exception.RemovedCount; issues.Add(new(entry, exception.Message, true)); }
                catch (Exception exception) when (exception is InvalidOperationException or FormatException or ArgumentException)
                { issues.Add(new(entry, exception.Message)); }
            }
            SelectionSnapshot();
            if (_selection.Count == 0 && affected > 0)
            {
                var remaining = Document.EnumerateEntries().ToArray();
                if (remaining.Length > 0) LuaSelectRecord(remaining[Math.Clamp(anchor, 0, remaining.Length - 1)]);
            }
            return Refresh(false);
        }, token);
        return new(snapshot, affected, issues);
    }
}
