using DogeDebugger.Core.Search;
using DogeDebugger.Core.Shortcuts;
using DogeDebugger.Debugger.Session;

internal static class MemoryRecordBehaviorVerification
{
    private sealed class Keys : IHotkeyKeySource
    {
        private IReadOnlySet<int> _down = new HashSet<int>();
        public void Set(params int[] keys) => Volatile.Write(ref _down, keys.ToHashSet());
        public IReadOnlySet<int> ReadDownKeys(IEnumerable<int> registeredKeys) => Volatile.Read(ref _down);
    }

    private sealed class Clock : TimeProvider
    {
        private long _now = 1000;
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => Interlocked.Read(ref _now);
        public void Advance(int milliseconds) => Interlocked.Add(ref _now, milliseconds);
    }

    internal static async Task RunAsync(DebuggerSession session, ulong buffer)
    {
        VerifyKeyStateMachine();
        VerifyDropDowns();
        Keys keys = new();
        Clock clock = new();
        await using AddressTableRuntime table = new(session.Target, keys, clock, TimeSpan.FromSeconds(10));
        CheatTableEntry number = new() { AddressExpression = $"{buffer:X}", VariableType = "4 Bytes", IsSigned = true };
        await table.AddAsync(number);
        int Read() => BitConverter.ToInt32(session.ReadBytes(buffer, 4));
        void Write(int value) => Check(session.WriteBytes(buffer, BitConverter.GetBytes(value)), "numeric fixture write");

        Write(-10);
        await table.SetFreezeModeAsync(number, MemoryFreezeMode.AllowIncrease);
        await table.SetActiveAsync(number, true);
        Write(-5);
        var state = await table.ReadValuesAsync();
        Check(Read() == -5 && state.Records[number].Value == "-5", "read-only UI snapshots never trigger freeze writes");
        await table.RefreshAsync();
        Check(Read() == -5, "signed allow-increase accepts a larger negative value");
        Write(-9);
        await table.RefreshAsync();
        Check(Read() == -5, "allow-increase retains the last accepted bound");
        state = await table.SetActiveAsync(number, false);
        Check(state.Records[number].FreezeMode == MemoryFreezeMode.Frozen, "deactivation resets ordered freeze mode like CE");
        await table.SetFreezeModeAsync(number, MemoryFreezeMode.AllowDecrease);
        await table.SetActiveAsync(number, true);
        Write(-12);
        await table.RefreshAsync();
        Write(7);
        await table.RefreshAsync();
        Check(Read() == -12, "allow-decrease updates and enforces a signed upper bound");
        await table.SetActiveAsync(number, false);

        CheatTableEntry wide = new() { AddressExpression = $"{buffer + 16:X}", VariableType = "8 Bytes" };
        await table.AddAsync(wide);
        await table.WriteAsync(wide, ulong.MaxValue.ToString(System.Globalization.CultureInfo.InvariantCulture));
        state = await table.AdjustValueAsync(wide, "1", false);
        Check(state.Records[wide].Value == "0", "UInt64 increment wraps exactly without floating-point precision loss");
        state = await table.AdjustValueAsync(wide, "1", true);
        Check(state.Records[wide].Value == "18446744073709551615", "UInt64 decrement wraps to all 64 bits");
        wide.IsSigned = true;
        state = await table.AdjustValueAsync(wide, "1", true);
        Check(state.Records[wide].Value == "-2", "signed 64-bit arithmetic uses the target width");
        wide.IsHexadecimal = true;
        await table.WriteAsync(wide, "FFFFFFFFFFFFFFFF");
        state = await table.AdjustValueAsync(wide, "1", false);
        Check(state.Records[wide].Value == "0000000000000000", "hexadecimal increment wraps and preserves display width");

        CheatTableEntry floating = new() { AddressExpression = $"{buffer + 32:X}", VariableType = "Float" };
        await table.AddAsync(floating);
        await table.WriteAsync(floating, "1.25");
        state = await table.AdjustValueAsync(floating, "0.5", false);
        Check(state.Records[floating].Value == "1.75", "floating hotkey arithmetic preserves fractional values");
        await table.SetFreezeModeAsync(floating, MemoryFreezeMode.AllowIncrease);
        await table.SetActiveAsync(floating, true);
        session.WriteBytes(buffer + 32, BitConverter.GetBytes(float.NaN));
        await table.RefreshAsync();
        Check(BitConverter.ToSingle(session.ReadBytes(buffer + 32, 4)) == 1.75f, "NaN does not replace an ordered freeze bound");
        session.WriteBytes(buffer + 32, BitConverter.GetBytes(float.PositiveInfinity));
        await table.RefreshAsync();
        session.WriteBytes(buffer + 32, BitConverter.GetBytes(4f));
        await table.RefreshAsync();
        Check(float.IsPositiveInfinity(BitConverter.ToSingle(session.ReadBytes(buffer + 32, 4))), "infinity is retained as an accepted freeze bound");
        await table.SetActiveAsync(floating, false);

        CheatTableEntry group = new() { IsGroup = true, Description = "recursive" };
        group.SetOption("moRecursiveSetValue", true);
        CheatTableEntry child = new() { AddressExpression = $"{buffer + 48:X}", VariableType = "4 Bytes" };
        CheatTableEntry nested = new() { IsGroup = true };
        nested.SetOption("moRecursiveSetValue", true);
        CheatTableEntry nestedValue = new() { AddressExpression = $"{buffer + 52:X}", VariableType = "4 Bytes" };
        nested.Children.Add(nestedValue);
        group.Children.AddRange([child, nested]);
        await table.AddAsync(group);
        state = await table.WriteAsync(group, "91");
        Check(state.Records[child].Value == "91" && state.Records[nestedValue].Value == "91", "recursive set traverses enabled group options");
        nested.SetOption("moRecursiveSetValue", false);
        state = await table.WriteAsync(group, "92");
        Check(state.Records[child].Value == "92" && state.Records[nestedValue].Value == "91", "recursive set stops at a child without its own recursive option");
        CheatTableEntry badChild = new() { AddressExpression = "1", VariableType = "4 Bytes", Description = "invalid child" };
        await table.AddChildAsync(group, badChild);
        state = await table.WriteAsync(group, "93");
        Check(state.Records[group].Error?.Contains("invalid child") == true && state.Records[child].Value == "93", "recursive write reports failures and still visits valid siblings");

        async Task Bind(MemoryRecordHotkeyAction action, string value = "", bool held = false)
        {
            keys.Set();
            await table.PollHotkeysAsync();
            CheatTableEntry replacement = number.Clone();
            replacement.SetHotkeys([new() { KeysText = "17 + 117", Action = action, Value = value, OnlyWhileDown = held }]);
            await table.UpdateAsync(number, replacement);
            number = replacement;
        }
        async Task<AddressTableSnapshot> Press(params int[] down)
        {
            keys.Set(down);
            return await table.PollHotkeysAsync();
        }

        Write(20);
        await Bind(MemoryRecordHotkeyAction.SetValue, "88", held: true);
        await Press(17, 117);
        Check(Read() == 88, "held set-value hotkey writes real target memory");
        CheatTableEntry unrelated = new() { IsGroup = true };
        await table.AddAsync(unrelated);
        Check(Read() == 88, "adding an unrelated record does not release a held hotkey");
        await table.RemoveAsync(unrelated);
        Check(Read() == 88, "removing an unrelated record preserves the held value");
        clock.Advance(1000);
        await Press(17, 117);
        await Press();
        Check(Read() == 20, "held set-value restores its original value after repeated polling");
        await Press(17, 117);
        table.HotkeysEnabled = false;
        await table.PollHotkeysAsync();
        Check(Read() == 20, "disabling table hotkeys releases held actions");
        table.HotkeysEnabled = true;
        await Press();

        await Bind(MemoryRecordHotkeyAction.IncreaseValue, "3");
        await Press(17, 117);
        Check(Read() == 23, "increase hotkey executes on initial press");
        clock.Advance(349);
        await Press(17, 117);
        Check(Read() == 23, "hotkey does not repeat before its monotonic delay");
        clock.Advance(1);
        await Press(17, 117);
        Check(Read() == 26, "hotkey repeats at the configured boundary");
        await Press();
        await Press(17, 117);
        Check(Read() == 29, "release and re-press bypasses the repeat delay");
        await Bind(MemoryRecordHotkeyAction.DecreaseValue, "4");
        await Press(17, 117);
        Check(Read() == 25, "decrease hotkey writes the delta");

        await Bind(MemoryRecordHotkeyAction.ToggleAllowIncrease, held: true);
        state = await Press(17, 117);
        Check(state.Records[number].Active && state.Records[number].FreezeMode == MemoryFreezeMode.AllowIncrease, "hotkey selects and activates ordered freezing");
        state = await Press();
        Check(!state.Records[number].Active && state.Records[number].FreezeMode == MemoryFreezeMode.Frozen, "held activation releases and resets mode");
        await Bind(MemoryRecordHotkeyAction.ToggleAllowDecrease);
        state = await Press(17, 117);
        Check(state.Records[number].Active && state.Records[number].FreezeMode == MemoryFreezeMode.AllowDecrease, "toggle decrease hotkey selects its freeze mode");
        await Press();
        state = await Press(17, 117);
        Check(!state.Records[number].Active, "toggle decrease hotkey deactivates on a subsequent press");
        await Bind(MemoryRecordHotkeyAction.Activate);
        state = await Press(17, 117);
        Check(state.Records[number].Active, "activate hotkey activates memory record");
        await Bind(MemoryRecordHotkeyAction.Deactivate);
        await table.SetActiveAsync(number, true);
        state = await Press(17, 117);
        Check(!state.Records[number].Active, "deactivate hotkey stops freezing");
        await Bind(MemoryRecordHotkeyAction.ToggleActivation);
        state = await Press(17, 117);
        Check(state.Records[number].Active, "toggle activation hotkey activates memory record");

        await Bind(MemoryRecordHotkeyAction.SetValue, "777", held: true);
        await Press(17, 117);
        await table.RemoveAsync(number);
        Check(Read() == 25, "removing the owning record releases its held set-value before removal");
        await Press();
        CheatTableEntry invalid = CheatTableDocument.Parse($"<CheatTable><CheatEntries><CheatEntry><Address>{buffer:X}</Address><Hotkeys><Hotkey><Keys><Key>999</Key></Keys></Hotkey><Hotkey><Action>Set Value</Action><Value>101</Value><Keys><Key>118</Key></Keys></Hotkey></Hotkeys></CheatEntry></CheatEntries></CheatTable>").Entries.Single();
        state = await table.AddAsync(invalid);
        Check(state.Records[invalid].Error?.Contains("hotkey") == true, "invalid hotkey remains visible as a diagnostic");
        await Press(118);
        Check(Read() == 101, "invalid hotkey does not prevent later valid hotkeys from registering");
        await Press();
    }

    private static void VerifyKeyStateMachine()
    {
        MemoryRecordHotkeyStateMachine state = new();
        CheatTableEntry record = new();
        MemoryRecordHotkeyBinding shortKey = new(record, new() { KeysText = "117" });
        MemoryRecordHotkeyBinding longKey = new(record, new() { KeysText = "17 + 117", OnlyWhileDown = true });
        state.Register(shortKey);
        state.Register(longKey);
        var events = state.Poll(new HashSet<int> { 17, 117 }, 1000);
        Check(events.Count == 1 && events[0].Binding == longKey, "CE most-complex key combination wins");
        Check(state.Poll(new HashSet<int> { 17, 117 }, 2000).Count == 0, "only-while-down does not autorepeat");
        events = state.Poll(new HashSet<int> { 117 }, 2001);
        Check(events.Count == 2 && events[0].Released && events[1].Binding == shortKey, "key release occurs before a newly eligible shorter hotkey");
        state.Clear();
        MemoryRecordHotkeyBinding first = new(record, new() { KeysText = "118" });
        MemoryRecordHotkeyBinding second = new(record, new() { KeysText = "118" });
        state.Register(first);
        state.Register(second);
        Check(state.Poll(new HashSet<int> { 118 }, 3000).Count == 2, "equal-length conflicting CE hotkeys both execute");
        state.Clear();
        MemoryRecordHotkeyBinding disabled = new(record, new() { KeysText = "119", Enabled = false });
        state.Register(disabled);
        Check(state.Poll(new HashSet<int> { 119 }, 4000).Count == 0, "disabled hotkey never executes");
    }

    private static void VerifyDropDowns()
    {
        CheatTableDocument document = new();
        CheatTableEntry source = new() { Description = "States" };
        source.SetDropDown("0000000A:十\n*:旧默认\n*:未匹配", true, true, true);
        CheatTableEntry middle = new() { Description = "Middle", DropDownLink = "states" };
        CheatTableEntry linked = new() { DropDownLink = "Middle" };
        document.Entries.AddRange([source, middle, linked]);
        var list = MemoryRecordDropDown.Resolve(document, linked);
        Check(list.ReadOnly && list.DescriptionOnly && list.Format("0000000a") == "十", "linked dropdown inherits flags and matches CE raw display case-insensitively");
        Check(list.Format("10") == "未匹配", "dropdown matches formatted text, retaining CE wildcard fallback order");
        source.DropDownLink = "Middle";
        Check(MemoryRecordDropDown.Resolve(document, linked).Error?.Contains("cycle") == true, "dropdown link cycles report a diagnostic");
        source.DropDownLink = "missing";
        Check(MemoryRecordDropDown.Resolve(document, linked).Error?.Contains("not found") == true, "missing dropdown link reports its target");
        source.DropDownLink = "";
        source.SetDropDown("7:seven:detail", false, false, true);
        Check(MemoryRecordDropDown.Resolve(document, linked).Format("7") == "7 : seven:detail", "dropdown splits only at the first colon");
        source.SetDropDown("7:seven", false, true, false);
        Check(MemoryRecordDropDown.Resolve(document, linked).Format("7") == "7", "dropdown editor mapping need not replace the address-table display");
    }

    private static void Check(bool result, string description)
    {
        if (!result) throw new InvalidOperationException("FAIL " + description);
        Console.WriteLine("PASS " + description);
    }
}
