using DogeDebugger.Core.Modules;
using DogeDebugger.Core.Process;
using DogeDebugger.Core.Scripting.AutoAssembler;
using DogeDebugger.Core.Shortcuts;

namespace DogeDebugger.Core.Search;

public sealed record AddressTableNode(CheatTableEntry Entry, IReadOnlyList<AddressTableNode> Children);
public sealed record AddressTableSnapshot(IReadOnlyDictionary<CheatTableEntry, MemoryRecordSnapshot> Records,
    IReadOnlyList<AddressTableNode> Roots, long Revision)
{
    public AddressTableSelection Selection { get; init; } = new([], null, 0, 0);
}

/// <summary>
/// Serializes refresh, script activation, writes and freeze operations. An opened
/// target generation invalidates every prior activation before the next write.
/// </summary>
public sealed partial class AddressTableRuntime : IAsyncDisposable
{
    private readonly TargetProcess _target;
    private readonly CancellationTokenSource _freezeStop = new();
    private readonly Task _freezeLoop;
    private readonly PeriodicTimer _pollTimer;
    private TimeSpan _freezeInterval;
    private long _lastFreezeTimestamp;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<CheatTableEntry, MemoryRecordRuntime> _records = [];
    private TargetProcess _boundTarget = new();
    private AutoAssemblerSymbolResolver? _symbols;
    private AddressExpressionResolver? _addresses;
    private long _generation;
    private long _boundGeneration = -1;
    private bool _disposed;
    public bool IsDisposed => Volatile.Read(ref _disposed);
    private long _revision;
    private readonly Dictionary<string, string> _tableSymbols = new(StringComparer.OrdinalIgnoreCase);
    public CheatTableDocument Document { get; private set; } = new();

    public AddressTableRuntime(TargetProcess target, TimeSpan? freezeInterval = null)
        : this(target, new WindowsHotkeyKeySource(), TimeProvider.System, freezeInterval) { }

    public AddressTableRuntime(TargetProcess target, IHotkeyKeySource keySource, TimeProvider clock, TimeSpan? freezeInterval = null)
    {
        _target = target;
        _keySource = keySource;
        _clock = clock;
        TimeSpan interval = freezeInterval ?? TimeSpan.FromMilliseconds(10);
        if (interval < TimeSpan.FromMilliseconds(1) || interval > TimeSpan.FromMinutes(1))
            throw new ArgumentOutOfRangeException(nameof(freezeInterval));
        _freezeInterval = interval;
        _lastFreezeTimestamp = clock.GetTimestamp();
        _pollTimer = new(TimeSpan.FromMilliseconds(Math.Min(10, interval.TotalMilliseconds)));
        target.Opened += OnOpened;
        target.Closed += OnClosed;
        _freezeLoop = Task.Run(FreezeLoopAsync);
    }

    public Task<AddressTableSnapshot> RefreshAsync(CancellationToken token = default) => RunAsync(Refresh, token);
    public Task<AddressTableSnapshot> ReadValuesAsync(CancellationToken token = default) => RunAsync(() => Refresh(false), token);
    public Task<AddressTableSnapshot> ReplaceFilesAsync(CheatTableDocument source, CancellationToken token = default) => RunAsync(() =>
    {
        if (source.SourceDocumentIdentity is { } origin && (origin != Document.DocumentIdentity || source.SourceFilesRevision != Document.FilesRevision))
            throw new InvalidOperationException("表内文件已在编辑期间发生变化，请重新打开附件窗口后再保存。");
        Document.CopyFilesFrom(source);
        return Snapshot();
    }, token);
    public Task<AddressTableSnapshot> ReinterpretAddressesAsync(CancellationToken token = default) => RunAsync(() =>
    {
        _symbols?.InvalidateModules();
        _addresses?.RequestFullRefresh();
        return Refresh(false);
    }, token);
    public Task<AddressTableSnapshot> SetFreezeIntervalAsync(TimeSpan interval, CancellationToken token = default) => RunAsync(() =>
    {
        if (interval < TimeSpan.FromMilliseconds(1) || interval > TimeSpan.FromMinutes(1))
            throw new ArgumentOutOfRangeException(nameof(interval));
        _freezeInterval = interval;
        _lastFreezeTimestamp = _clock.GetTimestamp();
        _pollTimer.Period = TimeSpan.FromMilliseconds(Math.Min(10, interval.TotalMilliseconds));
        return Snapshot();
    }, token);
    public Task<AddressTableSnapshot> DeactivateAsync(CancellationToken token = default) => RunAsync(() =>
    {
        DeactivateAll();
        return Refresh(false);
    }, token);
    public Task<AddressTableSnapshot> AppendAsync(CheatTableDocument document, CancellationToken token = default) => RunAsync(() =>
    {
        Document.Append(document);
        IndexTableSymbols();
        RebuildHotkeys();
        return Refresh(false);
    }, token);
    public Task<AddressTableSnapshot> AddAsync(CheatTableEntry entry, CancellationToken token = default) => RunAsync(() =>
        AddCore(entry, null), token);
    public Task<AddressTableSnapshot> AddChildAsync(CheatTableEntry parent, CheatTableEntry entry, CancellationToken token = default) => RunAsync(() =>
    {
        RequireEntry(parent);
        return AddCore(entry, parent);
    }, token);

    private AddressTableSnapshot AddCore(CheatTableEntry entry, CheatTableEntry? parent)
    {
        var incoming = Descendants(entry).ToArray();
        HashSet<int> ids = Document.EnumerateEntries().Where(e => e.Id.HasValue).Select(e => e.Id!.Value).ToHashSet();
        foreach (var node in incoming)
        {
            if (node.Id is int id && !ids.Add(id)) throw new InvalidOperationException($"Duplicate CheatEntry ID: {id}.");
        }
        foreach (var node in incoming.Where(e => e.Id is null))
        {
            int next = 0;
            while (ids.Contains(next)) next = checked(next + 1);
            node.Id = next;
            ids.Add(next);
        }
        (parent?.Children ?? Document.Entries).Add(entry);
        RebuildHotkeys();
        return Refresh(false);
    }
    public Task<AddressTableSnapshot> UpdateAsync(CheatTableEntry entry, CheatTableEntry replacement, CancellationToken token = default) => RunAsync(() =>
    {
        RequireEntry(entry);
        if (_luaEditDepths.GetValueOrDefault(entry) > 0) throw new InvalidOperationException("This record is being edited by Lua; wait for endEdit.");
        List<CheatTableEntry> siblings = Document.Entries.Contains(entry) ? Document.Entries
            : Document.EnumerateEntries().First(e => e.Children.Contains(entry)).Children;
        if (GetRecord(entry).Active) RequireInactive(GetRecord(entry).SetActive(false));
        ReleaseHotkeys(entry);
        if (!ReferenceEquals(entry, replacement))
        { replacement.Children.Clear(); replacement.Children.AddRange(entry.Children); }
        replacement.Id = entry.Id;
        siblings[siblings.IndexOf(entry)] = replacement;
        TransferSelection(entry, replacement);
        _records.Remove(entry); _addresses!.Forget(entry);
        _addresses.MemoryRecords?.Transfer(entry, replacement);
        RebuildHotkeys();
        return Refresh(false);
    }, token);
    public Task<AddressTableSnapshot> LoadAsync(CheatTableDocument document, CancellationToken token = default) => RunAsync(() =>
    {
        if (ReferenceEquals(document, Document)) return Refresh(false);
        var old = Document.EnumerateEntries().ToArray();
        var failures = DestroyRecords(old, () => Document.Entries.Clear(), wholeTable: true);
        DuringLuaTeardown(() => _addresses?.Clear());
        _luaEditDepths.Clear();
        Document = document;
        IndexTableSymbols();
        _symbols?.InvalidateModules();
        RebuildHotkeys();
        ReportDestructionFailures(old.Length, failures);
        return Refresh(false);
    }, token);

    public Task<AddressTableSnapshot> SetActiveAsync(CheatTableEntry entry, bool active, CancellationToken token = default) => RunAsync(() =>
    {
        RequireEntry(entry);
        var current = Refresh(false);
        ApplyActivation(entry, active, current.Records);
        return Snapshot();
    }, token);

    public Task<AddressTableSnapshot> SetFreezeModeAsync(CheatTableEntry entry, MemoryFreezeMode mode,
        CancellationToken token = default) => RunAsync(() =>
    {
        RequireEntry(entry);
        GetRecord(entry).SetFreezeMode(mode);
        return Snapshot();
    }, token);

    public Task<AddressTableSnapshot> WriteAsync(CheatTableEntry entry, string value, CancellationToken token = default) => RunAsync(() =>
    {
        RequireEntry(entry);
        if (_luaEditDepths.GetValueOrDefault(entry) > 0) throw new InvalidOperationException("This record is being edited by Lua; wait for endEdit.");
        var current = Refresh(false);
        WriteBranch(entry, value, current.Records);
        return Snapshot();
    }, token);

    private void WriteBranch(CheatTableEntry entry, string value, IReadOnlyDictionary<CheatTableEntry, MemoryRecordSnapshot> snapshots)
    {
        MemoryRecordRuntime runtime = GetRecord(entry);
        PreparedRecordValue prepared;
        try { prepared = runtime.PrepareInput(value); }
        catch (Exception exception) when (exception is FormatException or OverflowException or ArgumentException or NotSupportedException)
        { runtime.ReportError(exception.Message); return; }
        List<string> failures = [];
        if (entry.HasOption("moRecursiveSetValue"))
        {
            foreach (var child in entry.Children)
            {
                WriteBranch(child, prepared.Text, snapshots);
                if (GetRecord(child).Snapshot.Error is { } error) failures.Add($"{child.Description}: {error}");
            }
        }
        if (!entry.IsGroup) runtime.WritePrepared(value, prepared, ParentAddress(entry, snapshots));
        else
        {
            runtime.ClearError();
            runtime.Refresh(ParentAddress(entry, snapshots), false);
        }
        if (failures.Count > 0) runtime.ReportError(string.Join(Environment.NewLine, failures));
    }

    public Task<AddressTableSnapshot> UndoValueAsync(CheatTableEntry entry, CancellationToken token = default) => RunAsync(() =>
    {
        RequireEntry(entry);
        var current = Refresh(false);
        MemoryRecordRuntime record = GetRecord(entry);
        if (record.UndoValue is { Length: > 0 } previous) WriteBranch(entry, previous, current.Records);
        else record.ReportError("This record has no previous value to restore.");
        return Snapshot();
    }, token);

    public Task<AddressTableSnapshot> RemoveAsync(CheatTableEntry entry, CancellationToken token = default) => RunAsync(() =>
    {
        RequireEntry(entry);
        if (Descendants(entry).Any(item => _luaEditDepths.GetValueOrDefault(item) > 0)) throw new InvalidOperationException("This record or a child is being edited by Lua; wait for endEdit.");
        RemoveRecordCore(entry);
        return Refresh(false);
    }, token);

    private async Task<AddressTableSnapshot> RunAsync(Func<AddressTableSnapshot> work, CancellationToken token)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return await Task.Run(() => { BindTarget(); return work(); }, token).ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }

    public async Task<string> ExportAsync(CancellationToken token = default)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try { return await Task.Run(Document.Serialize, token).ConfigureAwait(false); }
        finally { _gate.Release(); }
    }

    private void RequireEntry(CheatTableEntry entry)
    {
        if (!Document.EnumerateEntries().Contains(entry))
            throw new InvalidOperationException("The address table entry has been removed or replaced.");
        entry.InheritedSigned = _defaultSigned;
    }

    private void BindTarget()
    {
        long generation = Volatile.Read(ref _generation);
        if (_boundGeneration == generation) return;
        _hotkeys.Clear(); // Never replay key-up writes against a new target generation.
        _heldValues.Clear();
        _registeredHotkeyEntries.Clear();
        _hotkeyErrors.Clear();
        _records.Clear();
        DuringLuaTeardown(() => _addresses?.Dispose());
        _luaEditDepths.Clear();
        _boundTarget.Dispose();
        _boundTarget = new TargetProcess();
        if (_target.IsOpen && !_boundTarget.Open(_target.ProcessId, _target.ProcessName, _target.FilePath))
            throw new InvalidOperationException("Cannot acquire the address table's target handle.");
        // A separate owned handle prevents a queued freeze from following a
        // mutable TargetProcess object into a different process during Open().
        _symbols = new AutoAssemblerSymbolResolver(_boundTarget, () => new ModuleCatalog().Enumerate(_boundTarget));
        HashSet<string> resolving = new(StringComparer.OrdinalIgnoreCase);
        ulong? Symbol(string name)
        {
            if (!_tableSymbols.TryGetValue(name, out string? expression))
                return _symbols.TryResolve(name, out ulong resolved) ? resolved : null;
            if (!resolving.Add(name)) throw new FormatException($"Circular user-defined symbol: {name}.");
            try { return _addresses!.TryResolve(expression, out ulong value, out _) ? value : null; }
            finally { resolving.Remove(name); }
        }
        _addresses = new AddressExpressionResolver(_boundTarget, _symbols.GetModules, Symbol, _clock)
        { TableDocument = () => Document, MemoryRecords = new(new(this)), Output = LuaOutput };
        _boundGeneration = generation;
        RebuildHotkeys();
    }

    private MemoryRecordRuntime GetRecord(CheatTableEntry entry)
    {
        entry.InheritedSigned = _defaultSigned;
        if (!_records.TryGetValue(entry, out var runtime))
        {
            runtime = new(_boundTarget, _addresses!, entry, new AutoAssemblerEngine(_boundTarget, _symbols!))
            { ValueLookup = ReadReferencedValue, ActivationCallback = (active, before, current) => _addresses!.InvokeRecordEvent(entry, active, before, current) };
            _records.Add(entry, runtime);
        }
        return runtime;
    }

    private static readonly HashSet<string> ReservedDescriptions = new(StringComparer.OrdinalIgnoreCase)
    { "BYTE", "WORD", "DWORD", "QWORD", "UINT64", "CHAR", "SHORT", "LONG", "LONGLONG", "INT64", "INT", "FLOAT", "DOUBLE", "DOUBLE32L", "DOUBLE32H" };

    private MemoryRecordValueReference? ReadReferencedValue(string description)
    {
        if (ReservedDescriptions.Contains(description)) return null;
        CheatTableEntry? selected = Document.EnumerateEntries().LastOrDefault(item => item.Description.Equals(description, StringComparison.OrdinalIgnoreCase));
        if (selected is null) return null;
        List<CheatTableEntry> path = [];
        bool Find(CheatTableEntry current)
        {
            path.Add(current);
            if (ReferenceEquals(current, selected)) return true;
            foreach (var child in current.Children) if (Find(child)) return true;
            path.RemoveAt(path.Count - 1);
            return false;
        }
        foreach (var root in Document.Entries) if (Find(root)) break;
        ulong? parent = null;
        foreach (var ancestor in path.Take(path.Count - 1))
            if (!InheritsParentAddress(ancestor)) parent = GetRecord(ancestor).Refresh(parent, false).Address;
        MemoryRecordSnapshot value = GetRecord(selected).Refresh(parent, false);
        if (value.Error is not null) throw new FormatException($"Referenced record '{description}': {value.Error}");
        return new(selected, value.Value);
    }

    private AddressTableSnapshot Refresh() => Refresh(true);
    private AddressTableSnapshot Refresh(bool applyFreeze)
    {
        foreach (var root in Document.Entries.ToArray()) if (Document.Entries.Contains(root)) RefreshBranch(root, null, applyFreeze);
        return Snapshot();
    }
    private void RefreshBranch(CheatTableEntry entry, ulong? parent, bool applyFreeze)
    {
        if (_boundGeneration != Volatile.Read(ref _generation)) return;
        var value = GetRecord(entry).Refresh(parent, applyFreeze);
        ulong? inherited = InheritsParentAddress(entry) ? parent : value.Address;
        foreach (var child in entry.Children.ToArray()) if (entry.Children.Contains(child)) RefreshBranch(child, inherited, applyFreeze);
    }
    private AddressTableSnapshot Snapshot()
    {
        static AddressTableNode Node(CheatTableEntry entry) => new(entry, entry.Children.Select(Node).ToArray());
        MemoryRecordSnapshot Display(CheatTableEntry entry, MemoryRecordRuntime record)
        {
            var list = MemoryRecordDropDown.Resolve(Document, entry);
            return record.Snapshot with { DisplayValue = list.Format(record.Snapshot.Value), IsBeingEdited = _luaEditDepths.GetValueOrDefault(entry) > 0,
                Error = record.Snapshot.Error ?? list.Error ?? _hotkeyErrors.GetValueOrDefault(entry) };
        }
        return new(_records.ToDictionary(pair => pair.Key, pair => Display(pair.Key, pair.Value)), Document.Entries.Select(Node).ToArray(), ++_revision)
        { Selection = SelectionSnapshot() };
    }

    private void IndexTableSymbols()
    {
        _tableSymbols.Clear();
        foreach (var symbol in Document.Metadata.Where(n => n.Name == "UserdefinedSymbols").SelectMany(n => n.Elements("SymbolEntry")))
        {
            string? name = (string?)symbol.Element("Name");
            string? expression = (string?)symbol.Element("Address");
            if (!string.IsNullOrEmpty(name) && !string.IsNullOrEmpty(expression)) _tableSymbols[name] = expression;
        }
    }

    private async Task FreezeLoopAsync()
    {
        try
        {
            while (await _pollTimer.WaitForNextTickAsync(_freezeStop.Token).ConfigureAwait(false))
            {
                await _gate.WaitAsync(_freezeStop.Token).ConfigureAwait(false);
                try
                {
                    if (_boundGeneration != Volatile.Read(ref _generation)) continue;
                    PollHotkeys();
                    long now = _clock.GetTimestamp();
                    if (_clock.GetElapsedTime(_lastFreezeTimestamp, now) < _freezeInterval) continue;
                    _lastFreezeTimestamp = now;
                    if (!_records.Values.Any(record => record.Active && !record.Entry.IsScript && !record.Entry.IsGroup)) continue;
                    HashSet<CheatTableEntry> activeBranches = [];
                    bool Collect(CheatTableEntry entry)
                    {
                        bool active = _records.TryGetValue(entry, out var record) && record.Active && !entry.IsScript && !entry.IsGroup;
                        foreach (var child in entry.Children) active |= Collect(child);
                        if (active) activeBranches.Add(entry);
                        return active;
                    }
                    foreach (var root in Document.Entries) Collect(root);
                    foreach (var root in Document.Entries.ToArray()) if (Document.Entries.Contains(root)) FreezeBranch(root, null, activeBranches);
                }
                finally { _gate.Release(); }
            }
        }
        catch (OperationCanceledException) when (_freezeStop.IsCancellationRequested) { }
    }

    private void FreezeBranch(CheatTableEntry entry, ulong? inherited, HashSet<CheatTableEntry> activeBranches)
    {
        if (_boundGeneration != Volatile.Read(ref _generation) || !activeBranches.Contains(entry)) return;
        var runtime = GetRecord(entry);
        ulong? address = runtime.Active && !entry.IsGroup && !entry.IsScript
            ? runtime.Refresh(inherited).Address
            : InheritsParentAddress(entry) ? inherited : runtime.ResolveAddress(inherited);
        foreach (var child in entry.Children.ToArray()) if (entry.Children.Contains(child)) FreezeBranch(child, address, activeBranches);
    }

    private void ApplyActivation(CheatTableEntry entry, bool active, IReadOnlyDictionary<CheatTableEntry, MemoryRecordSnapshot> snapshots)
    {
        var result = GetRecord(entry).SetActive(active, ParentAddress(entry, snapshots));
        if (result.Error is not null || result.Active != active) return;
        if (entry.HasOption(active ? "moActivateChildrenAsWell" : "moDeactivateChildrenAsWell") || entry.HasOption("moBindActivation"))
            foreach (var child in entry.Children) ApplyActivation(child, active, snapshots);
    }

    private ulong? ParentAddress(CheatTableEntry target, IReadOnlyDictionary<CheatTableEntry, MemoryRecordSnapshot> snapshots)
    {
        ulong? Find(CheatTableEntry current, ulong? inherited)
        {
            ulong? next = InheritsParentAddress(current) ? inherited : snapshots.GetValueOrDefault(current)?.Address;
            foreach (var child in current.Children)
            {
                if (ReferenceEquals(child, target)) return next;
                ulong? match = Find(child, next);
                if (match is not null) return match;
            }
            return null;
        }
        foreach (var root in Document.Entries)
        {
            var result = Find(root, null);
            if (result is not null) return result;
        }
        return null;
    }

    private static IEnumerable<CheatTableEntry> Descendants(CheatTableEntry entry)
    {
        yield return entry;
        foreach (var child in entry.Children)
            foreach (var descendant in Descendants(child)) yield return descendant;
    }

    private static bool InheritsParentAddress(CheatTableEntry entry) =>
        string.IsNullOrWhiteSpace(entry.AddressExpression) || entry.AddressExpression.Trim() == "0";
    private void DeactivateAll()
    {
        ReleaseHotkeys();
        foreach (var runtime in _records.Values.Reverse().Where(r => r.Active).ToArray())
        {
            var result = runtime.SetActive(false);
            RequireInactive(result);
        }
    }
    private void OnOpened(ITargetProcess process) => Interlocked.Increment(ref _generation);
    private void OnClosed() => Interlocked.Increment(ref _generation);

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        CancelRunningScript();
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed) return;
            BindTarget();
            var old = Document.EnumerateEntries().ToArray();
            var failures = DestroyRecords(old, () => Document.Entries.Clear(), wholeTable: true);
            if (failures.Count > 0) LuaOutput.Append(new MemoryRecordDestructionException(old.Length, failures).Message, true);
            _freezeStop.Cancel();
            _target.Opened -= OnOpened;
            _target.Closed -= OnClosed;
            DuringLuaTeardown(() => _addresses?.Dispose());
            _boundTarget.Dispose();
            _disposed = true;
            _pollTimer.Dispose();
        }
        finally { _gate.Release(); }
        await _freezeLoop.ConfigureAwait(false);
        _freezeStop.Dispose();
    }
}
