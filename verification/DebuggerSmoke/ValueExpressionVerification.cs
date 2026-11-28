using System.Diagnostics;
using DogeDebugger.Core.Search;
using DogeDebugger.Core.Shortcuts;
using DogeDebugger.Debugger.Session;

internal static class ValueExpressionVerification
{
    private sealed class NoKeys : IHotkeyKeySource
    {
        public IReadOnlySet<int> ReadDownKeys(IEnumerable<int> registeredKeys) => new HashSet<int>();
    }
    private sealed class Clock : TimeProvider
    {
        public override long GetTimestamp() => 0;
        public override long TimestampFrequency => 1000;
    }
    internal static async Task RunAsync(DebuggerSession session, ulong buffer)
    {
        await using AddressTableRuntime table = new(session.Target, new NoKeys(), new Clock(), TimeSpan.FromSeconds(60));
        CheatTableEntry Record(string description, string type, int offset) => new()
        { Description = description, VariableType = type, AddressExpression = $"{buffer + (ulong)offset:X}" };
        CheatTableEntry number = Record("Destination", "4 Bytes", 0);
        number.IsSigned = true;
        CheatTableEntry source = Record("Live value", "4 Bytes", 16);
        await table.AddAsync(number); await table.AddAsync(source);
        var state = await table.WriteAsync(number, "2+3*4");
        Check(state.Records[number].Value == "14", "unbracketed value arithmetic uses Lua operator precedence");
        state = await table.WriteAsync(number, "[value+oldvalue]");
        Check(state.Records[number].Value == "28", "Lua value and oldvalue refer to the same pre-write value");
        state = await table.WriteAsync(number, "[(~value) & 0xFF]");
        Check(state.Records[number].Value == "227", "value expressions support native Lua integer bit operations");
        state = await table.WriteAsync(number, "['0x2A']");
        Check(state.Records[number].Value == "42", "numeric string expression result uses the record value parser");
        state = await table.WriteAsync(number, "1e-3");
        Check(state.Records[number].Value == "0", "CE arithmetic prepass retains scientific notation semantics");
        await table.WriteAsync(source, "73");
        state = await table.WriteAsync(number, "(live VALUE)+7");
        Check(state.Records[number].Value == "80", "description reference reads live memory and resolves names case-insensitively");
        state = await table.WriteAsync(number, "((Live value)+2)*2");
        Check(state.Records[number].Value == "150", "nested arithmetic replaces innermost description references");
        source.IsHexadecimal = true;
        await table.WriteAsync(source, "2A");
        state = await table.WriteAsync(number, "(Live value)");
        Check(state.Records[number].Value == "42", "hexadecimal source reference preserves numeric radix in decimal destination");

        CheatTableEntry floating = Record("Floating", "Float", 32);
        await table.AddAsync(floating);
        await table.WriteAsync(floating, "1.5");
        state = await table.WriteAsync(floating, "[math.max(value*1.5,2)]");
        Check(state.Records[floating].Value == "2.25", "floating value expressions preserve fractional results");
        await table.WriteAsync(source, "3FC00000");
        state = await table.WriteAsync(floating, "(Live value)");
        Check(state.Records[floating].Value == "1.5", "hexadecimal referenced bits convert to destination floating type");
        CheatTableEntry wide = Record("Wide", "8 Bytes", 48);
        await table.AddAsync(wide);
        await table.WriteAsync(wide, "9007199254740993");
        state = await table.WriteAsync(wide, "[value+1]");
        Check(state.Records[wide].Value == "9007199254740994", "64-bit expression arithmetic remains exact above double precision");
        number.IsHexadecimal = true;
        byte[] before = session.ReadBytes(buffer, 4);
        state = await table.WriteAsync(number, "[value+1]");
        Check(state.Records[number].Error?.Contains("decimal") == true && session.ReadBytes(buffer, 4).SequenceEqual(before),
            "hexadecimal integer expression incompatibility is explicit and leaves memory unchanged");
        number.IsHexadecimal = false;

        foreach (string invalid in new[] { "[true]", "[nil]", "[{}]", "[value+", "[readInteger(1)]", "[(function() error('fixture failure') end)()]", "['a' .. '\\0']", "['" + new string('a', 4096) + "']" })
        {
            before = session.ReadBytes(buffer, 4);
            state = await table.WriteAsync(number, invalid);
            Check(state.Records[number].Error is not null && session.ReadBytes(buffer, 4).SequenceEqual(before),
                "invalid value expression does not write target bytes: " + invalid[..Math.Min(38, invalid.Length)]);
        }
        Stopwatch watch = Stopwatch.StartNew();
        state = await table.WriteAsync(number, "[(function() while true do end end)()]");
        Check(state.Records[number].Error?.Contains("budget") == true && watch.Elapsed < TimeSpan.FromSeconds(2), "value expression loop obeys native VM instruction budget");
        state = await table.WriteAsync(number, "[value+1]");
        Check(state.Records[number].Error is null, "value runtime remains usable after evaluation failure");

        await table.WriteAsync(number, "100");
        await table.SetActiveAsync(number, true);
        state = await table.WriteAsync(number, "[value+1]");
        Check(state.Records[number].Value == "101" && state.Records[number].FrozenExpression == "[value+1]", "active record retains the source expression after its first write");
        await table.ReadValuesAsync();
        var extra = new CheatTableEntry { IsGroup = true };
        await table.AddAsync(extra); await table.RemoveAsync(extra); await table.PollHotkeysAsync();
        Check(BitConverter.ToInt32(session.ReadBytes(buffer, 4)) == 101, "read-only refresh and unrelated mutations do not replay an expression");
        state = await table.RefreshAsync();
        Check(state.Records[number].Value == "102", "freeze tick reevaluates value using current target bytes exactly once");
        session.WriteBytes(buffer, BitConverter.GetBytes(200));
        state = await table.RefreshAsync();
        Check(state.Records[number].Value == "201", "dynamic freeze follows external value changes");
        state = await table.WriteAsync(number, "[value+]");
        Check(state.Records[number].Error is not null && state.Records[number].FrozenExpression == "[value+1]", "failed edit retains the prior dynamic freeze rule");
        state = await table.UndoValueAsync(number);
        Check(state.Records[number].Value == "100" && state.Records[number].FrozenExpression is null, "undo restores the user value and replaces expression with a literal freeze");
        await table.WriteAsync(source, "2A");
        state = await table.WriteAsync(number, "(Live value)");
        Check(state.Records[number].Value == "42", "reference freeze starts from referenced memory");
        session.WriteBytes(buffer + 16, BitConverter.GetBytes(91));
        state = await table.RefreshAsync();
        Check(state.Records[number].Value == "91", "reference freeze re-reads the source instead of freezing a stale expansion");
        await table.RemoveAsync(source);
        state = await table.RefreshAsync();
        Check(state.Records[number].Error is not null && BitConverter.ToInt32(session.ReadBytes(buffer, 4)) == 91, "missing reference fails freeze without writing zero");
        source = Record("Live value", "4 Bytes", 16);
        await table.AddAsync(source);
        state = await table.RefreshAsync();
        Check(state.Records[number].Error is null && state.Records[number].Value == "91", "reference freeze recovers after the source record returns");
        await table.SetFreezeModeAsync(number, MemoryFreezeMode.AllowIncrease);
        state = await table.RefreshAsync();
        Check(state.Records[number].Error?.Contains("literal") == true, "ordered freezing reports nonliteral bound incompatibility");
        await table.SetActiveAsync(number, false);
        await table.WriteAsync(number, "10");
        await table.SetActiveAsync(number, true);
        await table.WriteAsync(number, "[value+1]");
        await table.SetActiveAsync(number, false);
        Check(BitConverter.ToInt32(session.ReadBytes(buffer, 4)) == 11, "deactivation does not execute a pending expression again");

        CheatTableEntry parent = new() { IsGroup = true, AddressExpression = $"{buffer + 16:X}" };
        CheatTableEntry relative = new() { Description = "Relative source", AddressExpression = "+0", VariableType = "4 Bytes" };
        parent.Children.Add(relative); await table.AddAsync(parent);
        state = await table.WriteAsync(number, "(Relative source)+1");
        Check(state.Records[number].Value == "92", "description lookup resolves parent-relative source addresses without freeze side effects");
        await table.RemoveAsync(parent);
        CheatTableEntry duplicate = Record("Live value", "4 Bytes", 24);
        await table.AddAsync(duplicate); await table.WriteAsync(duplicate, "123");
        state = await table.WriteAsync(number, "(Live value)");
        Check(state.Records[number].Value == "123", "description lookup follows the last matching record in table order");
        await table.RemoveAsync(duplicate);
        CheatTableEntry reserved = Record("DWORD", "4 Bytes", 24);
        await table.AddAsync(reserved);
        before = session.ReadBytes(buffer, 4);
        state = await table.WriteAsync(number, "(DWORD)");
        Check(state.Records[number].Error is not null && session.ReadBytes(buffer, 4).SequenceEqual(before), "reserved CE type names do not resolve as description references");
        await table.RemoveAsync(reserved);

        CheatTableEntry group = new() { IsGroup = true, Description = "Recursive" };
        group.SetOption("moRecursiveSetValue", true);
        CheatTableEntry left = Record("Left", "4 Bytes", 64), right = Record("Right", "4 Bytes", 68);
        group.Children.AddRange([left, right]); await table.AddAsync(group);
        await table.WriteAsync(left, "10"); await table.WriteAsync(right, "20");
        state = await table.WriteAsync(group, "[value+5]");
        Check(state.Records[left].Value == "15" && state.Records[right].Value == "25", "recursive expression evaluates each child's own pre-write value");
        state = await table.WriteAsync(group, "(Left)+1");
        Check(state.Records[left].Value == "16" && state.Records[right].Value == "16", "parent substitutes description before recursive child writes");
        state = await table.WriteAsync(group, "[value+]");
        Check(state.Records[group].Error is not null && state.Records[left].Value == "???", "recursive expression failure is reported at child and parent");
        state = await table.WriteAsync(group, "[value+1]");
        Check(state.Records[group].Error is null && state.Records[left].Value == "17" && state.Records[right].Value == "17",
            "successful recursive retry clears the previous aggregate error");

        CheatTableEntry text = Record("Text", "String", 96); text.Length = 32;
        await table.AddAsync(text);
        state = await table.WriteAsync(text, "(Live value)");
        Check(state.Records[text].Value == "(Live value)", "string values never interpret description reference syntax");
        CheatTableEntry aob = Record("Bytes", "Array of byte", 144); aob.ByteLength = 4; aob.IsHexadecimal = true;
        CheatTableEntry aobCopy = Record("Bytes copy", "Array of byte", 160); aobCopy.ByteLength = 4; aobCopy.IsHexadecimal = true;
        await table.AddAsync(aob); await table.AddAsync(aobCopy);
        await table.WriteAsync(aob, "11 22 33 44");
        await table.SetActiveAsync(aobCopy, true);
        await table.WriteAsync(aobCopy, "(Bytes)");
        session.WriteBytes(buffer + 144, [0xAA, 0xBB, 0xCC, 0xDD]);
        state = await table.RefreshAsync();
        Check(state.Records[aobCopy].Value == "AA BB CC DD", "whole-record byte-array reference can be reevaluated while frozen");
        await table.SetActiveAsync(aobCopy, false);
        CheatTableEntry largeArray = Record("Large bytes", "Array of byte", 4096);
        largeArray.ByteLength = 22000; largeArray.IsHexadecimal = true;
        await table.AddAsync(largeArray);
        state = await table.WriteAsync(largeArray, string.Concat(Enumerable.Repeat("AA ", 22000)));
        Check(state.Records[largeArray].Error is null && session.ReadBytes(buffer + 4096, 22000).All(b => b == 0xAA),
            "numeric expression length budget does not restrict ordinary long byte-array writes");
        await table.RemoveAsync(largeArray);

        await table.WriteAsync(number, "[(function() shared_value_test=8; return 1 end)()]");
        session.WriteBytes(buffer + 176, session.Target.Is64Bit ? BitConverter.GetBytes(buffer + 192) : BitConverter.GetBytes((uint)(buffer + 192)));
        session.WriteBytes(buffer + 200, BitConverter.GetBytes(55));
        CheatTableEntry dynamic = Record("Shared", "4 Bytes", 176);
        dynamic.SetOffsets(["(function() return shared_value_test end)()"]);
        state = await table.AddAsync(dynamic);
        Check(state.Records[dynamic].Value == "55", "value and offset expressions share the target-bound native Lua state");
        await table.RemoveAsync(dynamic);

        string pointerXml = $"<CheatTable><CheatEntries><CheatEntry><Description>moving offset</Description><VariableType>4 Bytes</VariableType><Address>{buffer + 176:X}</Address><Offsets><Offset>(function() once=(once or 0)+1; return once*4 end)()</Offset></Offsets></CheatEntry></CheatEntries></CheatTable>";
        await table.LoadAsync(CheatTableDocument.Parse(pointerXml));
        CheatTableEntry moving = table.Document.Entries.Single();
        session.WriteBytes(buffer + 200, BitConverter.GetBytes(10));
        session.WriteBytes(buffer + 204, BitConverter.GetBytes(20));
        session.WriteBytes(buffer + 208, BitConverter.GetBytes(30));
        state = await table.WriteAsync(moving, "[value+1]");
        Check(state.Records[moving].Address == buffer + 204 && BitConverter.ToInt32(session.ReadBytes(buffer + 204, 4)) == 21 &&
            BitConverter.ToInt32(session.ReadBytes(buffer + 208, 4)) == 30,
            "one resolved write uses the same dynamic pointee for old value, write and readback");
    }

    private static void Check(bool result, string description)
    {
        if (!result) throw new InvalidOperationException("FAIL " + description);
        Console.WriteLine("PASS " + description);
    }
}
