using System.Diagnostics;
using System.Xml.Linq;
using DogeDebugger.Core.Modules;
using DogeDebugger.Core.Search;
using DogeDebugger.Core.Shortcuts;
using DogeDebugger.Debugger.Session;

internal static class DynamicOffsetVerification
{
    private sealed class Clock : TimeProvider
    {
        private long _now = 1000;
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => Interlocked.Read(ref _now);
        public void Advance(int milliseconds) => Interlocked.Add(ref _now, milliseconds);
    }
    private sealed class NoKeys : IHotkeyKeySource
    {
        public IReadOnlySet<int> ReadDownKeys(IEnumerable<int> registeredKeys) => new HashSet<int>();
    }
    internal static async Task RunAsync(DebuggerSession session, ModuleDescriptor module, ulong buffer)
    {
        Clock clock = new();
        Dictionary<string, ulong> symbols = new(StringComparer.OrdinalIgnoreCase) { ["delta"] = 0x20, ["slot"] = buffer + 0x200 };
        using AddressExpressionResolver resolver = new(session.Target, () => [module], name => symbols.TryGetValue(name, out ulong value) ? value : null, clock);
        void Put(ulong address, byte[] bytes)
        {
            if (!session.WriteBytes(address, bytes)) throw new InvalidOperationException("Offset fixture write failed.");
        }
        void Pointer(ulong address, ulong value) => Put(address, session.Target.Is64Bit ? BitConverter.GetBytes(value) : BitConverter.GetBytes(checked((uint)value)));
        Pointer(buffer, buffer + 0x100);
        Put(buffer + 0x100, BitConverter.GetBytes(0x20));
        CheatTableEntry entry = new() { Id = 17, Description = "动态偏移", AddressExpression = $"{buffer:X}", VariableType = "4 Bytes" };
        void Define(string expression, int? interval = null, bool full = false) => entry.SetOffsetDefinitions([
            new() { Expression = expression, IntervalMilliseconds = interval, UpdateOnFullRefresh = full }]);
        ulong Resolve()
        {
            if (!resolver.TryResolve(entry, out ulong address, out string error)) throw new InvalidOperationException("Offset resolution failed: " + error);
            return address;
        }
        Define("#10"); Check(Resolve() == buffer + 0x10A, "pointer offset supports explicit decimal literals");
        Define("$10"); Check(Resolve() == buffer + 0x110, "pointer offset supports dollar hexadecimal literals");
        Define("-FFFFFFFF"); Check(Resolve() == buffer + 0x101, "negative pointer literal narrows through CE signed 32-bit offset");
        Define("delta+4*2"); Check(Resolve() == buffer + 0x128, "dynamic symbol offset respects multiplication precedence");
        symbols["delta"] = 0x30;
        Check(Resolve() == buffer + 0x138, "uncached symbol offset follows current symbol value");
        Define("delta-38"); Check(Resolve() == buffer + 0xF8, "dynamic arithmetic supports negative offsets");

        Define("readInteger(address)");
        Check(Resolve() == buffer + 0x120, "Lua offset receives the dereferenced current base address");
        Put(buffer + 0x100, BitConverter.GetBytes(0x28));
        Check(Resolve() == buffer + 0x128, "cached Lua function reads current target bytes on each evaluation");
        Define("memrec.ID + memrec.OffsetCount");
        Check(Resolve() == buffer + 0x112, "Lua offset receives record ID and offset count");
        Define("(function() return memrec.Description == '动态偏移' and 8 or 0 end)()");
        Check(Resolve() == buffer + 0x108, "native Lua receives UTF-8 record description");
        Define("(function() return 0x20000000000001 - 0x20000000000000 end)()");
        Check(Resolve() == buffer + 0x101, "native Lua arithmetic preserves integers beyond double's exact range");
        Put(buffer + 0x200, BitConverter.GetBytes(0xF123456789ABCDEFUL));
        Define("readQword(getAddress('slot')) & 0xFF");
        Check(Resolve() == buffer + 0x1EF, "readQword and bitwise operations retain all 64 bits");
        Put(buffer + 0x200, BitConverter.GetBytes((short)-8));
        Define("readSmallInteger('slot',true) == -8 and 8 or 0");
        Check(Resolve() == buffer + 0x108, "readSmallInteger honors signed optional argument");
        Put(buffer + 0x200, BitConverter.GetBytes(12.75f));
        Define("math.floor(readFloat('slot'))");
        Check(Resolve() == buffer + 0x10C, "readFloat uses floating bits and Lua math semantics");
        Put(buffer + 0x200, BitConverter.GetBytes(24.75d));
        Define("math.floor(readDouble('slot'))");
        Check(Resolve() == buffer + 0x118, "readDouble uses floating bits and Lua math semantics");
        Define("(function() return 0x100000008 end)()");
        Check(Resolve() == buffer + 0x108, "Lua result narrows to signed 32-bit CE offset");

        Define("readInteger(address)", interval: 100);
        Check(Resolve() == buffer + 0x128, "interval expression evaluates immediately on first use");
        Put(buffer + 0x100, BitConverter.GetBytes(0x30));
        clock.Advance(99);
        Check(Resolve() == buffer + 0x128, "interval cache holds before deadline");
        resolver.RequestFullRefresh();
        Check(Resolve() == buffer + 0x128, "full refresh leaves valid interval-only cache until its deadline");
        clock.Advance(1);
        Check(Resolve() == buffer + 0x130, "interval cache updates exactly at its monotonic deadline");
        Define("readInteger(address)", interval: 100, full: true);
        Check(Resolve() == buffer + 0x130, "combined full-refresh and interval offset captures its first value");
        Put(buffer + 0x100, BitConverter.GetBytes(0x38));
        clock.Advance(1000);
        Check(Resolve() == buffer + 0x130, "full-refresh option keeps successful value even beyond interval");
        resolver.RequestFullRefresh();
        Check(Resolve() == buffer + 0x138, "explicit reinterpretation forces full-refresh offset evaluation");

        Pointer(buffer + 0x210, 1);
        symbols["indirect"] = buffer + 0x210;
        Define("readInteger(readPointer('indirect'))", interval: 10000);
        Check(!resolver.TryResolve(entry, out _, out string failed) && failed.Contains("integer"), "failed Lua read is an unresolved offset rather than a zero displacement");
        Pointer(buffer + 0x210, buffer + 0x100);
        Check(!resolver.TryResolve(entry, out _, out _), "failed interval evaluation retains error until retry is due");
        resolver.RequestFullRefresh();
        Check(Resolve() == buffer + 0x138, "full refresh retries invalid offsets without waiting for interval");
        Define("(function() while true do end end)()");
        Stopwatch watch = Stopwatch.StartNew();
        Check(!resolver.TryResolve(entry, out _, out failed) && failed.Contains("budget") && watch.Elapsed < TimeSpan.FromSeconds(2),
            "native Lua infinite loop exits at the instruction budget");
        Define("readInteger(address)");
        Check(Resolve() == buffer + 0x138, "Lua state remains reusable after a budget error");
        Define("(function() return 1.5 end)()");
        Check(!resolver.TryResolve(entry, out _, out _), "noninteger offset result is reported explicitly");
        Define("readInteger(");
        Check(!resolver.TryResolve(entry, out _, out failed) && failed.Length > 0, "malformed Lua offset reports its parse error");
        Define("delta", interval: -1);
        Check(!resolver.TryResolve(entry, out _, out failed) && failed.Contains("negative"), "invalid interval metadata reports an explicit record error");
        Define("(function() error({}) end)()");
        Check(!resolver.TryResolve(entry, out _, out _), "native error objects cross the C ABI as diagnostics without allocation during error formatting");
        Define("(function() local t={}; while true do t={t,t,t,t,t,t,t,t} end end)()");
        Check(!resolver.TryResolve(entry, out _, out _), "allocation-heavy Lua expression remains bounded");
        Define("(function() counter=(counter or 0)+1; return counter end)()");
        Check(Resolve() == buffer + 0x101 && Resolve() == buffer + 0x102, "compiled Lua functions reuse table-local runtime state");
        resolver.Clear();
        Check(Resolve() == buffer + 0x101, "clearing target-bound resolver destroys prior Lua globals and offset caches");

        Pointer(buffer + 0x220, buffer + 0x240);
        Pointer(buffer + 0x248, buffer + 0x280);
        Put(buffer + 0x280, BitConverter.GetBytes(12));
        CheatTableEntry multilevel = new() { AddressExpression = $"{buffer + 0x220:X}" };
        multilevel.SetOffsets(["readInteger(address)", "8"]);
        Check(resolver.TryResolve(multilevel, out ulong multi, out _) && multi == buffer + 0x28C,
            "each dynamic offset sees its own dereferenced level in a leaf-first CT chain");

        string xml = $$"""<CheatTable><CheatEntries><CheatEntry><ID>19</ID><Address>{{buffer:X}}</Address><Offsets Vendor="keep"><Offset Interval="100" UpdateOnFullRefresh="1" Custom="preserve">readInteger(address)</Offset><Future>keep</Future></Offsets></CheatEntry></CheatEntries></CheatTable>""";
        var document = CheatTableDocument.Parse(xml);
        var defined = document.Entries.Single();
        var definitions = defined.OffsetDefinitions;
        var originalXml = defined.ToXml();
        defined.SetOffsetDefinitions(definitions);
        Check(XNode.DeepEquals(originalXml, defined.ToXml()), "unchanged offset edits preserve XML node order and extensions exactly");
        definitions[0].Expression = "readInteger(address)+8";
        defined.SetOffsetDefinitions(definitions);
        var offsetXml = defined.ToXml().Element("Offsets")!;
        Check((string?)offsetXml.Attribute("Vendor") == "keep" && offsetXml.Element("Future")?.Value == "keep" &&
            (string?)offsetXml.Element("Offset")?.Attribute("Custom") == "preserve", "offset editing retains container and per-offset extensions");
        var roundtrip = CheatTableDocument.Parse(document.Serialize()).Entries.Single().OffsetDefinitions.Single();
        Check(roundtrip.IntervalMilliseconds == 100 && roundtrip.UpdateOnFullRefresh && roundtrip.Expression.EndsWith("+8"), "dynamic offset expression and update attributes round-trip through CT");

        await using AddressTableRuntime table = new(session.Target, new NoKeys(), clock, TimeSpan.FromSeconds(60));
        Define("readInteger(address)", full: true);
        await table.AddAsync(entry);
        Put(buffer + 0x138, BitConverter.GetBytes(71));
        var state = await table.ReadValuesAsync();
        Check(state.Records[entry].Value == "71", "table runtime reads a dynamically offset value");
        Put(buffer + 0x100, BitConverter.GetBytes(0x40));
        Put(buffer + 0x140, BitConverter.GetBytes(83));
        state = await table.ReadValuesAsync();
        Check(state.Records[entry].Value == "71", "UI read-only refresh preserves full-refresh offset cache");
        state = await table.ReinterpretAddressesAsync();
        Check(state.Records[entry].Address == buffer + 0x140 && state.Records[entry].Value == "83", "explicit table refresh reaches new dynamic offset");
        await table.SetActiveAsync(entry, true);
        Put(buffer + 0x100, BitConverter.GetBytes(0x48));
        Put(buffer + 0x148, BitConverter.GetBytes(99));
        await table.ReinterpretAddressesAsync();
        state = await table.RefreshAsync();
        Check(state.Records[entry].Address == buffer + 0x148 && BitConverter.ToInt32(session.ReadBytes(buffer + 0x148, 4)) == 83,
            "freeze follows reinterpreted dynamic offset with its captured value");
        await table.SetActiveAsync(entry, false);

        using (AddressExpressionResolver cleanup = new(session.Target, () => [module]))
        {
            Define("(function() _G.finalizer=setmetatable({}, {__gc=function() while true do end end}); return 8 end)()");
            Check(cleanup.TryResolve(entry, out _, out _), "Lua finalizer fixture is registered");
            watch.Restart();
            cleanup.Clear();
            Check(watch.Elapsed < TimeSpan.FromSeconds(2), "native Lua finalizers obey the instruction budget during cleanup");
        }
    }

    private static void Check(bool result, string description)
    {
        if (!result) throw new InvalidOperationException("FAIL " + description);
        Console.WriteLine("PASS " + description);
    }
}
