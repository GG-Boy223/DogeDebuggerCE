using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using DogeDebugger.Core.Search;
using DogeDebugger.Core.Settings;
using DogeDebugger.Debugger.Session;
using DogeDebugger.UI.ViewModels.Panels;
using DogeDebugger.UI.Views.Panels;

internal static class CustomScanUiVerification
{
    internal static async Task RunAsync(DebuggerSession session,string directory,Action<FrameworkElement,string,int,int> render)
    {
        const int count=4097;ulong address=session.Target.AllocateMemory(0,count*2,0x04);
        if(address==0)throw new InvalidOperationException("Cannot allocate custom scan UI fixture.");
        byte[] data=new byte[count*2];for(int i=0;i<count;i++)data[i*2+1]=100;session.WriteBytes(address,data);
        MemorySearchViewModel model=new(session,_=>{},new SettingsStore(Path.Combine(directory,"custom-scan-settings.json")));
        MemorySearchView view=new(){DataContext=model};
        try
        {
            model.SelectedValueType=model.ValueTypes.Single(type=>type.Value==MemoryValueKind.Custom);
            Check(!model.FirstScanCommand.CanExecute(null) && model.CustomScanTypes.Count==0,"custom scan UI requires a registered type rather than using a numeric fallback");
            var executed=await model.ExecuteTableScriptAsync("ct=registerCustomTypeLua('BE16 scan',2,function(a,b,address) return (a<<8)|b end,function(v,address) return (v>>8)&255,v&255 end);ct.preferedAlignment=2");
            Check(executed.Succeeded && model.SelectedCustomScanType?.Name=="BE16 scan" && model.FastScanParameter=="2","executing table registration populates scan type choices and their preferred alignment");
            model.StartAddress=address.ToString("X");model.EndAddress=(address+count*2).ToString("X");
            model.SelectedScanType=model.ScanTypes.Single(type=>type.Value==MemoryScanType.UnknownInitialValue);
            render(view,Path.Combine(directory,"custom-scan-ready.png"),1060,900);
            var selector=(ComboBox)view.FindName("CustomScanTypeCombo");
            Check(ReferenceEquals(selector.SelectedItem,model.SelectedCustomScanType),"custom scan selector binds to the actual registered definition");
            await model.FirstScanCommand.ExecuteAsync(null);
            Check(model.ResultCount==count && model.Results.Count==1000 && model.Results.All(row=>row.DisplayValue.Contains("未转换")) && !selector.IsEnabled,
                "custom unknown first scan retains full raw baseline and locks the selected type");
            model.ScanResultPosition=count.ToString();await model.GoToScanResultCommand.ExecuteAsync(null);
            Check(model.Results.Count==1 && model.Results[0].Address==address+(count-1)*2,"custom raw scan page navigation reaches an off-page candidate");
            ulong last=address+(count-1)*2;session.WriteBytes(last,[0,110]);
            model.SelectedScanType=model.ScanTypes.Single(type=>type.Value==MemoryScanType.ChangedValue);await model.NextScanCommand.ExecuteAsync(null);
            Check(model.ResultCount==1 && model.Results[0].DisplayValue=="110" && model.Results[0].PreviousValueText=="100","WPF custom rescan compares converted current and raw historical values");
            model.SavedScanName="converted 110";model.SaveScanCommand.Execute(null);
            model.SelectedScanReference=model.ScanReferences.Single(item=>item.IsFirst);
            session.WriteBytes(last,[0,100]);model.SelectedScanType=model.ScanTypes.Single(type=>type.Value==MemoryScanType.UnchangedValue);
            await model.NextScanCommand.ExecuteAsync(null);
            Check(model.ResultCount==1 && model.Results[0].PreviousValueText=="100" && model.ScanComparisonText.Contains("首次"),"custom WPF compare-first preserves the current candidate set");
            model.UndoScanCommand.Execute(null);
            Check(model.Results[0].DisplayValue=="110" && model.Results[0].CustomFormat?.Type.Name=="BE16 scan","custom undo restores captured logical values and metadata without invoking Lua");
            model.AddSelectedToAddressListCommand.Execute(null);
            Stopwatch wait=Stopwatch.StartNew();while(!model.SavedAddresses.OfType<SavedAddressRow>().Any())
            {if(wait.Elapsed>TimeSpan.FromSeconds(3))throw new TimeoutException(model.StatusText);await Task.Delay(10);}
            var row=model.SavedAddresses.OfType<SavedAddressRow>().Single();
            Check(row.Entry.IsCustom && row.Entry.CustomTypeName=="BE16 scan" && row.Value=="100","custom scan transfer keeps the original converter and reads the live target value");
            await model.WriteRecordValueAsync(row,"258");
            Check(session.ReadBytes(last,2).SequenceEqual(new byte[]{1,2}),"editing a transferred custom result uses its reverse conversion");
            model.AddSelectedToAddressListCommand.Execute(null);
            Check(model.SavedAddresses.Count==1 && model.StatusText.Contains("已存在"),"custom result deduplication includes the custom type name");
            await model.ExecuteTableScriptAsync("registerCustomTypeLua('BE16 scan',2,function(a,b,address) return a+b end,function(v,address) return v&255,0 end)");
            model.SelectedScanReference=model.ScanReferences.First();model.SelectedScanType=model.ScanTypes.Single(type=>type.Value==MemoryScanType.ExactValue);model.SearchValue="3";
            await model.NextScanCommand.ExecuteAsync(null);
            Check(model.ResultCount==1 && model.Results[0].DisplayValue=="110" && model.StatusText.Contains("版本") && model.IsCustomDefinitionStale &&
                selector.SelectedItem is MemoryCustomTypeInfo {Name:"BE16 scan"},"custom definition replacement reports a stale generation and preserves its visible type selection and results");
            render(view,Path.Combine(directory,"custom-scan-results.png"),1060,900);
            model.ResetScanCommand.Execute(null);await model.RefreshCustomScanTypesAsync();
            model.SearchValue="3";await model.FirstScanCommand.ExecuteAsync(null);
            Check(model.ResultCount==1 && model.Results[0].DisplayValue=="3","new custom search uses the replacement definition after reset");
            model.ResetScanCommand.Execute(null);
            await model.ExecuteTableScriptAsync("local s=registerCustomTypeLua('text scan',2,function(a,b,address) return a==0 and ' ' or '' end,function(v,address) return 0,0 end);s.scriptUsesString=true");
            selector.SelectedItem=model.CustomScanTypes.Single(type=>type.Name=="text scan");
            Check(model.IsCustomStringScan && model.AvailableScanTypes.Count==1 && !model.CanUseHexInput && !model.CanUsePercentage,"custom text scan exposes exact text matching and disables numeric-only options");
            model.StartAddress=address.ToString("X");model.EndAddress=(address+2).ToString("X");model.SearchValue=" ";
            await model.FirstScanCommand.ExecuteAsync(null);
            Check(model.ResultCount==1 && model.Results[0].DisplayValue==" ","custom text input preserves whitespace-only logical values");
            model.ResetScanCommand.Execute(null);model.StartAddress=last.ToString("X");model.EndAddress=(last+2).ToString("X");model.SearchValue="";
            await model.FirstScanCommand.ExecuteAsync(null);
            Check(model.ResultCount==1 && model.Results[0].DisplayValue=="","custom text scan accepts an empty converted string");
            Console.WriteLine("PASS WPF custom type registration, unknown baseline, refine, named reference, transfer, definition change and string input");
        }
        finally{await model.DisposeAddressTableAsync();view.DataContext=null;session.Target.FreeMemory(address);}
    }
    private static void Check(bool condition,string description)
    {if(!condition)throw new InvalidOperationException("FAIL "+description);Console.WriteLine("PASS "+description);}
}
