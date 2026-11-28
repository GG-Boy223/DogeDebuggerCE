using DogeDebugger.Core.Search;
using DogeDebugger.Debugger.Session;

internal static class SelectionVerification
{
    internal static async Task RunAsync(DebuggerSession session, ulong buffer)
    {
        await using AddressTableRuntime table = new(session.Target, TimeSpan.FromSeconds(60));
        CheatTableDocument document = new();
        CheatTableEntry group = new() { Id = 1, Description = "组", IsGroup = true };
        CheatTableEntry a = new() { Id = 2, Description = "A", AddressExpression = buffer.ToString("X") };
        CheatTableEntry b = new() { Id = 3, Description = "B", AddressExpression = (buffer + 8).ToString("X") };
        CheatTableEntry c = new() { Id = 4, Description = "C", AddressExpression = (buffer + 16).ToString("X") };
        group.Children.AddRange([a, b]); document.Entries.AddRange([group, c]);
        session.WriteBytes(buffer, BitConverter.GetBytes(10)); session.WriteBytes(buffer + 8, BitConverter.GetBytes(20)); session.WriteBytes(buffer + 16, BitConverter.GetBytes(30));
        await table.LoadAsync(document);
        async Task Run(string source, string description)
        {
            var result = await table.ExecuteTableScriptAsync(source);
            Check(result.Succeeded, description + (result.Succeeded ? "" : ": " + result.ErrorText));
        }
        await Run("al=getAddressList(); assert(al.SelectedRecord==nil and al.getSelectedRecords()==nil and al.SelCount==0)", "empty selection returns nil instead of an empty Lua table");
        var state = await table.SetSelectionAsync([c, a], c, request: 2);
        Check(state.Selection.Entries.SequenceEqual(new[] { a, c }) && state.Selection.Focused == c, "selection snapshots use tree order and retain the focused row separately");
        await Run("assert(al.SelectedRecord==al[3]); local s=al.getSelectedRecords(); assert(s[1]==nil and s[2]==al[1] and s[3]==nil and s[4]==al[3]); assert(al[1].Selected and al[1].isSelected() and not al[2].Selected); assert(memoryrecord_isSelected(al[3]) and addresslist_getSelectedRecords(al)[4]==al[3])", "CE selected-record tables retain sparse absolute-index keys");
        state = await table.SetSelectionAsync([b], b, request: 1);
        Check(state.Selection.Entries.SequenceEqual(new[] { a, c }) && state.Selection.AcknowledgedRequest == 2, "out-of-order UI selection requests cannot replace a newer selection");
        state = await table.SetSelectionAsync([b], b, request: 2);
        Check(state.Selection.Entries.SequenceEqual(new[] { a, c }), "replayed selection request IDs are idempotent");
        await Run("al.SelectedRecord=al[2]; assert(al.SelCount==1 and al.getSelectedRecord()==al[2]); addresslist_setSelectedRecord(al,al[1]); assert(addresslist_getSelectedRecord(al)==al[1]); al:setSelectedRecord(nil); assert(al.getSelectedRecords()==nil)", "Lua property and legacy methods replace or clear the entire selection");
        await Run("assert(not pcall(function() al[0].Selected=true end))", "MemoryRecord.Selected remains read-only as in CE");
        state = await table.SetSelectionAsync([a, b], b, request: 3);
        CheatTableEntry replacement = b.Clone(); replacement.Description = "B edited";
        state = await table.UpdateAsync(b, replacement); b = replacement;
        Check(state.Selection.Entries.Contains(b) && state.Selection.Focused == b, "definition editing transfers selection to the replacement entry");
        var write = await table.WriteManyAsync([c, a, c], "[value+1]");
        Check(write.AffectedCount == 2 && write.Issues.Count == 0 && BitConverter.ToInt32(session.ReadBytes(buffer, 4)) == 11 && BitConverter.ToInt32(session.ReadBytes(buffer + 16, 4)) == 31,
            "batch expressions deduplicate selected rows and evaluate each current value");
        group.SetOption("moRecursiveSetValue", true);
        write = await table.WriteManyAsync([group, a], "[value+1]");
        Check(write.AffectedCount == 2 && BitConverter.ToInt32(session.ReadBytes(buffer, 4)) == 13 && BitConverter.ToInt32(session.ReadBytes(buffer + 8, 4)) == 21,
            "selected recursive parent and child preserve CE per-selected-row write semantics");
        group.SetOption("moRecursiveSetValue", false);
        CheatTableEntry invalid = new() { Id = 5, Description = "不可读", AddressExpression = "1" };
        await table.AddAsync(invalid);
        write = await table.WriteManyAsync([a, invalid, c], "42");
        Check(write.AffectedCount == 2 && write.Issues.Count == 1 && write.Issues[0].Entry == invalid &&
            BitConverter.ToInt32(session.ReadBytes(buffer, 4)) == 42 && BitConverter.ToInt32(session.ReadBytes(buffer + 16, 4)) == 42,
            "batch writes report individual failure while preserving independent successful writes");
        var restored = await table.UndoManyAsync([a, c]);
        Check(restored.AffectedCount == 2 && BitConverter.ToInt32(session.ReadBytes(buffer, 4)) == 13 && BitConverter.ToInt32(session.ReadBytes(buffer + 16, 4)) == 31,
            "batch undo restores each record's distinct previous value");
        await table.UndoManyAsync([a, c]);
        await Run("al.getMemoryRecordByID(4).OnActivate=function() return false end", "install a batch activation veto");
        var activation = await table.SetActiveManyAsync([a, c], true);
        Check(activation.AffectedCount == 1 && activation.Issues.Count == 1 && activation.Snapshot.Records[a].Active && !activation.Snapshot.Records[c].Active,
            "batch activation reports callback veto without claiming all rows changed");
        session.WriteBytes(buffer, BitConverter.GetBytes(99)); await table.RefreshAsync();
        Check(BitConverter.ToInt32(session.ReadBytes(buffer, 4)) == 42, "successful member of a partial batch continues to freeze real memory");
        await table.SetActiveManyAsync([a], false);
        await Run("al.getMemoryRecordByID(4).OnActivate=nil; al.getMemoryRecordByID(3).beginEdit()", "mark one batch member as Lua-owned");
        write = await table.WriteManyAsync([a, b], "55");
        Check(write.AffectedCount == 1 && write.Issues.Single().Entry == b && BitConverter.ToInt32(session.ReadBytes(buffer + 8, 4)) == 21,
            "batch writes respect per-entry Lua edit ownership");
        await Run("al.getMemoryRecordByID(2).OnActivate=function() al.SelectedRecord=al.getMemoryRecordByID(3); return true end", "prepare a callback that changes selection during a batch");
        activation = await table.SetActiveManyAsync([a, c], true);
        Check(activation.AffectedCount == 2 && activation.Snapshot.Records[a].Active && activation.Snapshot.Records[c].Active && activation.Snapshot.Selection.Focused == b,
            "batch targets remain fixed even when an activation callback changes the live selection");
        await table.SetActiveManyAsync([a, c], false);
        await Run("al.getMemoryRecordByID(2).OnActivate=nil", "remove the selection-changing callback");
        await Run("al.getMemoryRecordByID(3).endEdit(); destroyed=0; al.getMemoryRecordByID(1).OnDestroy=function() destroyed=destroyed+1 end; al.getMemoryRecordByID(2).OnDestroy=function() destroyed=destroyed+1 end; al.getMemoryRecordByID(3).OnDestroy=function() destroyed=destroyed+1 end", "register parent and child deletion accounting");
        await table.SetSelectionAsync([group, a, b], group, request: 4);
        var deleted = await table.RemoveManyAsync([b, group, a]);
        Check(deleted.AffectedCount == 3 && deleted.Issues.Count == 0 && deleted.Snapshot.Selection.Focused == c, "batch deletion handles a selected parent and descendants once and selects the next row");
        await Run("assert(destroyed==3 and al.SelectedRecord==al.getMemoryRecordByID(4))", "destruction callbacks and Lua selection agree after batch deletion");
        await Run("al.SelectedRecord=al.getMemoryRecordByID(4); al.SelectedRecord.OnDestroy=function() error('selected-destroy-error') end", "prepare a selected destroy callback failure");
        deleted = await table.RemoveManyAsync([c, invalid]);
        Check(deleted.AffectedCount == 2 && deleted.Issues.Count == 1 && deleted.Issues[0].Completed && deleted.Snapshot.Selection.Entries.Count == 0,
            "batch deletion reports completed callback errors and clears removed selections");
        await Run("assert(al.SelectedRecord==nil and al.getSelectedRecords()==nil)", "empty table contains no dangling selection objects");
        await table.LoadAsync(new CheatTableDocument());
        Check((await table.ReadValuesAsync()).Selection.Entries.Count == 0, "document replacement starts without a stale selection");
    }
    private static void Check(bool condition, string description)
    { if (!condition) throw new InvalidOperationException("FAIL " + description); Console.WriteLine("PASS " + description); }
}
