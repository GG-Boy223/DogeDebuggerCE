using System.IO;
using System.Xml;
using System.Xml.Linq;
using DogeDebugger.Core.Search;
using DogeDebugger.Debugger.Session;

internal static class EntryTransferVerification
{
    internal static async Task RunAsync(DebuggerSession session, ulong buffer)
    {
        await using AddressTableRuntime table = new(session.Target, TimeSpan.FromSeconds(60));
        CheatTableDocument document = CheatTableDocument.Parse($"<CheatTable Vendor='root'><CheatEntries><CheatEntry Vendor='entry'><ID>1</ID><Description>原始组</Description><GroupHeader>1</GroupHeader><Address>{buffer:X}</Address><CheatEntries><CheatEntry><ID>2</ID><Description>原始子项</Description><VariableType>4 Bytes</VariableType><Address>+0</Address><Options moManualExpandCollapse='1'/><Future Data='keep'/><DropDownList ReadOnly='1'>111:原值</DropDownList><Hotkeys><Hotkey><ID>0</ID><Keys><Key>119</Key></Keys><Action>Set Value</Action><Value>112</Value></Hotkey></Hotkeys></CheatEntry></CheatEntries></CheatEntry><CheatEntry><ID>3</ID><Description>目标组</Description><GroupHeader>1</GroupHeader><Address>{buffer + 64:X}</Address></CheatEntry><CheatEntry><ID>4</ID><Description>脚本</Description><VariableType>Auto Assembler Script</VariableType><AssemblerScript>[ENABLE]\n{buffer + 128:X}:\ndb 11\n[DISABLE]\n{buffer + 128:X}:\ndb 00</AssemblerScript></CheatEntry></CheatEntries><LuaScript>error('root script must not copy')</LuaScript><Structures><Structure Name='not-copied'/></Structures></CheatTable>");
        document.PutFile("root-file", [1, 2]);
        session.WriteBytes(buffer, BitConverter.GetBytes(111)); session.WriteBytes(buffer + 64, BitConverter.GetBytes(222)); session.WriteBytes(buffer + 128, [0]);
        await table.LoadAsync(document);
        var group = document.Entries[0]; var child = group.Children[0]; var target = document.Entries[1]; var script = document.Entries[2];
        await table.SetActiveAsync(child, true);
        AddressEntryTransfer copy = await table.PrepareEntryCopyAsync([child, group]);
        var fragment = XDocument.Parse(copy.Xml).Root!;
        Check(copy.RootCount == 1 && copy.EntryCount == 2 && fragment.Element("CheatEntries")!.Elements().Count() == 1,
            "copy deduplicates selected parent and child but retains the entire subtree");
        Check(fragment.Elements().Count() == 1 && !copy.Xml.Contains("root script") && !copy.Xml.Contains("root-file"),
            "CE clipboard fragment contains entries without table Lua, files or structure metadata");
        Check((string?)fragment.Element("CheatEntries")!.Element("CheatEntry")!.Attribute("Vendor") == "entry" && copy.Xml.Contains("Data=\"keep\""),
            "copy retains unknown entry attributes and nodes");
        await using (AddressTableRuntime another = new(session.Target, TimeSpan.FromSeconds(60)))
        {
            var crossTable = await another.PasteEntriesAsync(copy.Xml);
            var imported = crossTable.Selection.Entries.Single();
            Check(imported.Id == 1 && imported.Children.Single().Id == 2 && !crossTable.Records[imported.Children[0]].Active && another.Document.LuaScript.Length == 0,
                "cross-table entry paste preserves unused IDs without importing source globals or activation");
            var loneChild = await table.PrepareEntryCopyAsync([child]);
            Check(AddressEntryTransferCodec.Parse(loneChild.Xml).Single().AddressExpression == "+0", "copying only a child preserves its relative expression rather than baking in a live address");
        }
        var pasted = await table.PasteEntriesAsync(copy.Xml, target);
        var newGroup = pasted.Selection.Entries.Single(); var newChild = newGroup.Children.Single();
        Check(document.Entries.IndexOf(newGroup) == document.Entries.IndexOf(target) + 1 && newGroup.Id == 5 && newChild.Id == 6,
            "paste inserts after the focused row and allocates CE-style IDs above existing IDs");
        Check(!ReferenceEquals(child, newChild) && !pasted.Records[newChild].Active && pasted.Records[child].Active &&
            newChild.Hotkeys.Count == 1 && newChild.DropDownReadOnly && newChild.HasOption("moManualExpandCollapse"),
            "pasted records preserve definitions while runtime activation is independent");
        await table.PasteEntriesAsync(copy.Xml, target, AddressEntryPlacement.Child);
        Check(target.Children.Count == 1 && target.Children[0].Children.Count == 1, "paste-as-child retains nested hierarchy");
        var duplicate = "<CheatTable><CheatEntries><CheatEntry><ID>50</ID><Description>first</Description><Address>0</Address></CheatEntry><CheatEntry><ID>50</ID><Description>second</Description><Address>0</Address></CheatEntry><CheatEntry><ID>-1</ID><Address>0</Address></CheatEntry></CheatEntries></CheatTable>";
        pasted = await table.PasteEntriesAsync(duplicate, null, AddressEntryPlacement.RootEnd);
        Check(pasted.Selection.Entries.Select(e => e.Id).SequenceEqual(new int?[] { 50, 51, 52 }), "clipboard parser accepts duplicate and missing IDs then remaps them in insertion order");
        int before = document.EnumerateEntries().Count();
        await Reject(() => table.PasteEntriesAsync("not XML"), "malformed clipboard data leaves the destination unchanged");
        await Reject(() => table.PasteEntriesAsync("<!DOCTYPE CheatTable [<!ENTITY x SYSTEM 'file:///missing'>]><CheatTable><CheatEntries>&x;</CheatEntries></CheatTable>"), "clipboard XML prohibits external DTD/entity resolution");
        Check(document.EnumerateEntries().Count() == before, "failed clipboard parsing never attaches partial entries");
        var scriptCopy = await table.PrepareEntryCopyAsync([script]);
        await table.PasteEntriesAsync(scriptCopy.Xml);
        Check(session.ReadBytes(buffer + 128, 1)[0] == 0, "pasting an Auto Assembler record never runs ENABLE");

        var live = await table.ExecuteTableScriptAsync("held=getAddressList().getMemoryRecordByID(2); movedEvents=0; held.OnDeactivate=function() movedEvents=movedEvents+1; return true end; held.OnDestroy=function() movedEvents=movedEvents+100 end");
        Check(live.Succeeded, "capture Lua identity before moving a frozen child");
        var moved = await table.MoveEntriesAsync([child], target, AddressEntryPlacement.Child);
        Check(target.Children.Last() == child && group.Children.Count == 0 && moved.Records[child].Active && moved.Records[child].Address == buffer + 64,
            "moving a live relative record retains activation and rebinds to its new parent");
        await table.RefreshAsync();
        Check(BitConverter.ToInt32(session.ReadBytes(buffer + 64, 4)) == 111, "existing freeze rule follows the moved record into its new parent address");
        live = await table.ExecuteTableScriptAsync("assert(held==getAddressList().getMemoryRecordByID(2) and movedEvents==0)");
        Check(live.Succeeded, "moving preserves Lua identity without activation or destroy callbacks");
        var treeBefore = document.Serialize();
        await Reject(() => table.MoveEntriesAsync([target], child, AddressEntryPlacement.Child), "dragging an ancestor onto a descendant rejects cycles");
        Check(document.Serialize() == treeBefore, "rejected hierarchy move leaves the original ordering intact");
        await table.MoveEntriesAsync([child], group, AddressEntryPlacement.After);
        Check(document.Entries[1] == child && !target.Children.Contains(child), "drop-after can promote a child to its target sibling level");
        var bottomA = document.Entries.Single(e => e.Description == "first"); var bottomB = document.Entries.Single(e => e.Description == "second");
        await table.MoveEntriesAsync([bottomB, bottomA], group, AddressEntryPlacement.Before);
        Check(document.Entries[0] == bottomA && document.Entries[1] == bottomB, "multi-row move preserves source tree order regardless of selection order");
        await table.MoveEntriesAsync([newChild, newGroup], null, AddressEntryPlacement.RootEnd);
        Check(document.Entries.Last() == newGroup && newGroup.Children.Single() == newChild, "moving a selected parent and child moves only the selected root");
        var locked = await table.ExecuteTableScriptAsync("held.beginEdit()"); Check(locked.Succeeded, "mark a live entry as script-owned before transfer");
        await Reject(() => table.MoveEntriesAsync([child], group, AddressEntryPlacement.Child), "Lua edit ownership blocks a structural move");
        await table.ExecuteTableScriptAsync("held.endEdit(); held.OnDeactivate=nil; held.OnDestroy=nil");

        var adjusted = await table.PasteEntriesAsync(copy.Xml, null, AddressEntryPlacement.RootEnd,
            new("原始", "副本", AddressAdjustment: 0x10, IncludeChildren: true));
        var adjustedRoot = adjusted.Selection.Entries.Single();
        Check(adjustedRoot.Description == "副本组" && adjustedRoot.AddressExpression == (buffer + 16).ToString("X") &&
            adjustedRoot.Children.Single().Description == "副本子项" && adjustedRoot.Children.Single().AddressExpression == "+0",
            "special paste replaces descriptions and adjusts absolute addresses while retaining relative child offsets");
        string pointerXml = "<CheatTable><CheatEntries><CheatEntry><Description>Pointer</Description><Address>missing.dll+10</Address><Offsets Vendor='keep'><Offset Interval='500' Custom='keep'>-8</Offset><Offset>0</Offset></Offsets></CheatEntry></CheatEntries></CheatTable>";
        adjusted = await table.PasteEntriesAsync(pointerXml, options: new(AddressAdjustment: -0x10, FinalOffsetAdjustment: 0x10));
        var pointer = adjusted.Selection.Entries.Single();
        Check(pointer.AddressExpression == "missing.dll+10-10" && pointer.Offsets[0] == "8" && pointer.OffsetDefinitions[0].IntervalMilliseconds == 500 &&
            (string?)pointer.OffsetDefinitions[0].ToXml().Attribute("Custom") == "keep", "special paste adjusts unresolved symbols and final pointer offset without losing metadata");
        adjusted = await table.PasteEntriesAsync(copy.Xml, options: new(AddressAdjustment: 4, AdjustRelativeAddresses: true));
        Check(adjusted.Selection.Entries.Single().Children[0].AddressExpression == "+0+4", "relative address adjustment is explicit and preserves its relative form");
        Check(AddressEntryTransferCodec.ParseAdjustment("-8000000000000000") == long.MinValue, "special-paste signed hexadecimal minimum is parsed without overflow");

        var stale = await table.PrepareEntryCopyAsync([bottomA]); bottomA.Description = "changed-after-copy";
        await Reject(() => table.CutEntriesAsync(stale), "cut does not remove a definition that changed after clipboard preparation");
        Check(document.Entries.Contains(bottomA), "stale-cut source remains present");
        var pairCopy = await table.PrepareEntryCopyAsync([bottomA, child]);
        await table.ExecuteTableScriptAsync("held.OnDeactivate=function() return false end");
        await Reject(() => table.CutEntriesAsync(pairCopy), "cut preflights all roots before detaching any source when deactivation is vetoed");
        Check(document.Entries.Contains(bottomA) && document.Entries.Contains(child), "vetoed cut retains all source roots");
        await table.ExecuteTableScriptAsync("held.OnDeactivate=nil");
        await table.ExecuteTableScriptAsync("held.OnDeactivate=function(m,before,current) if before then m.Description='callback-new-definition' end return true end");
        await Reject(() => table.CutEntriesAsync(pairCopy), "cut rechecks copied definitions after deactivation callbacks modify them");
        Check(document.Entries.Contains(child) && child.Description == "callback-new-definition", "new callback-generated content remains in the source after cut is cancelled");
        await table.ExecuteTableScriptAsync("held.OnDeactivate=nil");
        pairCopy = await table.PrepareEntryCopyAsync([bottomA, child]);
        var cut = await table.CutEntriesAsync(pairCopy);
        Check(cut.AffectedCount == 2 && !document.Entries.Contains(child) && !document.Entries.Contains(bottomA), "successful cut deactivates and removes exactly the copied source roots");
        await table.PasteEntriesAsync(pairCopy.Xml, null, AddressEntryPlacement.RootEnd);
        Check(document.Entries.Count(e => e.Description == "changed-after-copy") == 1 && document.EnumerateEntries().Select(e => e.Id).Distinct().Count() == document.EnumerateEntries().Count(),
            "cut clipboard can be pasted back with unique IDs and definitions intact");
        await table.ExecuteTableScriptAsync("assert(not pcall(function() return held.Value end))");
        var depthRoot = new CheatTableEntry { Description = "deep", IsGroup = true };
        var deepest = depthRoot;
        for (int i = 0; i < 128; i++) { var next = new CheatTableEntry { IsGroup = true }; deepest.Children.Add(next); deepest = next; }
        await table.AddAsync(depthRoot);
        int priorCount = document.EnumerateEntries().Count();
        await Reject(() => table.PasteEntriesAsync(copy.Xml, deepest, AddressEntryPlacement.Child), "paste validates destination plus subtree depth before inserting anything");
        await Reject(() => table.MoveEntriesAsync([newGroup], deepest, AddressEntryPlacement.Child), "move validates the full resulting tree depth");
        Check(document.EnumerateEntries().Count() == priorCount && document.Entries.Contains(newGroup), "depth failures preserve all source and destination records");
        await using AddressTableRuntime overflow = new(session.Target, TimeSpan.FromSeconds(60));
        CheatTableEntry maximumId = new() { Id = int.MaxValue, AddressExpression = "0" }; await overflow.AddAsync(maximumId);
        var maxCopy = await overflow.PrepareEntryCopyAsync([maximumId]);
        await Reject(() => overflow.PasteEntriesAsync(maxCopy.Xml), "ID allocation overflow is rejected before paste mutates the table");
        Check(overflow.Document.Entries.Count == 1, "ID exhaustion never leaves a partially pasted root");
        var captured = await table.PrepareEntryCopyAsync([target]);
        var changedDocument = new CheatTableDocument();
        await table.LoadAsync(changedDocument);
        await Reject(() => table.CutEntriesAsync(captured), "cut tokens from a replaced table cannot delete new document entries");
    }
    private static async Task Reject(Func<Task> action, string description)
    {
        try { await action(); }
        catch (Exception exception) when (exception is InvalidOperationException or ArgumentException or FormatException or XmlException or InvalidDataException or OverflowException)
        { Check(true, description); return; }
        throw new InvalidOperationException("FAIL " + description);
    }
    private static void Check(bool condition, string description)
    { if (!condition) throw new InvalidOperationException("FAIL " + description); Console.WriteLine("PASS " + description); }
}
