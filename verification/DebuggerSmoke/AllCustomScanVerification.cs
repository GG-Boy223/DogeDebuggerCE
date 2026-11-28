using System.Buffers.Binary;
using System.IO;
using DogeDebugger.Core.Search;
using DogeDebugger.Debugger.Session;

internal static class AllCustomScanVerification
{
    private sealed class ProgressSink(Action<MemoryScanProgress> action) : IProgress<MemoryScanProgress>
    { public void Report(MemoryScanProgress value) => action(value); }
    internal const string Registration = """
        calls=0
        registerCustomTypeLua('be16',2,function(a,b,address) calls=calls+1; return (a<<8)|b end,function(v,address) return (v>>8)&255,v&255 end)
        registerCustomTypeLua('be16 copy',2,function(a,b,address) calls=calls+1; return (a<<8)|b end,function(v,address) return (v>>8)&255,v&255 end)
        registerCustomTypeLua('float32',4,function(a,b,c,d,address) return string.unpack('<f',string.char(a,b,c,d)) end,function(v,address) return string.byte(string.pack('<f',v),1,4) end,true)
        local s=registerCustomTypeLua('excluded text',2,function(a,b,address) error('AllTypes must never call text') end,function(v,address) return 0,0 end)
        s.scriptUsesString=true
        """;
    private static MemoryValueScanOptions Options(ulong address, int bytes, string value = "100") => new()
    { Kind = MemoryValueKind.AllTypes, IncludeCustomTypes = true, IncludedNumericTypes = MemoryScanNumericTypes.Byte | MemoryScanNumericTypes.Int16,
        StartAddress = address, EndAddress = address + (uint)bytes, Alignment = 1, AlignAllTypesNaturally = true, Value = value };
    internal static async Task RunAsync(DebuggerSession session)
    {
        ulong address = session.Target.AllocateMemory(0, 2 * 1024 * 1024 + 4096, 0x04);
        Check(address != 0, "allocate mixed AllTypes fixture");
        DiskScanSettings settings = new(Path.Combine(AppContext.BaseDirectory, "all-custom-tests", Guid.NewGuid().ToString("N")));
        await using AddressTableRuntime table = new(session.Target, TimeSpan.FromSeconds(60));
        try
        {
            await Script(table, Registration, "register numeric and excluded string AllTypes converters");
            await VerifyMixed(session, table, address, settings);
            await VerifyHistory(session, table, address, settings);
            await VerifyBoundaries(session, table, address, settings);
            await VerifyConcurrency(session, table, address, settings);
            await VerifyOwnedLifetimes(session, address, settings);
            await VerifyFailures(session, table, address, settings);
            Check(Directory.GetFiles(settings.Directory!).Length == 0, "mixed AllTypes releases completed, retained and failed cache files");
        }
        finally { session.Target.FreeMemory(address); }
    }
    private static async Task VerifyMixed(DebuggerSession session, AddressTableRuntime table, ulong address, DiskScanSettings settings)
    {
        session.WriteBytes(address, [0, 100, 0, 100, 100, 0, 1, 2, 0, 100, 0, 0]);
        var options = Options(address, 12);
        using var disk = await table.ScanCustomValuesToDiskAsync(session, options, settings: settings);
        var memory = await table.ScanCustomValuesAsync(session, options);
        string[] Expected() => new[] { "0:be16", "0:be16 copy", "1:Byte", "2:be16", "2:be16 copy", "3:Byte", "4:Byte", "4:Int16", "8:be16", "8:be16 copy", "9:Byte" };
        string Key(MemoryValueMatch row) => $"{row.Address-address}:{row.CustomFormat?.Type.Name ?? row.Kind.ToString()}";
        Check(disk.ReadPage(0,100).Select(Key).SequenceEqual(Expected()), "AllTypes preserves same-address built-in and custom records in CE type order");
        Check(memory.Matches.Select(Key).SequenceEqual(Expected()), "memory and disk AllTypes searches use the same mixed predicate pipeline");
        var memoryAgain = await table.ScanCustomValuesAsync(session, options, memory.Matches);
        Check(memoryAgain.Matches.Count == memory.Matches.Count && memoryAgain.Matches.All(row => row.PreviousValueText == "100"),
            "mixed in-memory absolute refinement retains captured custom values without reconstructing display text");
        Check(disk.AllFormat!.Entries.Length == 5 && disk.AllFormat.Entries.All(entry => entry.Custom?.Type.Kind != MemoryCustomValueKind.String), "string custom types are excluded from the AllTypes key space");
        var entry = SavedAddressTableCodec.FromMatch(disk.ReadPage(0,1)[0]);
        Check(entry.IsCustom && entry.CustomTypeName == "be16", "mixed AllTypes transfer retains the concrete custom type");
        options.MaximumResults = 3;
        Check((await table.ScanCustomValuesAsync(session, options)) is { Truncated: true, Matches.Count: 3 }, "mixed memory AllTypes honors its result cap without merging same-address types");
        options.IncludedNumericTypes = MemoryScanNumericTypes.None;
        using var customOnly = await table.ScanCustomValuesToDiskAsync(session, options, settings: settings);
        Check(customOnly.Count == 6 && customOnly.ReadPage(0,10).All(row => row.Kind == MemoryValueKind.Custom), "AllTypes permits only the custom category to be selected");
        options.AddressSuffix = "1"; options.Value = "25600";
        using var odd = await table.ScanCustomValuesToDiskAsync(session, options, settings: settings);
        Check(odd.Count == 2 && odd.ReadPage(0,10).All(row => row.Address == address+1), "CE custom AllTypes candidates do not inherit built-in natural or preferred alignment");
        await Reject<InvalidOperationException>(() => Task.Run(() => { using var _=session.ScanValuesToDisk(options,settings); }), "unbound custom AllTypes cannot silently fall back to ordinary numeric scans");
    }
    private static async Task VerifyHistory(DebuggerSession session, AddressTableRuntime table, ulong address, DiskScanSettings settings)
    {
        byte[] bytes = new byte[8193*2]; for(int i=0;i<bytes.Length;i+=2)bytes[i+1]=100; session.WriteBytes(address,bytes);
        var options=Options(address,bytes.Length); options.Comparison=MemoryValueComparison.UnknownInitialValue;
        await Script(table,"calls=0","reset mixed raw conversion counter");
        using var first=await table.ScanCustomValuesToDiskAsync(session,options,settings:settings);
        long expected=bytes.Length+(bytes.Length-1)/2+1+2*(bytes.Length-1)+(bytes.Length-3);
        Check(first.IsRawSnapshot && first.StorageBytes==bytes.Length+32 && first.Count==expected,"mixed unknown scan stores each raw byte once and counts all address/type interpretations");
        foreach(int start in new[]{0,255,256,257,10000,(int)expected-3})
        {
            var page=first.ReadPage(start,3);
            Check(page.Count==Math.Min(3,expected-start) && page.Where(row=>row.Kind==MemoryValueKind.Custom).All(row=>row.DisplayValue.Contains("未转换")),$"mixed raw arithmetic page at {start}");
        }
        await Script(table,"assert(calls==0)","mixed unknown first scan and paging execute no conversions");
        ulong last=address+(uint)bytes.Length-2; session.WriteBytes(last,[0,110]); options.Comparison=MemoryValueComparison.Changed;
        using var changed=await table.ScanCustomValuesToDiskAsync(session,options,first,settings:settings);
        var changedRows=changed.ReadPage(0,100);
        Check(changedRows.Count(row=>row.Address==last && row.Kind==MemoryValueKind.Custom)==2 && changedRows.Where(row=>row.Address==last && row.Kind==MemoryValueKind.Custom).All(row=>row.DisplayValue=="110" && row.PreviousValueText=="100"),"mixed changed rescan evaluates both converters against original bytes at the same address");
        using SavedScanCatalog catalog=new();catalog.SetFirst(first);catalog.Save("changed",changed);
        using var named=catalog.Acquire("changed");
        session.WriteBytes(last,[0,100]); options.Comparison=MemoryValueComparison.Unchanged;
        using var restored=await table.ScanCustomValuesToDiskAsync(session,options,changed,first,settings);
        Check(restored.Count==changed.Count,"mixed compare-first restores candidates using raw type-specific references");
        session.WriteBytes(last,[0,120]);options.Comparison=MemoryValueComparison.IncreasedBy;options.Value="10";
        using var by=await table.ScanCustomValuesToDiskAsync(session,options,changed,named,settings);
        Check(by.ReadPage(0,100).Count(row=>row.Address==last && row.CustomFormat is not null && row.PreviousValueText=="110" && row.DisplayValue=="120")==2,"named mixed reference distinguishes different custom types at one address");
        options.Comparison=MemoryValueComparison.Exact;options.Value="100";
        using var exact=await table.ScanCustomValuesToDiskAsync(session,options,settings:settings);
        await Script(table,"capturedCalls=calls","capture mixed materialized callback count");
        foreach(int start in new[]{255,256,257,4096}) Check(exact.ReadPage(start,3).Count==3,$"mixed materialized sparse page at {start}");
        await Script(table,"assert(calls==capturedCalls)","mixed materialized paging never reruns Lua");
        using var again=await table.ScanCustomValuesToDiskAsync(session,options,exact,settings:settings);
        Check(again.Count==exact.Count && again.ReadPage(0,1)[0].PreviousValueText=="100","absolute mixed rescan preserves its captured old logical value");
        options.Comparison=MemoryValueComparison.Unchanged;
        using var same=await table.ScanCustomValuesToDiskAsync(session,options,again,exact,settings);
        Check(same.Count==again.Count,"materialized reference lookup crosses sparse index boundaries with duplicate addresses");
        options.Comparison=MemoryValueComparison.Exact; options.Value="120";
        using var disjoint=await table.ScanCustomValuesToDiskAsync(session,options,settings:settings);
        options.Comparison=MemoryValueComparison.Unchanged;
        await Reject<InvalidOperationException>(async()=>{using var _=await table.ScanCustomValuesToDiskAsync(session,options,again,disjoint,settings);},"missing mixed reference key fails instead of borrowing another type or zero");
        await Script(table,"getCustomType('be16').preferedAlignment=8","change a type definition after a mixed scan");
        await Reject<InvalidOperationException>(async()=>{using var _=await table.ScanCustomValuesToDiskAsync(session,options,first,settings:settings);},"mixed rescan rejects a changed converter definition");
        Check(exact.ReadPage(0,1)[0].DisplayValue=="100","old mixed results remain readable after converter revision changes");
        await using var other=new AddressTableRuntime(session.Target);
        await Script(other,Registration,"register matching names in a different table");
        await Reject<InvalidOperationException>(async()=>{using var _=await other.ScanCustomValuesToDiskAsync(session,options,first,settings:settings);},"mixed baselines reject another table's same-name converters");
    }
    private static async Task VerifyBoundaries(DebuggerSession session, AddressTableRuntime table, ulong address, DiskScanSettings settings)
    {
        const int length=1024*1024+15;
        byte[] data=new byte[length];
        foreach(int offset in new[]{4095,1024*1024-1,length-2}){data[offset]=1;data[offset+1]=2;}
        session.WriteBytes(address,data);
        var options=Options(address,length,"258");options.IncludedNumericTypes=MemoryScanNumericTypes.None;options.AlignAllTypesNaturally=false;
        using var hits=await table.ScanCustomValuesToDiskAsync(session,options,settings:settings);
        Check(hits.ReadPage(0,100).Where(row=>row.CustomFormat?.Type.Name=="be16").Select(row=>row.Address).SequenceEqual(new[]{address+4095,address+1024*1024-1,address+length-2}),"mixed custom matching crosses page and 1 MiB windows and includes the final full field");
        options.Alignment=3;options.Comparison=MemoryValueComparison.UnknownInitialValue;
        using var raw=await table.ScanCustomValuesToDiskAsync(session,options,settings:settings);
        var expected=new List<(ulong Address,string Name)>();
        for(ulong candidate=address;candidate<address+length;candidate++)
        {
            if(candidate%3!=0)continue;
            if(candidate+2<=address+length){expected.Add((candidate,"be16"));expected.Add((candidate,"be16 copy"));}
            if(candidate+4<=address+length)expected.Add((candidate,"float32"));
        }
        Check(raw.Count==expected.Count,"mixed raw count respects non-power-of-two absolute stride across windows");
        foreach(int rank in new[]{0,255,256,expected.Count/2,expected.Count-4})
            Check(raw.ReadPage(rank,4).Select(row=>(row.Address,row.CustomFormat!.Type.Name)).SequenceEqual(expected.Skip(rank).Take(4)),$"mixed raw rank lookup matches independent enumeration at {rank}");
        session.WriteBytes(address,BitConverter.GetBytes(float.NaN));
        options=Options(address,4);options.IncludedNumericTypes=MemoryScanNumericTypes.Single;options.Alignment=4;options.Comparison=MemoryValueComparison.UnknownInitialValue;
        using var nonFinite=await table.ScanCustomValuesToDiskAsync(session,options,settings:settings);
        options.Comparison=MemoryValueComparison.Changed;
        using var nan=await table.ScanCustomValuesToDiskAsync(session,options,nonFinite,settings:settings);
        Check(nan.ReadPage(0,10).Any(row=>row.CustomFormat?.Type.Name=="float32" && row.DisplayValue=="NaN") && nan.ReadPage(0,10).All(row=>row.Kind!=MemoryValueKind.Single),"AllTypes keeps CE custom NaN comparison separate from built-in float filtering");
    }
    private static async Task VerifyConcurrency(DebuggerSession session, AddressTableRuntime table, ulong address, DiskScanSettings settings)
    {
        session.WriteBytes(address,new byte[32]);var options=Options(address,32,"0");
        using var entered=new ManualResetEventSlim();using var release=new ManualResetEventSlim();
        var progress=new ProgressSink(value=>{if(value.Completed==0){entered.Set();if(!release.Wait(TimeSpan.FromSeconds(10)))throw new TimeoutException("mixed scan barrier");}});
        Task<MemoryScanGeneration> scan=table.ScanCustomValuesToDiskAsync(session,options,settings:settings,progress:progress);
        Check(await Task.Run(()=>entered.Wait(TimeSpan.FromSeconds(5))),"mixed scan reaches a known active gate barrier");
        var queued=table.ExecuteTableScriptAsync("allQueueRan=true");options.Value="99";
        try{Check(!queued.IsCompleted,"same-table script queues while mixed converters are pinned");}
        finally{release.Set();}
        using var result=await scan;
        Check(result.Count>0 && (await queued).Succeeded,"mixed scan snapshots its request and releases the table gate");
        await Script(table,"assert(allQueueRan)","queued mixed-scan script completes after lease release");
    }
    private static async Task VerifyFailures(DebuggerSession session, AddressTableRuntime table, ulong address, DiskScanSettings settings)
    {
        var options=Options(address,64,"0");
        using var cancel=new CancellationTokenSource();cancel.Cancel();
        await Reject<OperationCanceledException>(async()=>{using var _=await table.ScanCustomValuesToDiskAsync(session,options,settings:settings,token:cancel.Token);},"mixed scans honor cancellation before gate acquisition");
        await Reject<IOException>(async()=>{using var _=await table.ScanCustomValuesToDiskAsync(session,options,settings:settings with{MaximumBytes=40});},"mixed result storage budget failure cleans up the uncommitted generation");
        await Script(table,"registerCustomTypeLua('broken',1,function(a,address) error('mixed conversion failure') end,function(v,address) return 0 end)","register a failing mixed converter");
        await Reject<FormatException>(async()=>{using var _=await table.ScanCustomValuesToDiskAsync(session,options,settings:settings);},"mixed converter errors propagate without substituting a default value");
        await Script(table,"getCustomType('broken').destroy()","failed mixed scan releases all converter pins");
        using var recovered=await table.ScanCustomValuesToDiskAsync(session,options,settings:settings);
        Check(recovered.Count>0,"mixed scan recovers after converter failure");
        await Script(table,"getCustomType('be16').destroy();getCustomType('be16 copy').destroy();getCustomType('float32').destroy()","remove numeric converters after mixed scan");
        Check(recovered.ReadPage(0,100).Any(row=>row.CustomFormat is not null),"mixed captured values survive removal of every numeric converter");
        options.IncludedNumericTypes=MemoryScanNumericTypes.None;
        using var noNumeric=await table.ScanCustomValuesToDiskAsync(session,options,settings:settings);
        Check(noNumeric.Count==0,"custom-only AllTypes with only string registrations yields no numeric matches");
    }
    private static async Task VerifyOwnedLifetimes(DebuggerSession session, ulong address, DiskScanSettings settings)
    {
        await using var table = new AddressTableRuntime(session.Target, TimeSpan.FromSeconds(60));
        await Script(table, Registration, "register isolated mixed lifetime fixture");
        session.WriteBytes(address, new byte[64]);
        var options = Options(address, 64, "0"); options.Comparison = MemoryValueComparison.UnknownInitialValue;
        var first = await table.ScanCustomValuesToDiskAsync(session, options, settings: settings);
        string path = first.StoragePath;
        options.Comparison = MemoryValueComparison.Unchanged;
        using var entered = new ManualResetEventSlim(); using var release = new ManualResetEventSlim();
        var progress = new ProgressSink(value =>
        { if (value.Completed == 0) { entered.Set(); if (!release.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException("retained mixed barrier"); } });
        var pending = table.ScanCustomValuesToDiskAsync(session, options, first, first, settings, progress);
        try
        {
            Check(await Task.Run(() => entered.Wait(TimeSpan.FromSeconds(5))), "mixed refinement reaches barrier with retained previous and reference owners");
            first.Dispose(); Check(File.Exists(path), "disposing the caller's raw owner does not remove an active mixed baseline");
        }
        finally { release.Set(); }
        using var completed = await pending;
        Check(completed.Count > 0 && !File.Exists(path), "mixed raw baseline is released only after candidate and reference readers finish");

        entered.Reset(); release.Reset(); using var cancellation = new CancellationTokenSource();
        var cancelled = table.ScanCustomValuesToDiskAsync(session, options, completed, settings: settings, progress: progress, token: cancellation.Token);
        try
        {
            Check(await Task.Run(() => entered.Wait(TimeSpan.FromSeconds(5))), "mixed cancellation targets a confirmed active scan");
            cancellation.Cancel();
        }
        finally { release.Set(); }
        await Reject<OperationCanceledException>(async () => { using var _ = await cancelled; }, "active mixed cancellation releases its uncommitted result and every type pin");
        Check(completed.ReadPage(0,1).Count == 1, "cancelled mixed rescan leaves the previous committed results readable");
        await Script(table, "getCustomType('be16').preferedAlignment=2", "mixed cancellation restores the table Lua execution scope");

        await Script(table, """
            registerCustomTypeLua('pin probe',1,function(a,address)
              getCustomType('be16 copy').preferedAlignment=9
              return a
            end,function(v,address) return v end)
            """, "register converter that attempts to mutate another participating type");
        options.Comparison = MemoryValueComparison.Exact;
        await Reject<FormatException>(async () => { using var _ = await table.ScanCustomValuesToDiskAsync(session, options, settings: settings); },
            "AllTypes pins the entire converter set before the first callback");
        await Script(table, "getCustomType('pin probe').destroy()", "cross-converter mutation failure releases all acquired pins");

        await Script(table, "registerCustomTypeLua('address byte',1,function(a,currentAddress) return currentAddress%256 end,function(v,address) return v end)",
            "register address-dependent mixed converter");
        options.Value = ((address+7)%256).ToString(); options.IncludedNumericTypes = MemoryScanNumericTypes.None;
        using var addressDependent = await table.ScanCustomValuesToDiskAsync(session, options, settings: settings);
        Check(addressDependent.ReadPage(0,100).Any(row => row.CustomFormat?.Type.Name == "address byte" && row.Address == address+7),
            "AllTypes passes each candidate's target address to custom conversion");
        options.Comparison = MemoryValueComparison.Unchanged;
        using var unchanged = await table.ScanCustomValuesToDiskAsync(session, options, addressDependent, settings: settings);
        Check(unchanged.Count == addressDependent.Count, "mixed historical conversion uses the same candidate address as current conversion");
        await table.DisposeAsync();
        Check(completed.ReadPage(0,100).Count > 0 && unchanged.ReadPage(0,100).Count > 0,
            "mixed storage and retained formats remain readable after the owning Lua VM is closed");
    }
    private static async Task Script(AddressTableRuntime table,string script,string description)
    { var result=await table.ExecuteTableScriptAsync(script);Check(result.Succeeded,description+ (result.Succeeded?"":" "+result.ErrorText)); }
    private static async Task Reject<T>(Func<Task> action,string description) where T:Exception
    {try{await action();}catch(T){Check(true,description);return;}throw new InvalidOperationException("FAIL "+description);}
    private static void Check(bool condition,string description)
    {if(!condition)throw new InvalidOperationException("FAIL "+description);Console.WriteLine("PASS "+description);}
}
