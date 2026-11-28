using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using DogeDebugger.Core.Search;
using DogeDebugger.Debugger.Session;

internal static class CustomScanVerification
{
    private sealed class ProgressSink(Action<MemoryScanProgress> action) : IProgress<MemoryScanProgress>
    { public void Report(MemoryScanProgress value) => action(value); }
    private static MemoryValueScanOptions Options(ulong address, int bytes, string name, string value = "0") => new()
    { Kind = MemoryValueKind.Custom, CustomTypeName = name, StartAddress = address, EndAddress = address + (uint)bytes, Value = value, Alignment = 1 };
    internal static async Task RunAsync(DebuggerSession session)
    {
        ulong address = session.Target.AllocateMemory(0, 2 * 1024 * 1024 + 4096, 0x04);
        Check(address != 0, "allocate custom scan fixture");
        DiskScanSettings settings = new(Path.Combine(AppContext.BaseDirectory, "custom-scan-tests", Guid.NewGuid().ToString("N")));
        await using AddressTableRuntime table = new(session.Target, TimeSpan.FromSeconds(60));
        try
        {
            await Script(table, """
                calls=0
                registerCustomTypeLua('be16',2,function(a,b,address) calls=calls+1; return (a<<8)|b end,function(v,address) return (v>>8)&255,v&255 end)
                registerCustomTypeLua('i32',4,function(a,b,c,d,address) return a|(b<<8)|(c<<16)|(d<<24) end,function(v,address) return v&255,(v>>8)&255,(v>>16)&255,(v>>24)&255 end)
                registerCustomTypeLua('float',4,function(a,b,c,d,address) return string.unpack('<f',string.char(a,b,c,d)) end,function(v,address) return string.byte(string.pack('<f',v),1,4) end,true)
                local txt=registerCustomTypeLua('text',4,function(a,b,c,d,address) return string.char(a,b,c,d) end,function(v,address) return string.byte(v,1,4) end)
                txt.scriptUsesString=true
                """, "register custom scan integer, Single and text fixtures");
            await VerifyNumeric(session, table, address, settings);
            await VerifyFloats(session, table, address, settings);
            await VerifyStrings(session, table, address, settings);
            await VerifySnapshots(session, table, address, settings);
            await VerifyBoundaries(session, table, address, settings);
            await VerifyLargePayloads(session, table, address, settings);
            await VerifyConcurrency(session, table, address, settings);
            await VerifyFailures(session, table, address, settings);
            Check(Directory.GetFiles(settings.Directory!).Length == 0, "custom scans and failed operations release every temporary storage file");
        }
        finally { session.Target.FreeMemory(address); }
    }
    private static async Task VerifyNumeric(DebuggerSession session, AddressTableRuntime table, ulong address, DiskScanSettings settings)
    {
        int[] values = [-3, -1, 0, 10, 20, int.MaxValue];
        byte[] bytes = values.SelectMany(BitConverter.GetBytes).ToArray(); session.WriteBytes(address, bytes);
        var options = Options(address, bytes.Length, "i32"); options.Alignment = 4;
        foreach ((MemoryValueComparison comparison, string value, string? second, int[] expected) in new[]
        {
            (MemoryValueComparison.Exact, "4294967295", (string?)null, new[]{1}),
            (MemoryValueComparison.GreaterThan,"-1",(string?)null,new[]{2,3,4,5}),
            (MemoryValueComparison.LessThan,"0",(string?)null,new[]{0,1}),
            (MemoryValueComparison.Between,"0","4294967295",new[]{0,1,2,3,4,5}),
            (MemoryValueComparison.Between,"-3","0",new[]{0,1,2}),
            (MemoryValueComparison.NotEqual,"10",(string?)null,new[]{0,1,2,4,5})
        })
        {
            options.Comparison = comparison; options.Value = value; options.SecondValue = second;
            using var disk = await table.ScanCustomValuesToDiskAsync(session, options, settings: settings);
            var memory = await table.ScanCustomValuesAsync(session, options);
            var expectedAddresses = expected.Select(i => address + (uint)(i * 4)).ToArray();
            Check(disk.ReadPage(0, 100).Select(row => row.Address).SequenceEqual(expectedAddresses) && memory.Matches.Select(row => row.Address).SequenceEqual(expectedAddresses),
                $"custom Int32 {comparison} uses CE signed/unsigned interpretation: {value}, {second}");
        }
        options.Comparison = MemoryValueComparison.UnknownInitialValue; options.Value = "";
        using var first = await table.ScanCustomValuesToDiskAsync(session, options, settings: settings);
        session.WriteBytes(address + 12, BitConverter.GetBytes(12));
        options.Comparison = MemoryValueComparison.IncreasedBy; options.Value = "2";
        using var increased = await table.ScanCustomValuesToDiskAsync(session, options, first, settings: settings);
        Check(increased.Count == 1 && increased.ReadPage(0, 1)[0] is { DisplayValue: "12", PreviousValueText: "10" }, "custom increased-by compares both converted generations");
        options.Comparison = MemoryValueComparison.DecreasedBy; options.Value = "4294967295";
        using var none = await table.ScanCustomValuesToDiskAsync(session, options, first, settings: settings);
        Check(none.Count == 0, "custom UInt32 delta does not wrap its widened integer comparison");
        options.Comparison = MemoryValueComparison.IncreasedBy; options.Percentage = true; options.Value = "10"; options.SecondValue = "30";
        using var percent = await table.ScanCustomValuesToDiskAsync(session, options, first, settings: settings);
        Check(percent.Count == 1 && percent.ReadPage(0, 1)[0].Address == address + 12, "custom percentage increased-by applies CE open bounds to converted integers");
        options.Percentage = false; options.Comparison = MemoryValueComparison.Changed; options.Value = "";
        var captured = await table.ScanCustomValuesAsync(session, Options(address, bytes.Length, "i32").withComparison(MemoryValueComparison.UnknownInitialValue));
        session.WriteBytes(address + 4, BitConverter.GetBytes(23));
        var refined = await table.ScanCustomValuesAsync(session, options, captured.Matches);
        Check(refined.Matches.Any(row => row.Address == address + 4 && row.PreviousValueText == "-1"), "in-memory custom result refinement retains its captured raw field");
    }
    private static MemoryValueScanOptions withComparison(this MemoryValueScanOptions options, MemoryValueComparison comparison)
    { options.Comparison = comparison; return options; }
    private static async Task VerifyFloats(DebuggerSession session, AddressTableRuntime table, ulong address, DiskScanSettings settings)
    {
        float[] values = [1.5f, 1.625f, 1.75f, float.PositiveInfinity, float.NaN];
        session.WriteBytes(address, values.SelectMany(BitConverter.GetBytes).ToArray());
        var options = Options(address, 20, "float", "1.625"); options.Alignment = 4; options.FloatMode = MemoryFloatScanMode.Exact;
        using var exact = await table.ScanCustomValuesToDiskAsync(session, options, settings: settings);
        Check(exact.Count == 1 && exact.ReadPage(0, 1)[0].DisplayValue == "1.625", "custom Single exact scan compares the conversion output");
        options.Value = "1.6"; options.FloatMode = MemoryFloatScanMode.ExtremeRounded;
        using var extreme = await table.ScanCustomValuesToDiskAsync(session, options, settings: settings);
        Check(extreme.Count == 1 && extreme.ReadPage(0, 1)[0].Address == address + 4, "CE custom extreme-rounded float excludes its lower endpoint");
        options.Comparison = MemoryValueComparison.UnknownInitialValue;
        using var first = await table.ScanCustomValuesToDiskAsync(session, options, settings: settings);
        options.Comparison = MemoryValueComparison.Unchanged;
        using var unchanged = await table.ScanCustomValuesToDiskAsync(session, options, first, settings: settings);
        Check(unchanged.Count == 4 && unchanged.ReadPage(0, 10).Any(row => row.DisplayValue == "Infinity"), "custom float unknown baseline retains infinity; equality excludes NaN");
        options.Comparison = MemoryValueComparison.Changed;
        using var changed = await table.ScanCustomValuesToDiskAsync(session, options, first, settings: settings);
        Check(changed.Count == 1 && changed.ReadPage(0, 1)[0].Address == address + 16, "CE custom NaN compares unequal to itself in a changed scan");
        options.Comparison=MemoryValueComparison.GreaterThan;options.Value="100";
        using var greater=await table.ScanCustomValuesToDiskAsync(session,options,settings:settings);
        Check(greater.Count==1 && greater.ReadPage(0,1)[0].Address==address+12,"custom float ordered comparisons retain CE infinity semantics instead of ordinary scan filtering");
    }
    private static async Task VerifyStrings(DebuggerSession session, AddressTableRuntime table, ulong address, DiskScanSettings settings)
    {
        session.WriteBytes(address, "Ab CAb cXYZZ"u8);
        var options = Options(address, 12, "text", "Ab c"); options.Alignment = 4;
        using var sensitive = await table.ScanCustomValuesToDiskAsync(session, options, settings: settings);
        Check(sensitive.Count == 1 && sensitive.ReadPage(0, 1)[0].Address == address + 4, "custom string exact scan uses full converted text");
        options.IgnoreCase = true;
        using var insensitive = await table.ScanCustomValuesToDiskAsync(session, options, settings: settings);
        Check(insensitive.Count == 2 && insensitive.ReadPage(0, 10).Select(row => row.DisplayValue).SequenceEqual(new[] { "Ab C", "Ab c" }), "custom string ignore-case matching preserves captured display case");
        options.Value = "XYZZ";
        using var refined = await table.ScanCustomValuesToDiskAsync(session, options, insensitive, settings: settings);
        Check(refined.Count == 0, "custom string rescan cannot admit a new address outside the current candidate set");
        options.Comparison = MemoryValueComparison.Changed;
        await Reject<NotSupportedException>(async () => { using var _ = await table.ScanCustomValuesToDiskAsync(session, options, insensitive, settings: settings); }, "custom string rejects unsupported historical numeric comparisons");
        var captured = insensitive.ReadPage(0, 1)[0];
        await Script(table, "getCustomType('text').destroy()", "remove a custom text type after its scan");
        Check(insensitive.ReadPage(0, 1)[0].DisplayValue == captured.DisplayValue, "custom disk pagination never invokes a removed conversion function");
        var entry = SavedAddressTableCodec.FromMatch(captured);
        Check(entry.IsCustom && entry.CustomTypeName == "text", "custom string result transfers the captured custom type name");
    }
    private static async Task VerifySnapshots(DebuggerSession session, AddressTableRuntime table, ulong address, DiskScanSettings settings)
    {
        const int count = 8193;
        byte[] bytes = new byte[count * 2];
        for (int i = 0; i < count; i++) BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(i * 2), 100);
        session.WriteBytes(address, bytes);
        await Script(table, "calls=0", "reset conversion call counter");
        var options = Options(address, bytes.Length, "be16"); options.Alignment = 2; options.MaximumResults = 3; options.Comparison = MemoryValueComparison.UnknownInitialValue;
        using var first = await table.ScanCustomValuesToDiskAsync(session, options, settings: settings);
        Check(first.IsRawSnapshot && first.Count == count && first.StorageBytes == bytes.Length + 32, "custom unknown scan stores compact raw memory rather than duplicated per-candidate logical values");
        var rawPage = first.ReadPage(count - 2, 2);
        Check(rawPage.Count == 2 && rawPage[0].CurrentBytes.SequenceEqual(new byte[] { 0,100 }) && rawPage[0].DisplayValue.Contains("未转换"), "custom unknown deep-page lookup exposes raw samples without executing Lua");
        await Script(table, "assert(calls==0)", "unknown scan and raw paging invoke zero custom conversions");
        ulong changedAddress = address + (count - 1) * 2;
        session.WriteBytes(changedAddress, [0,110]); options.Comparison = MemoryValueComparison.Changed;
        using var changed = await table.ScanCustomValuesToDiskAsync(session, options, first, settings: settings);
        Check(changed.Count == 1 && changed.ReadPage(0, 1)[0] is { DisplayValue: "110", PreviousValueText: "100" }, "custom refine evaluates current and historical bytes at their original address");
        using SavedScanCatalog catalog = new(); catalog.SetFirst(first); catalog.Save("stage", changed);
        using var named = catalog.Acquire("stage");
        session.WriteBytes(changedAddress, [0,100]); options.Comparison = MemoryValueComparison.Unchanged;
        using var restored = await table.ScanCustomValuesToDiskAsync(session, options, changed, first, settings, token: default);
        Check(restored.Count == 1 && restored.ReadPage(0,1)[0].PreviousValueText == "100", "compare-first custom scan finds a value restored to its first snapshot");
        session.WriteBytes(changedAddress,[0,120]); options.Comparison=MemoryValueComparison.IncreasedBy; options.Value="10";
        using var increased=await table.ScanCustomValuesToDiskAsync(session,options,changed,named,settings);
        Check(increased.Count==1 && increased.ReadPage(0,1)[0].PreviousValueText=="110","named custom baseline supplies its original captured bytes for increased-by comparison");
        options.Comparison=MemoryValueComparison.Exact;options.Value="100";
        using var materialized=await table.ScanCustomValuesToDiskAsync(session,options,settings:settings);
        foreach(int start in new[]{0,255,256,257,8190})
            Check(materialized.ReadPage(start,3).All(row=>row.DisplayValue=="100" && row.CustomFormat==materialized.CustomFormat),$"custom result sparse paging retains logical value and type at {start}");
        var limited=await table.ScanCustomValuesAsync(session,options);
        Check(limited.Truncated && limited.Matches.Count==3,"custom in-memory scan respects the legacy result cap");
        await Script(table,"snapshotCalls=calls","capture post-scan conversion count");
        _=materialized.ReadPage(4000,100);_=named.ReadPage(0,1);
        await Script(table,"assert(calls==snapshotCalls)","materialized custom paging and retained snapshots do not rerun conversion side effects");
        using var exactAgain=await table.ScanCustomValuesToDiskAsync(session,options,materialized,settings:settings);
        Check(exactAgain.ReadPage(0,1)[0].PreviousValueText=="100","absolute custom rescan preserves the captured previous display without re-converting old bytes");
        await Script(table,$"assert(calls==snapshotCalls+{materialized.Count})","absolute custom scan executes only the current conversion once per candidate");
        await Script(table,"getCustomType('be16').preferedAlignment=4","change the custom definition revision");
        await Reject<InvalidOperationException>(async()=>{using var _=await table.ScanCustomValuesToDiskAsync(session,options,materialized,settings:settings);},"custom rescan rejects a changed definition revision");
        Check(materialized.ReadPage(0,1)[0].DisplayValue=="100","old custom generation remains readable after type revision changes");
        await using AddressTableRuntime other=new(session.Target);
        await Script(other,CustomTypeVerification.BigEndianScript.Replace("大端 16","be16"),"register same-name custom type in another table");
        await Reject<InvalidOperationException>(async()=>{using var _=await other.ScanCustomValuesToDiskAsync(session,options,materialized,settings:settings);},"custom generations reject a same-name converter owned by another table");
        await Script(table,"getCustomType('be16').preferedAlignment=2","restore preferred alignment for later scans");
    }
    private static async Task VerifyBoundaries(DebuggerSession session, AddressTableRuntime table, ulong address, DiskScanSettings settings)
    {
        const int bytes=1024*1024+17; byte[] data=new byte[bytes];
        int[] indices=[4095,1024*1024-1,bytes-2];foreach(int i in indices){data[i]=0x12;data[i+1]=0x34;}session.WriteBytes(address,data);
        var options=Options(address,bytes,"be16","4660");
        using var scan=await table.ScanCustomValuesToDiskAsync(session,options,settings:settings);
        Check(scan.ReadPage(0,10).Select(row=>row.Address).SequenceEqual(indices.Select(i=>address+(uint)i)),"custom values survive page, chunk and final-range boundaries");
        options.EndAddress--;
        using var shortened=await table.ScanCustomValuesToDiskAsync(session,options,settings:settings);
        Check(shortened.Count==2,"custom scan never reads a candidate beyond the requested range");
        await Script(table,"registerCustomTypeLua('parity',2,function(a,b,address) return (a~(address&255))&1 end,function(v,address) return v~(address&255),0 end)","register address-dependent lossy custom converter");
        byte[] encoded=Enumerable.Range(0,32).SelectMany(i=>new[]{(byte)((address+(uint)(i*2))&255),(byte)0}).ToArray();session.WriteBytes(address,encoded);
        options=Options(address,64,"parity");options.Alignment=2;options.Comparison=MemoryValueComparison.UnknownInitialValue;
        using var first=await table.ScanCustomValuesToDiskAsync(session,options,settings:settings);
        session.WriteBytes(address+1,[255]);options.Comparison=MemoryValueComparison.Changed;
        using var noChange=await table.ScanCustomValuesToDiskAsync(session,options,first,settings:settings);
        Check(noChange.Count==0,"raw custom bytes may change without a converted-value change");
        session.WriteBytes(address+20,[(byte)(((address+20)&255)^1)]);
        using var change=await table.ScanCustomValuesToDiskAsync(session,options,first,settings:settings);
        Check(change.Count==1 && change.ReadPage(0,1)[0].Address==address+20,"custom comparison passes each candidate address to both conversions");
    }
    private static async Task VerifyFailures(DebuggerSession session, AddressTableRuntime table, ulong address, DiskScanSettings settings)
    {
        session.WriteBytes(address,[0,100,0,100]);var options=Options(address,4,"be16","100");options.Alignment=2;
        using var baseline=await table.ScanCustomValuesToDiskAsync(session,options,settings:settings);
        using CancellationTokenSource cancellation=new();
        await Reject<OperationCanceledException>(async()=>{using var _=await table.ScanCustomValuesToDiskAsync(session,options,settings:settings,progress:new ProgressSink(_=>cancellation.Cancel()),token:cancellation.Token);},"custom cancellation deletes the unpublished generation and releases its type lease");
        await Reject<IOException>(async()=>{using var _=await table.ScanCustomValuesToDiskAsync(session,options,settings:new(settings.Directory,32));},"custom storage budget failure does not publish partial results");
        await Script(table,"registerCustomTypeLua('broken',1,function() error('scan sentinel') end,function(v) return v end)","register failing scan conversion");
        options=Options(address,4,"broken","1");
        await Reject<FormatException>(async()=>{using var _=await table.ScanCustomValuesToDiskAsync(session,options,settings:settings);},"custom conversion failure aborts the scan instead of fabricating zero results");
        options.Comparison=MemoryValueComparison.UnknownInitialValue;
        using var raw=await table.ScanCustomValuesToDiskAsync(session,options,settings:settings);
        Check(raw.Count==4,"unknown custom scan does not execute a failing conversion");
        options.Comparison=MemoryValueComparison.Exact;
        await Reject<FormatException>(async()=>{using var _=await table.ScanCustomValuesToDiskAsync(session,options,raw,settings:settings);},"first refine of raw custom memory exposes conversion errors");
        await Script(table,"getCustomType('broken').destroy(); registerCustomTypeLua('lease',1,function(b,address) assert(not pcall(function() getCustomType('lease').name='renamed' end)); return b end,function(v) return v end)","register scan lease regression converter");
        options=Options(address,4,"lease","0");using var lease=await table.ScanCustomValuesToDiskAsync(session,options,settings:settings);
        Check(lease.Count==2,"scan pins the type definition while callbacks attempt mutation");
        await Script(table,"getCustomType('lease').name='after scan'","type lease is released after successful scanning");
        await Script(table,"registerCustomTypeLua('loop',1,function(b,address) while true do end end,function(v) return v end)","register budget-exhausting custom scan converter");
        await Reject<FormatException>(async()=>{using var _=await table.ScanCustomValuesToDiskAsync(session,Options(address,1,"loop","0"),settings:settings);},"custom scan budget failure unwinds native conversion and scan leases");
        await Script(table,"getCustomType('loop').destroy()","type registry remains mutable after a failed scan");
        await table.LoadAsync(new CheatTableDocument());
        Check(baseline.ReadPage(0,1)[0].DisplayValue=="100" && raw.ReadPage(0,1)[0].DisplayValue.Contains("未转换"),"custom scan files outlive their closed Lua registry without retaining interpreter callbacks");
    }
    private static async Task VerifyConcurrency(DebuggerSession session, AddressTableRuntime table, ulong address, DiskScanSettings settings)
    {
        session.WriteBytes(address,[0,100,0,100]); var options=Options(address,4,"be16","100"); options.Alignment=2;
        var previous=await table.ScanCustomValuesToDiskAsync(session,options,settings:settings);
        using ManualResetEventSlim entered=new(), resume=new();
        bool blocked=false;
        var sink=new ProgressSink(_=>
        {
            if(blocked)return;blocked=true;entered.Set();
            if(!resume.Wait(TimeSpan.FromSeconds(5)))throw new TimeoutException("Custom scan concurrency barrier.");
        });
        var pending=table.ScanCustomValuesToDiskAsync(session,options,previous,settings:settings,progress:sink);
        Task<DogeDebugger.Debugger.Scripting.LuaScriptExecutionResult>? script=null;
        Task<AddressTableSnapshot>? refresh=null;
        try
        {
            Check(entered.Wait(TimeSpan.FromSeconds(5)),"custom rescan enters while owning its table gate and source storage");
            previous.Dispose();options.CustomTypeName="missing";options.Value="999";
            script=table.ExecuteTableScriptAsync("queuedAfterScan=true");refresh=table.ReadValuesAsync();
            Check(!script.IsCompleted && !refresh.IsCompleted && File.Exists(previous.StoragePath),"table scripts and refresh queue behind the custom scan while retired source storage stays leased");
        }
        finally{resume.Set();}
        using var result=await pending.WaitAsync(TimeSpan.FromSeconds(5));
        Check(result.Count==2 && result.CustomFormat!.Type.Name=="be16" && !File.Exists(previous.StoragePath),"custom rescan owns captured options and finishes before retiring its source file");
        Check((await script!).Succeeded,"queued table script resumes when custom scanning releases its gate");await refresh!;
        await Script(table,"assert(queuedAfterScan)","custom scan preserves the shared table environment for subsequent work");
    }
    private static async Task VerifyLargePayloads(DebuggerSession session, AddressTableRuntime table, ulong address, DiskScanSettings settings)
    {
        var options=Options(address+1,1024*1024+129,"be16");options.Alignment=3;options.Comparison=MemoryValueComparison.UnknownInitialValue;
        using var raw=await table.ScanCustomValuesToDiskAsync(session,options,settings:settings);
        ulong first=(options.StartAddress+2)/3*3;
        long expected=(long)((options.EndAddress-2-first)/3+1);
        Check(raw.Count==expected && raw.StorageBytes<1024*1024+512,"custom raw snapshot counts absolute stride-three candidates across chunk boundaries compactly");
        foreach(long rank in new[]{0L,1,expected/2,expected-3,expected-1})
        {
            var page=raw.ReadPage(rank,3);
            Check(page.Count==Math.Min(3,expected-rank) && page.Select((row,index)=>row.Address==first+(ulong)(rank+index)*3 && row.CurrentBytes.SequenceEqual(session.ReadBytes(row.Address,2))).All(value=>value),
                $"custom raw arithmetic page lookup is correct at rank {rank}");
        }
        await Script(table,"local t=registerCustomTypeLua('large text',1,function(b,address) return string.rep('x',1048576) end,function(v,address) return 0 end);t.scriptUsesString=true", "register maximum string-output converter");
        options=Options(address,3,"large text",new string('x',1024*1024));
        using var large=await table.ScanCustomValuesToDiskAsync(session,options,settings:settings);
        Check(large.Count==3 && large.ReadPage(0,1000).Count==1 && large.ReadPage(2,1)[0].DisplayValue.Length==1024*1024,"custom string result payload allows 1 MiB text plus backing bytes and bounds page expansion");
        await Script(table,"getCustomType('large text').destroy()","large output converter can retire while captured result pages remain readable");
        Check(large.ReadPage(1,1)[0].DisplayValue.All(c=>c=='x'),"captured large custom text survives native type removal");
    }
    private static async Task Script(AddressTableRuntime table,string source,string description)
    {var result=await table.ExecuteTableScriptAsync(source);Check(result.Succeeded,description+(result.Succeeded?"":": "+result.ErrorText));}
    private static async Task Reject<T>(Func<Task> action,string description) where T:Exception
    {try{await action();}catch(T){Check(true,description);return;}throw new InvalidOperationException("FAIL "+description);}
    private static void Check(bool condition,string description)
    {if(!condition)throw new InvalidOperationException("FAIL "+description);Console.WriteLine("PASS "+description);}
}
