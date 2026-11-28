using System.IO;
using System.Text;
using DogeDebugger.Core.Search;
using DogeDebugger.Core.Settings;
using DogeDebugger.Debugger.Session;

internal static class RawAllTypesVerification
{
    internal static async Task RunAsync(DebuggerSession session)
    {
        string folder=Path.Combine(AppContext.BaseDirectory,"raw-all-types",Guid.NewGuid().ToString("N"));Directory.CreateDirectory(folder);
        DiskScanSettings storage=new(folder);
        ulong address=session.Target.AllocateMemory(0,2*1024*1024+4096,0x04);
        if(address==0)throw new InvalidOperationException("raw interpretation fixture allocation");
        try
        {
            string oldPath=Path.Combine(folder,"legacy.json");File.WriteAllText(oldPath,"{\"ValueLockIntervalMs\":77}",new UTF8Encoding(false));
            var migrated=new SettingsStore(oldPath);
            Check(migrated.Current.ScanAllTypes.NumericTypes==(MemoryScanNumericTypes.Int32|MemoryScanNumericTypes.Single|MemoryScanNumericTypes.Double) && migrated.Current.ValueLockIntervalMs==77,"legacy settings acquire CE defaults without replacing unrelated values");
            File.WriteAllText(oldPath,"{\"ScanAllTypes\":null}",new UTF8Encoding(false));
            Check(new SettingsStore(oldPath).Current.ScanAllTypes.Int32,"null scan settings recover the documented CE defaults");
            var options=new MemoryValueScanOptions{Kind=MemoryValueKind.AllTypes,IncludedNumericTypes=MemoryScanNumericTypes.Int32,
                StartAddress=address,EndAddress=address+128,Alignment=1,AlignAllTypesNaturally=true,Comparison=MemoryValueComparison.UnknownInitialValue};
            session.WriteBytes(address,new byte[128]);
            using(var first=session.ScanValuesToDisk(options,storage))
            {
                options.IncludedNumericTypes=MemoryScanNumericTypes.Byte;options.Comparison=MemoryValueComparison.Unchanged;
                using var bytes=session.RefineDiskValues(first,options,storage);
                Check(bytes.Count==128,"raw Dword baseline can be reinterpreted as Byte candidates");
                using var compared=session.RefineDiskValuesAgainst(bytes,first,options,storage);
                Check(compared.Count==128,"materialized Byte candidates compare against the original Dword raw snapshot");
            }
            options.IncludedNumericTypes=MemoryScanNumericTypes.None;options.Comparison=MemoryValueComparison.UnknownInitialValue;
            using(var empty=session.ScanValuesToDisk(options,storage))
            {
                Check(empty.Count==0 && empty.StorageBytes==160,"zero selected types preserve raw bytes instead of discarding the scan");
                options.IncludedNumericTypes=MemoryScanNumericTypes.Int16;options.Comparison=MemoryValueComparison.Unchanged;
                using var words=session.RefineDiskValues(empty,options,storage);
                Check(words.Count==64,"empty raw snapshot accepts subsequently selected Word interpretations");
            }
            const int length=1024*1024+1024;
            session.WriteBytes(address,new byte[length]);
            options.EndAddress=address+length;options.IncludedNumericTypes=MemoryScanNumericTypes.Byte;options.Comparison=MemoryValueComparison.UnknownInitialValue;
            options.AlignAllTypesNaturally=false;
            using var raw=session.ScanValuesToDisk(options,storage);
            await using var table=new AddressTableRuntime(session.Target);
            var registration=await table.ExecuteTableScriptAsync("""
                function wide(...)
                  local sum=0
                  for i=1,64 do sum=sum+select(i,...) end
                  return sum
                end
                registerCustomTypeLua('wide64',64,wide,function(value,address) local b={} for i=1,64 do b[i]=0 end return table.unpack(b) end)
                """);
            Check(registration.Succeeded,"register a wider converter after the unknown baseline was captured");
            session.WriteBytes(address+1024*1024,[1]);
            options.IncludeCustomTypes=true;options.IncludedNumericTypes=MemoryScanNumericTypes.None;options.Comparison=MemoryValueComparison.Changed;
            using(var wider=await table.ScanCustomValuesToDiskAsync(session,options,raw,settings:storage))
            {
                Check(wider.Count==64 && wider.ReadPage(0,100).All(row=>row.PreviousValueText=="0" && row.DisplayValue=="1"),"wider custom interpretation stitches captured blocks across the 1 MiB seam");
                using var compared=await table.ScanCustomValuesToDiskAsync(session,options,wider,raw,storage);
                Check(compared.Count==64,"new custom interpretation compares against a standard-only raw reference");
                using SavedScanCatalog catalog=new();catalog.SetFirst(raw);catalog.Save("wide",wider);
                Check(catalog.Items.Count==2,"a named result may capture a new type selected after the raw first scan");
                options.IncludeCustomTypes=false;options.IncludedNumericTypes=MemoryScanNumericTypes.Byte;
                using var standard=session.RefineDiskValues(raw,options,storage);
                options.IncludeCustomTypes=true;options.IncludedNumericTypes=MemoryScanNumericTypes.None;
                await Reject<InvalidOperationException>(async()=>{using var _=await table.ScanCustomValuesToDiskAsync(session,options,wider,standard,storage);},"materialized standard-only history cannot invent a missing custom type");
            }
            options.IncludeCustomTypes=false;options.IncludedNumericTypes=MemoryScanNumericTypes.Byte;options.Comparison=MemoryValueComparison.UnknownInitialValue;
            options.EndAddress=address+3*4096;
            Check(session.Target.TryChangeMemoryProtection(address+4096,4096,0x01,out _),"create a gap in historical raw coverage");
            using var gap=session.ScanValuesToDisk(options,storage);
            Check(session.Target.TryChangeMemoryProtection(address+4096,4096,0x04,out _),"make the old coverage gap readable after capture");
            session.WriteBytes(address+4096,[1]);options.IncludeCustomTypes=true;options.IncludedNumericTypes=MemoryScanNumericTypes.None;options.Comparison=MemoryValueComparison.Changed;
            using(var noBridge=await table.ScanCustomValuesToDiskAsync(session,options,gap,settings:storage))
                Check(noBridge.Count==0,"raw reinterpretation never fills a historical gap with current process bytes");
            options.Comparison=MemoryValueComparison.Unchanged;
            using(var unchanged=await table.ScanCustomValuesToDiskAsync(session,options,gap,settings:storage))
                Check(unchanged.Count==2*(4096-63),"wider raw fields stop at each captured region's end");
            using CancellationTokenSource cancel=new();cancel.Cancel();
            await Reject<OperationCanceledException>(async()=>{using var _=await table.ScanCustomValuesToDiskAsync(session,options,gap,settings:storage,token:cancel.Token);},"cancelled raw reinterpretation releases ownership without mutating its source");
        }
        finally{session.Target.FreeMemory(address);}
    }
    private static async Task Reject<T>(Func<Task> action,string description) where T:Exception
    {try{await action();}catch(T){Check(true,description);return;}throw new InvalidOperationException("FAIL "+description);}
    private static void Check(bool condition,string description)
    {if(!condition)throw new InvalidOperationException("FAIL "+description);Console.WriteLine("PASS "+description);}
}
