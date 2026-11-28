using System.IO;
using System.Windows;
using System.Windows.Controls;
using DogeDebugger.Core.Search;
using DogeDebugger.Core.Settings;
using DogeDebugger.Debugger.Session;
using DogeDebugger.UI.ViewModels.Panels;
using DogeDebugger.UI.Views.Panels;

internal static class NumericScanUiVerification
{
    internal static async Task RunAsync(DebuggerSession session, ulong buffer, string directory, Action<FrameworkElement, string, int, int> render)
    {
        SettingsStore settings = new(Path.Combine(directory, "numeric-scan-settings.json"));
        MemorySearchViewModel model = new(session, _ => { }, settings);
        MemorySearchView view = new() { DataContext = model };
        try
        {
            model.SelectedValueType = model.ValueTypes.Single(item => item.Value == MemoryValueKind.Double);
            model.IsFastScanEnabled = true; model.FastScanAlignmentValue = 8;
            model.StartAddress = buffer.ToString("X"); model.EndAddress = (buffer + 32).ToString("X");
            model.SearchValue = "2";
            session.WriteBytes(buffer, new[] { 1.5, 2.0, 2.5, 3.0 }.SelectMany(BitConverter.GetBytes).ToArray());
            Check(model.AvailableScanTypes.All(type => type.Value is not (MemoryScanType.ChangedValue or MemoryScanType.IncreasedValue)), "first-scan UI hides conditions requiring previous values");
            await model.FirstScanCommand.ExecuteAsync(null);
            Console.WriteLine($"INFO numeric UI first-scan address={buffer:X} count={model.Results.Count} mode={model.FloatScanMode} type={model.SelectedValueType.Value} comparison={model.SelectedScanType.Value} searched={model.HasSearched} scanning={model.IsScanning} status={model.StatusText}");
            Check(model.Results.Count == 3 && model.FloatScanMode == MemoryFloatScanMode.Rounded && !model.IsValueTypeEditable,
                "CE rounded mode is the UI default and initial results lock the value interpretation");
            model.UndoScanCommand.Execute(null);
            Check(!model.HasSearched && model.IsValueTypeEditable && model.Results.Count == 0, "undoing the first scan restores the pre-scan interpretation state");
            await model.FirstScanCommand.ExecuteAsync(null);
            ((ComboBox)view.FindName("FloatScanModeCombo")).SelectedValue = MemoryFloatScanMode.Truncated;
            await model.NextScanCommand.ExecuteAsync(null);
            Check(model.Results.Count == 2 && model.Results.Any(item => item.Address == buffer + 16), "changing the float mode changes actual rescan results");
            model.UndoScanCommand.Execute(null);
            Check(model.Results.Count == 3, "scan undo restores previous exact bytes and result set");
            model.ResetScanCommand.Execute(null);
            model.SelectedScanType = model.ScanTypes.Single(item => item.Value == MemoryScanType.UnknownInitialValue);
            session.WriteBytes(buffer, Enumerable.Repeat(100d, 4).SelectMany(BitConverter.GetBytes).ToArray());
            await model.FirstScanCommand.ExecuteAsync(null);
            model.SelectedScanType = model.ScanTypes.Single(item => item.Value == MemoryScanType.IncreasedValueBy);
            model.ScanPercentage = true; model.SearchValue = "10"; model.SearchValueSecondary = "20";
            Check(model.CanUsePercentage && model.IsSecondValueEnabled, "percentage rescan exposes both input bounds");
            session.WriteBytes(buffer, new[] { 110d, 115d, 120d, 125d }.SelectMany(BitConverter.GetBytes).ToArray());
            await model.NextScanCommand.ExecuteAsync(null);
            Check(model.Results.Count == 1 && model.Results[0].Address == buffer + 8, "WPF percentage range reaches the numeric scan engine");
            render(view, Path.Combine(directory, "floating-scan.png"), 1060, 760);
            model.ResetScanCommand.Execute(null);
            Check(model.IsValueTypeEditable && !model.ScanPercentage, "new scan clears history-only percent state and unlocks type selection");
            model.SelectedValueType = model.ValueTypes.Single(item => item.Value == MemoryValueKind.Utf8String);
            Check(!model.IsFloatScanModeVisible && model.AvailableScanTypes.Count == 1, "string input hides float-only controls and unsupported first comparisons");
            model.SelectedValueType = model.ValueTypes.Single(item => item.Value == MemoryValueKind.Double);
            model.SelectedScanType = model.ScanTypes.Single(item => item.Value == MemoryScanType.ExactValue);
            model.SearchValue = "98765";
            Task staleScan = model.FirstScanCommand.ExecuteAsync(null);
            model.ResetScanCommand.Execute(null);
            await staleScan;
            Check(!model.HasSearched && model.Results.Count == 0 && model.StatusText == "就绪", "reset during a scan invalidates its late result and status update");
            model.StartAddress = "10"; model.EndAddress = "F";
            await model.FirstScanCommand.ExecuteAsync(null);
            Check(!model.HasSearched && model.StatusText == "结束地址不能小于起始地址。", "pure-digit scan addresses are hexadecimal like addresses containing A-F");
            model.StartAddress = "#16"; model.EndAddress = "$F";
            await model.FirstScanCommand.ExecuteAsync(null);
            Check(!model.HasSearched && model.StatusText == "结束地址不能小于起始地址。", "scan address input supports explicit decimal and dollar-hex prefixes");
            Console.WriteLine("PASS WPF floating modes, scan-state choices, percentage bounds, real rescan and undo");
        }
        finally { await model.DisposeAddressTableAsync(); view.DataContext = null; }
    }
    private static void Check(bool condition, string description)
    { if (!condition) throw new InvalidOperationException("FAIL " + description); Console.WriteLine("PASS " + description); }
}
