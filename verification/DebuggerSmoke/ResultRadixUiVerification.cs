using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using DogeDebugger.Core.Search;
using DogeDebugger.Core.Settings;
using DogeDebugger.Debugger.Session;
using DogeDebugger.UI.ViewModels.Panels;
using DogeDebugger.UI.Views.Panels;

internal static class ResultRadixUiVerification
{
    internal static async Task RunAsync(DebuggerSession session,string directory,Action<FrameworkElement,string,int,int> render)
    {
        ulong address=session.Target.AllocateMemory(0,8192,0x04);
        if(address==0)throw new InvalidOperationException("result radix UI allocation");
        session.WriteBytes(address,Enumerable.Repeat(100,1025).SelectMany(BitConverter.GetBytes).ToArray());
        SettingsStore settings=new(Path.Combine(directory,"radix-settings-"+Guid.NewGuid().ToString("N")+".json"));
        var preferences=settings.Current.Clone();preferences.FoundResultsRefreshIntervalMs=40;settings.Replace(preferences);
        MemorySearchViewModel model=new(session,_=>{},settings);MemorySearchView view=new(){DataContext=model};
        Window host=new(){Content=view,Width=1060,Height=900,ShowInTaskbar=false,ShowActivated=false,Title="CE result display verification"};
        try
        {
            model.StartAddress=address.ToString("X");model.EndAddress=(address+1025*4).ToString("X");model.SearchValue="100";
            await model.FirstScanCommand.ExecuteAsync(null);host.Show();
            var row=model.Results[0];await Until(()=>row.HasLiveValue,"decimal scan starts a live result display");
            var grid=(DataGrid)view.FindName("ResultsGrid");var menu=grid.ContextMenu;menu.PlacementTarget=grid;menu.IsOpen=true;
            await Dispatcher.Yield(DispatcherPriority.ContextIdle);
            var opposite=menu.Items.OfType<MenuItem>().Single(item=>item.Name=="ResultOppositeRadixMenu");
            var standard=menu.Items.OfType<MenuItem>().Single(item=>item.Name=="ResultDefaultDisplayMenu");
            Check(opposite.IsEnabled && Equals(opposite.Header,"十六进制") && standard.IsChecked && !opposite.IsChecked,"actual result menu exposes CE default and inverse radix choices");
            opposite.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent,opposite));
            await Until(()=>row.LiveValue=="00000064" && row.LiveComparisonValue=="00000064","right-click radix action formats both visible columns");
            Check(opposite.IsChecked && !standard.IsChecked && model.SearchValue=="100" && !model.IsHexValue && model.ResultCount==1025,"result display selection changes neither scan input nor candidates");
            opposite.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent,opposite));
            Check(opposite.IsChecked && !standard.IsChecked && model.IsOppositeResultRadix,"reselecting the active radix remains a radio choice rather than toggling twice");
            menu.IsOpen=false;session.WriteBytes(address,BitConverter.GetBytes(110));
            await Until(()=>row.LiveValue=="0000006E","live refresh retains selected hexadecimal display");
            Check(row.LiveComparisonValue=="00000064" && row.PreviousValueText=="100" && row.IsValueChanged,"formatted previous value retains the saved comparison and change state");
            var comparisonColumn=(DataGridTextColumn)grid.Columns.Single(column=>Equals(column.Header,"比较值"));
            Check(comparisonColumn.GetCellContent(row) is TextBlock {Text:"00000064"},"actual historical cell binds to display comparison rather than captured decimal text");
            model.SelectedResult=row;model.AddSelectedToAddressListCommand.Execute(null);
            await Until(()=>model.SavedAddresses.OfType<SavedAddressRow>().Any(),"displayed result transfers to address list");
            var saved=model.SavedAddresses.OfType<SavedAddressRow>().Single();
            Check(!saved.Entry.IsHexadecimal && saved.Entry.VariableType=="4 Bytes" && saved.Value=="110","address transfer retains scan definition despite hexadecimal presentation");
            await model.ShowScanPageAsync(1000);grid.ScrollIntoView(model.Results[0]);grid.UpdateLayout();
            await Until(()=>model.Results[0].LiveValue=="00000064","display choice persists across disk result pages");
            model.SelectedScanType=model.ScanTypes.Single(item=>item.Value==MemoryScanType.ChangedValue);await model.NextScanCommand.ExecuteAsync(null);
            grid.ScrollIntoView(model.Results[0]);grid.UpdateLayout();
            await Until(()=>model.Results[0].LiveValue=="0000006E","rescan preserves radix while comparing original bytes");
            Check(model.ResultCount==1 && model.Results[0].PreviousValueText=="100","radix action cannot overwrite scan history");
            render(view,Path.Combine(directory,"result-radix-hex.png"),(int)Math.Ceiling(view.ActualWidth),(int)Math.Ceiling(view.ActualHeight));
            model.UndoScanCommand.Execute(null);grid.ScrollIntoView(model.Results[0]);grid.UpdateLayout();
            await Until(()=>model.Results[0].HasLiveValue,"undo result page receives the display selection");
            Check(model.IsOppositeResultRadix && model.ResultCount==1025,"undo does not reset the current found-list display choice");
            standard.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent,standard));
            await Until(()=>model.Results[0].LiveValue=="100","default restores the scanned type's decimal presentation");
            Check(standard.IsChecked && !opposite.IsChecked,"default and inverse menu checks remain mutually exclusive");
            model.SetResultDisplayRadix(true);model.ResetScanCommand.Execute(null);
            Check(model.IsDefaultResultDisplay && !model.CanChangeResultDisplay && !opposite.IsEnabled,"new search resets the display override and disables empty result actions");
            model.EndAddress=(address+4).ToString("X");model.IsHexValue=true;model.SearchValue="6E";
            model.SelectedScanType=model.ScanTypes.Single(item=>item.Value==MemoryScanType.ExactValue);await model.FirstScanCommand.ExecuteAsync(null);
            grid.ScrollIntoView(model.Results[0]);grid.UpdateLayout();
            await Until(()=>model.Results[0].LiveValue=="0000006E","hexadecimal scan input establishes the default hexadecimal result display");
            Check(Equals(opposite.Header,"十进制") && model.IsDefaultResultDisplay,"inverse menu caption becomes decimal when scan display is hexadecimal");
            opposite.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent,opposite));
            await Until(()=>model.Results[0].LiveValue=="110" && model.Results[0].LiveComparisonValue=="110","decimal override works relative to a hexadecimal default");
            Check(model.IsHexValue && model.SearchValue=="6E","decimal result presentation leaves hexadecimal scan input untouched");
            model.ResetScanCommand.Execute(null);model.IsHexValue=false;
            Check((await model.ExecuteTableScriptAsync("registerCustomTypeLua('radix UI',2,function(a,b,address)return (a<<8)|b end,function(v,address)return (v>>8)&255,v&255 end)")).Succeeded,"register radix UI converter");
            session.WriteBytes(address,[0,100]);model.EndAddress=(address+2).ToString("X");model.SelectedValueType=model.ValueTypes.Single(item=>item.Value==MemoryValueKind.Custom);
            model.SelectedScanType=model.ScanTypes.Single(item=>item.Value==MemoryScanType.UnknownInitialValue);await model.FirstScanCommand.ExecuteAsync(null);
            grid.ScrollIntoView(model.Results[0]);grid.UpdateLayout();
            await Until(()=>model.Results[0].LiveComparisonValue=="100","raw custom baseline is converted only for the visible comparison column");
            model.SetResultDisplayRadix(true);session.WriteBytes(address,[0,120]);
            await Until(()=>model.Results[0].LiveValue=="00000078" && model.Results[0].LiveComparisonValue=="00000064","custom UI displays current and historical logical integers in hexadecimal");
            Check(model.Results[0].PreviousValueText.Contains("未转换") && model.Results[0].IsValueChanged,"custom display conversion preserves raw historical capture while highlighting actual changes");
            host.Width=878;host.Height=938;await Dispatcher.Yield(DispatcherPriority.ContextIdle);view.UpdateLayout();
            render(view,Path.Combine(directory,"result-radix-custom.png"),(int)Math.Ceiling(view.ActualWidth),(int)Math.Ceiling(view.ActualHeight));
            Console.WriteLine("PASS WPF CE result radix menu, current/history, paging, rescan, undo, reset and custom display");
        }
        finally{host.Close();view.DataContext=null;await model.DisposeAddressTableAsync();session.Target.FreeMemory(address);}
    }
    private static async Task Until(Func<bool> predicate,string description)
    {var watch=Stopwatch.StartNew();while(!predicate()){if(watch.Elapsed>TimeSpan.FromSeconds(5))throw new TimeoutException("FAIL "+description);await Task.Delay(10);}Check(true,description);}
    private static void Check(bool condition,string description)
    {if(!condition)throw new InvalidOperationException("FAIL "+description);Console.WriteLine("PASS "+description);}
}
