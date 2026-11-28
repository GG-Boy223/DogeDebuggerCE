using System.IO;
using System.Numerics;
using System.Text;
using System.Xml.Linq;
using DogeDebugger.Core.Search;
using DogeDebugger.Core.Settings;
using DogeDebugger.Debugger.Session;

internal static class SignedDisplayVerification
{
    internal static async Task RunAsync(DebuggerSession session)
    {
        ulong address=session.Target.AllocateMemory(0,4096,0x04);
        Check(address!=0,"allocate signed display fixture");
        await using AddressTableRuntime table=new(session.Target,TimeSpan.FromSeconds(60));
        try
        {
            foreach(var (kind,width) in new[]{(MemoryValueKind.Byte,1),(MemoryValueKind.Int16,2),(MemoryValueKind.Int32,4),(MemoryValueKind.Int64,8)})
            {
                byte[] negative=Enumerable.Repeat((byte)255,width).ToArray();session.WriteBytes(address,negative);
                var row=LiveScanResultsVerification.Row(address,kind,negative);
                string maximum=((BigInteger.One<<(width*8))-1).ToString();
                var signed=(await table.ReadScanResultPresentationAsync(session.Target.SessionIdentity,[row],new(false){Signed=true}))[0];
                var unsigned=(await table.ReadScanResultPresentationAsync(session.Target.SessionIdentity,[row],new(false){Signed=false}))[0];
                Check(signed.Value=="-1" && signed.ComparisonValue=="-1" && unsigned.Value==maximum && unsigned.ComparisonValue==maximum,
                    $"{width*8}-bit display flag controls current and saved values independently of the stored scan kind");
                byte[] minimum=new byte[width];minimum[^1]=128;session.WriteBytes(address,minimum);
                signed=(await table.ReadScanResultPresentationAsync(session.Target.SessionIdentity,[row],new(false){Signed=true}))[0];
                Check(signed.Value==(-(BigInteger.One<<(width*8-1))).ToString() && signed.ComparisonValue=="-1",$"{width*8}-bit signed minimum is exact without floating conversion");
                var hex=(await table.ReadScanResultPresentationAsync(session.Target.SessionIdentity,[row],new(true){Signed=true}))[0];
                Check(hex.Value==((BigInteger.One<<(width*8-1))).ToString("X").TrimStart('0').PadLeft(width==8?8:width*2,'0') && hex.ComparisonValue==new string('F',width*2),
                    $"{width*8}-bit hexadecimal display ignores sign and retains exact bits");
            }
            session.WriteBytes(address,BitConverter.GetBytes(-1));
            var dword=LiveScanResultsVerification.Row(address,MemoryValueKind.Int32,BitConverter.GetBytes(-2));
            var covered=(await table.ReadScanResultPresentationAsync(session.Target.SessionIdentity,[dword],new(false){Signed=true,TypeOverride=MemoryValueKind.UInt32}))[0];
            Check(covered.Value=="4294967295" && covered.ComparisonValue=="-2","CE type override current value is unsigned while the historical column retains found-list signed mode");
            var radix=(await table.ReadScanResultPresentationAsync(session.Target.SessionIdentity,[dword],new(false){Signed=true,IsRadixOverride=true}))[0];
            Check(radix.Value=="4294967295" && radix.ComparisonValue=="-2","CE decimal radix override re-reads unsigned current value but uses signed historical formatting");
            var aob=LiveScanResultsVerification.Row(address,MemoryValueKind.ByteArray,[128,255]);session.WriteBytes(address,[255,127]);
            var bytes=(await table.ReadScanResultPresentationAsync(session.Target.SessionIdentity,[aob],new(false){Signed=true}))[0];
            Check(bytes.Value=="-1 127 " && bytes.ComparisonValue=="-128 -1 ","found-list AOB decimal display applies signed Byte interpretation");
            session.WriteBytes(address,BitConverter.GetBytes(-1.5f));
            var floating=LiveScanResultsVerification.Row(address,MemoryValueKind.Single,BitConverter.GetBytes(1.5f));
            Check((await table.ReadScanResultPresentationAsync(session.Target.SessionIdentity,[floating],new(false){Signed=false}))[0].Value=="-1.5","unsigned display does not reinterpret a floating value as an integer");
            var register=await table.ExecuteTableScriptAsync("registerCustomTypeLua('signed output',1,function(a,address)return -1 end,function(v,address)return 255 end)");
            Check(register.Succeeded,"register custom converter with negative Int32 output");
            var options=new MemoryValueScanOptions{Kind=MemoryValueKind.Custom,CustomTypeName="signed output",Value="-1",StartAddress=address,EndAddress=address+1};
            using var custom=await table.ScanCustomValuesToDiskAsync(session,options);
            Check((await table.ReadScanResultPresentationAsync(session.Target.SessionIdentity,custom.ReadPage(0,1),new(false){Signed=false}))[0].Value=="-1",
                "custom found-list integer conversion retains CE's signed return regardless of global numeric display flag");
            await VerifyRecords(session,table,address);
            VerifySettings();
        }
        finally{session.Target.FreeMemory(address);}
    }
    private static async Task VerifyRecords(DebuggerSession session,AddressTableRuntime table,ulong address)
    {
        session.WriteBytes(address,BitConverter.GetBytes(-1));
        CheatTableEntry inherited=new(){AddressExpression=address.ToString("X"),Description="inherited",VariableType="4 Bytes"};
        CheatTableEntry signed=new(){AddressExpression=address.ToString("X"),Description="signed",VariableType="4 Bytes",IsSigned=true};
        CheatTableEntry unsigned=new(){AddressExpression=address.ToString("X"),Description="unsigned",VariableType="4 Bytes",IsSigned=false};
        await table.AddAsync(inherited);await table.AddAsync(signed);var snapshot=await table.AddAsync(unsigned);
        Check(snapshot.Records[inherited].Value=="4294967295" && snapshot.Records[signed].Value=="-1" && snapshot.Records[unsigned].Value=="4294967295",
            "new records inherit unsigned default while explicit signed and unsigned settings stay distinct");
        snapshot=await table.SetDefaultSignedAsync(true);
        Check(snapshot.Records[inherited].Value=="-1" && snapshot.Records[signed].Value=="-1" && snapshot.Records[unsigned].Value=="4294967295",
            "changing the table default updates only records without explicit signed overrides");
        Check(inherited.IsSigned && inherited.SignedOverride is null && inherited.ToXml().Element("ShowAsSigned") is null,
            "effective signed inheritance never writes an override node into the CT document");
        Check(inherited.Clone().IsSigned && inherited.Clone().SignedOverride is null,"editor clone retains runtime display default without manufacturing CT metadata");
        string xml=await table.ExportAsync();var loaded=CheatTableDocument.Parse(xml);
        Check(loaded.Entries[0].SignedOverride is null && loaded.Entries[1].SignedOverride==true && loaded.Entries[2].SignedOverride==false,
            "CT roundtrip distinguishes missing, explicit one and explicit zero ShowAsSigned");
        await using var other=new AddressTableRuntime(session.Target,TimeSpan.FromSeconds(60),false);
        var imported=await other.LoadAsync(loaded);
        Check(imported.Records[loaded.Entries[0]].Value=="4294967295" && imported.Records[loaded.Entries[1]].Value=="-1",
            "imported inherited records use the destination table's default rather than the source display state");
        var copy=await table.PrepareEntryCopyAsync([inherited]);
        Check(!copy.Xml.Contains("ShowAsSigned"),"clipboard entry copy does not freeze a source table's inherited sign preference");
        var lua=await table.ExecuteTableScriptAsync($"""
            r=getAddressList().getMemoryRecordByDescription('inherited')
            assert(r.ShowAsSigned and r.Value=='-1' and r.NumericalValue==-1)
            x=getAddressList().createMemoryRecord();x.Address='{address:X}';x.Type=vtDword
            assert(x.ShowAsSigned and x.Value=='-1')
            x.ShowAsSigned=false;assert(x.Value=='4294967295' and not x.ShowAsSigned)
            r.Description='inherited renamed';assert(r.ShowAsSigned)
            """);Check(lua.Succeeded,"Lua properties and NumericalValue use inherited sign and explicit property writes create overrides");
        Check(inherited.SignedOverride is null,"unrelated Lua definition edits preserve the absence of ShowAsSigned");
        var preview=await table.PreviewAsync(new(){AddressExpression=address.ToString("X"),VariableType="4 Bytes"});
        Check(preview.Value=="-1" && preview.Error is null,"manual preview resolves the current table's sign default for an unattached draft");
        snapshot=await table.SetDefaultSignedAsync(false);
        Check(snapshot.Records[inherited].Value=="4294967295" && snapshot.Records[unsigned].Value=="4294967295","turning inherited signed display off restores unsigned values without mutating explicit records");
        unsigned.SignedOverride=null;await table.SetDefaultSignedAsync(true);
        Check((await table.ReadValuesAsync()).Records[unsigned].Value=="-1","clearing an explicit override resumes inheritance");

        await table.SetDefaultSignedAsync(false);
        await table.SetFreezeModeAsync(inherited,MemoryFreezeMode.AllowIncrease);await table.SetActiveAsync(inherited,true);
        session.WriteBytes(address,BitConverter.GetBytes(1));
        snapshot=await table.SetDefaultSignedAsync(true);
        Check(snapshot.Records[inherited].Value=="1" && session.ReadBytes(address,4).SequenceEqual(BitConverter.GetBytes(1)),
            "changing the sign default only refreshes display and does not write an active frozen record");
        snapshot=await table.RefreshAsync();
        Check(snapshot.Records[inherited].Active && snapshot.Records[inherited].Value=="1","ordered freeze compares against the original bound bytes using inherited signed ordering");
        session.WriteBytes(address,BitConverter.GetBytes(-2));snapshot=await table.RefreshAsync();
        Check(snapshot.Records[inherited].Value=="1","signed allow-increase freezing rejects a lower value after the global preference changes");
        await table.SetActiveAsync(inherited,false);
        await table.SetDefaultSignedAsync(false);session.WriteBytes(address,BitConverter.GetBytes(-1));await table.SetActiveAsync(inherited,true);
        session.WriteBytes(address,BitConverter.GetBytes(1));snapshot=await table.RefreshAsync();
        Check(snapshot.Records[inherited].Value=="4294967295","unsigned allow-increase freezing retains the larger unsigned bound");
        await table.SetActiveAsync(inherited,false);
        CheatTableEntry array=new(){AddressExpression=address.ToString("X"),VariableType="Array of byte",ByteLength=2};await table.AddAsync(array);await table.SetDefaultSignedAsync(true);
        Check((await table.ReadValuesAsync()).Records[array].Value=="255 255","CE address-table AOB remains unsigned even though found-list AOB can display signed bytes");
        CheatTableEntry custom=new(){AddressExpression=address.ToString("X"),VariableType="Custom",CustomTypeName="signed output"};
        snapshot=await table.AddAsync(custom);
        Check(snapshot.Records[custom].Value=="-1" && custom.SignedOverride is null,"custom address record inherits signed display independently of found-list conversion rules");
        snapshot=await table.SetDefaultSignedAsync(false);
        Check(snapshot.Records[custom].Value=="4294967295","custom address record interprets converted Int32 bits as UInt32 under the unsigned default");
        var written=await table.WriteAsync(inherited,"-2");
        Check(written.Records[inherited].Value=="4294967294" && BitConverter.ToInt32(session.ReadBytes(address,4))==-2,
            "unsigned presentation preserves negative input bit patterns when writing a record");
        await table.SetDefaultSignedAsync(true);var restored=await table.UndoValueAsync(inherited);
        Check(restored.Records[inherited].Value=="-1","value undo survives a global sign change by restoring the original bit pattern");
        using var cancelled=new CancellationTokenSource();cancelled.Cancel();
        try{await table.SetDefaultSignedAsync(false,cancelled.Token);throw new InvalidOperationException("FAIL cancelled default change");}
        catch(OperationCanceledException){Check((await table.ReadValuesAsync()).Records[inherited].Value=="-1","cancelled default update leaves the existing effective sign unchanged");}
    }
    private static void VerifySettings()
    {
        string path=Path.Combine(AppContext.BaseDirectory,"signed-settings",Guid.NewGuid().ToString("N"),"settings.json");
        SettingsStore store=new(path);Check(!store.Current.ShowValuesAsSigned,"missing settings default to CE unsigned display");
        var changed=store.Current.Clone();changed.ShowValuesAsSigned=true;store.Replace(changed);
        Check(new SettingsStore(path).Current.ShowValuesAsSigned,"global signed display preference survives settings reload");
        changed=store.Current.Clone();changed.ShowValuesAsSigned=false;store.Replace(changed);
        Check(!new SettingsStore(path).Current.ShowValuesAsSigned,"explicit unsigned preference survives settings reload");
    }
    private static void Check(bool condition,string description)
    {if(!condition)throw new InvalidOperationException("FAIL "+description);Console.WriteLine("PASS "+description);}
}
