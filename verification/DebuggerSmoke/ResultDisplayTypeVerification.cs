using System.IO;
using DogeDebugger.Core.Search;
using DogeDebugger.Debugger.Session;

internal static class ResultDisplayTypeVerification
{
    internal static async Task RunAsync(DebuggerSession session)
    {
        ulong address=session.Target.AllocateMemory(0,8192,0x04);
        Check(address!=0,"allocate display override fixture");
        DiskScanSettings settings=new(Path.Combine(AppContext.BaseDirectory,"display-types",Guid.NewGuid().ToString("N")));
        await using AddressTableRuntime table=new(session.Target);
        try
        {
            byte[] before=[1,0,0,0,0,0,0,0],now=[2,0,0,0,0,0,0,0];
            session.WriteBytes(address,before);
            var options=new MemoryValueScanOptions{Kind=MemoryValueKind.Int64,Value="1",StartAddress=address,EndAddress=address+8};
            using var first=session.ScanValuesToDisk(options,settings);var row=first.ReadPage(0,1).Single();
            Check(row.ScanKind==MemoryValueKind.Int64 && row.DisplayByteSize==8,"single-type disk results retain CE display width independent of selected menu type");
            session.WriteBytes(address,now);
            foreach(var (kind,current,old) in new[]{(MemoryValueKind.Byte,"2","1"),(MemoryValueKind.UInt16,"2","1"),
                (MemoryValueKind.UInt32,"2","1"),(MemoryValueKind.UInt64,"2","1"),
                (MemoryValueKind.Single,BitConverter.ToSingle(now).ToString("R",System.Globalization.CultureInfo.InvariantCulture),BitConverter.ToSingle(before).ToString("R",System.Globalization.CultureInfo.InvariantCulture)),
                (MemoryValueKind.Double,BitConverter.ToDouble(now).ToString("R",System.Globalization.CultureInfo.InvariantCulture),BitConverter.ToDouble(before).ToString("R",System.Globalization.CultureInfo.InvariantCulture))})
            {
                var displayed=(await table.ReadScanResultPresentationAsync(session.Target.SessionIdentity,[row],new(true){TypeOverride=kind}))[0];
                Check(displayed.Value==current && displayed.ComparisonValue==old && displayed.Error is null && displayed.ComparisonError is null,
                    $"{kind} override uses decimal prefix interpretation for both scalar columns");
            }
            Check(row.Kind==MemoryValueKind.Int64 && row.CurrentBytes.SequenceEqual(before) && row.PreviousBytes.SequenceEqual(before),"display type overrides preserve the candidate kind and all captured bytes");
            Check(SavedAddressTableCodec.FromMatch(row).VariableType=="8 Bytes","transfer uses the original scan kind after a display override");
            session.WriteBytes(address,[255,255,255,255,0,0,0,0]);
            var unsigned=(await table.ReadScanResultPresentationAsync(session.Target.SessionIdentity,[row],new(false){TypeOverride=MemoryValueKind.UInt32}))[0];
            Check(unsigned.Value=="4294967295","CE numeric display override uses unsigned Dword interpretation");
            await Reject<ArgumentException>(()=>table.ReadScanResultPresentationAsync(session.Target.SessionIdentity,[row],new(false){TypeOverride=MemoryValueKind.Grouped}),"display format rejects unsupported override kinds before reading the target");
            var byteRow=LiveScanResultsVerification.Row(address,MemoryValueKind.Byte,[1]);
            var tooWide=(await table.ReadScanResultPresentationAsync(session.Target.SessionIdentity,[byteRow],new(false){TypeOverride=MemoryValueKind.UInt32}))[0];
            Check(tooWide.Error is not null && tooWide.ComparisonError is not null,"a scalar Byte result cannot be displayed as a wider Dword field");
            await VerifyAllTypes(session,table,address,settings);
            await VerifyCustom(session,table,address,settings);
            await VerifyVariable(session,table,address,settings);
            var noBytes=new MemoryValueMatch{Address=address,Kind=MemoryValueKind.Int32,CurrentBytes=[1,0,0,0],PreviousBytes=[1],DisplayValue="1",PreviousValueText="1"};
            session.WriteBytes(address,[1,0,0,0]);
            var incomplete=(await table.ReadScanResultPresentationAsync(session.Target.SessionIdentity,[noBytes],new(false){TypeOverride=MemoryValueKind.UInt32}))[0];
            Check(incomplete.Value=="1" && incomplete.ComparisonError is not null,"insufficient captured historical bytes never get zero-filled or reread from the target");
            using var stop=new CancellationTokenSource();stop.Cancel();
            await Reject<OperationCanceledException>(()=>table.ReadScanResultPresentationAsync(session.Target.SessionIdentity,[row],new(false){TypeOverride=MemoryValueKind.Single},stop.Token),
                "cancelled type-display request cannot publish either column");
        }
        finally{session.Target.FreeMemory(address);}
    }
    private static async Task VerifyAllTypes(DebuggerSession session,AddressTableRuntime table,ulong address,DiskScanSettings settings)
    {
        session.WriteBytes(address,new byte[16]);
        var options=new MemoryValueScanOptions{Kind=MemoryValueKind.AllTypes,IncludedNumericTypes=MemoryScanNumericTypes.Byte,
            Value="0",StartAddress=address,EndAddress=address+1};
        using var disk=session.ScanValuesToDisk(options,settings);var rows=disk.ReadPage(0,1);
        var memory=session.ScanValues(options);
        Check(rows[0].DisplayByteSize==8 && rows[0].ScanKind==MemoryValueKind.AllTypes && memory.Matches[0].DisplayByteSize==8 && memory.Matches[0].ScanKind==MemoryValueKind.AllTypes,
            "AllTypes Byte candidates retain the eight-byte menu width in both disk and memory results");
        session.WriteBytes(address,BitConverter.GetBytes(1.5f));
        var format=new MemoryResultDisplayFormat(false){TypeOverride=MemoryValueKind.Single};
        foreach(var row in new[]{rows[0],memory.Matches[0]})
        {
            var result=(await table.ReadScanResultPresentationAsync(session.Target.SessionIdentity,[row],format))[0];
            Check(result.Value=="1.5" && result.ComparisonValue=="0" && result.Error is null && result.ComparisonError is null,
                "AllTypes display override reads a wider current field while historical column retains the original Byte type");
        }
        options.Comparison=MemoryValueComparison.Unchanged;
        using var unchanged=session.RefineDiskValues(disk,options,settings);
        Check(unchanged.Count==1,"displaying a wider float cannot replace the original Byte scan comparison");
        using var retained=disk.Retain();
        Check(retained.ReadPage(0,1)[0].ScanKind==MemoryValueKind.AllTypes,"retained and paged results keep their AllTypes display context");
    }
    private static async Task VerifyCustom(DebuggerSession session,AddressTableRuntime table,ulong address,DiskScanSettings settings)
    {
        Check((await table.ExecuteTableScriptAsync("""
            displayCalls=0
            registerCustomTypeLua('view BE16',2,function(a,b,address) displayCalls=displayCalls+1;return (a<<8)|b end,function(v,address)return (v>>8)&255,v&255 end)
            local text=registerCustomTypeLua('view wide text',16,function(...)return 'text@'..select(17,...)end,function(v,address)return string.byte(string.rep('x',16),1,16)end)
            text.scriptUsesString=true
            """)).Succeeded,"register numeric and wide string custom display types");
        var types=await table.GetCustomTypesAsync();var be=types.Single(type=>type.Name=="view BE16");
        var options=new MemoryValueScanOptions{Kind=MemoryValueKind.Int32,Value="25600",StartAddress=address,EndAddress=address+4};
        session.WriteBytes(address,[0,100,0,0]);using var first=session.ScanValuesToDisk(options,settings);var row=first.ReadPage(0,1)[0];
        session.WriteBytes(address,[0,120,0,0]);
        var format=new MemoryResultDisplayFormat(true){CustomTypeOverride=be};
        var result=(await table.ReadScanResultPresentationAsync(session.Target.SessionIdentity,[row],format))[0];
        Check(result.Value=="120" && result.ComparisonValue=="100","custom display override converts scalar current and historical raw prefixes in decimal");
        Check((await table.ExecuteTableScriptAsync("assert(displayCalls==2)")).Succeeded,"one scalar custom display invokes current and historical conversion exactly once each");
        await Reject<ArgumentException>(()=>table.ReadScanResultPresentationAsync(session.Target.SessionIdentity,[row],format with{TypeOverride=MemoryValueKind.UInt32}),"a display format cannot combine standard and custom overrides");
        options.Kind=MemoryValueKind.AllTypes;options.IncludeCustomTypes=true;options.IncludedNumericTypes=MemoryScanNumericTypes.Byte;options.Value="0";
        using var mixed=await table.ScanCustomValuesToDiskAsync(session,options,settings:settings);var byteRow=mixed.ReadPage(0,10).First(item=>item.Kind==MemoryValueKind.Byte);
        Check(byteRow.DisplayByteSize==16,"AllTypes display width includes registered string custom types even though numeric scanning excludes them");
        result=(await table.ReadScanResultPresentationAsync(session.Target.SessionIdentity,[byteRow],format))[0];
        Check(result.Value=="120" && result.ComparisonValue=="0","AllTypes custom display override preserves the original built-in historical type");
        var wide=types.Single(type=>type.Name=="view wide text");
        result=(await table.ReadScanResultPresentationAsync(session.Target.SessionIdentity,[byteRow],new(false){CustomTypeOverride=wide}))[0];
        Check(result.Value=="text@"+address && result.ComparisonValue=="0","wide custom string display uses the current candidate address without inventing wider historical bytes");
        Check((await table.ExecuteTableScriptAsync("getCustomType('view BE16').preferedAlignment=8")).Succeeded,"replace custom display metadata after it has been selected");
        result=(await table.ReadScanResultPresentationAsync(session.Target.SessionIdentity,[byteRow],format))[0];
        Check(result.Error is not null && result.ComparisonValue=="0" && result.ComparisonError is null,"stale selected converter fails only the overridden current column of an AllTypes result");
        options.Kind=MemoryValueKind.Custom;options.CustomTypeName="view BE16";options.Value="120";options.EndAddress=address+2;
        using var custom=await table.ScanCustomValuesToDiskAsync(session,options,settings:settings);var customRow=custom.ReadPage(0,1)[0];
        Check((await table.ExecuteTableScriptAsync("getCustomType('view BE16').destroy()")).Succeeded,"remove a scanned custom converter before choosing a built-in display");
        result=(await table.ReadScanResultPresentationAsync(session.Target.SessionIdentity,[customRow],new(false){TypeOverride=MemoryValueKind.UInt16}))[0];
        Check(result.Value=="30720" && result.ComparisonValue=="30720" && result.Error is null && result.ComparisonError is null,
            "built-in override can display saved custom bytes without invoking the removed original converter");
        Check(customRow.CustomFormat?.Type.Name=="view BE16" && SavedAddressTableCodec.FromMatch(customRow).CustomTypeName=="view BE16",
            "built-in display never changes the custom result's transfer definition");
        Check((await table.ExecuteTableScriptAsync("registerCustomTypeLua('view pin',1,function(a,address)getCustomType('view pin').preferedAlignment=2;return a end,function(v,address)return v end)")).Succeeded,
            "register a display converter that attempts to alter its own definition");
        var pin=(await table.GetCustomTypesAsync()).Single(type=>type.Name=="view pin");
        result=(await table.ReadScanResultPresentationAsync(session.Target.SessionIdentity,[row],new(false){CustomTypeOverride=pin}))[0];
        Check(result.Error is not null && result.ComparisonError is not null,"custom type override is pinned for both current and historical conversion");
        Check((await table.ExecuteTableScriptAsync("getCustomType('view pin').destroy()")).Succeeded,"display conversion errors release the selected type pin");
    }
    private static async Task VerifyVariable(DebuggerSession session,AddressTableRuntime table,ulong address,DiskScanSettings settings)
    {
        session.WriteBytes(address,"ABCD"u8);
        var options=new MemoryValueScanOptions{Kind=MemoryValueKind.Utf8String,Value="ABCD",StartAddress=address,EndAddress=address+4};
        using var text=session.ScanValuesToDisk(options,settings);var row=text.ReadPage(0,1)[0];
        var result=(await table.ReadScanResultPresentationAsync(session.Target.SessionIdentity,[row],new(false){TypeOverride=MemoryValueKind.UInt32}))[0];
        Check(row.DisplayByteSize==4 && result.Value=="1145258561" && result.ComparisonValue=="ABCD","string display override reads numeric current bytes without rewriting the captured text comparison");
        options.Kind=MemoryValueKind.Binary;options.Value="10101010";options.Alignment=1;options.EndAddress=address+2;session.WriteBytes(address,[0b01010100,1]);
        using var binary=session.ScanValuesToDisk(options,settings);var bitRow=binary.ReadPage(0,100).Single(item=>item.BitStart==1);
        result=(await table.ReadScanResultPresentationAsync(session.Target.SessionIdentity,[bitRow],new(false){TypeOverride=MemoryValueKind.Byte}))[0];
        Check(bitRow.DisplayByteSize==1 && result.Value=="84" && bitRow.BitStart==1 && bitRow.DisplayValue=="10101010",
            "binary numeric display starts at the byte address rather than shifting by the saved start bit");
        options.Value="1010";using var shortBits=session.ScanValuesToDisk(options,settings);
        Check(shortBits.ReadPage(0,10).All(item=>item.DisplayByteSize==0),"sub-byte binary results expose no byte-width numeric overrides");
        options.Kind=MemoryValueKind.Grouped;options.Value="BA:1 1:84 1:1";
        using var grouped=session.ScanValuesToDisk(options,settings);var group=grouped.ReadPage(0,1)[0];
        result=(await table.ReadScanResultPresentationAsync(session.Target.SessionIdentity,[group],new(false){TypeOverride=MemoryValueKind.Byte}))[0];
        Check(group.DisplayByteSize==1 && result.Value=="84" && group.Group!.Offsets.SequenceEqual(new[]{0,1}),"grouped scan's CE fallback width permits Byte display without changing element offsets");
        Check(session.Target.TryChangeMemoryProtection(address+4096,4096,0x01,out _),"set up wider display read failure");
        try
        {
            options.Kind=MemoryValueKind.AllTypes;options.IncludeCustomTypes=false;options.IncludedNumericTypes=MemoryScanNumericTypes.Byte;
            options.Value="0";options.StartAddress=address+4095;options.EndAddress=address+4096;
            using var edge=session.ScanValuesToDisk(options,settings);var edgeRow=edge.ReadPage(0,1)[0];
            result=(await table.ReadScanResultPresentationAsync(session.Target.SessionIdentity,[edgeRow],new(false){TypeOverride=MemoryValueKind.UInt64}))[0];
            Check(result.Value=="???" && result.Error is not null && result.ComparisonValue=="0","unreadable wider current display does not hide the valid narrow AllTypes historical value");
            var unreadableBit=LiveScanResultsVerification.Row(address+4096,MemoryValueKind.Binary,[0],bit:new MemoryBitScanFormat(8,false));
            result=(await table.ReadScanResultPresentationAsync(session.Target.SessionIdentity,[unreadableBit],new(false){TypeOverride=MemoryValueKind.Byte}))[0];
            Check(result.Value=="???" && result.Error is not null,"numeric override of Binary uses CE's numeric read-error marker");
        }
        finally{session.Target.TryChangeMemoryProtection(address+4096,4096,0x04,out _);}
    }
    private static async Task Reject<T>(Func<Task> action,string description) where T:Exception
    {try{await action();}catch(T){Check(true,description);return;}throw new InvalidOperationException("FAIL "+description);}
    private static void Check(bool condition,string description)
    {if(!condition)throw new InvalidOperationException("FAIL "+description);Console.WriteLine("PASS "+description);}
}
