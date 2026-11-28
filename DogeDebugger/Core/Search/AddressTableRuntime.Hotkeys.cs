using DogeDebugger.Core.Shortcuts;

namespace DogeDebugger.Core.Search;

public sealed record MemoryRecordHotkeyFeedback(string RecordDescription, string Description, string CurrentValue,
    string HotkeyValue, string Sound, string? Speech)
{
    public CheatTableFile? TableFile { get; init; }
    public string ExpandedSpeech => Sound
        .Replace("{MRDescription}", RecordDescription, StringComparison.OrdinalIgnoreCase)
        .Replace("{Description}", Description, StringComparison.OrdinalIgnoreCase)
        .Replace("{MRValue}", CurrentValue, StringComparison.OrdinalIgnoreCase)
        .Replace("{Value}", HotkeyValue, StringComparison.OrdinalIgnoreCase);
}

public sealed partial class AddressTableRuntime
{
    private readonly IHotkeyKeySource _keySource;
    private readonly TimeProvider _clock;
    private readonly MemoryRecordHotkeyStateMachine _hotkeys = new();
    private readonly Dictionary<MemoryRecordHotkeyBinding, string> _heldValues = [];
    private readonly HashSet<CheatTableEntry> _registeredHotkeyEntries = [];
    private readonly Dictionary<CheatTableEntry, string> _hotkeyErrors = [];
    private volatile bool _hotkeysEnabled = true;
    public bool HotkeysEnabled { get => _hotkeysEnabled; set => _hotkeysEnabled = value; }
    public event Action<MemoryRecordHotkeyFeedback>? HotkeyFeedback;

    public Task<AddressTableSnapshot> PollHotkeysAsync(CancellationToken token = default) => RunAsync(() =>
    {
        PollHotkeys();
        return Snapshot();
    }, token);

    public Task<AddressTableSnapshot> AdjustValueAsync(CheatTableEntry entry, string delta, bool decrease, CancellationToken token = default) => RunAsync(() =>
    {
        RequireEntry(entry);
        var current = Refresh(false);
        AdjustValue(entry, delta, decrease, current.Records);
        return Snapshot();
    }, token);

    private void RebuildHotkeys()
    {
        CheatTableEntry[] entries = Document.EnumerateEntries().ToArray();
        HashSet<CheatTableEntry> live = entries.ToHashSet();
        foreach (var removed in _registeredHotkeyEntries.Where(entry => !live.Contains(entry)).ToArray())
            ReleaseHotkeys(removed);
        foreach (var entry in entries)
        {
            // Keep the state and captured key-down value of unchanged records.
            // Rebuilding everything here turns an unrelated add into a key-up.
            if (!_registeredHotkeyEntries.Add(entry)) continue;
            List<string> errors = [];
            foreach (var definition in entry.Hotkeys)
            {
                try { _hotkeys.Register(new(entry, definition)); }
                catch (Exception exception) when (exception is FormatException or OverflowException)
                {
                    errors.Add(exception.Message);
                }
            }
            if (errors.Count > 0) _hotkeyErrors[entry] = string.Join(Environment.NewLine, errors);
        }
    }

    private void ReleaseHotkeys(CheatTableEntry entry)
    {
        foreach (var transition in _hotkeys.RemoveWhere(binding => ReferenceEquals(binding.Entry, entry))) ExecuteHotkey(transition);
        _registeredHotkeyEntries.Remove(entry);
        _hotkeyErrors.Remove(entry);
    }

    private void ReleaseHotkeys()
    {
        foreach (var transition in _hotkeys.Clear()) ExecuteHotkey(transition);
        _heldValues.Clear();
        _registeredHotkeyEntries.Clear();
        _hotkeyErrors.Clear();
    }

    private void PollHotkeys()
    {
        if (!_boundTarget.IsOpen || _hotkeys.Bindings.Count == 0) return;
        var keys = _keySource.ReadDownKeys(_hotkeys.Bindings.SelectMany(binding => binding.Definition.Keys));
        long now = (long)(_clock.GetTimestamp() * (1000d / _clock.TimestampFrequency));
        foreach (var transition in _hotkeys.Poll(keys, now, _hotkeysEnabled)) ExecuteHotkey(transition);
    }

    private void ExecuteHotkey(MemoryRecordHotkeyTransition transition)
    {
        CheatTableEntry entry = transition.Binding.Entry;
        MemoryRecordHotkey key = transition.Binding.Definition;
        MemoryRecordRuntime runtime = GetRecord(entry);
        var current = Refresh(false);
        try
        {
            if (transition.Released)
            {
                if (key.Action is MemoryRecordHotkeyAction.Activate or MemoryRecordHotkeyAction.ToggleActivation or
                    MemoryRecordHotkeyAction.ToggleAllowIncrease or MemoryRecordHotkeyAction.ToggleAllowDecrease)
                    ApplyActivation(entry, false, current.Records);
                else if (key.Action == MemoryRecordHotkeyAction.SetValue && _heldValues.Remove(transition.Binding, out string? restore))
                    WriteBranch(entry, restore, current.Records);
                return;
            }

            switch (key.Action)
            {
                case MemoryRecordHotkeyAction.ToggleAllowIncrease:
                case MemoryRecordHotkeyAction.ToggleAllowDecrease:
                    if (runtime.SetFreezeMode(key.Action == MemoryRecordHotkeyAction.ToggleAllowIncrease
                            ? MemoryFreezeMode.AllowIncrease : MemoryFreezeMode.AllowDecrease).Error is not null) return;
                    ApplyActivation(entry, !runtime.Active, current.Records);
                    break;
                case MemoryRecordHotkeyAction.ToggleActivation:
                    ApplyActivation(entry, !runtime.Active, current.Records);
                    break;
                case MemoryRecordHotkeyAction.Activate:
                    ApplyActivation(entry, true, current.Records);
                    break;
                case MemoryRecordHotkeyAction.Deactivate:
                    ApplyActivation(entry, false, current.Records);
                    break;
                case MemoryRecordHotkeyAction.SetValue:
                    if (runtime.Snapshot.Error is not null) return;
                    if (key.OnlyWhileDown) _heldValues.TryAdd(transition.Binding, runtime.Snapshot.Value);
                    WriteBranch(entry, key.Value, current.Records);
                    break;
                case MemoryRecordHotkeyAction.IncreaseValue:
                case MemoryRecordHotkeyAction.DecreaseValue:
                    AdjustValue(entry, key.Value, key.Action == MemoryRecordHotkeyAction.DecreaseValue, current.Records);
                    break;
            }

            if (runtime.Snapshot.Error is not null) return;
            bool deactivate = key.Action == MemoryRecordHotkeyAction.Deactivate ||
                key.Action is MemoryRecordHotkeyAction.ToggleActivation or MemoryRecordHotkeyAction.ToggleAllowIncrease or MemoryRecordHotkeyAction.ToggleAllowDecrease && !runtime.Active;
            string sound = deactivate ? key.DeactivateSound : key.ActivateSound;
            if (sound.Length > 0)
                HotkeyFeedback?.Invoke(new(entry.Description, key.Description, runtime.Snapshot.Value, key.Value,
                    sound, deactivate ? key.DeactivateSpeech : key.ActivateSpeech)
                    { TableFile = Document.FindFile(sound) });
        }
        catch (Exception exception) when (exception is FormatException or OverflowException or ArgumentException or NotSupportedException)
        {
            runtime.ReportError(exception.Message);
        }
    }

    private void AdjustValue(CheatTableEntry entry, string delta, bool decrease, IReadOnlyDictionary<CheatTableEntry, MemoryRecordSnapshot> snapshots)
    {
        var runtime = GetRecord(entry);
        try
        {
            string value = MemoryRecordValueCodec.AdjustNumeric(entry, runtime.Snapshot.Value, delta, decrease);
            WriteBranch(entry, value, snapshots);
        }
        catch (Exception exception) when (exception is FormatException or OverflowException or ArgumentException or NotSupportedException)
        {
            runtime.ReportError(exception.Message);
        }
    }
}
