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

internal static class ResultDisplayTypeUiVerification
{
    internal static async Task RunAsync(DebuggerSession session,string directory,Action<FrameworkElement,string,int,int> render)
    {
        ulong address=session.Target.AllocateMemory(0,8192,0x04);
        if(address==0)throw new InvalidOperationException("display type UI fixture allocation");
        SettingsStore settings=new(Path.Combine(directory,"display-types-"+Guid.NewGuid().ToString("N")+".json"));
        settings.Replace(new AppSettings{FoundResultsRefreshIntervalMs=40});
        MemorySearchViewModel model=new(session,_=>{},settings);MemorySearchView view=new(){DataContext=model};
        Window host=new(){Content=view,Width=1060,Height=900,ShowInTaskbar=false,ShowActivated=false,Title="CE display type verification"};
        try
        {
            var script=await model.ExecuteTableScriptAsync("""
                registerCustomTypeLua('display sum4',4,function(a,b,c,d,address)return a+b+c+d end,function(v,address)return v&255,0,0,0 end)
                registerCustomTypeLua('display two',2,function(a,b,address)return a+b end,function(v,address)return v&255,0 end)
                registerCustomTypeLua('display eight',8,function(...)return 1 end,function(v,address)return 0,0,0,0,0,0,0,0 end)
                """);Check(script.Succeeded,"register display types of multiple widths in the current table");
            session.WriteBytes(address,BitConverter.GetBytes(1.5f));
            model.StartAddress=address.ToString("X");model.EndAddress=(address+4).ToString("X");model.SearchValue="1069547520";
            await model.FirstScanCommand.ExecuteAsync(null);host.Show();
            var row=model.Results.Single();await Until(()=>row.HasLiveValue,"captured Dword result receives current display");
            var grid=(DataGrid)view.FindName("ResultsGrid");var menu=grid.ContextMenu;menu.PlacementTarget=grid;
            async Task OpenMenu()
            {
                menu.IsOpen=false;menu.IsOpen=true;
                await Until(()=>menu.Items.OfType<MenuItem>().Any(item=>item.DataContext is ResultDisplayTypeChoice),"display menu populated from current scan width and type registry");
                await Dispatcher.Yield(DispatcherPriority.ContextIdle);
            }
            MenuItem Choice(Func<ResultDisplayTypeChoice,bool> predicate)=>menu.Items.OfType<MenuItem>().Single(item=>item.DataContext is ResultDisplayTypeChoice choice && predicate(choice));
            await OpenMenu();
            var choices=menu.Items.OfType<MenuItem>().Where(item=>item.DataContext is ResultDisplayTypeChoice).ToArray();
            Check(choices.Length==6 && choices.All(item=>!item.HasItems) && choices.Select(item=>item.Header.ToString()).SequenceEqual(new[]{"单字节","双字节","四字节","浮点数","display sum4","display two"}),
                "CE type overrides appear flat in standard order followed by eligible custom types");
            render(menu,Path.Combine(directory,"display-type-menu.png"),(int)Math.Ceiling(menu.ActualWidth),(int)Math.Ceiling(menu.ActualHeight));
            var single=Choice(choice=>choice.Kind==MemoryValueKind.Single);
            single.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent,single));
            await Until(()=>row.LiveValue=="1.5" && row.LiveComparisonValue=="1.5","Float menu action reinterprets both current and saved Dword bytes");
            Check(model.HasResultTypeOverride && !model.IsDefaultResultDisplay && !model.IsOppositeResultRadix && single.IsChecked,"type override is exclusive with default and radix menu choices");
            single.SetCurrentValue(MenuItem.IsCheckedProperty,false);single.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent,single));
            Check(single.IsChecked,"reselecting a type keeps its radio selection checked");
            menu.IsOpen=false;session.WriteBytes(address,BitConverter.GetBytes(2.5f));
            await Until(()=>row.LiveValue=="2.5" && row.LiveComparisonValue=="1.5","live refresh retains the selected display type and original history");
            model.SelectedResult=row;model.AddSelectedToAddressListCommand.Execute(null);
            await Until(()=>model.SavedAddresses.OfType<SavedAddressRow>().Any(),"overridden result transfers to the address list");
            Check(model.SavedAddresses.OfType<SavedAddressRow>().Single().Entry.VariableType=="4 Bytes" && row.Kind==MemoryValueKind.Int32,"displaying Float preserves original Dword record type on transfer");
            await OpenMenu();var sum=Choice(choice=>choice.Custom?.Name=="display sum4");sum.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent,sum));menu.IsOpen=false;
            await Until(()=>row.LiveValue=="96" && row.LiveComparisonValue=="255","custom display menu converts current and historical raw prefixes");
            Check(!single.IsChecked && model.ResultTypeOverrideText.Contains("display sum4"),"changing from a built-in type to a custom type clears prior selection");
            await model.ExecuteTableScriptAsync("getCustomType('display sum4').preferedAlignment=8");
            await Until(()=>row.IsLiveUnavailable && row.IsComparisonUnavailable,"selected display definition revision change reports both affected columns");
            await OpenMenu();sum=Choice(choice=>choice.Custom?.Name=="display sum4");sum.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent,sum));menu.IsOpen=false;
            await Until(()=>row.LiveValue=="96" && !row.IsComparisonUnavailable,"reopening and reselecting obtains the current registered display definition");
            await OpenMenu();var opposite=menu.Items.OfType<MenuItem>().Single(item=>item.Name=="ResultOppositeRadixMenu");
            opposite.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent,opposite));menu.IsOpen=false;
            await Until(()=>row.LiveValue=="40200000" && row.LiveComparisonValue=="3FC00000","hexadecimal menu clears custom type override and uses the captured Dword type");
            Check(!model.HasResultTypeOverride && model.IsOppositeResultRadix,"radix override and display type cannot remain active simultaneously");
            await OpenMenu();single=Choice(choice=>choice.Kind==MemoryValueKind.Single);single.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent,single));menu.IsOpen=false;
            model.SelectedScanType=model.ScanTypes.Single(type=>type.Value==MemoryScanType.ChangedValue);await model.NextScanCommand.ExecuteAsync(null);
            grid.ScrollIntoView(model.Results[0]);grid.UpdateLayout();
            await Until(()=>model.Results[0].LiveValue=="2.5","rescan keeps display override while scanning original Dword values");
            Check(model.ResultCount==1 && model.Results[0].Kind==MemoryValueKind.Int32 && model.Results[0].PreviousValueText=="1069547520","display override never rewrites the numerical scan history");
            render(view,Path.Combine(directory,"display-type-float.png"),(int)Math.Ceiling(view.ActualWidth),(int)Math.Ceiling(view.ActualHeight));
            model.UndoScanCommand.Execute(null);Check(model.HasResultTypeOverride,"undo preserves the per-search display choice");
            model.ResetScanCommand.Execute(null);Check(!model.HasResultTypeOverride && model.IsDefaultResultDisplay,"new search clears both type and radix overrides");
            model.SelectedValueType=model.ValueTypes.Single(item=>item.Value==MemoryValueKind.AllTypes);model.SelectedNumericTypes=MemoryScanNumericTypes.Byte;
            model.StartAddress=address.ToString("X");model.EndAddress=(address+1).ToString("X");model.SearchValue="0";
            model.SelectedScanType=model.ScanTypes.Single(type=>type.Value==MemoryScanType.ExactValue);await model.FirstScanCommand.ExecuteAsync(null);
            grid.ScrollIntoView(model.Results[0]);grid.UpdateLayout();await OpenMenu();
            Check(menu.Items.OfType<MenuItem>().Any(item=>item.DataContext is ResultDisplayTypeChoice{Kind:MemoryValueKind.Double}),"AllTypes Byte result offers the CE eight-byte display width");
            single=Choice(choice=>choice.Kind==MemoryValueKind.Single);single.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent,single));menu.IsOpen=false;
            await Until(()=>model.Results[0].LiveValue=="2.5" && model.Results[0].LiveComparisonValue=="0","AllTypes UI uses overridden current Float with original Byte history");
            Check(model.Results[0].TypeText=="单字节" && model.Results[0].Kind==MemoryValueKind.Byte,"AllTypes result identity remains its original scanned type");
            host.Width=878;host.Height=938;await Dispatcher.Yield(DispatcherPriority.ContextIdle);view.UpdateLayout();
            render(view,Path.Combine(directory,"display-type-alltypes.png"),(int)Math.Ceiling(view.ActualWidth),(int)Math.Ceiling(view.ActualHeight));
            Check(grid.Columns.Where(column=>column.Visibility==Visibility.Visible).Sum(column=>column.ActualWidth)<=grid.ActualWidth,"type-overridden AllTypes current and history columns fit the narrow window");
            Console.WriteLine("PASS WPF CE flat display-type menus, widths, custom definitions, history, rescan, undo and AllTypes semantics");
        }
        finally{host.Close();view.DataContext=null;await model.DisposeAddressTableAsync();session.Target.FreeMemory(address);}
    }
    private static async Task Until(Func<bool> predicate,string description)
    {var watch=Stopwatch.StartNew();while(!predicate()){if(watch.Elapsed>TimeSpan.FromSeconds(5))throw new TimeoutException("FAIL "+description);await Task.Delay(10);}Check(true,description);}
    private static void Check(bool condition,string description)
    {if(!condition)throw new InvalidOperationException("FAIL "+description);Console.WriteLine("PASS "+description);}
}
