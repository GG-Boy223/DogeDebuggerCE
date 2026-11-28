using System.Diagnostics;
using System.IO;
using System.Text;
using DogeDebugger.Core.Search;
using DogeDebugger.Debugger.Session;

internal static class TableLuaVerification
{
    internal static async Task RunAsync(DebuggerSession session, ulong buffer)
    {
        await using AddressTableRuntime table = new(session.Target, TimeSpan.FromSeconds(60));
        CheatTableDocument document = new();
        CheatTableEntry value = new() { Id = 1, AddressExpression = buffer.ToString("X"), VariableType = "4 Bytes" };
        document.Entries.Add(value);
        document.PutFile("existing", [1, 2, 3]);
        document.SetLuaScript("error('imports must not execute Lua')");
        await table.LoadAsync(document);
        async Task Run(string source, string description)
        {
            var result = await table.ExecuteTableScriptAsync(source).WaitAsync(TimeSpan.FromSeconds(5));
            Check(result.Succeeded, description + (result.Succeeded ? "" : ": " + result.ErrorText));
        }
        await Run("assert(_VERSION == 'Lua 5.4'); shared = 9007199254740993; function transform(n) return n+7 end; print(shared)", "native table script executes with exact Lua integers");
        var output = await table.ExecuteTableScriptAsync("print(shared, type(findTableFile('existing')))");
        Check(output.Succeeded && output.OutputText.Contains("9007199254740993\tuserdata"), "table globals persist and TableFile uses real userdata");
        var binaryOutput = await table.ExecuteTableScriptAsync("print('A\\0B')");
        Check(binaryOutput.Succeeded && binaryOutput.OutputText == "A\0B\n", "Lua print output preserves embedded NUL bytes across the ABI");
        await Run("f=createTableFile('数据.bin'); s=f.getData(); assert(s==f.Stream); s.writeByte(0xAB); s:writeWord(0x1234); s.writeDword(0x89ABCDEF); s.writeQword(9007199254740993); s.writeFloat(1.25); s.writeDouble(-2.5); assert(s.Size==27)", "table streams write fixed-width numeric values with dot and colon methods");
        await Run("s.Position=0; assert(s.readByte()==0xAB and s:readWord()==0x1234 and s.readDword()==0x89ABCDEF and s.readQword()==9007199254740993 and s.readFloat()==1.25 and s.readDouble()==-2.5)", "stream numeric readback retains integer precision and IEEE values");
        Check(document.ReadFile("数据.bin").Length == 27 && document.ReadFile("数据.bin")[0] == 0xAB, "Lua stream mutations reach the existing document snapshot API");
        CheatTableFile immutable = document.FindFile("数据.bin")!;
        await Run("s.Position=0; s.writeByte(0xCD); assert(tablefile_getData(f).Position==1); assert(findTableFile('数据.bin')==f and s.Position==0)", "getData shares position while findTableFile resets it");
        Check(immutable.ReadBytes()[0] == 0xAB && document.ReadFile("数据.bin")[0] == 0xCD, "queued attachment snapshots stay immutable after Lua writes");
        await Run("assert(not pcall(function() createTableFile('existing') end)); assert(findTableFile('EXISTING')==nil); createTableFile('EXISTING'); assert(findTableFile('missing')==nil)", "duplicate names reject and case-sensitive lookup remains distinct");
        await Run("s.clear(); s.writeString('A\\0B',true); assert(s.Size==2); s.Position=0; assert(s.readString(2)=='A' and s.Position==2); s.clear(); s.writeAnsiString('中文'); s.Position=0; assert(s.readAnsiString()=='中文')", "stream strings preserve UTF-8 and CE NUL/length/terminator behavior");
        await Run("s.clear(); s.write({1,257,-1,4},3); assert(s.Size==3); s.Position=0; local b=s.read(10); assert(#b==3 and b[1]==1 and b[2]==1 and b[3]==255); local p=s.Position; assert(not pcall(function() s.readQword() end)); assert(s.Position==p)", "byte arrays wrap to bytes, short reads return only data and exact reads reject EOF");
        await Run("s.Size=8; s.Position=3; local b=s.read(5); for _,v in ipairs(b) do assert(v==0) end; s.Size=2; assert(s.Size==2 and s.Position==2); assert(not pcall(function() s.Size=-1 end)); assert(s.Size==2)", "stream resizing zero-fills growth, clamps position and rejects invalid ranges");
        await Run("s.Position=100; assert(s.readString(0)==''); s.write({}); s.writeString(''); assert(s.Size==2 and s.Position==100); s.Position=0", "empty stream operations beyond EOF neither read bytes nor grow storage");
        await Run("g=createTableFile('copy'); t=g.Stream; t.copyFrom(s,0); assert(t.Size==2 and s.Position==2); t.Position=1; s.Position=0; t:copyFrom(s,1); assert(t.Size==2); assert(not pcall(function() t.copyFrom(s,9) end)); assert(t.Size==2)", "copyFrom implements whole-source and counted copies without partial overread writes");
        await Run("assert(not pcall(function() s.destroy() end)); saved=s; tablefile_delete(f); assert(findTableFile('数据.bin')==nil); assert(not pcall(function() return saved.Size end)); f=createTableFile('数据.bin'); assert(f.Stream.Size==0 and not pcall(function() saved.writeByte(1) end))", "protected file stream cannot be destroyed and deleted aliases cannot follow a reused name");
        await Run("f.Name='renamed.bin'; f.doNotSave=true; f.Stream.writeDword(123); assert(findTableFile('renamed.bin')==f)", "TableFile name and doNotSave properties are live");
        string exported = await table.ExportAsync();
        Check(!exported.Contains("renamed.bin") && document.ReadFile("renamed.bin").Length == 4,
            "doNotSave omits CT persistence without removing the current file");
        CheatTableDocument clone = await table.CloneDocumentAsync();
        Check(clone.FindFile("renamed.bin")?.DoNotSave == true && clone.ReadFile("renamed.bin").Length == 4,
            "detached document clone retains temporary attachments");
        await table.ReplaceFilesAsync(clone);
        await Run("assert(f.Stream.Size==4); f.doNotSave=false", "unchanged attachment editor save retains live userdata identity");
        Check(CheatTableDocument.Parse(await table.ExportAsync()).ReadFile("renamed.bin").SequenceEqual(BitConverter.GetBytes(123)), "re-enabling save persists current stream bytes");
        var staleEditor = await table.CloneDocumentAsync();
        await Run("findTableFile('existing').Stream.writeByte(99)", "background Lua can modify attachments while an editor holds a draft");
        try { await table.ReplaceFilesAsync(staleEditor); throw new InvalidOperationException("Stale attachment editor overwrote Lua changes"); }
        catch (InvalidOperationException exception) when (exception.Message.Contains("编辑期间"))
        { Check(document.ReadFile("existing")[0] == 99, "stale attachment editor rejects conflicts and preserves the newer bytes"); }
        document.RemoveFile("copy");
        await Run("assert(not pcall(function() return t.Size end))", "document deletion invalidates existing Lua stream aliases");
        document.PutFile("renamed.bin", [7], replace: true);
        await Run("assert(not pcall(function() return f.Stream end)); assert(findTableFile('renamed.bin').Stream.readByte()==7)", "document replacement invalidates stale handles and exposes replacement bytes");
        session.WriteBytes(buffer, BitConverter.GetBytes(10));
        var write = await table.WriteAsync(value, "[transform(value)]");
        Check(write.Records[value].Error is null && BitConverter.ToInt32(session.ReadBytes(buffer, 4)) == 17,
            "table-defined Lua function is shared with real address-table value writes");
        ulong slot = buffer + 64, pointee = buffer + 128;
        session.WriteBytes(slot, session.Target.Is64Bit ? BitConverter.GetBytes(pointee) : BitConverter.GetBytes((uint)pointee));
        session.WriteBytes(pointee + 8, BitConverter.GetBytes(321));
        CheatTableEntry pointer = new() { AddressExpression = slot.ToString("X"), VariableType = "4 Bytes" };
        pointer.SetOffsets(["tableOffset()"]);
        await Run("function tableOffset() return 8 end", "table script defines a dynamic offset function");
        var pointed = await table.PreviewAsync(pointer);
        Check(pointed.Address == pointee + 8 && pointed.Value == "321", "table-defined functions share the actual pointer-offset environment");
        await using (AddressTableRuntime independent = new(session.Target, TimeSpan.FromSeconds(60)))
        {
            var isolated = await independent.ExecuteTableScriptAsync("assert(shared==nil and findTableFile('existing')==nil)");
            Check(isolated.Succeeded, "separate search tables do not inherit one another's Lua state or files");
            var capacity = await independent.ExecuteTableScriptAsync("local files={}; for i=1,4 do files[i]=createTableFile('large'..i); files[i].Stream.Size=64*1024*1024 end; local extra=createTableFile('extra'); assert(not pcall(function() extra.Stream.Size=1 end)); assert(extra.Stream.Size==0); for i=1,4 do files[i].delete() end; extra.Stream.Size=1; assert(extra.Stream.Size==1)");
            Check(capacity.Succeeded, "decoded stream budget rejects aggregate overflow before mutation and releases deleted storage: " + capacity.ErrorText);
        }
        string directory = Path.Combine(AppContext.BaseDirectory, "table-file-tests"); Directory.CreateDirectory(directory);
        string sourceFile = Path.Combine(directory, "输入.bin"), targetFile = Path.Combine(directory, "输出.bin");
        await File.WriteAllBytesAsync(sourceFile, [4, 5, 6]);
        string Quote(string path) => "[=[" + path + "]=]";
        await Run($"disk=createTableFile('disk',{Quote(sourceFile)}); d=disk.Stream; assert(d.readByte()==4); disk.saveToFile({Quote(targetFile)}); assert(d.Position==0); local ok,msg=d.loadFromFileNoError({Quote(sourceFile + ".missing")}); assert(ok==false and type(msg)=='string' and d.Size==3); assert(d.saveToFileNoError({Quote(targetFile)}))", "TableFile and stream disk operations report failures and preserve existing data");
        Check((await File.ReadAllBytesAsync(targetFile)).SequenceEqual(new byte[] { 4, 5, 6 }), "Unicode-path file export writes exact attachment bytes");
        var ordinaryError = await table.ExecuteTableScriptAsync("error('expected-script-error')");
        Check(!ordinaryError.Succeeded && ordinaryError.ErrorText.Contains("expected-script-error"), "table script errors reach the caller");
        await Run("local ok,a,b=pcall(function(n) return n,7 end,5); assert(ok and a==5 and b==7); local ok,msg=xpcall(function() error('bad') end,function(e) return 'handled' end); assert(not ok and msg=='handled'); local ok,n=xpcall(function(n) return n end,tostring,12); assert(ok and n==12)", "protected calls retain normal return values and error-handler semantics");
        Stopwatch watch = Stopwatch.StartNew();
        var loop = await table.ExecuteTableScriptAsync("while true do pcall(function() while true do end end) end").WaitAsync(TimeSpan.FromSeconds(5));
        Check(!loop.Succeeded && loop.ErrorText.Contains("budget") && watch.Elapsed < TimeSpan.FromSeconds(3), "pcall cannot swallow the native script instruction budget");
        var handledLoop = await table.ExecuteTableScriptAsync("xpcall(function() while true do end end,function(e) return 'ignored' end)").WaitAsync(TimeSpan.FromSeconds(5));
        Check(!handledLoop.Succeeded && handledLoop.ErrorText.Contains("budget"), "xpcall error handler cannot swallow the native instruction budget");
        await Run("assert(shared==9007199254740993); print('reusable')", "native shared state is reusable after errors and budget interruption");
        await Run("f=findTableFile('renamed.bin'); f.doNotSave=true", "temporary flag can be set after a replacement");
        document.PutFile("renamed.bin", [8], replace: true);
        Check(document.FindFile("renamed.bin")!.DoNotSave && !document.Serialize().Contains("renamed.bin"), "replacing temporary attachment bytes preserves its persistence choice");
        using CancellationTokenSource cancellation = new(); cancellation.Cancel();
        try { await table.ExecuteTableScriptAsync("while true do end", cancellation.Token); throw new InvalidOperationException("Cancelled script executed"); }
        catch (OperationCanceledException) { Check(true, "cancelled table script never enters the runtime queue"); }
        using CancellationTokenSource runningCancellation = new();
        Task<DogeDebugger.Debugger.Scripting.LuaScriptExecutionResult> running = table.ExecuteTableScriptAsync("while true do string.rep('x',1000000) end", runningCancellation.Token);
        await Task.Delay(20); runningCancellation.Cancel();
        var cancelled = await running.WaitAsync(TimeSpan.FromSeconds(5));
        Check(!cancelled.Succeeded && cancelled.ErrorText.Contains("cancelled", StringComparison.OrdinalIgnoreCase), "cancellation interrupts an executing native script between VM budgets");
        await Run("assert(not pcall(function() tablefile_delete(findTableFile('existing').Stream) end)); assert(findTableFile('existing')~=nil)", "legacy file deletion API cannot bypass protected stream ownership");
        await table.SaveTableScriptAsync("function tableFunction() return 123 end");
        Check(CheatTableDocument.Parse(await table.ExportAsync()).LuaScript.Contains("tableFunction"), "table script source persists with its CT document");
        await table.LoadAsync(new CheatTableDocument());
        await Run("assert(shared==nil and findTableFile('existing')==nil)", "loading a new table resets the previous Lua environment");
    }
    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("FAIL " + message);
        Console.WriteLine("PASS " + message);
    }
}
