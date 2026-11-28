using System.Diagnostics;
using System.IO;
using System.Text;
using DogeDebugger.Core.Search;
using DogeDebugger.Debugger.Session;

internal static class LiveScanResultsVerification
{
    internal static async Task RunAsync(DebuggerSession session)
    {
        ulong address = session.Target.AllocateMemory(0, 3*4096, 0x04);
        Check(address != 0, "allocate live found-list fixture");
        await using AddressTableRuntime table = new(session.Target,TimeSpan.FromSeconds(60));
        DiskScanSettings settings = new(Path.Combine(AppContext.BaseDirectory,"live-results",Guid.NewGuid().ToString("N")));
        var identity = session.Target.SessionIdentity;
        try
        {
            session.WriteBytes(address,BitConverter.GetBytes(100));
            var options=new MemoryValueScanOptions{Kind=MemoryValueKind.Int32,Value="100",StartAddress=address,EndAddress=address+4};
            using var first=session.ScanValuesToDisk(options,settings);var match=first.ReadPage(0,1).Single();
            session.WriteBytes(address,BitConverter.GetBytes(120));
            var value=(await table.ReadScanResultsAsync(identity,[match])).Single();
            Check(value.Value=="120" && value.Error is null && ReferenceEquals(value.Source,match),"live numeric display reads the current target at the captured result address");
            Check(match.DisplayValue=="100" && BitConverter.ToInt32(match.CurrentBytes)==100 && match.PreviousValueText=="100", "live reading cannot mutate captured bytes, scan text or historical comparison");
            match.ApplyLiveValue(value.Value,value.Error);
            Check(match.LiveValue=="120" && match.IsValueChanged && match.DisplayValue=="100", "observable live presentation is separate from immutable scan value");
            options.Comparison=MemoryValueComparison.Changed;
            using var changed=session.RefineDiskValues(first,options,settings);
            Check(changed.Count==1 && changed.ReadPage(0,1)[0].PreviousValueText=="100", "refinement after a live refresh still compares against the scan-time baseline");
            session.WriteBytes(address,BitConverter.GetBytes(100));value=(await table.ReadScanResultsAsync(identity,[match])).Single();match.ApplyLiveValue(value.Value,value.Error);
            Check(!match.IsValueChanged && match.LiveValue=="100", "live change highlighting clears when the value returns to the saved baseline");
            session.WriteBytes(address+4,BitConverter.GetBytes(float.PositiveInfinity));
            var floating=Row(address+4,MemoryValueKind.Single,BitConverter.GetBytes(0f));
            Check((await table.ReadScanResultsAsync(identity,[floating]))[0].Value=="Infinity", "found-list display can show nonfinite current floats independently of scan filtering");

            await VerifyVariable(session,table,address,settings);
            await VerifyCustom(session,table,address,settings);
            session.WriteBytes(address+4094,[1,2,3,4]);var crossing=Row(address+4094,MemoryValueKind.Int32,[1,2,3,4]);
            Check(session.Target.TryChangeMemoryProtection(address+4096,4096,0x01,out _),"make a result field partially unreadable");
            var failed=(await table.ReadScanResultsAsync(identity,[crossing,match]));
            Check(failed[0].Value=="???" && failed[0].Error is not null && failed[1].Error is null, "partial reads fail explicitly without zero-filling and without hiding healthy rows");
            var unreadableBits=Row(address+4094,MemoryValueKind.Binary,[1,2,3,4],bit:new MemoryBitScanFormat(32,false));
            Check((await table.ReadScanResultsAsync(identity,[unreadableBits]))[0] is {Value:"??",Error:not null},"binary found-list preserves CE's distinct unreadable-value marker");
            crossing.ApplyLiveValue(failed[0].Value,failed[0].Error);
            Check(crossing.IsLiveUnavailable && !crossing.IsValueChanged && crossing.LiveValueToolTip.Contains("无法完整读取"),"unreadable current values expose the failure reason in their presentation");
            Check(session.Target.TryChangeMemoryProtection(address+4096,4096,0x04,out _),"restore result field readability");
            var recovered=(await table.ReadScanResultsAsync(identity,[crossing]))[0];crossing.ApplyLiveValue(recovered.Value,recovered.Error);
            Check(!crossing.IsLiveUnavailable && crossing.LiveError is null,"a later successful read clears the previous live error");
            await Reject<InvalidOperationException>(()=>table.ReadScanResultsAsync(Guid.NewGuid(),[match]),"live batches reject a different target session identity");
            using CancellationTokenSource cancel=new();cancel.Cancel();
            await Reject<OperationCanceledException>(()=>table.ReadScanResultsAsync(identity,[match],cancel.Token),"cancelled live request never queues an uncancellable table operation");
            using var alternate = new DogeDebugger.Core.Process.TargetProcess();
            Check(alternate.Open(session.Target.ProcessId,session.Target.ProcessName,session.Target.FilePath),"open a separate owned target session for refresh identity validation");
            await using(var otherTable=new AddressTableRuntime(alternate))
            {
                Guid original=alternate.SessionIdentity;
                Check((await otherTable.ReadScanResultsAsync(original,[match])).Count==1,"independent live reader binds to its own target session");
                alternate.Close();
                await Reject<InvalidOperationException>(()=>otherTable.ReadScanResultsAsync(original,[match]),"closed target session cannot produce current result values");
                Check(alternate.Open(session.Target.ProcessId,session.Target.ProcessName,session.Target.FilePath),"reopen same PID with a new session identity");
                await Reject<InvalidOperationException>(()=>otherTable.ReadScanResultsAsync(original,[match]),"reopening the same PID never revives a stale result session");
            }
            await table.DisposeAsync();
            Check(first.ReadPage(0,1)[0].DisplayValue=="100","closing the live reader's Lua owner leaves the scan snapshot readable");
            await Reject<ObjectDisposedException>(()=>table.ReadScanResultsAsync(identity,[match]),"disposed table rejects further found-list refreshes");
        }
        finally{session.Target.FreeMemory(address);}
    }
    internal static MemoryValueMatch Row(ulong address,MemoryValueKind kind,byte[] bytes,MemoryStringFormat? text=null,MemoryBitScanFormat? bit=null,int start=0)
        =>new(){Address=address,Kind=kind,CurrentBytes=bytes,PreviousBytes=bytes,DisplayValue="captured",PreviousValueText="captured",StringFormat=text,BitFormat=bit,BitStart=start};
    private static async Task VerifyVariable(DebuggerSession session,AddressTableRuntime table,ulong address,DiskScanSettings settings)
    {
        var id=session.Target.SessionIdentity;
        session.WriteBytes(address+32,[0xAB,0x00,0xFE]);
        Check((await table.ReadScanResultsAsync(id,[Row(address+32,MemoryValueKind.ByteArray,[0,0,0])]))[0].Value=="AB 00 FE","live AOB display uses the captured full byte width");
        session.WriteBytes(address+40,[0b10101100,0b00000011]);
        var bit=new MemoryBitScanFormat(9,false);var bits=Row(address+40,MemoryValueKind.Binary,[0,0],bit:bit,start:3);
        Check((await table.ReadScanResultsAsync(id,[bits]))[0].Value==bit.Decode([0b10101100,0b00000011],3),"live binary display retains captured start bit and leading-zero width");
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var format=new MemoryStringFormat(936,false);byte[] chinese=format.Encode("测试");session.WriteBytes(address+64,chinese);
        var text=Row(address+64,MemoryValueKind.Utf8String,new byte[4],format);
        Check((await table.ReadScanResultsAsync(id,[text]))[0].Value=="测试","live text decoding uses the captured code page");
        session.WriteBytes(address+64,[0,0,0,0]);
        Check((await table.ReadScanResultsAsync(id,[text]))[0].Value=="","live text displays a changed zero terminator as empty");
        session.WriteBytes(address+64,[0xC3,0x28]);
        var invalid=Row(address+64,MemoryValueKind.Utf8String,[0,0],new(65001,false));
        Check((await table.ReadScanResultsAsync(id,[invalid]))[0] is {Value:"???",Error:not null},"invalid live encoded text reports an error rather than replacement characters");

        session.WriteBytes(address+128,BitConverter.GetBytes(10));session.WriteBytes(address+132,BitConverter.GetBytes(20));
        var options=new MemoryValueScanOptions{Kind=MemoryValueKind.Grouped,Value="BA:1 BS:8 OOO:U 4:10 4:20",StartAddress=address+128,EndAddress=address+136};
        using var group=session.ScanValuesToDisk(options,settings);var row=group.ReadPage(0,1).Single();
        session.WriteBytes(address+128,BitConverter.GetBytes(30));session.WriteBytes(address+132,BitConverter.GetBytes(40));
        var live=(await table.ReadScanResultsAsync(id,[row]))[0];
        Check(live.Value.Contains("4[0]:30") && live.Value.Contains("4[4]:40") && live.Error is null,"live grouped values use stored offsets even when the group no longer matches");
        Check(row.Group!.Offsets.SequenceEqual(new[]{0,4}) && row.DisplayValue.Contains("10"),"refreshing a group never recomputes offsets or changes its scan payload");
        Check(SavedAddressTableCodec.FromGroupMatch(row).Select(entry=>entry.AddressExpression).SequenceEqual(new[]{$"{address+128:X}+0",$"{address+128:X}+4"}),"group transfer retains captured element positions after live changes");
    }
    private static async Task VerifyCustom(DebuggerSession session,AddressTableRuntime table,ulong address,DiskScanSettings settings)
    {
        var id=session.Target.SessionIdentity;
        await Script(table,"""
            liveCalls=0
            registerCustomTypeLua('live be16',2,function(a,b,address) liveCalls=liveCalls+1;return (a<<8)|b end,function(v,address)return (v>>8)&255,v&255 end)
            local text=registerCustomTypeLua('live text',2,function(a,b,address)return string.char(a,b) end,function(v,address)return string.byte(v,1,2)end)
            text.scriptUsesString=true
            ""","register live integer and string converters");
        session.WriteBytes(address+256,[0,100]);
        var options=new MemoryValueScanOptions{Kind=MemoryValueKind.Custom,CustomTypeName="live be16",StartAddress=address+256,EndAddress=address+258,Comparison=MemoryValueComparison.UnknownInitialValue};
        using var raw=await table.ScanCustomValuesToDiskAsync(session,options,settings:settings);var row=raw.ReadPage(0,1).Single();
        await Script(table,"assert(liveCalls==0)","custom raw pagination remains conversion-free before visible refresh");
        var result=(await table.ReadScanResultsAsync(id,[row]))[0];
        Check(result.Value=="100" && result.Error is null && row.DisplayValue.Contains("未转换"),"visible refresh converts raw custom candidates without changing the raw snapshot");
        row.ApplyLiveValue(result.Value,result.Error);
        Check(!row.HasCapturedComparisonValue && !row.IsValueChanged,"raw custom rows track an unavailable logical baseline explicitly rather than comparing placeholder text");
        await Script(table,"assert(liveCalls==1)","one live custom row invokes exactly one current conversion");
        session.WriteBytes(address+256,[0,120]);
        Check((await table.ReadScanResultsAsync(id,[row]))[0].Value=="120","live custom display follows target memory changes");
        options.Comparison=MemoryValueComparison.Changed;
        using var changed=await table.ScanCustomValuesToDiskAsync(session,options,raw,settings:settings);
        Check(changed.ReadPage(0,1)[0] is {PreviousValueText:"100",DisplayValue:"120"},"live custom refresh cannot replace the historical raw comparison bytes");
        options.CustomTypeName="live text";options.Value="Ab";options.Comparison=MemoryValueComparison.Exact;session.WriteBytes(address+256,"Ab"u8);
        using var text=await table.ScanCustomValuesToDiskAsync(session,options,settings:settings);var textRow=text.ReadPage(0,1).Single();session.WriteBytes(address+256,"Cd"u8);
        Check((await table.ReadScanResultsAsync(id,[textRow]))[0].Value=="Cd","live custom text follows the captured converter kind");
        await Script(table,"getCustomType('live be16').preferedAlignment=8","change converter revision after capturing results");
        var invalid=(await table.ReadScanResultsAsync(id,[row,textRow]));
        Check(invalid[0] is {Value:"???",Error:not null} && invalid[1].Value=="Cd","a stale converter affects only its own visible rows");
        await Script(table,"getCustomType('live text').destroy()","remove a converter after its scan");
        Check((await table.ReadScanResultsAsync(id,[textRow]))[0] is {Value:"???",Error:not null} && text.ReadPage(0,1)[0].DisplayValue=="Ab","removed custom definitions fail live reads while saved values remain accessible");
        await Script(table,"""
            registerCustomTypeLua('sometimes',1,function(a,address) if a==255 then error('live converter failed') end return a end,function(v,address)return v end)
            ""","register a converter with an input-dependent failure");
        options.CustomTypeName="sometimes";options.StartAddress=address+300;options.EndAddress=address+302;options.Value="1";session.WriteBytes(address+300,[1,1]);
        using var stable=await table.ScanCustomValuesToDiskAsync(session,options,settings:settings);var rows=stable.ReadPage(0,2);session.WriteBytes(address+300,[255,2]);
        var errors=await table.ReadScanResultsAsync(id,rows);
        Check(errors[0].Error?.Contains("live converter failed")==true && errors[1].Value=="2","one converter failure does not erase other current values in the batch");
        await Script(table,"getCustomType('sometimes').preferedAlignment=2","live converter failure releases its definition lease");
        await Script(table,$"""
            runForever=false
            liveMarker=getAddressList().createMemoryRecord()
            liveMarker.Address='{address+512:X}'
            liveMarker.Type=vtByte
            registerCustomTypeLua('cancellable',1,function(a,currentAddress)
              if runForever then liveMarker.Value='1';while true do end end
              return a
            end,function(v,address)return v end)
            ""","register a cancellable live converter");
        options.CustomTypeName="cancellable";options.StartAddress=address+300;options.EndAddress=address+301;options.Value="255";
        using var cancellable=await table.ScanCustomValuesToDiskAsync(session,options,settings:settings);
        session.WriteBytes(address+512,[0]);await Script(table,"runForever=true","arm active live cancellation fixture");
        using CancellationTokenSource stop=new();var running=table.ReadScanResultsAsync(id,cancellable.ReadPage(0,1),stop.Token);
        Stopwatch wait=Stopwatch.StartNew();
        while(session.ReadBytes(address+512,1)[0]==0 && !running.IsCompleted && wait.Elapsed<TimeSpan.FromSeconds(5))await Task.Delay(1);
        Check(session.ReadBytes(address+512,1)[0]==1,"live cancellation waits for a confirmed running Lua conversion");stop.Cancel();
        try{var outcome=await running;Check(outcome[0].Error is not null,"live infinite converter terminates with an explicit execution error");}
        catch(OperationCanceledException){Check(true,"active live conversion observes cancellation");}
        await Script(table,"runForever=false;getCustomType('cancellable').preferedAlignment=2","live cancellation or Lua budget failure restores VM and releases its pin");
        await Script(table,"""
            registerCustomTypeLua('batch cancellation',1,function(a,address)
              liveMarker.Value='1'
              local sum=0 for i=1,500 do sum=sum+i end
              return a
            end,function(v,address)return v end)
            ""","register finite live converter for active batch cancellation");
        options.CustomTypeName="batch cancellation";options.Comparison=MemoryValueComparison.UnknownInitialValue;
        using var batchRaw=await table.ScanCustomValuesToDiskAsync(session,options,settings:settings);
        session.WriteBytes(address+512,[0]);using CancellationTokenSource batchStop=new();
        var batch=table.ReadScanResultsAsync(id,Enumerable.Repeat(batchRaw.ReadPage(0,1)[0],10000).ToArray(),batchStop.Token);
        wait.Restart();
        while(session.ReadBytes(address+512,1)[0]==0 && !batch.IsCompleted && wait.Elapsed<TimeSpan.FromSeconds(5))await Task.Delay(1);
        Check(session.ReadBytes(address+512,1)[0]==1 && !batch.IsCompleted,"finite live batch is confirmed running before cancellation");
        batchStop.Cancel();
        await Reject<OperationCanceledException>(()=>batch,"active finite live batch cancellation aborts before publishing partial values");
        await Script(table,"getCustomType('batch cancellation').destroy()","cancelled live batch releases its type definition lease");
    }
    private static async Task Script(AddressTableRuntime table,string source,string description)
    {var result=await table.ExecuteTableScriptAsync(source);Check(result.Succeeded,description+ (result.Succeeded?"":" "+result.ErrorText));}
    private static async Task Reject<T>(Func<Task> action,string description) where T:Exception
    {try{await action();}catch(T){Check(true,description);return;}throw new InvalidOperationException("FAIL "+description);}
    private static void Check(bool condition,string description)
    {if(!condition)throw new InvalidOperationException("FAIL "+description);Console.WriteLine("PASS "+description);}
}
