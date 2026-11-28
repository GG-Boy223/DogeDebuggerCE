using System.Globalization;
using System.IO;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using DogeDebugger.Core.Modules;
using DogeDebugger.Core.Process;
using DogeDebugger.Core.Search;
using DogeDebugger.Debugger.Session;

internal static class AddressTableVerification
{
    internal static async Task RunAsync(DebuggerSession session, ModuleDescriptor module, IReadOnlyDictionary<string, ulong> exports)
    {
        ulong buffer = exports["ScanBytes"];
        ulong slot = buffer + 0x900;
        Check(session.WriteBytes(slot, BitConverter.GetBytes(123)), "table fixture initial value");
        string xml = $$"""
            <CheatTable CheatEngineTableVersion="46" Vendor="preserve">
              <CheatEntries>
                <CheatEntry><ID>1</ID><Description>"状态分组"</Description><GroupHeader>1</GroupHeader>
                  <Address>"{{module.Name}}"+{{buffer - module.BaseAddress:X}}</Address>
                  <Options moActivateChildrenAsWell="1" moDeactivateChildrenAsWell="1"/>
                  <CheatEntries>
                    <CheatEntry><ID>2</ID><Description>"动态数值"</Description><VariableType>4 Bytes</VariableType><Address>+900</Address><ShowAsSigned>1</ShowAsSigned>
                      <DropDownList ReadOnly="1" DescriptionOnly="1">123:初始
            456:变更</DropDownList><Hotkeys><Hotkey Active="0"><Action>Toggle Activation</Action><Keys><Key>112</Key></Keys></Hotkey></Hotkeys>
                      <Extension Type="future"><Node>keep-me</Node></Extension>
                    </CheatEntry>
                  </CheatEntries>
                </CheatEntry>
                <CheatEntry><ID>3</ID><Description>"两级指针"</Description><VariableType>4 Bytes</VariableType><Address>{{exports["ScanPointer2"]:X}}</Address>
                  <Offsets><Offset Interval="100">8</Offset><Offset UpdateOnFullRefresh="1">0</Offset></Offsets>
                </CheatEntry>
                <CheatEntry><ID>4</ID><Description>"缺失模块仍保留"</Description><VariableType>Custom</VariableType><CustomType>FutureType</CustomType><Address>"not-loaded.dll"+1000</Address></CheatEntry>
                <CheatEntry><ID>5</ID><Description>"脚本"</Description><VariableType>Auto Assembler Script</VariableType><AssemblerScript Async="0">[ENABLE]
            {{buffer + 0xA00:X}}:
            db 11 22 33 44
            [DISABLE]
            {{buffer + 0xA00:X}}:
            db 00 00 00 00</AssemblerScript></CheatEntry>
                <CheatEntry><ID>6</ID><Description>"用户符号"</Description><VariableType>4 Bytes</VariableType><Address>table_value</Address></CheatEntry>
              </CheatEntries>
              <UserdefinedSymbols><SymbolEntry><Name>table_value</Name><Address>{{slot:X}}</Address></SymbolEntry></UserdefinedSymbols>
              <LuaScript>error('must never run on import')</LuaScript>
              <Structures><Structure Name="fixture"/></Structures><FutureRoot Flag="1"/>
            </CheatTable>
            """;

        CheatTableDocument document = CheatTableDocument.Parse(xml);
        Check(document.Entries.Count == 5 && document.EnumerateEntries().Count() == 6, "CT hierarchy and unresolved entries retained");
        var reread = CheatTableDocument.Parse(document.Serialize());
        Check(reread.LuaScript.Contains("must never run") && reread.EnumerateEntries().Count() == 6, "CT script stored without automatic execution");
        Check(XNode.DeepEquals(XDocument.Parse(xml), XDocument.Parse(document.Serialize())), "CT round trip preserves nested fields, offsets, hotkeys, scripts and unknown metadata");
        Check(SavedAddressTableCodec.Deserialize(xml, [module]).Count == 5, "legacy adapter does not drop groups and unresolved roots");
        Check(XNode.DeepEquals(XDocument.Parse(xml), XDocument.Parse(SavedAddressTableCodec.Serialize(SavedAddressTableCodec.Deserialize(xml, [module])))),
            "legacy CT adapter preserves root metadata during round trip");
        ExpectFailure<InvalidDataException>(() => CheatTableDocument.Parse("<CheatTable><CheatEntries><CheatEntry><ID>2</ID></CheatEntry><CheatEntry><ID>2</ID></CheatEntry></CheatEntries></CheatTable>"), "duplicate record IDs rejected");
        ExpectFailure<XmlException>(() => CheatTableDocument.Parse("<!DOCTYPE CheatTable [<!ENTITY x SYSTEM 'file:///no-access'>]><CheatTable>&x;</CheatTable>"), "CT parser rejects DTD/entity access");
        ExpectFailure<InvalidDataException>(() => CheatTableDocument.Parse("<not-a-table/>"), "invalid CT root rejected");

        using TargetProcess tableTarget = new();
        Check(tableTarget.Open(session.Target.ProcessId, session.Target.ProcessName, session.Target.FilePath), "table gets owned target handle");
        await using AddressTableRuntime table = new(tableTarget);
        var state = await table.LoadAsync(document);
        var group = document.Entries[0];
        var numeric = group.Children.Single();
        var pointer = document.Entries[1];
        var script = document.Entries[3];
        Check(state.Records[numeric].Address == slot && state.Records[numeric].Value == "123", "module-relative parent and child-relative address resolve");
        Check(state.Records[pointer].Address == buffer + 72, "CT pointer offsets use CE leaf-first storage order");
        Check(state.Records[document.Entries[4]].Address == slot, "table user-defined symbol resolves");
        Check(state.Records[document.Entries[2]].Address is null && state.Records[document.Entries[2]].Error is not null, "missing symbol is explicit unresolved state");

        CheatTableEntry wrapper = new() { IsGroup = true, Description = "无地址中间组" };
        CheatTableEntry inherited = new() { AddressExpression = "+900", VariableType = "4 Bytes" };
        wrapper.Children.Add(inherited);
        state = await table.AddChildAsync(group, wrapper);
        Check(state.Records[inherited].Address == slot, "relative addresses inherit through non-address groups");
        await table.RemoveAsync(wrapper);

        session.WriteBytes(buffer + 72, BitConverter.GetBytes(42));
        await table.SetActiveAsync(pointer, true);
        session.WriteBytes(buffer + 72, BitConverter.GetBytes(99));
        byte[] originalPointer = session.ReadBytes(exports["ScanPointer"], session.Target.Is64Bit ? 8 : 4);
        session.WriteBytes(exports["ScanPointer"], session.Target.Is64Bit ? BitConverter.GetBytes(buffer + 128) : BitConverter.GetBytes((uint)(buffer + 128)));
        state = await table.RefreshAsync();
        Check(state.Records[pointer].Address == buffer + 136 && BitConverter.ToInt32(session.ReadBytes(buffer + 136, 4)) == 42,
            "pointer freeze follows changed pointee rather than stale address");
        await table.SetActiveAsync(pointer, false);
        session.WriteBytes(exports["ScanPointer"], originalPointer);

        state = await table.WriteAsync(numeric, "456");
        Check(state.Records[numeric].Value == "456" && BitConverter.ToInt32(session.ReadBytes(slot, 4)) == 456, "table write changes real target memory");
        state = await table.SetActiveAsync(group, true);
        Check(state.Records[numeric].Active, "CE activation option activates child freeze");
        session.WriteBytes(slot, BitConverter.GetBytes(789));
        await Task.Delay(100);
        Check(BitConverter.ToInt32(session.ReadBytes(slot, 4)) == 456, "background freeze operates without UI refresh calls");
        state = await table.RefreshAsync();
        Check(BitConverter.ToInt32(session.ReadBytes(slot, 4)) == 456, "freeze restores target value after external change");
        await table.WriteAsync(numeric, "-123");
        session.WriteBytes(slot, BitConverter.GetBytes(111));
        await table.RefreshAsync();
        Check(BitConverter.ToInt32(session.ReadBytes(slot, 4)) == -123, "writing an active freeze changes its captured value");
        await table.SetActiveAsync(group, false);
        session.WriteBytes(slot, BitConverter.GetBytes(987));
        state = await table.RefreshAsync();
        Check(!state.Records[numeric].Active && state.Records[numeric].Value == "987", "group deactivate stops writes and resumes live reads");

        var resolver = new AddressExpressionResolver(tableTarget, () => [module]);
        Check(resolver.TryResolve("1000", out ulong address, out _) && address == 0x1000, "CE bare addresses are hexadecimal");
        Check(resolver.TryResolve($"[[{exports["ScanPointer2"]:X}]+0]+8", out address, out _) && address == buffer + 72, "nested pointer expression resolves");
        CheatTableEntry negative = new() { AddressExpression = $"{exports["ScanPointer"]:X}" };
        negative.SetOffsets(["-8"]);
        Check(resolver.TryResolve(negative, out address, out _) && address == buffer + 56, "negative pointer offset resolves");
        Check(!resolver.TryResolve("FFFFFFFFFFFFFFFF+1", out _, out _), "address arithmetic rejects overflow");
        Check(!resolver.TryResolve("[1]+10", out _, out _), "unreadable pointer does not invent an address");
        Check(!resolver.TryResolve("+10", out _, out _), "relative address requires a parent");

        CheatTableEntry binary = new() { AddressExpression = $"{buffer + 0xB00:X}", VariableType = "Binary", BitStart = 5, BitLength = 7 };
        await table.AddAsync(binary);
        session.WriteBytes(buffer + 0xB00, [0x1F, 0xF0]);
        await table.WriteAsync(binary, "85");
        Check(session.ReadBytes(buffer + 0xB00, 2).SequenceEqual(new byte[] { 0xBF, 0xFA }), "cross-byte bitfield write preserves surrounding bits");
        await table.SetActiveAsync(binary, true);
        session.WriteBytes(buffer + 0xB00, [0x00, 0x50]);
        await table.RefreshAsync();
        Check(session.ReadBytes(buffer + 0xB00, 2).SequenceEqual(new byte[] { 0xA0, 0x5A }), "bitfield freeze merges only monitored bits");
        await table.SetActiveAsync(binary, false);

        CheatTableEntry unicode = new() { AddressExpression = $"{buffer + 0xC00:X}", VariableType = "String", IsUnicode = true, Length = 6, ZeroTerminate = true };
        await table.AddAsync(unicode);
        session.WriteBytes(buffer + 0xC00, Enumerable.Repeat((byte)0x7F, 20).ToArray());
        state = await table.WriteAsync(unicode, "中文");
        Check(state.Records[unicode].Value == "中文" && session.ReadBytes(buffer + 0xC00, 8).SequenceEqual(new byte[] { 0x2D, 0x4E, 0x87, 0x65, 0, 0, 0x7F, 0x7F }), "UTF-16 write terminates without clearing trailing memory");
        state = await table.WriteAsync(unicode, "1234567");
        Check(state.Records[unicode].Error is null && state.Records[unicode].Value == "1234567" && unicode.Length == 7,
            "longer string writes extend CE record length");
        state = await table.WriteAsync(numeric, "2147483648");
        Check(state.Records[numeric].Value == "-2147483648", "integer writes retain low target bits independently of signed display");
        byte[] before = session.ReadBytes(slot, 4);
        state = await table.WriteAsync(numeric, "18446744073709551616");
        Check(state.Records[numeric].Error is not null && before.SequenceEqual(session.ReadBytes(slot, 4)), "input outside the 64-bit parser domain leaves memory unchanged");

        state = await table.SetActiveAsync(script, true);
        Check(state.Records[script].Active && session.ReadBytes(buffer + 0xA00, 4).SequenceEqual(new byte[] { 0x11, 0x22, 0x33, 0x44 }), "CT script ENABLE executes through the real assembler");
        await table.RemoveAsync(script);
        Check(session.ReadBytes(buffer + 0xA00, 4).All(b => b == 0), "deleting active CT script executes DISABLE first");

        await table.SetActiveAsync(numeric, true);
        tableTarget.Close();
        Check(tableTarget.Open(session.Target.ProcessId, session.Target.ProcessName, session.Target.FilePath), "reopen address-table target");
        session.WriteBytes(slot, BitConverter.GetBytes(1357));
        state = await table.RefreshAsync();
        Check(!state.Records[numeric].Active && state.Records[numeric].Value == "1357", "target generation change invalidates old freeze state");
        Check(CheatTableDocument.Parse(table.Document.Serialize()).EnumerateEntries().Any(e => e.Description == "缺失模块仍保留"), "export after runtime edits retains unresolved entries");
        await MemoryRecordBehaviorVerification.RunAsync(session, buffer + 0x10000);
        await MemoryRecordValueVerification.RunAsync(session, buffer + 0x20000);
        await DynamicOffsetVerification.RunAsync(session, module, buffer + 0x30000);
        await TableFeedbackVerification.RunAsync(session, buffer + 0x40000);
        await StringEncodingVerification.RunAsync(session, buffer);
        await ValueExpressionVerification.RunAsync(session, buffer + 0x60000);
    }

    private static void Check(bool success, string description)
    {
        if (!success) throw new InvalidOperationException("FAIL " + description);
        Console.WriteLine("PASS " + description);
    }
    private static void ExpectFailure<T>(Action action, string description) where T : Exception
    {
        try { action(); }
        catch (T) { Check(true, description); return; }
        throw new InvalidOperationException("FAIL " + description);
    }
}
