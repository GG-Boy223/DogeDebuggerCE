namespace DogeDebugger.Core.Search;

public sealed class MemoryRecordDestructionException(int removedCount, IReadOnlyList<string> failures)
    : InvalidOperationException($"已完成 {removedCount} 个条目的销毁，但回调发生错误：{string.Join("; ", failures)}")
{
    public int RemovedCount { get; } = removedCount;
    public IReadOnlyList<string> Failures { get; } = failures;
}

public sealed partial class AddressTableRuntime
{
    private readonly HashSet<CheatTableEntry> _destructionReserved = [];
    private readonly HashSet<CheatTableEntry> _destroyingRecords = [];
    private readonly HashSet<CheatTableEntry> _destroyNotified = [];
    private bool _destroyingWholeTable;
    private void DuringLuaTeardown(Action action)
    {
        bool previous = _destroyingWholeTable; _destroyingWholeTable = true;
        try { action(); }
        finally { _destroyingWholeTable = previous; }
    }

    // Resolve the complete set and deactivate before removing any runtime or
    // callback. A veto leaves every entry reachable and the worker running.
    private List<string> DestroyRecords(CheatTableEntry[] nodes, Action detach, bool wholeTable = false, Action? validateAfterDeactivate = null)
    {
        if (nodes.Any(item => _destructionReserved.Contains(item) || _luaRecordOperations.Contains(item) ||
            _luaRecordReads.Contains(item) || _addresses!.IsEvaluating(item) || GetRecord(item).IsChangingActivation || GetRecord(item).IsConvertingCustom))
            throw new InvalidOperationException("Cannot delete a record while evaluating, activating or destroying it.");
        foreach (var entry in nodes) _destructionReserved.Add(entry);
        bool previousWhole = _destroyingWholeTable;
        _destroyingWholeTable |= wholeTable;
        try
        {
            foreach (var entry in nodes.Reverse())
                if (GetRecord(entry).Active) RequireInactive(GetRecord(entry).SetActive(false));
            if (nodes.Any(entry => GetRecord(entry).Active))
                throw new InvalidOperationException("A callback reactivated a record during deactivation; deletion has been cancelled.");
            validateAfterDeactivate?.Invoke();
            foreach (var entry in nodes) _destroyingRecords.Add(entry);
            List<string> failures = [];
            // CE invokes the parent callback while its children still exist.
            foreach (var entry in nodes)
            {
                _destroyNotified.Add(entry);
                try { _addresses!.InvokeRecordDestroy(entry); }
                catch (Exception exception) when (exception is FormatException or InvalidOperationException or ArgumentException)
                { failures.Add($"{entry.Description}: {exception.Message}"); }
            }
            foreach (var entry in nodes.Reverse())
            {
                ReleaseHotkeys(entry);
                _records.Remove(entry); _luaEditDepths.Remove(entry);
                _addresses!.Forget(entry); _addresses.ForgetRecordCallbacks(entry);
            }
            detach(); RebuildHotkeys();
            return failures;
        }
        finally
        {
            foreach (var entry in nodes)
            { _destructionReserved.Remove(entry); _destroyingRecords.Remove(entry); _destroyNotified.Remove(entry); }
            _destroyingWholeTable = previousWhole;
        }
    }
    private static void ReportDestructionFailures(int count, List<string> failures)
    {
        if (failures.Count > 0) throw new MemoryRecordDestructionException(count, failures);
    }
    private void RemoveRecordCore(CheatTableEntry entry)
    {
        RequireEntry(entry);
        var nodes = Descendants(entry).ToArray();
        List<CheatTableEntry> siblings = LuaParent(entry)?.Children ?? Document.Entries;
        var failures = DestroyRecords(nodes, () => siblings.Remove(entry));
        ReportDestructionFailures(nodes.Length, failures);
    }
}
