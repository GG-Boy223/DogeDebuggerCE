using System.Diagnostics;
using DogeDebugger.Core.Search;
using DogeDebugger.Debugger.Session;

internal static class MemoryRecordLuaVerification
{
    internal static async Task RunAsync(DebuggerSession session, ulong buffer)
    {
        await using AddressTableRuntime table = new(session.Target, TimeSpan.FromSeconds(60));
        async Task Run(string source, string description)
        {
            var result = await table.ExecuteTableScriptAsync(source).WaitAsync(TimeSpan.FromSeconds(8));
            Check(result.Succeeded, description + (result.Succeeded ? "" : ": " + result.ErrorText));
        }
        session.WriteBytes(buffer, BitConverter.GetBytes(10));
        session.WriteBytes(buffer + 8, BitConverter.GetBytes(25));
        await Run($"al=getAddressList(); assert(al.Count==0); a=al.createMemoryRecord(); a.Description='生命值'; a.Address=0x{buffer:X}; a.Type=vtDword; b=al:createMemoryRecord(); b:setDescription('增量'); b:setAddress(0x{buffer + 8:X}); assert(a.Value=='10' and b.NumericalValue==25)", "Lua creates real records and reads actual target values");
        await Run("assert(al.Count==2 and al.getCount()==2); assert(al[0]==a and al.MemoryRecord[1]==b and al['生命值']==a); assert(al.getMemoryRecord('1')==b and al.getMemoryRecordByDescription('生命值')==a and al.getMemoryRecordByID(a.ID)==a); assert(al[-1]==nil and al[99]==nil and a.Child[0]==nil)", "AddressList methods and arrays use zero-based live identity");
        await Run("assert(addresslist_getCount(al)==2 and addresslist_getMemoryRecord(al,0)==a); memoryrecord_setDescription(a,'生命值改名'); assert(memoryrecord_getDescription(a)=='生命值改名'); assert(al.getMemoryRecordByDescription('生命值')==nil and al.getMemoryRecordByDescription('生命值改名')==a)", "legacy list/property APIs and renamed description lookup stay coherent");
        await Run("a.Value='[tonumber(getAddressList()[1].Value)+value]'; assert(a.Value=='35'); a.Value='[tonumber(memrec.Value)+1]'; assert(a.Value=='36' and type(a)=='userdata'); print('outer-output-survived',a.Value)", "nested Lua value writes preserve the outer VM stack and allow self-value reads");
        Check(BitConverter.ToInt32(session.ReadBytes(buffer, 4)) == 36, "Lua Value expression writes changed the real target");
        ulong pointerSlot = buffer + 0x40, pointee = buffer + 0x100;
        session.WriteBytes(pointerSlot, session.Target.Is64Bit ? BitConverter.GetBytes(pointee) : BitConverter.GetBytes((uint)pointee));
        session.WriteBytes(pointee + 8, BitConverter.GetBytes(123));
        await Run($"p=al.createMemoryRecord(); p.Description='指针'; p:setAddress(0x{pointerSlot:X},{{8}}); assert(p.CurrentAddress==0x{pointee + 8:X}); local addr,ofs=p.getAddress(); assert(addr=='{pointerSlot:X}' and ofs[1]==8); assert(p.Offset[0]==8 and p.OffsetText[0]=='8')", "pointer methods retain CE offset ordering and return address plus offset table");
        await Run($"local addr,chain=memoryrecord_getAddress(p); assert(addr==0x{pointee + 8:X} and chain[1]==0x{pointerSlot:X} and chain[2]==8); memoryrecord_setAddress(p,0x{pointerSlot:X},8); assert(p.OffsetCount==1 and p.Offset[0]==8)", "legacy address APIs retain resolved-address/base-chain and variadic-offset shapes");
        await Run("p.OffsetText[0]='tonumber(getAddressList()[1].Value)-17'; assert(p.Value=='123'); a.Value='[tonumber(getAddressList()[2].Value)+1]'; assert(a.Value=='124'); print('nested-ok')", "nested record reads execute dynamic Lua offsets in the same environment");
        await Run("p.Value='[tonumber(memrec.Value)+1]'; assert(p.Value=='124')", "pointer record self-value expressions preserve nested evaluation frames");
        await Run($"p.Address=0x{pointerSlot:X}; assert(p.OffsetCount==0); p.OffsetCount=2; p.Offset[0]=-8; p.Offset[1]=0; assert(p.Offset[0]==-8); p.OffsetCount=1; assert(not pcall(function() p.Offset[1]=2 end)); p.OffsetText[0]='8'", "address assignments clear old offsets and offset arrays enforce bounds");
        await Run("a.Type=vtQword; a.NumericalValue=9007199254740993; assert(a.NumericalValue==9007199254740993); a.ShowAsHex=true; assert(a.Value=='0020000000000001'); a.ShowAsHex=false; a.ShowAsSigned=true; a.NumericalValue=-1; assert(a.Value=='-1')", "MemoryRecord numeric properties retain 64-bit signed and unsigned payloads");
        await Run("a.Type=vtSingle; a.NumericalValue=1.25; assert(a.NumericalValue==1.25); a.ShowAsHex=true; a.NumericalValue=3.5; assert(a.Value=='40600000' and a.NumericalValue==3.5); a.ShowAsHex=false; a.Type=vtDword; a.Value='10'", "NumericalValue handles floating values and hexadecimal bit patterns");
        await Run("group=al.createMemoryRecord(); group.Description='分组'; group.IsGroupHeader=true; b.appendToEntry(group); p.Parent=group; assert(group.Count==2 and group[0]==b and group.Child[1]==p and b.Parent==group); assert(not pcall(function() group.Parent=b end)); assert(not pcall(function() group.Parent=group end)); b.Parent=nil; assert(group.Count==1 and b.Parent==nil)", "Lua hierarchy movement preserves identities and rejects cycles");
        await Run("a.ID=100; assert(al.getMemoryRecordByID(100)==a); assert(not pcall(function() b.ID=100 end)); assert(a.ID==100 and b.ID~=100)", "document IDs change without replacing userdata and duplicate IDs reject atomically");
        await Run($"txt=al.createMemoryRecord(); txt.Address=0x{buffer + 0x200:X}; txt.Type=vtUnicodeString; txt.String.Size=8; txt.Value='中文'; assert(txt.String.Unicode and txt.Value=='中文'); txt.String.Codepage=true; assert(not txt.String.Unicode); txt.Type=vtByteArray; txt.Aob.Size=3; txt.ShowAsHex=true; txt.Value='11 22 33'; assert(txt.Value=='11 22 33'); txt.Type=vtBinary; txt.ShowAsHex=false; txt.Binary.Startbit=7; txt.Binary.Size=9; txt.Value='257'; assert(txt.NumericalValue==257 and txt.Value=='257')", "record-specific string, byte-array and binary properties reach the existing codecs");
        await Run("local old=txt.Binary.Size; assert(not pcall(function() txt.Binary.Size=0 end)); assert(txt.Binary.Size==old); assert(not pcall(function() a.Type=999 end)); assert(a.Type==vtDword)", "invalid record properties do not partially replace the live definition");
        await Run("a.beginEdit(); a:beginEdit(); a.endEdit(); a.Description='编辑中'", "beginEdit is a nested edit marker");
        var locked = await table.ReadValuesAsync();
        CheatTableEntry a = table.Document.EnumerateEntries().Single(entry => entry.Id == 100);
        Check(locked.Records[a].IsBeingEdited, "Lua edit marker reaches snapshots while the entry remains readable");
        try { await table.UpdateAsync(a, a.Clone()); throw new Exception("UI replaced a record during beginEdit"); }
        catch (InvalidOperationException exception) when (exception.Message.Contains("endEdit")) { Check(true, "UI definition editing respects Lua beginEdit ownership"); }
        try { await table.WriteAsync(a, "999"); throw new Exception("UI wrote a record during beginEdit"); }
        catch (InvalidOperationException exception) when (exception.Message.Contains("endEdit")) { Check(true, "UI value editing respects Lua beginEdit ownership"); }
        await Run("a.endEdit(); a.endEdit(); a.Active=true; assert(a.Active); a.beginEdit(); assert(a.Active); a.endEdit()", "endEdit is idempotent at zero and editing does not deactivate a frozen entry");
        session.WriteBytes(buffer, BitConverter.GetBytes(77));
        await table.RefreshAsync();
        Check(BitConverter.ToInt32(session.ReadBytes(buffer, 4)) == 10, "Lua activation uses the real freeze worker state");
        session.WriteBytes(buffer, BitConverter.GetBytes(99));
        await Run("a.Type=vtWord; assert(a.Active)", "active type edit preserves activation");
        await table.RefreshAsync();
        Check(BitConverter.ToUInt16(session.ReadBytes(buffer, 2)) == 10, "changing an active type retains the original frozen literal instead of capturing current target data");
        await Run("a.Type=vtDword", "restore active record type");
        await Run("a.Value='[value+1]'; assert(a.Value=='11')", "Lua updates an active record with a reusable frozen expression");
        await table.RefreshAsync();
        Check(BitConverter.ToInt32(session.ReadBytes(buffer, 4)) == 12, "Lua-installed frozen expression reevaluates outside the script call");
        await Run("a.Active=false; assert(not a.Active); memoryrecord_freeze(a,1); assert(a.AllowIncrease); memoryrecord_unfreeze(a)", "Lua activation and legacy ordered freeze controls share runtime behavior");
        await Run("events={}; function onMemRecPreExecute(m,want) table.insert(events,'pre:'..tostring(want)) end; function onMemRecPostExecute(m,want,ok) table.insert(events,'post:'..tostring(ok)) end; a.OnActivate=function(m,before,current) assert(m==a); table.insert(events,'activate:'..tostring(before)..':'..tostring(current)); return false end; a.Active=true; assert(not a.Active and #events==2)", "activation callbacks can veto before any freeze state is changed");
        await Run("events={}; a.OnActivate=function(m,before,current) table.insert(events,'activate:'..tostring(before)..':'..tostring(current)); return true end; a.Active=true; assert(a.Active and table.concat(events,',')=='pre:true,activate:true:false,post:true,activate:false:true')", "global and per-record activation callbacks run in CE order with accurate state");
        await Run("a.OnDeactivate=function(m,before,current) return not before end; a.Active=false; assert(a.Active); assert(not pcall(function() a.delete() end)); assert(al.getMemoryRecordByID(100)==a and a.Active); a.OnDeactivate=nil; a.Active=false; events={}", "vetoed deactivation blocks deletion and preserves the active entry");
        CheatTableEntry callbackEntry = table.Document.EnumerateEntries().Single(entry => entry.Id == 100);
        await table.SetActiveAsync(callbackEntry, true);
        await Run("assert(a.Active and #events==4); a.OnActivate=nil; onMemRecPreExecute=nil; onMemRecPostExecute=nil; a.Active=false", "UI/runtime activation invokes the same registered Lua callbacks");
        await Run("old=p; group.delete(); assert(al.getMemoryRecordByDescription('指针')==nil); assert(not pcall(function() return old.Value end)); replacement=al.createMemoryRecord(); replacement.ID=groupID or 200; assert(not pcall(function() old.Description='stale' end))", "deleting a parent invalidates all descendant handles");
        await Run("a.Value='[memrec.ID]'; assert(a.Value=='100'); assert(not pcall(function() a.Value='[(function() memrec.delete(); return 1 end)()]' end)); assert(al.getMemoryRecordByID(100)==a)", "expression memrec is the real object and cannot delete its executing record");
        var huge = await table.ExecuteTableScriptAsync("a.Description=string.rep('x',200000); assert(#a.Description==200000); a.Description='after-large-text'");
        Check(huge.Succeeded, "record strings transfer their actual length without fixed multi-megabyte buffers: " + huge.ErrorText);
        Stopwatch watch = Stopwatch.StartNew();
        var budget = await table.ExecuteTableScriptAsync("function innerLoop() while true do end end; pcall(function() a.Value='[innerLoop()]' end); error('budget escaped')").WaitAsync(TimeSpan.FromSeconds(5));
        Check(!budget.Succeeded && budget.ErrorText.Contains("budget") && !budget.ErrorText.Contains("escaped") && watch.Elapsed < TimeSpan.FromSeconds(3), "nested expression budget abort propagates through managed callbacks and pcall");
        await Run("a.Value='123'; assert(a.Value=='123'); print('usable-again')", "shared VM remains usable after nested budget abort");
        var persisted = CheatTableDocument.Parse(await table.ExportAsync());
        Check(persisted.EnumerateEntries().Any(entry => entry.Id == 100 && entry.Description == "after-large-text"), "Lua definitions and hierarchy persist to CT");
        await table.LoadAsync(new CheatTableDocument());
        await Run("assert(getAddressList().Count==0 and a==nil)", "document replacement resets script object roots");
    }
    private static void Check(bool success, string description)
    {
        if (!success) throw new InvalidOperationException("FAIL " + description);
        Console.WriteLine("PASS " + description);
    }
}
