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

internal static class SignedDisplayUiVerification
{
    internal static async Task RunAsync(DebuggerSession session,string directory,Action<FrameworkElement,string,int,int> render)
    {
        ulong address=session.Target.AllocateMemory(0,8192,0x04);
        if(address==0)throw new InvalidOperationException("signed UI fixture allocation");
        session.WriteBytes(address,Enumerable.Repeat((byte)255,4100).ToArray());
        SettingsStore settings=new(Path.Combine(directory,"signed-ui-"+Guid.NewGuid().ToString("N")+".json"));
        settings.Replace(new AppSettings{FoundResultsRefreshIntervalMs=40});
        MemorySearchWorkspaceViewModel workspace=new(session,_=>{},settings);var model=workspace.ActiveTab;
        MemorySearchView view=new(){DataContext=model};Window host=new(){Content=view,Width=1060,Height=900,ShowActivated=false,ShowInTaskbar=false,Title="CE signed display verification"};
        try
        {
            SettingsWindow cancelled=new(settings,"常规");var choice=(CheckBox)cancelled.FindName("ShowValuesAsSignedCheck");
            Check(!choice.IsChecked.GetValueOrDefault() && !settings.Current.ShowValuesAsSigned,"global signed option is present in general settings and defaults off");
            choice.IsChecked=true;cancelled.Close();
            Check(!settings.Current.ShowValuesAsSigned,"cancelling signed settings leaves the current default unchanged");
            model.StartAddress=address.ToString("X");model.EndAddress=(address+4100).ToString("X");model.SearchValue="-1";
            await model.FirstScanCommand.ExecuteAsync(null);host.Show();var first=model.Results[0];
            await Until(()=>first.LiveValue=="4294967295" && first.LiveComparisonValue=="4294967295","default found-list shows unsigned current and historical Dword values despite a negative scan literal");
            Check(first.DisplayValue=="-1" && model.SearchValue=="-1" && model.ResultCount==1025,"display signedness does not change scan predicates or captured API values");
            model.SelectedResult=first;model.AddSelectedToAddressListCommand.Execute(null);
            await Until(()=>model.SavedAddresses.OfType<SavedAddressRow>().Any(),"scanned result is added to the address list");
            var inherited=model.SavedAddresses.OfType<SavedAddressRow>().Single();
            Check(inherited.Entry.SignedOverride is null && inherited.Value=="4294967295","result transfer creates an inherited record rather than deriving signedness from the scan kind");
            await model.AddManualAddressAsync(new(){Description="explicit unsigned",AddressExpression=address.ToString("X"),VariableType="4 Bytes",IsSigned=false});
            await model.AddManualAddressAsync(new(){Description="explicit signed",AddressExpression=address.ToString("X"),VariableType="4 Bytes",IsSigned=true});
            async Task SaveSigned(bool enabled)
            {
                SettingsWindow dialog=new(settings,"常规");((CheckBox)dialog.FindName("ShowValuesAsSignedCheck")).IsChecked=enabled;
                Check(dialog.TrySave(),"save signed preference using the actual settings control");dialog.Close();await Dispatcher.Yield(DispatcherPriority.Background);
            }
            await SaveSigned(true);await Until(()=>inherited.Value=="-1","existing address record follows new global signed display without recreating its definition");
            Check(model.SavedAddresses.OfType<SavedAddressRow>().Single(row=>row.Description=="explicit unsigned").Value=="4294967295" &&
                model.SavedAddresses.OfType<SavedAddressRow>().Single(row=>row.Description=="explicit signed").Value=="-1","explicit record overrides ignore global changes in both directions");
            await Task.Delay(150);
            Check(first.LiveValue=="4294967295" && first.LiveComparisonValue=="4294967295","already initialized found-list retains its captured unsigned flag after settings change");
            var grid=(DataGrid)view.FindName("ResultsGrid");await model.ShowScanPageAsync(1000);grid.ScrollIntoView(model.Results[0]);grid.UpdateLayout();
            await Until(()=>model.Results[0].LiveValue=="4294967295","paging does not reinitialize found-list signed mode");
            model.SelectedScanType=model.ScanTypes.Single(type=>type.Value==MemoryScanType.UnchangedValue);await model.NextScanCommand.ExecuteAsync(null);
            grid.ScrollIntoView(model.Results[0]);grid.UpdateLayout();
            await Until(()=>model.Results[0].LiveValue=="-1" && model.Results[0].LiveComparisonValue=="-1","successful rescan initializes found-list with the latest global signed flag");
            await model.RefreshResultDisplayChoicesAsync();model.SelectResultDisplayType(model.ResultDisplayTypeChoices.Single(item=>item.Kind==MemoryValueKind.UInt32));
            await Until(()=>model.Results[0].LiveValue=="4294967295" && model.Results[0].LiveComparisonValue=="-1","CE Dword display override keeps current unsigned and comparison signed");
            model.SetResultDisplayRadix(true);
            await Until(()=>model.Results[0].LiveValue=="FFFFFFFF" && model.Results[0].LiveComparisonValue=="FFFFFFFF","hexadecimal result display bypasses signed decimal interpretation");
            model.SetResultDisplayRadix(false);
            await Until(()=>model.Results[0].LiveValue=="-1","default restores the captured signed found-list mode");
            render(view,Path.Combine(directory,"signed-results.png"),(int)Math.Ceiling(view.ActualWidth),(int)Math.Ceiling(view.ActualHeight));
            model.UndoScanCommand.Execute(null);grid.ScrollIntoView(model.Results[0]);grid.UpdateLayout();
            await Until(()=>model.Results[0].LiveValue=="-1","CE undo reopens the previous result files while preserving current found-list signed mode");

            var draft=model.CreateManualAddressDraft();draft.AddressExpression=address.ToString("X");
            ManualAddressDialog manual=new(draft,(entry,token)=>model.PreviewAddressAsync(entry,token:token));
            Check(((CheckBox)manual.FindName("SignedBox")).IsChecked==true,"new manual-address draft shows the inherited global sign");
            await manual.RefreshPreviewAsync();Check(((TextBlock)manual.FindName("ValuePreview")).Text.Contains("-1"),"manual preview uses the same effective inherited sign as the table");
            Check(manual.TryApply() && manual.Result.SignedOverride is null,"saving an untouched manual signed control keeps ShowAsSigned absent");manual.Close();
            ManualAddressDialog edited=new(inherited.Entry,(entry,token)=>model.PreviewAddressAsync(entry,token:token),editing:true);
            var signedCheck=(CheckBox)edited.FindName("SignedBox");signedCheck.IsChecked=false;
            Check(edited.TryApply() && edited.Result.SignedOverride==false,"explicit manual edit persists ShowAsSigned zero");edited.Close();
            ManualAddressDialog returned=new(inherited.Entry,(entry,token)=>model.PreviewAddressAsync(entry,token:token),editing:true);
            var returnCheck=(CheckBox)returned.FindName("SignedBox");returnCheck.IsChecked=false;returnCheck.IsChecked=true;
            Check(returned.TryApply() && returned.Result.SignedOverride==true,"explicit signed toggle back to inherited value still creates a deliberate override");returned.Close();
            AddressRecordEditor advanced=new(inherited.Entry);Check(advanced.TryApply() && advanced.Result.SignedOverride is null,"advanced editor preserves inherited sign when no signed edit occurs");advanced.Close();
            string exported=await model.ExportTableXmlAsync();
            var doc=CheatTableDocument.Parse(exported);
            Check(doc.Entries[0].SignedOverride is null && doc.Entries[1].SignedOverride==false && doc.Entries[2].SignedOverride==true,
                "UI table export preserves absent, explicit false and explicit true signed metadata");
            workspace.NewTabCommand.Execute(null);var other=workspace.ActiveTab;
            await other.AddManualAddressAsync(new(){AddressExpression=address.ToString("X"),VariableType="4 Bytes"});
            Check(other.SavedAddresses.OfType<SavedAddressRow>().Single().Value=="-1","new search tables initialize their sign default from current global settings");
            await SaveSigned(false);
            await Until(()=>inherited.Value=="4294967295" && other.SavedAddresses.OfType<SavedAddressRow>().Single().Value=="4294967295","global sign change updates inherited address records across search pages");
            model.ResetScanCommand.Execute(null);model.EndAddress=(address+4).ToString("X");model.SelectedScanType=model.ScanTypes.Single(type=>type.Value==MemoryScanType.ExactValue);
            await model.FirstScanCommand.ExecuteAsync(null);grid.ScrollIntoView(model.Results[0]);grid.UpdateLayout();
            await Until(()=>model.Results[0].LiveValue=="4294967295","new search captures the latest unsigned preference");
            var closed=await model.CloneTableDocumentAsync();Check(closed.Entries[0].SignedOverride is null,"document clone does not serialize a runtime inherited sign");
            await SaveSigned(true);model.ResetScanCommand.Execute(null);model.IsHexValue=true;model.SearchValue="FFFFFFFF";
            await model.FirstScanCommand.ExecuteAsync(null);grid.ScrollIntoView(model.Results[0]);grid.UpdateLayout();
            await Until(()=>model.Results[0].LiveValue=="FFFFFFFF","hex scan default keeps bits despite signed display preference");
            model.SetResultDisplayRadix(true);
            await Until(()=>model.Results[0].LiveValue=="4294967295" && model.Results[0].LiveComparisonValue=="-1","decimal radix override follows CE unsigned current and signed historical branches");
            SettingsWindow shown=new(settings,"常规");((ScrollViewer)shown.FindName("GeneralPage")).ScrollToBottom();
            render((FrameworkElement)shown.Content,Path.Combine(directory,"signed-settings.png"),980,640);shown.Close();
            Console.WriteLine("PASS WPF CE global signed settings, captured found-list mode, inherited records, editors, export and multi-page synchronization");
        }
        finally{host.Close();view.DataContext=null;await workspace.CloseAddressTablesAsync();session.Target.FreeMemory(address);}
    }
    private static async Task Until(Func<bool> predicate,string description)
    {var watch=Stopwatch.StartNew();while(!predicate()){if(watch.Elapsed>TimeSpan.FromSeconds(5))throw new TimeoutException("FAIL "+description);await Task.Delay(10);}Check(true,description);}
    private static void Check(bool condition,string description)
    {if(!condition)throw new InvalidOperationException("FAIL "+description);Console.WriteLine("PASS "+description);}
}
