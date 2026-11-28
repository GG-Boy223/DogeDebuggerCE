using System.Diagnostics;
using DogeDebugger.Core.Search;
using DogeDebugger.Core.Shortcuts;
using DogeDebugger.Debugger.Session;

internal static class LuaEventVerification
{
    private sealed class Keys : IHotkeyKeySource
    {
        public bool Down;
        public IReadOnlySet<int> ReadDownKeys(IEnumerable<int> registeredKeys) => Down ? new HashSet<int> { 119 } : new HashSet<int>();
    }
    internal static async Task RunAsync(DebuggerSession session, ulong buffer)
    {
        Keys keys = new();
        await using AddressTableRuntime table = new(session.Target, keys, TimeProvider.System, TimeSpan.FromSeconds(60));
        async Task Run(string source, string message)
        {
            var result = await table.ExecuteTableScriptAsync(source).WaitAsync(TimeSpan.FromSeconds(5));
            Check(result.Succeeded, message + (result.Succeeded ? "" : ": " + result.ErrorText));
        }
        string Log() => string.Concat(table.LuaOutput.Read().Entries.Select(entry => entry.Text));
        session.WriteBytes(buffer, BitConverter.GetBytes(41));
        await Run($"m=getAddressList().createMemoryRecord(); m.ID=100; m.Description='事件值'; m.Address=0x{buffer:X}; m.OnActivate=function(m,before,current) print('activate',before,current,m.Value); return true end; m.OnDeactivate=function(m,before,current) print('deactivate',before,current); return true end", "register output-producing activation callbacks");
        CheatTableEntry entry = table.Document.Entries.Single();
        table.LuaOutput.Clear();
        var active = await table.SetActiveAsync(entry, true);
        Check(active.Records[entry].Active && Log().Contains("activate\ttrue\tfalse\t41") && Log().Contains("activate\tfalse\ttrue\t41"),
            "UI-originated activation print succeeds and reaches the persistent table journal");
        Check(table.LuaOutput.Read().Entries.Count == 2, "separate activation phases each emit one output entry");
        await table.SetActiveAsync(entry, false); table.LuaOutput.Clear();
        var nested = await table.ExecuteTableScriptAsync("print('outer-start'); m.Active=true; print('outer-end')");
        Check(nested.Succeeded && nested.OutputText.StartsWith("outer-start\n") && nested.OutputText.EndsWith("outer-end\n") &&
            table.LuaOutput.Read().Entries.Count == 1 && Log() == nested.OutputText,
            "nested callback output stays in the outer script and is journaled exactly once");
        await table.SetActiveAsync(entry, false);
        entry.SetHotkeys([new MemoryRecordHotkey { KeysText = "119", Action = MemoryRecordHotkeyAction.ToggleActivation }]);
        await table.UpdateAsync(entry, entry.Clone()); entry = table.Document.Entries.Single();
        table.LuaOutput.Clear(); keys.Down = true; await table.PollHotkeysAsync(); keys.Down = false; await table.PollHotkeysAsync();
        Check((await table.ReadValuesAsync()).Records[entry].Active && Log().Contains("activate"), "hotkey activation preserves registered callbacks and journals their output");
        await table.SetActiveAsync(entry, false);
        await Run("m.OnDestroy=function(m) print('must-not-run-on-edit') end", "register destroy notification before a UI definition edit");
        table.LuaOutput.Clear();
        var renamed = entry.Clone(); renamed.Description = "edited";
        await table.UpdateAsync(entry, renamed);
        await Run("assert(m.Description=='edited' and type(m.OnActivate)=='function' and type(m.OnDestroy)=='function')", "UI definition edits retain Lua object identity and all callbacks");
        Check(!Log().Contains("must-not-run-on-edit"), "editing a record never masquerades as destruction");
        table.LuaOutput.Clear();
        var failed = await table.ExecuteTableScriptAsync("print('before-error'); error('journal-error')");
        var errorEntries = table.LuaOutput.Read().Entries;
        Check(!failed.Succeeded && errorEntries.Count == 2 && !errorEntries[0].IsError && errorEntries[1].IsError &&
            errorEntries[1].Text.Contains("journal-error"), "partial output is retained before the visible execution error");
        await Run("m.OnActivate=function() print('callback-before-error'); error('callback-failed') end", "register a failing callback");
        table.LuaOutput.Clear();
        active = await table.SetActiveAsync(renamed, true);
        Check(!active.Records[renamed].Active && active.Records[renamed].Error!.Contains("callback-failed") && Log().Contains("callback-before-error") &&
            table.LuaOutput.Read().Entries.Any(item => item.IsError), "callback failure retains prior state and exposes output plus error");
        await Run("m.OnActivate=nil; m.OnDeactivate=nil; m.OnDestroy=nil", "unregister event functions without resetting the VM");
        table.LuaOutput.Clear();
        var expression = await table.WriteAsync(renamed, "[(function() print('value-expression',value); return value+1 end)()]");
        Check(expression.Records[renamed].Error is null && Log().Contains("value-expression\t41"), "non-script value expression print shares the table journal");
        await Run("m.OnDestroy=function(x) print('destroy-single',x.Description); assert(not pcall(function() x.delete() end)); assert(not pcall(function() x.Active=true end)) end", "destroy callback can inspect its live record but cannot destroy or reactivate it recursively");
        table.LuaOutput.Clear(); await table.RemoveAsync(renamed);
        Check(table.Document.Entries.Count == 0 && Log().Contains("destroy-single\tedited"), "UI deletion invokes OnDestroy before releasing object identity");
        await Run("assert(not pcall(function() return m.Value end))", "deleted userdata is inaccessible after OnDestroy returns");

        await Run("al=getAddressList(); parent=al.createMemoryRecord(); parent.Description='parent'; parent.IsGroupHeader=true; child=al.createMemoryRecord(); child.Description='child'; child.IsGroupHeader=true; child.Parent=parent; leaf=al.createMemoryRecord(); leaf.Description='leaf'; leaf.Parent=child; function destroyed(x) print('destroy',x.Description); assert(al.getMemoryRecordByDescription(x.Description)==nil) end; memoryrecord_onDestroy(parent,destroyed); child.OnDestroy='destroyed'; leaf.OnDestroy=function(x) destroyed(x); error('leaf-destroy-error') end", "register parent, child and legacy/name-based destruction callbacks");
        table.LuaOutput.Clear();
        try { await table.RemoveAsync(table.Document.Entries.Single()); throw new Exception("Destroy failure was hidden"); }
        catch (MemoryRecordDestructionException exception)
        { Check(exception.RemovedCount == 3 && exception.Failures.Count == 1 && table.Document.Entries.Count == 0, "destroy errors report completed removal after releasing the entire subtree"); }
        string order = Log();
        Check(order.IndexOf("destroy\tparent", StringComparison.Ordinal) < order.IndexOf("destroy\tchild", StringComparison.Ordinal) &&
            order.IndexOf("destroy\tchild", StringComparison.Ordinal) < order.IndexOf("destroy\tleaf", StringComparison.Ordinal), "OnDestroy follows parent-first order with child objects still available");
        await Run("assert(not pcall(function() return parent.Description end) and not pcall(function() return child.Description end) and not pcall(function() return leaf.Description end))", "all handles are invalid even when a descendant destroy callback failed");

        await Run($"guard=al.createMemoryRecord(); guard.IsGroupHeader=true; guard.Description='guard'; left=al.createMemoryRecord(); left.Address=0x{buffer:X}; left.Parent=guard; right=al.createMemoryRecord(); right.Address=0x{buffer:X}; right.Parent=guard; left.Active=true; right.Active=true; left.OnDeactivate=function() return false end", "create a subtree whose second deactivation vetoes removal");
        var guarded = table.Document.Entries.Single();
        try { await table.RemoveAsync(guarded); throw new Exception("Subtree veto ignored"); }
        catch (InvalidOperationException exception) when (exception.Message.Contains("prevented deactivation"))
        {
            var preserved = await table.ReadValuesAsync();
            Check(preserved.Records.Count == 3 && table.Document.EnumerateEntries().Count() == 3 && preserved.Records[guarded.Children[0]].Active,
                "a later veto leaves every subtree runtime and object reachable");
        }
        await Run("left.OnDeactivate=nil; left.OnDeactivate=function(m,before,current) if before then right.Active=true end return true end", "register a callback that reactivates an already-checked child");
        try { await table.RemoveAsync(guarded); throw new Exception("Reactivated child was orphaned"); }
        catch (InvalidOperationException exception) when (exception.Message.Contains("reactivated"))
        { Check(table.Document.EnumerateEntries().Count() == 3, "reactivation during preflight cancels deletion before detaching any object"); }
        await Run("left.OnDeactivate=nil; guard.delete()", "subtree cleanup succeeds after removing the callback conflict");

        await Run("replaceMe=al.createMemoryRecord(); replaceMe.Description='old-document'; replaceMe.OnDestroy=function(x) print('replace-destroy',x.Description); assert(not pcall(function() al.createMemoryRecord() end)) end", "register a whole-table destruction callback");
        await Run("finalizer=setmetatable({}, {__gc=function() getAddressList().createMemoryRecord() end})", "prepare a finalizer that attempts to add an entry during VM teardown");
        table.LuaOutput.Clear();
        CheatTableDocument oldDocument = table.Document;
        CheatTableDocument replacement = new(); replacement.Entries.Add(new() { Description = "replacement", AddressExpression = buffer.ToString("X") });
        await table.LoadAsync(replacement);
        Check(Log().Contains("replace-destroy\told-document") && table.Document.Entries.Single().Description == "replacement", "document replacement notifies old objects before rebuilding the Lua state");
        Check(oldDocument.Entries.Count == 0, "VM finalization cannot recreate orphaned entries in the old table");
        table.LuaOutput.Clear();
        await Run("for i=1,1200 do local r=getAddressList().createMemoryRecord(); r.OnDestroy=function() print('bounded-output') end; r.delete() end", "many nested callbacks retain bounded native output");
        // Individual top-level executions exercise journal eviction, unlike one root VM capture.
        for (int i = 0; i < 1030; i++)
        {
            var result = await table.ExecuteTableScriptAsync("print('journal-item')");
            if (!result.Succeeded) throw new InvalidOperationException(result.ErrorText);
        }
        var journal = table.LuaOutput.Read();
        Check(journal.Entries.Count <= 1024 && journal.DroppedEntries > 0 && journal.Entries.Sum(item => item.Text.Length) <= 256 * 1024,
            "journal evicts old output with an explicit count and bounded storage");
        table.LuaOutput.Clear();
        Check(table.LuaOutput.Read().Entries.Count == 0 && table.LuaOutput.Read().DroppedEntries == 0, "clearing output resets visible entries and truncation status");

        await VerifyFailedClose(session, buffer + 64);
        await VerifyDestroyFailureOnClose(session);
    }
    private static async Task VerifyFailedClose(DebuggerSession session, ulong address)
    {
        AddressTableRuntime table = new(session.Target, new Keys(), TimeProvider.System, TimeSpan.FromMilliseconds(5));
        session.WriteBytes(address, BitConverter.GetBytes(63));
        try
        {
            var result = await table.ExecuteTableScriptAsync($"m=getAddressList().createMemoryRecord(); m.Address=0x{address:X}; m.Active=true; m.OnDeactivate=function() return false end");
            Check(result.Succeeded, "create a real active freeze that vetoes close");
            try { await table.DisposeAsync(); throw new Exception("Close ignored a deactivation veto"); }
            catch (InvalidOperationException exception) when (exception.Message.Contains("prevented deactivation"))
            { Check(!table.IsDisposed && table.Document.Entries.Count == 1, "failed close keeps the table and its runtime alive"); }
            session.WriteBytes(address, BitConverter.GetBytes(99));
            Stopwatch watch = Stopwatch.StartNew();
            while (BitConverter.ToInt32(session.ReadBytes(address, 4)) != 63 && watch.Elapsed < TimeSpan.FromSeconds(2)) await Task.Delay(10);
            Check(BitConverter.ToInt32(session.ReadBytes(address, 4)) == 63, "freeze worker continues after a rejected disposal attempt");
            result = await table.ExecuteTableScriptAsync("m.OnDeactivate=nil; m.OnDestroy=function(x) print('closed',x.Value) end");
            Check(result.Succeeded, "callback causing a failed close can be corrected in the same environment");
            await table.DisposeAsync();
            Check(table.IsDisposed && table.LuaOutput.Read().Entries.Any(item => item.Text.Contains("closed\t63")), "retry closes cleanly and retains destruction output");
        }
        finally { if (!table.IsDisposed) { await table.ExecuteTableScriptAsync("m.OnDeactivate=nil"); await table.DisposeAsync(); } }
    }
    private static async Task VerifyDestroyFailureOnClose(DebuggerSession session)
    {
        AddressTableRuntime table = new(session.Target, TimeSpan.FromSeconds(60));
        await table.ExecuteTableScriptAsync("r=getAddressList().createMemoryRecord(); r.OnDestroy=function() print('closing-output'); error('closing-error') end");
        await table.DisposeAsync();
        Check(table.IsDisposed && table.LuaOutput.Read().Entries.Any(item => item.IsError && item.Text.Contains("closing-error")),
            "OnDestroy failure is logged while final disposal still releases resources");
        AddressTableRuntime runningTable = new(session.Target, TimeSpan.FromSeconds(60));
        Task<DogeDebugger.Debugger.Scripting.LuaScriptExecutionResult> running = runningTable.ExecuteTableScriptAsync("while true do string.rep('x',1000000) end");
        await Task.Delay(20);
        await runningTable.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        var ended = await running;
        Check(!ended.Succeeded && runningTable.IsDisposed, "disposal cancels an executing script before waiting for exclusive ownership");
    }
    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("FAIL " + message);
        Console.WriteLine("PASS " + message);
    }
}
