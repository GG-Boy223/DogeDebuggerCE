using System.Diagnostics;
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

internal static class LiveScanResultsUiVerification
{
    internal static async Task RunAsync(DebuggerSession session,string directory,Action<FrameworkElement,string,int,int> render)
    {
        ulong address=session.Target.AllocateMemory(0,16384,0x04);
        if(address==0)throw new InvalidOperationException("live UI fixture allocation");
        byte[] bytes=Enumerable.Repeat(100,2048).SelectMany(BitConverter.GetBytes).ToArray();session.WriteBytes(address,bytes);
        SettingsStore settings=new(Path.Combine(directory,"live-settings-"+Guid.NewGuid().ToString("N")+".json"));
        Check(settings.Current.FoundResultsRefreshIntervalMs==500,"found-list refresh defaults to CE's independent 500 ms timer");
        var preferences=settings.Current.Clone();preferences.FoundResultsRefreshIntervalMs=40;settings.Replace(preferences);
        MemorySearchViewModel model=new(session,_=>{},settings);
        MemorySearchView view=new(){DataContext=model};
        Window host=new(){Content=view,Width=1060,Height=900,ShowInTaskbar=false,ShowActivated=false,Title="Found-list verification"};
        try
        {
            model.StartAddress=address.ToString("X");model.EndAddress=(address+(uint)bytes.Length).ToString("X");model.SearchValue="100";
            await model.FirstScanCommand.ExecuteAsync(null);
            Check(model.ResultCount==2048 && model.Results.Count==1000,"live display begins from a full disk scan with one loaded page");
            host.Show();
            await Until(()=>model.Results[0].HasLiveValue,"loaded visible rows receive the live refresh timer");
            var first=model.Results[0];var offscreen=model.Results[500];
            Check(first.LiveValue=="100" && !offscreen.HasLiveValue,"only realized visible rows are refreshed rather than all 1000 loaded results");
            model.SelectedResult=first;session.WriteBytes(address,BitConverter.GetBytes(120));
            await Until(()=>first.LiveValue=="120","live current value updates without another scan");
            Check(first.DisplayValue=="100" && first.PreviousValueText=="100" && BitConverter.ToInt32(first.CurrentBytes)==100 && first.IsValueChanged && ReferenceEquals(model.SelectedResult,first),
                "live UI update preserves history, scan bytes, row identity and selection");
            var grid=(DataGrid)view.FindName("ResultsGrid");
            var currentColumn=(DataGridTextColumn)grid.Columns.Single(column=>Equals(column.Header,"当前值"));
            await Dispatcher.Yield(DispatcherPriority.ContextIdle);
            Check(currentColumn.GetCellContent(first) is TextBlock {Text:"120"},"actual WPF current-value cell binds to the live presentation");
            model.AddSelectedToAddressListCommand.Execute(null);
            await Until(()=>model.SavedAddresses.OfType<SavedAddressRow>().Any(),"live result transfers to address list");
            Check(model.SavedAddresses.OfType<SavedAddressRow>().Single().Value=="120","transferred result reads the live value while retaining its captured type");
            session.WriteBytes(address+500*4,BitConverter.GetBytes(130));grid.ScrollIntoView(offscreen);grid.UpdateLayout();
            await Until(()=>offscreen.LiveValue=="130","scrolling refreshes the newly visible result row");
            session.WriteBytes(address,BitConverter.GetBytes(140));await Task.Delay(150);
            Check(first.LiveValue=="120","offscreen rows are not periodically reread");
            session.WriteBytes(address+1000*4,BitConverter.GetBytes(150));
            await model.ShowScanPageAsync(1000);grid.ScrollIntoView(model.Results[0]);grid.UpdateLayout();
            var next=model.Results[0];await Until(()=>next.LiveValue=="150","new disk page acquires current values for its own rows");
            Check(next.Address==address+4000 && model.Results.All(row=>row.Address>=address+4000),"page refresh cannot repopulate or overwrite rows from the previous page");
            host.Hide();await Task.Delay(100);session.WriteBytes(address+4000,BitConverter.GetBytes(160));await Task.Delay(150);
            Check(next.LiveValue=="150","hidden search view stops found-list polling");host.Show();
            await Until(()=>next.LiveValue=="160","visible search view resumes live polling");
            preferences=settings.Current.Clone();preferences.FoundResultsRefreshIntervalMs=60000;settings.Replace(preferences);await Dispatcher.Yield(DispatcherPriority.Background);
            session.WriteBytes(address+4000,BitConverter.GetBytes(170));await Task.Delay(150);
            Check(next.LiveValue=="160","changing the global result interval affects the existing view timer");
            preferences=settings.Current.Clone();preferences.FoundResultsRefreshIntervalMs=40;settings.Replace(preferences);await Dispatcher.Yield(DispatcherPriority.Background);
            await Until(()=>next.LiveValue=="170","restoring a short interval resumes updates");
            model.SelectedScanType=model.ScanTypes.Single(type=>type.Value==MemoryScanType.ChangedValue);
            await model.NextScanCommand.ExecuteAsync(null);
            Check(model.ResultCount==3 && model.Results.All(row=>row.PreviousValueText=="100"),"rescan uses captured data after several live UI refreshes");
            grid.ScrollIntoView(model.Results[0]);grid.UpdateLayout();await Until(()=>model.Results[0].HasLiveValue,"new result generation receives a live display");
            render(view,Path.Combine(directory,"live-results-changed.png"),1060,900);
            model.UndoScanCommand.Execute(null);grid.ScrollIntoView(model.Results[0]);grid.UpdateLayout();
            Check(model.ResultCount==2048,"undo restores the previous candidate generation after live updates");
            model.ResetScanCommand.Execute(null);await Task.Delay(100);
            Check(model.Results.Count==0 && !model.HasSearched,"reset cancels display work and leaves no stale rows");

            var executed=await model.ExecuteTableScriptAsync("""
                visibleCalls=0
                registerCustomTypeLua('live UI',2,function(a,b,address) visibleCalls=visibleCalls+1;return (a<<8)|b end,function(v,address)return (v>>8)&255,v&255 end)
                """);Check(executed.Succeeded,"register live custom UI converter");
            session.WriteBytes(address,[0,100]);model.StartAddress=address.ToString("X");model.EndAddress=(address+2).ToString("X");
            model.SelectedValueType=model.ValueTypes.Single(type=>type.Value==MemoryValueKind.Custom);
            model.SelectedScanType=model.ScanTypes.Single(type=>type.Value==MemoryScanType.UnknownInitialValue);
            await model.FirstScanCommand.ExecuteAsync(null);grid.ScrollIntoView(model.Results[0]);grid.UpdateLayout();
            var custom=model.Results[0];await Until(()=>custom.LiveValue=="100","raw custom result receives its live converted current value");
            Check(custom.DisplayValue.Contains("未转换") && custom.PreviousValueText.Contains("未转换"),"live custom rendering leaves raw historical capture unchanged");
            session.WriteBytes(address,[0,110]);await Until(()=>custom.LiveValue=="110","custom current value updates using the owning table VM");
            await model.ExecuteTableScriptAsync("getCustomType('live UI').preferedAlignment=8");
            await Until(()=>custom.IsLiveUnavailable,"changed custom definition is reported in its live row");
            Check(custom.LiveValue=="???" && custom.LiveError!.Contains("版本") && custom.DisplayValue.Contains("未转换"),"stale custom live display reports the error without corrupting raw results");
            host.Width=878;host.Height=938;await Dispatcher.Yield(DispatcherPriority.ContextIdle);view.UpdateLayout();
            render(view,Path.Combine(directory,"live-results-unavailable.png"),(int)Math.Ceiling(view.ActualWidth),(int)Math.Ceiling(view.ActualHeight));
            Check(grid.Columns.Where(column=>column.Visibility==Visibility.Visible).Sum(column=>column.ActualWidth)<=grid.ActualWidth && view.ActualWidth<=861,
                "live error state and all result columns fit the actual narrow host window");
            SettingsWindow dialog=new(settings,"扫描设置");
            var interval=(Wpf.Ui.Controls.NumberBox)dialog.FindName("FoundResultsRefreshIntervalBox");interval.Value=1.5;
            Check(!dialog.TrySave() && settings.Current.FoundResultsRefreshIntervalMs==40,"fractional refresh interval is rejected without changing global settings");
            interval.Value=int.MaxValue;
            Check(dialog.TrySave() && settings.Current.FoundResultsRefreshIntervalMs==int.MaxValue,"refresh interval accepts CE's full positive integer range");
            interval.Value=125;
            Check(dialog.TrySave() && settings.Current.FoundResultsRefreshIntervalMs==125,"result refresh interval saves through the real settings control");
            render((FrameworkElement)dialog.Content,Path.Combine(directory,"live-results-settings.png"),980,640);dialog.Close();
            await model.DisposeAddressTableAsync();await Task.Delay(150);
            Check(model.Results.Count==1 && custom.LiveValue=="???","closing the table stops display callbacks without changing captured result objects");
            Console.WriteLine("PASS WPF visible found-list refresh, scrolling, paging, hiding, settings, rescan, undo and custom errors");
        }
        finally{host.Close();view.DataContext=null;await model.DisposeAddressTableAsync();session.Target.FreeMemory(address);}
    }
    private static async Task Until(Func<bool> predicate,string description)
    {
        var watch=Stopwatch.StartNew();
        while(!predicate()){if(watch.Elapsed>TimeSpan.FromSeconds(5))throw new TimeoutException("FAIL "+description);await Task.Delay(10);}
        Check(true,description);
    }
    private static void Check(bool condition,string description)
    {if(!condition)throw new InvalidOperationException("FAIL "+description);Console.WriteLine("PASS "+description);}
}
