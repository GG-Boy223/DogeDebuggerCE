using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using DogeDebugger.Core.Search;
using DogeDebugger.Core.Settings;
using DogeDebugger.Debugger.Session;
using DogeDebugger.UI.ViewModels.Panels;
using DogeDebugger.UI.Views.Panels;

internal static class AllCustomScanUiVerification
{
    internal static async Task RunAsync(DebuggerSession session, string directory, Action<FrameworkElement, string, int, int> render)
    {
        ulong address = session.Target.AllocateMemory(0, 4096, 0x04);
        if (address == 0) throw new InvalidOperationException("Cannot allocate mixed AllTypes UI fixture.");
        byte[] bytes = new byte[128]; for (int i = 0; i < bytes.Length; i += 2) bytes[i+1] = 100;
        session.WriteBytes(address, bytes);
        var settings = new SettingsStore(Path.Combine(directory, "all-custom-settings.json"));
        await ScanSettingsUiVerification.ApplyTypesAsync(settings, MemoryScanNumericTypes.Byte, true);
        MemorySearchViewModel model = new(session, _ => { }, settings);
        MemorySearchView view = new() { DataContext = model };
        try
        {
            var registered = await model.ExecuteTableScriptAsync(AllCustomScanVerification.Registration);
            Check(registered.Succeeded && model.AllCustomTypesHint.Contains("3 种"), "mixed AllTypes UI reflects numeric registrations and excludes string converters");
            model.SelectedValueType = model.ValueTypes.Single(type => type.Value == MemoryValueKind.AllTypes);
            model.StartAddress = address.ToString("X"); model.EndAddress = (address+128).ToString("X");
            model.SelectedNumericTypes = MemoryScanNumericTypes.Byte; model.FastScanParameter = "1"; model.SearchValue = "100";
            render(view, Path.Combine(directory, "all-custom-ready.png"), 1060, 900);
            var summary = (Border)view.FindName("AllTypesSummary");
            Check(model.ScanAllCustom && model.AllTypesSelectionText.Contains("2/7") && model.CanOpenScanSettings,
                "global AllTypes custom category is reflected in the scan model and summary");
            render(view, Path.Combine(directory, "all-custom-options.png"), 1060, 900);
            await model.FirstScanCommand.ExecuteAsync(null);
            Check(model.ResultCount == 192 && model.Results.Select(row => row.CustomFormat?.Type.Name ?? row.Kind.ToString()).Distinct().Count() == 3 && !model.IsScanScopeEditable,
                "mixed first scan shows three concrete types and locks the custom category");
            model.SelectedResult = model.Results.First(row => row.CustomFormat?.Type.Name == "be16");
            model.AddSelectedToAddressListCommand.Execute(null);
            var waiting = Stopwatch.StartNew();
            while (!model.SavedAddresses.OfType<SavedAddressRow>().Any())
            { if (waiting.Elapsed > TimeSpan.FromSeconds(3)) throw new TimeoutException(model.StatusText); await Task.Delay(10); }
            var transferred = model.SavedAddresses.OfType<SavedAddressRow>().Single();
            Check(transferred.Entry.IsCustom && transferred.Entry.CustomTypeName == "be16" && transferred.Value == "100",
                "mixed result transfer creates an address record using the selected converter");
            await model.WriteRecordValueAsync(transferred, "110");
            Check(session.ReadBytes(address,2).SequenceEqual(new byte[] { 0,110 }), "mixed transferred record writes through its reverse converter");
            model.ScanAllCustom = false;
            model.SelectedScanType = model.ScanTypes.Single(type => type.Value == MemoryScanType.ChangedValue);
            await model.NextScanCommand.ExecuteAsync(null);
            Check(model.ResultCount == 3 && model.Results.Count(row => row.CustomFormat is not null) == 2,
                "mixed rescan retains the captured custom set despite programmatic preference changes");
            Check(model.ScanAllCustom && model.AllTypesSelectionText.Contains("2/7"),
                "locked AllTypes controls display the captured scope instead of mutable preferences");
            model.SavedScanName = "混合类型 110"; model.SaveScanCommand.Execute(null);
            model.SelectedScanReference = model.ScanReferences.Single(item => item.IsFirst);
            session.WriteBytes(address,[0,100]);
            model.SelectedScanType = model.ScanTypes.Single(type => type.Value == MemoryScanType.UnchangedValue);
            await model.NextScanCommand.ExecuteAsync(null);
            Check(model.ResultCount == 3 && model.ScanComparisonText.Contains("首次"), "mixed WPF compare-first uses original values for each concrete type");
            model.UndoScanCommand.Execute(null);
            Check(model.Results.All(row => row.DisplayValue == "110") && !model.IsScanScopeEditable, "mixed undo restores captured type/value pairs and keeps the scan scope locked");
            model.SelectedScanReference = model.ScanReferences.First();
            await model.ExecuteTableScriptAsync("getCustomType('be16').preferedAlignment=8");
            await model.NextScanCommand.ExecuteAsync(null);
            Check(model.ResultCount == 3 && model.Results.All(row => row.DisplayValue == "110") && model.StatusText.Contains("版本"),
                "mixed type replacement reports a definition mismatch and preserves the visible prior results");
            render(view, Path.Combine(directory, "all-custom-results.png"), 1060, 900);
            render(view, Path.Combine(directory, "all-custom-results-narrow.png"), 860, 900);
            var grid = (DataGrid)view.FindName("ResultsGrid");
            Check(grid.Columns.Sum(column => column.ActualWidth) <= grid.ActualWidth && summary.ActualWidth == 316,
                "mixed type controls and result columns fit the narrow layout");
            model.ResetScanCommand.Execute(null); await ScanSettingsUiVerification.ApplyTypesAsync(settings, MemoryScanNumericTypes.None, true);
            model.SelectedScanType = model.ScanTypes.Single(type => type.Value == MemoryScanType.ExactValue); model.SearchValue = "100";
            Check(!model.IsAllTypesSelectionInvalid && model.FirstScanCommand.CanExecute(null), "custom-only category is valid after reset");
            await model.FirstScanCommand.ExecuteAsync(null);
            Check(model.ResultCount == 128 && model.Results.All(row => row.Kind == MemoryValueKind.Custom), "new mixed scan uses revised converters and the custom-only selection");
            MemorySearchViewModel copied = new(session, _ => { }, settings);
            try
            {
                copied.CopyOptionsFrom(model);
                Check(copied.ScanAllCustom && copied.SelectedNumericTypes == MemoryScanNumericTypes.None, "duplicating options retains the custom category without copying another table's VM");
            }
            finally { await copied.DisposeAddressTableAsync(); }
            Console.WriteLine("PASS WPF mixed AllTypes custom selection, baseline, transfer, undo, replacement and layout");
        }
        finally { await model.DisposeAddressTableAsync(); view.DataContext = null; session.Target.FreeMemory(address); }
    }
    private static void Check(bool condition, string description)
    { if (!condition) throw new InvalidOperationException("FAIL " + description); Console.WriteLine("PASS " + description); }
}
