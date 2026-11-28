using System.IO;
using DogeDebugger.Core.Search;
using DogeDebugger.Debugger.Session;

internal static class ResultRadixVerification
{
    internal static async Task RunAsync(DebuggerSession session)
    {
        ulong address=session.Target.AllocateMemory(0,8192,0x04);
        Check(address!=0,"allocate result radix fixture");
        await using AddressTableRuntime table=new(session.Target);
        Guid identity=session.Target.SessionIdentity;
        try
        {
            var cases=new (MemoryValueKind Kind,byte[] Now,byte[] Before,string Hex,string OldHex,string Decimal)[]
            {
                (MemoryValueKind.Byte,[255],[1],"FF","01","255"),
                (MemoryValueKind.SByte,[255],[1],"FF","01","-1"),
                (MemoryValueKind.Int16,BitConverter.GetBytes((short)-2),BitConverter.GetBytes((short)1),"FFFE","0001","-2"),
                (MemoryValueKind.Int32,BitConverter.GetBytes(-100),BitConverter.GetBytes(100),"FFFFFF9C","00000064","-100"),
                (MemoryValueKind.Int64,BitConverter.GetBytes(42L),BitConverter.GetBytes(1L),"0000002A","00000001","42"),
                (MemoryValueKind.UInt64,BitConverter.GetBytes(ulong.MaxValue),BitConverter.GetBytes(1UL),"FFFFFFFFFFFFFFFF","00000001","18446744073709551615"),
                (MemoryValueKind.Single,BitConverter.GetBytes(1.5f),BitConverter.GetBytes(1f),"3FC00000","3F800000","1.5"),
                (MemoryValueKind.Double,BitConverter.GetBytes(1.5d),BitConverter.GetBytes(1d),"3FF8000000000000","3FF0000000000000","1.5")
            };
            foreach(var item in cases)
            {
                session.WriteBytes(address,item.Now);
                var row=new MemoryValueMatch{Address=address,Kind=item.Kind,CurrentBytes=item.Before,PreviousBytes=item.Before,DisplayValue="scan",PreviousValueText="history"};
                var hex=(await table.ReadScanResultPresentationAsync(identity,[row],new MemoryResultDisplayFormat(true)))[0];
                Check(hex.Value==item.Hex && hex.ComparisonValue==item.OldHex && hex.Error is null && hex.ComparisonError is null,$"{item.Kind} hex displays current bits and original comparison bits with CE padding");
                var dec=(await table.ReadScanResultPresentationAsync(identity,[row],new MemoryResultDisplayFormat(false)))[0];
                Check(dec.Value==item.Decimal && row.DisplayValue=="scan" && row.PreviousValueText=="history" && row.CurrentBytes.SequenceEqual(item.Before),$"{item.Kind} decimal restores the captured interpretation without modifying baseline");
                row.ApplyLivePresentation(hex);
                Check(row.LiveValue==item.Hex && row.LiveComparisonValue==item.OldHex && row.IsValueChanged,$"{item.Kind} live comparison formatting drives change display");
            }
            session.WriteBytes(address,[0x10,0xFF]);
            var aob=LiveScanResultsVerification.Row(address,MemoryValueKind.ByteArray,[0,0x80]);
            var aobHex=(await table.ReadScanResultPresentationAsync(identity,[aob],new MemoryResultDisplayFormat(true)))[0];
            var aobDec=(await table.ReadScanResultPresentationAsync(identity,[aob],new MemoryResultDisplayFormat(false)))[0];
            Check(aobHex.Value=="10 FF " && aobHex.ComparisonValue=="00 80 " && aobDec.Value=="16 255 " && aobDec.ComparisonValue=="0 128 ","AOB display switches each byte between hexadecimal and decimal using CE separators");
            var text=LiveScanResultsVerification.Row(address,MemoryValueKind.Utf8String,[0,0],new(65001,false));session.WriteBytes(address,"AB"u8);
            Check((await table.ReadScanResultPresentationAsync(identity,[text],new MemoryResultDisplayFormat(true)))[0].Value=="AB","text display ignores radix without changing its captured encoding");
            var options=new MemoryValueScanOptions{Kind=MemoryValueKind.Int32,Value="100",StartAddress=address,EndAddress=address+4};
            session.WriteBytes(address,BitConverter.GetBytes(100));
            using var first=session.ScanValuesToDisk(options);var result=first.ReadPage(0,1)[0];
            session.WriteBytes(address,BitConverter.GetBytes(110));
            var shown=(await table.ReadScanResultPresentationAsync(identity,[result],new MemoryResultDisplayFormat(true)))[0];result.ApplyLivePresentation(shown);
            options.Comparison=MemoryValueComparison.Changed;
            using var next=session.RefineDiskValues(first,options);
            Check(next.Count==1 && next.ReadPage(0,1)[0].PreviousValueText=="100" && result.LiveComparisonValue=="00000064","radix changes cannot alter the next-scan comparison baseline");
            var entry=SavedAddressTableCodec.FromMatch(result);
            Check(entry.VariableType=="4 Bytes" && !entry.IsHexadecimal && entry.StoredValue=="100","display-only radix does not rewrite the transferred address definition");
            await VerifyCustom(session,table,address);
        }
        finally{session.Target.FreeMemory(address);}
    }
    private static async Task VerifyCustom(DebuggerSession session,AddressTableRuntime table,ulong address)
    {
        var script=await table.ExecuteTableScriptAsync("""
            radixCalls=0
            registerCustomTypeLua('radix i',2,function(a,b,address) radixCalls=radixCalls+1;return (a<<8)|b end,function(v,address)return (v>>8)&255,v&255 end)
            registerCustomTypeLua('radix f',4,function(a,b,c,d,address)return string.unpack('<f',string.char(a,b,c,d))end,function(v,address)return string.byte(string.pack('<f',v),1,4)end,true)
            """);Check(script.Succeeded,"register radix integer and float converters");
        var options=new MemoryValueScanOptions{Kind=MemoryValueKind.Custom,CustomTypeName="radix i",Value="100",StartAddress=address,EndAddress=address+2,Comparison=MemoryValueComparison.UnknownInitialValue};
        session.WriteBytes(address,[0,100]);using var raw=await table.ScanCustomValuesToDiskAsync(session,options);var row=raw.ReadPage(0,1)[0];session.WriteBytes(address,[0,110]);
        var value=(await table.ReadScanResultPresentationAsync(session.Target.SessionIdentity,[row],new MemoryResultDisplayFormat(true)))[0];
        Check(value.Value=="0000006E" && value.ComparisonValue=="00000064" && row.PreviousValueText.Contains("未转换"),"custom radix converts both current and original raw bytes at the candidate address");
        var calls=await table.ExecuteTableScriptAsync("assert(radixCalls==2)");Check(calls.Succeeded,"explicit found-list presentation runs one current and one historical custom conversion");
        row.ApplyLivePresentation(value);Check(row.IsValueChanged && !row.HasCapturedComparisonValue && row.LiveComparisonValue=="00000064","raw custom logical comparison is display state without materializing the raw snapshot");
        options.CustomTypeName="radix f";options.EndAddress=address+4;options.Comparison=MemoryValueComparison.Exact;options.Value="1.5";
        session.WriteBytes(address,BitConverter.GetBytes(1.5f));using var floating=await table.ScanCustomValuesToDiskAsync(session,options);
        session.WriteBytes(address,BitConverter.GetBytes(2.5f));
        value=(await table.ReadScanResultPresentationAsync(session.Target.SessionIdentity,floating.ReadPage(0,1),new MemoryResultDisplayFormat(true)))[0];
        Check(value.Value=="2.5" && value.ComparisonValue=="1.5","CE custom float ignores hexadecimal while ordinary float displays its bit pattern");
        var failure=await table.ExecuteTableScriptAsync("registerCustomTypeLua('radix failure',1,function(a,address) if a==1 then error('bad historical input') end return a end,function(v,address)return v end)");Check(failure.Succeeded,"register historical-only conversion failure");
        options.CustomTypeName="radix failure";options.EndAddress=address+1;options.Comparison=MemoryValueComparison.UnknownInitialValue;session.WriteBytes(address,[1]);
        using var failed=await table.ScanCustomValuesToDiskAsync(session,options);var failedRow=failed.ReadPage(0,1)[0];session.WriteBytes(address,[2]);
        value=(await table.ReadScanResultPresentationAsync(session.Target.SessionIdentity,[failedRow],new MemoryResultDisplayFormat(true)))[0];
        Check(value.Value=="00000002" && value.Error is null && value.ComparisonValue=="???" && value.ComparisonError!.Contains("bad historical input"),"historical converter failure preserves the successfully read current value");
        failedRow.ApplyLivePresentation(value);Check(failedRow.IsComparisonUnavailable && !failedRow.IsLiveUnavailable && !failedRow.IsValueChanged,"current and historical error states remain independent");
        session.WriteBytes(address,BitConverter.GetBytes(1));
        var ordinary=new MemoryValueMatch{Address=address,Kind=MemoryValueKind.Int32,CurrentBytes=BitConverter.GetBytes(1),PreviousBytes=BitConverter.GetBytes(1),DisplayValue="1",PreviousValueText="1"};
        Check(session.Target.TryChangeMemoryProtection(address,4096,0x01,out _),"make current result unreadable while keeping a captured baseline");
        try
        {
            value=(await table.ReadScanResultPresentationAsync(session.Target.SessionIdentity,[ordinary],new MemoryResultDisplayFormat(true)))[0];
            Check(value.Value=="???" && value.ComparisonValue=="00000001" && value.ComparisonError is null,"unreadable current memory does not hide a valid historical value");
        }
        finally{session.Target.TryChangeMemoryProtection(address,4096,0x04,out _);}
    }
    private static void Check(bool condition,string description)
    {if(!condition)throw new InvalidOperationException("FAIL "+description);Console.WriteLine("PASS "+description);}
}
