using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using DogeDebugger.Core.Search;
using DogeDebugger.Core.Settings;
using DogeDebugger.Debugger.Session;
using DogeDebugger.UI.ViewModels.Panels;
using DogeDebugger.UI.Views.Panels;

internal static class AllTypesScanUiVerification
{
    internal static async Task RunAsync(DebuggerSession session, string directory, Action<FrameworkElement, string, int, int> render)
    {
        ulong address = session.Target.AllocateMemory(0, 4096, 0x04);
        if (address == 0 || !session.WriteBytes(address, new byte[4096])) throw new InvalidOperationException("Cannot allocate AllTypes UI fixture.");
        var settings = new SettingsStore(Path.Combine(directory, "all-types-settings.json"));
        settings.Replace(new());
        MemorySearchViewModel model = new(session, _ => { }, settings);
        MemorySearchView view = new() { DataContext = model };
        try
        {
            model.SelectedValueType = model.ValueTypes.Single(item => item.Value == MemoryValueKind.AllTypes);
            model.StartAddress = address.ToString("X"); model.EndAddress = (address + 128).ToString("X"); model.SearchValue = "0";
            model.FastScanParameter = "1"; model.FloatScanMode = MemoryFloatScanMode.Exact;
            render(view, Path.Combine(directory, "all-types-compact.png"), 1060, 900);
            var summary = (Border)view.FindName("AllTypesSummary");
            Check(summary.Visibility == Visibility.Visible && model.SelectedNumericTypes == (MemoryScanNumericTypes.Int32 | MemoryScanNumericTypes.Single | MemoryScanNumericTypes.Double),
                "WPF AllTypes starts with CE Dword, Single and Double defaults");
            await ScanSettingsUiVerification.ApplyTypesAsync(settings, MemoryScanNumericTypes.Int64 | MemoryScanNumericTypes.Double);
            Check(model.SelectedNumericTypes == (MemoryScanNumericTypes.Int64 | MemoryScanNumericTypes.Double) && model.AllTypesSelectionText.Contains("2/7"),
                "global type settings update the scan model and summary");
            render(view, Path.Combine(directory, "all-types-options.png"), 1060, 900);
            Check(summary.ActualWidth == 316 && ((Button)view.FindName("OpenScanSettingsButton")).IsEnabled,
                "compact AllTypes summary offers the global settings entry in the existing sidebar");
            await model.FirstScanCommand.ExecuteAsync(null);
            Check(model.ResultCount == 62 && model.Results.All(row => row.Address % 4 == 0 && row.Kind is MemoryValueKind.Int64 or MemoryValueKind.Double) &&
                !model.IsScanScopeEditable && model.Results.Any(row => row.Address % 8 == 4),
                "WPF AllTypes uses CE four-byte qword/double alignment and locks the captured type set");
            render(view, Path.Combine(directory, "all-types-results.png"), 860, 900);
            var results = (DataGrid)view.FindName("ResultsGrid");
            var typeColumn = (DataGridTextColumn)view.FindName("ResultTypeColumn");
            Check(typeColumn.Visibility == Visibility.Visible &&
                model.Results.Select(row => row.TypeText).Distinct().Order().SequenceEqual(new[] { "八字节", "双精度浮点" }.Order()) &&
                results.Columns.Sum(column => column.ActualWidth) <= results.ActualWidth,
                "AllTypes results show concrete types and all value columns within the narrow results grid");
            model.SavedScanName = "类型基线"; model.SaveScanCommand.Execute(null);
            model.SelectedScanReference = model.ScanReferences.Single(item => item.Name == "类型基线");
            await ScanSettingsUiVerification.ApplyTypesAsync(settings, MemoryScanNumericTypes.Byte); model.IsFastScanEnabled = false;
            model.SelectedScanType = model.ScanTypes.Single(item => item.Value == MemoryScanType.UnchangedValue);
            await model.NextScanCommand.ExecuteAsync(null);
            Check(model.ResultCount == 62 && model.Results.All(row => row.Kind is MemoryValueKind.Int64 or MemoryValueKind.Double),
                "AllTypes rescan and named comparison use captured scope despite later model edits");
            model.SelectedResult = model.Results.First(row => row.Kind == MemoryValueKind.Double);
            model.AddSelectedToAddressListCommand.Execute(null);
            Stopwatch waiting = Stopwatch.StartNew();
            while (!model.SavedAddresses.OfType<SavedAddressRow>().Any())
            {
                if (waiting.Elapsed > TimeSpan.FromSeconds(3)) throw new TimeoutException("AllTypes result transfer.");
                await Task.Delay(10);
            }
            Check(model.SavedAddresses.OfType<SavedAddressRow>().Single().ValueKind == MemoryValueKind.Double,
                "adding an AllTypes match preserves the match's concrete type in the address table");
            model.UndoScanCommand.Execute(null);
            Check(model.ResultCount == 62 && model.HasSearched && !model.IsScanScopeEditable, "undo keeps the materialized generation's type contract locked");
            model.ResetScanCommand.Execute(null);
            await ScanSettingsUiVerification.ApplyTypesAsync(settings, MemoryScanNumericTypes.None);
            Check(!model.IsAllTypesSelectionInvalid && model.FirstScanCommand.CanExecute(null), "CE permits saving an empty AllTypes category set");
            model.SelectedScanType = model.ScanTypes.Single(item => item.Value == MemoryScanType.ExactValue);
            await model.FirstScanCommand.ExecuteAsync(null);
            Check(model.HasSearched && model.ResultCount == 0, "empty AllTypes selection produces an empty result without choosing a fallback type");
            model.ResetScanCommand.Execute(null);
            await ScanSettingsUiVerification.ApplyTypesAsync(settings, MemoryScanNumericTypes.Double);
            Check(model.FirstScanCommand.CanExecute(null) && model.IsScanScopeEditable, "choosing a global type after reset restores its scan interpretation");
            model.SelectedScanType = model.ScanTypes.Single(item => item.Value == MemoryScanType.ExactValue);
            await model.FirstScanCommand.ExecuteAsync(null);
            Check(model.ResultCount == 121 && model.Results.All(row => row.Kind == MemoryValueKind.Double) && model.Results.Any(row => row.Address % 4 != 0),
                "disabling fast scan makes the selected double type search every byte");
            model.ResetScanCommand.Execute(null); model.IsFastScanEnabled = true; model.IsFastScanEnding = true; model.FastScanParameter = "1";
            await model.FirstScanCommand.ExecuteAsync(null);
            Check(model.HasSearched && model.ResultCount == 0 && !model.NextScanCommand.CanExecute(null),
                "an odd-address suffix has no naturally aligned doubles and produces an honest empty result");
            model.UndoScanCommand.Execute(null);
            Check(!model.HasSearched && model.IsScanScopeEditable && model.ScanReferences.Count == 1,
                "undo of an empty AllTypes first scan releases its baseline and unlocks choices");
            MemorySearchViewModel copied = new(session, _ => { }, settings);
            try
            {
                copied.CopyOptionsFrom(model);
                Check(copied.SelectedNumericTypes == MemoryScanNumericTypes.Double && copied.IsFastScanEnding && copied.FastScanParameter == "1",
                    "duplicating scan options preserves the selected numeric types and address filter");
            }
            finally { await copied.DisposeAddressTableAsync(); }
            model.SelectedNumericTypes = MemoryScanNumericTypes.All; model.IsFastScanEnding = false; model.IsFastScanAligned = true; model.FastScanParameter = "1";
            render(view, Path.Combine(directory, "all-types-options-narrow.png"), 860, 900);
            model.SelectedValueType = model.ValueTypes.Single(item => item.Value == MemoryValueKind.Int32);
            Check(summary.Visibility == Visibility.Collapsed && typeColumn.Visibility == Visibility.Collapsed, "AllTypes summary disappears for single-type scans");
            Console.WriteLine("PASS WPF AllTypes selection, natural alignment, saved comparison, transfer, undo, validation and copy");
        }
        finally { await model.DisposeAddressTableAsync(); view.DataContext = null; session.Target.FreeMemory(address); }
    }

    private static void Check(bool condition, string description)
    { if (!condition) throw new InvalidOperationException("FAIL " + description); Console.WriteLine("PASS " + description); }
}
