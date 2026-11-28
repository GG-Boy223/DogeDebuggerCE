using System.Globalization;
using System.Xml.Linq;

namespace DogeDebugger.Core.Search;

public enum MemoryRecordHotkeyAction
{
    ToggleActivation, ToggleAllowIncrease, ToggleAllowDecrease, Activate, Deactivate, SetValue, IncreaseValue, DecreaseValue
}

public enum MemoryRecordSoundMode { TableFile, Speech, EnglishSpeech }

public sealed class MemoryRecordHotkey
{
    private readonly XElement _xml;
    public MemoryRecordHotkey() : this(new XElement("Hotkey")) { }
    internal MemoryRecordHotkey(XElement xml) => _xml = new XElement(xml);
    public int? Id { get => (int?)_xml.Element("ID"); set => _xml.SetElementValue("ID", value); }
    public string Description { get => (string?)_xml.Element("Description") ?? ""; set => _xml.SetElementValue("Description", value); }
    public string Value { get => (string?)_xml.Element("Value") ?? ""; set => _xml.SetElementValue("Value", value); }
    public bool Enabled { get => (string?)_xml.Attribute("Active") != "0"; set => _xml.SetAttributeValue("Active", value ? null : "0"); }
    public bool OnlyWhileDown { get => (string?)_xml.Attribute("OnlyWhileDown") == "1"; set => _xml.SetAttributeValue("OnlyWhileDown", value ? "1" : null); }
    public MemoryRecordHotkeyAction Action
    {
        get => ((string?)_xml.Element("Action") ?? "Toggle Activation") switch
        {
            "Toggle Activation" => MemoryRecordHotkeyAction.ToggleActivation,
            "Toggle Activation Allow Increase" => MemoryRecordHotkeyAction.ToggleAllowIncrease,
            "Toggle Activation Allow Decrease" => MemoryRecordHotkeyAction.ToggleAllowDecrease,
            "Activate" => MemoryRecordHotkeyAction.Activate,
            "Deactivate" => MemoryRecordHotkeyAction.Deactivate,
            "Set Value" => MemoryRecordHotkeyAction.SetValue,
            "Increase Value" => MemoryRecordHotkeyAction.IncreaseValue,
            "Decrease Value" => MemoryRecordHotkeyAction.DecreaseValue,
            var action => throw new FormatException($"Unsupported memory-record hotkey action: {action}.")
        };
        set => _xml.SetElementValue("Action", value switch
        {
            MemoryRecordHotkeyAction.ToggleActivation => "Toggle Activation",
            MemoryRecordHotkeyAction.ToggleAllowIncrease => "Toggle Activation Allow Increase",
            MemoryRecordHotkeyAction.ToggleAllowDecrease => "Toggle Activation Allow Decrease",
            MemoryRecordHotkeyAction.Activate => "Activate",
            MemoryRecordHotkeyAction.Deactivate => "Deactivate",
            MemoryRecordHotkeyAction.SetValue => "Set Value",
            MemoryRecordHotkeyAction.IncreaseValue => "Increase Value",
            MemoryRecordHotkeyAction.DecreaseValue => "Decrease Value",
            _ => throw new ArgumentOutOfRangeException(nameof(value))
        });
    }
    public IReadOnlyList<int> Keys => _xml.Element("Keys")?.Elements("Key")
        .Select(e => int.Parse(e.Value, NumberStyles.Integer, CultureInfo.InvariantCulture)).TakeWhile(k => k != 0).ToArray() ?? [];
    public string KeysText
    {
        get => string.Join(" + ", Keys);
        set
        {
            int[] keys = value.Split(['+', ',', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(k => int.Parse(k, NumberStyles.Integer, CultureInfo.InvariantCulture)).ToArray();
            if (keys.Length is < 1 or > 5 || keys.Distinct().Count() != keys.Length || keys.Any(k => k is < 1 or > 254))
                throw new FormatException("A hotkey requires 1–5 distinct virtual-key codes in the range 1–254.");
            _xml.Element("Keys")?.Remove();
            _xml.Add(new XElement("Keys", keys.Select(k => new XElement("Key", k))));
        }
    }
    public string ActivateSound { get => (string?)_xml.Element("ActivateSound") ?? ""; set => _xml.SetElementValue("ActivateSound", value); }
    public string DeactivateSound { get => (string?)_xml.Element("DeactivateSound") ?? ""; set => _xml.SetElementValue("DeactivateSound", value); }
    public string? ActivateSpeech => (string?)_xml.Element("ActivateSound")?.Attribute("TTS");
    public string? DeactivateSpeech => (string?)_xml.Element("DeactivateSound")?.Attribute("TTS");
    public MemoryRecordSoundMode ActivateSoundMode { get => SoundMode("ActivateSound"); set => SetSoundMode("ActivateSound", value); }
    public MemoryRecordSoundMode DeactivateSoundMode { get => SoundMode("DeactivateSound"); set => SetSoundMode("DeactivateSound", value); }
    private MemoryRecordSoundMode SoundMode(string name) => (string?)_xml.Element(name)?.Attribute("TTS") switch
    {
        null => MemoryRecordSoundMode.TableFile, "EN" => MemoryRecordSoundMode.EnglishSpeech, _ => MemoryRecordSoundMode.Speech
    };
    private void SetSoundMode(string name, MemoryRecordSoundMode mode)
    {
        if (!Enum.IsDefined(mode)) throw new ArgumentOutOfRangeException(nameof(mode));
        XElement? node = _xml.Element(name);
        if (node is null) { node = new XElement(name); _xml.Add(node); }
        node.SetAttributeValue("TTS", mode == MemoryRecordSoundMode.TableFile ? null : mode == MemoryRecordSoundMode.EnglishSpeech ? "EN" : "");
    }
    public XElement ToXml() => new(_xml);

    public void Validate()
    {
        var keys = Keys;
        if (keys.Count is < 1 or > 5 || keys.Any(k => k is < 1 or > 254) || keys.Distinct().Count() != keys.Count)
            throw new FormatException("Invalid hotkey key combination.");
        _ = Action;
    }
}

public sealed record MemoryRecordHotkeyBinding(CheatTableEntry Entry, MemoryRecordHotkey Definition);
public readonly record struct MemoryRecordHotkeyTransition(MemoryRecordHotkeyBinding Binding, bool Released);

/// <summary>Pure monotonic-clock state machine; only registered key combinations are evaluated.</summary>
public sealed class MemoryRecordHotkeyStateMachine
{
    private sealed class KeyState { public long? LastActivation; public bool Held; }
    private readonly Dictionary<MemoryRecordHotkeyBinding, KeyState> _states = [];
    public IReadOnlyList<MemoryRecordHotkeyBinding> Bindings => _states.Keys.ToArray();
    public int RepeatDelayMilliseconds { get; set; } = 350;

    public void Register(MemoryRecordHotkeyBinding binding)
    {
        binding.Definition.Validate();
        _states.Add(binding, new KeyState());
    }

    public IReadOnlyList<MemoryRecordHotkeyTransition> Poll(IReadOnlySet<int> keysDown, long nowMilliseconds, bool enabled = true)
    {
        if (RepeatDelayMilliseconds < 1) throw new InvalidOperationException("Hotkey repeat delay must be positive.");
        List<MemoryRecordHotkeyTransition> result = [];
        var matching = _states.Where(pair => enabled && pair.Key.Definition.Enabled && pair.Key.Definition.Keys.All(keysDown.Contains)).ToArray();
        HashSet<MemoryRecordHotkeyBinding> down = matching.Select(pair => pair.Key).ToHashSet();
        foreach (var (binding, state) in _states)
        {
            if (down.Contains(binding)) continue;
            if (state.Held && binding.Definition.OnlyWhileDown) result.Add(new(binding, true));
            state.Held = false;
            state.LastActivation = null;
        }
        int longest = matching.Select(pair => pair.Key.Definition.Keys.Count).DefaultIfEmpty(0).Max();
        foreach (var (binding, state) in matching.Where(pair => pair.Key.Definition.Keys.Count == longest))
        {
            if (binding.Definition.OnlyWhileDown && state.Held) continue;
            if (state.LastActivation is long last && nowMilliseconds - last < RepeatDelayMilliseconds) continue;
            state.LastActivation = nowMilliseconds;
            state.Held = true;
            result.Add(new(binding, false));
        }
        return result;
    }
    public IReadOnlyList<MemoryRecordHotkeyTransition> Clear()
    {
        return RemoveWhere(_ => true);
    }

    public IReadOnlyList<MemoryRecordHotkeyTransition> RemoveWhere(Predicate<MemoryRecordHotkeyBinding> predicate)
    {
        List<MemoryRecordHotkeyTransition> releases = [];
        foreach (var (binding, state) in _states.Where(pair => predicate(pair.Key)).ToArray())
        {
            if (state.Held && binding.Definition.OnlyWhileDown) releases.Add(new(binding, true));
            _states.Remove(binding);
        }
        return releases;
    }
}
