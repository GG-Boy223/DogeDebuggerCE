using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using DogeDebugger.Core.Search;
using DogeDebugger.Core.Settings;
using DogeDebugger.Debugger.Session;
using DogeDebugger.UI.ViewModels.Panels;
using DogeDebugger.UI.Views.Dialogs;
using DogeDebugger.UI.Views.Panels;

internal static class ScanSettingsUiVerification
{
    private static readonly (string Name, MemoryScanNumericTypes Flag)[] Choices =
    [ ("ScanAllByteCheck",MemoryScanNumericTypes.Byte), ("ScanAllInt16Check",MemoryScanNumericTypes.Int16),
      ("ScanAllInt32Check",MemoryScanNumericTypes.Int32), ("ScanAllInt64Check",MemoryScanNumericTypes.Int64),
      ("ScanAllSingleCheck",MemoryScanNumericTypes.Single), ("ScanAllDoubleCheck",MemoryScanNumericTypes.Double) ];
    internal static async Task ApplyTypesAsync(SettingsStore settings, MemoryScanNumericTypes types, bool custom = false)
    {
        var update = settings.Current.Clone(); update.ScanAllTypes = new()
        { Byte=types.HasFlag(MemoryScanNumericTypes.Byte),Int16=types.HasFlag(MemoryScanNumericTypes.Int16),
          Int32=types.HasFlag(MemoryScanNumericTypes.Int32),Int64=types.HasFlag(MemoryScanNumericTypes.Int64),
          Single=types.HasFlag(MemoryScanNumericTypes.Single),Double=types.HasFlag(MemoryScanNumericTypes.Double),Custom=custom };
        settings.Replace(update);
        await Dispatcher.Yield(DispatcherPriority.Background);
    }
    internal static async Task RunAsync(DebuggerSession session,string directory,Action<FrameworkElement,string,int,int> render)
    {
        string folder=Path.Combine(directory,"scan-settings-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(folder);
        string path=Path.Combine(folder,"settings.json");
        SettingsStore settings=new(path);
        var defaults=MemoryScanNumericTypes.Int32|MemoryScanNumericTypes.Single|MemoryScanNumericTypes.Double;
        Check(settings.Current.ScanAllTypes.NumericTypes==defaults && !settings.Current.ScanAllTypes.Custom,"missing settings use CE's three default AllTypes categories");
        MemorySearchWorkspaceViewModel workspace=new(session,_=>{},settings);
        ulong address=session.Target.AllocateMemory(0,4096,0x04);
        if(address==0)throw new InvalidOperationException("settings fixture allocation");session.WriteBytes(address,new byte[128]);
        try
        {
            workspace.NewTabCommand.Execute(null);
            var first=workspace.Tabs[0];var second=workspace.Tabs[1];
            Check(workspace.Tabs.All(tab=>tab.SelectedNumericTypes==defaults),"new and duplicated searches inherit global CE defaults");
            SettingsWindow cancelled=new(settings,"扫描设置");
            var cancelChoice=(CheckBox)cancelled.FindName("ScanAllByteCheck");cancelChoice.IsChecked=true;
            Check(settings.Current.ScanAllTypes.NumericTypes==defaults && !File.Exists(path),"editing settings changes only the dialog draft");
            cancelled.Close();
            Check(first.SelectedNumericTypes==defaults && second.SelectedNumericTypes==defaults,"closing without save leaves every search unchanged");
            SettingsWindow window=new(settings,"扫描设置");
            render((FrameworkElement)window.Content,Path.Combine(directory,"scan-settings-default.png"),980,560);
            Check(((ScrollViewer)window.FindName("ScanPage")).Visibility==Visibility.Visible &&
                Choices.All(choice=>((CheckBox)window.FindName(choice.Name)).IsChecked==defaults.HasFlag(choice.Flag)),"settings navigation opens all seven type choices with CE defaults");
            foreach(var choice in Choices)((CheckBox)window.FindName(choice.Name)).IsChecked=choice.Flag is MemoryScanNumericTypes.Byte or MemoryScanNumericTypes.Int16;
            ((CheckBox)window.FindName("ScanAllCustomCheck")).IsChecked=true;
            Check(window.TrySave(),"global AllTypes settings save through the actual dialog");window.Close();
            await Dispatcher.Yield(DispatcherPriority.Background);
            Check(workspace.Tabs.All(tab=>tab.SelectedNumericTypes==(MemoryScanNumericTypes.Byte|MemoryScanNumericTypes.Int16) && tab.ScanAllCustom),"saving updates all idle search pages");
            var reloaded=new SettingsStore(path);
            Check(reloaded.Current.ScanAllTypes.NumericTypes==(MemoryScanNumericTypes.Byte|MemoryScanNumericTypes.Int16) && reloaded.Current.ScanAllTypes.Custom,"saved global choices survive loading a new SettingsStore");
            byte[] file=File.ReadAllBytes(path);
            Check(!(file.Length>=3 && file[0]==239 && file[1]==187 && file[2]==191),"scan preferences persist as UTF-8 without BOM");

            await ApplyTypesAsync(settings,MemoryScanNumericTypes.Int32);
            foreach(var tab in workspace.Tabs)
            {tab.SelectedValueType=tab.ValueTypes.Single(t=>t.Value==MemoryValueKind.AllTypes);tab.StartAddress=address.ToString("X");tab.EndAddress=(address+128).ToString("X");tab.FastScanParameter="1";tab.SearchValue="0";}
            first.SelectedScanType=first.ScanTypes.Single(t=>t.Value==MemoryScanType.UnknownInitialValue);
            await first.FirstScanCommand.ExecuteAsync(null);
            Check(first.ResultCount==32,"unknown first scan captures original Dword interpretation");
            await Task.Run(()=>{var update=settings.Current.Clone();update.ScanAllTypes=new(){Byte=true,Int32=false,Single=false,Double=false};settings.Replace(update);});
            await Dispatcher.Yield(DispatcherPriority.Background);
            Check(first.ScanAllByte && second.ScanAllByte && !first.ScanAllInt32,"background settings publication updates raw and idle searches on the UI dispatcher");
            first.SelectedScanType=first.ScanTypes.Single(t=>t.Value==MemoryScanType.UnchangedValue);
            await first.NextScanCommand.ExecuteAsync(null);
            Check(first.ResultCount==128 && first.Results.All(row=>row.Kind==MemoryValueKind.Byte),$"raw unknown rescan applies newly saved global type choices: {first.ResultCount}, {first.StatusText}");
            first.SelectedScanReference=first.ScanReferences.Single(item=>item.IsFirst);
            await first.NextScanCommand.ExecuteAsync(null);
            Check(first.ResultCount==128 && first.Results.All(row=>row.PreviousValueText=="0"),"compare-first can read a new interpretation from the original raw baseline");
            first.SavedScanName="byte snapshot";first.SaveScanCommand.Execute(null);
            Check(first.ScanReferences.Any(item=>item.Name=="byte snapshot"),"new raw interpretation can be saved as a named result");
            await ApplyTypesAsync(settings,MemoryScanNumericTypes.Double);
            Check(first.ScanAllByte && second.ScanAllDouble && !second.ScanAllByte,"materialized candidate types stay captured while idle search adopts global changes");
            await first.NextScanCommand.ExecuteAsync(null);
            Check(first.ResultCount==128 && first.Results.All(row=>row.Kind==MemoryValueKind.Byte),"materialized rescan retains its old type keys after changing global defaults");
            workspace.ActiveTab=first;workspace.NewTabCommand.Execute(null);
            Check(workspace.ActiveTab.SelectedNumericTypes==MemoryScanNumericTypes.Double && !workspace.ActiveTab.ScanAllByte,"duplicating an older search uses the latest global type settings");
            first.ResetScanCommand.Execute(null);
            Check(first.ScanAllDouble && !first.ScanAllByte,"new search releases captured scope and adopts latest global settings");
            await ApplyTypesAsync(settings,MemoryScanNumericTypes.None);
            first.SelectedScanType=first.ScanTypes.Single(t=>t.Value==MemoryScanType.UnknownInitialValue);
            await first.FirstScanCommand.ExecuteAsync(null);
            Check(first.ResultCount==0 && first.NextScanCommand.CanExecute(null),"empty unknown type selection still keeps raw memory for a later interpretation");
            await ApplyTypesAsync(settings,MemoryScanNumericTypes.Int16);
            first.SelectedScanType=first.ScanTypes.Single(t=>t.Value==MemoryScanType.UnchangedValue);
            await first.NextScanCommand.ExecuteAsync(null);
            Check(first.ResultCount==64 && first.Results.All(row=>row.Kind==MemoryValueKind.Int16),"enabling a type after an empty unknown scan interprets captured raw memory");
            MemorySearchView view=new(){DataContext=first};
            render(view,Path.Combine(directory,"scan-settings-results-narrow.png"),860,900);view.DataContext=null;

            string blocked=Path.Combine(folder,"blocked.json");Directory.CreateDirectory(blocked);
            SettingsStore broken=new(blocked);var old=broken.Current;int events=0;broken.Changed+=_=>events++;
            SettingsWindow failed=new(broken,"扫描设置");((CheckBox)failed.FindName("ScanAllByteCheck")).IsChecked=true;
            Check(!failed.TrySave() && ReferenceEquals(broken.Current,old) && events==0 && ((TextBlock)failed.FindName("SaveErrorText")).Text.Contains("保存失败"),
                "failed settings persistence keeps current values and notifications unchanged and reports the error");failed.Close();
            Check(new SettingsStore(path).Current.ScanAllTypes.NumericTypes==MemoryScanNumericTypes.Int16,"unrelated failed save does not modify successful global preferences");
            Console.WriteLine("PASS WPF CE global AllTypes settings, defaults, persistence, multi-page synchronization and raw/materialized transitions");
        }
        finally{await workspace.CloseAddressTablesAsync();session.Target.FreeMemory(address);}
    }
    private static void Check(bool condition,string description)
    {if(!condition)throw new InvalidOperationException("FAIL "+description);Console.WriteLine("PASS "+description);}
}
