using System.IO;
using System.Windows;
using System.Windows.Controls;
using DogeDebugger.Core.Search;
using DogeDebugger.Core.Settings;
using DogeDebugger.Debugger.Session;
using DogeDebugger.UI.ViewModels.Panels;
using DogeDebugger.UI.Views.Panels;

internal static class FastScanUiVerification
{
    internal static async Task RunAsync(DebuggerSession session, ulong buffer, string directory, Action<FrameworkElement, string, int, int> render)
    {
        SettingsStore settings = new(Path.Combine(directory, "fast-scan-settings.json"));
        MemorySearchViewModel model = new(session, _ => { }, settings);
        MemorySearchView view = new() { DataContext = model };
        try
        {
            ulong start = (buffer + 255) & ~255UL;
            session.WriteBytes(start, Enumerable.Repeat((byte)0x5A, 512).ToArray());
            model.SelectedValueType = model.ValueTypes.Single(type => type.Value == MemoryValueKind.Byte);
            model.StartAddress = start.ToString("X"); model.EndAddress = (start + 512).ToString("X"); model.SearchValue = "90";
            render(view, Path.Combine(directory, "fast-scan-suffix.png"), 1060, 900);
            var input = (TextBox)view.FindName("FastScanAlignmentInput");
            input.Text = "10";
            Check(model.FastScanParameter == "10" && model.FastScanAlignmentValue == 16, "fast-scan text parses alignment as hexadecimal while the legacy numeric property stays numeric");
            await model.PrimaryScanCommand.ExecuteAsync(null);
            Check(model.Results.Count == 32 && model.Results.All(match => match.Address % 16 == 0) && model.PrimaryScanText == "新的搜索" && !model.IsScanScopeEditable,
                "primary scan executes hexadecimal alignment and locks its candidate scope");
            model.FastScanParameter = "3"; model.StartAddress = "invalid";
            model.SelectedScanType = model.ScanTypes.Single(type => type.Value == MemoryScanType.UnchangedValue);
            await model.NextScanCommand.ExecuteAsync(null);
            Check(model.Results.Count == 32, "rescan uses captured initial range and fast-scan parameters despite unrelated model edits");
            await model.PrimaryScanCommand.ExecuteAsync(null);
            Check(model.Results.Count == 0 && !model.HasSearched && model.IsScanScopeEditable, "new-search button resets results and unlocks scope settings");
            model.StartAddress = start.ToString("X"); model.EndAddress = (start + 512).ToString("X");
            model.IsFastScanEnding = true; input.Text = "00";
            await model.FirstScanCommand.ExecuteAsync(null);
            Check(model.Results.Count == 2 && model.Results.All(match => (match.Address & 255) == 0) && model.FastScanParameter == "00",
                "WPF last-digits mode preserves leading zeros and reaches real scanning");
            model.UndoScanCommand.Execute(null);
            Check(model.IsScanScopeEditable && model.FastScanParameter == "00", "undoing the first suffix scan keeps editable text intact");
            input.Text = "0"; await model.FirstScanCommand.ExecuteAsync(null);
            Check(model.Results.Count == 32, "one zero suffix differs from two zero suffixes in the actual UI");
            model.ResetScanCommand.Execute(null);
            input.Text = "ZZ";
            await model.FirstScanCommand.ExecuteAsync(null);
            Check(model.IsFastScanParameterInvalid && !model.HasSearched && model.StatusText.Contains("十六进制"), "invalid last digits report an inline validation error without starting a scan");
            model.IsFastScanEnabled = false;
            await model.FirstScanCommand.ExecuteAsync(null);
            Check(model.Results.Count == 512, "disabling fast scan ignores its stale invalid text and scans every address");
            model.ResetScanCommand.Execute(null); model.IsFastScanEnabled = true; input.Text = "00";
            MemorySearchViewModel copied = new(session, _ => { }, settings);
            try { copied.CopyOptionsFrom(model); Check(copied.IsFastScanEnding && copied.FastScanParameter == "00", "duplicating scan options retains the exact suffix text"); }
            finally { await copied.DisposeAddressTableAsync(); }
            render(view, Path.Combine(directory, "fast-scan-suffix.png"), 1060, 900);
            model.SelectedValueType = model.ValueTypes.Single(type => type.Value == MemoryValueKind.ByteArray);
            model.IsWritable = null; model.IsExecutable = null;
            model.IsFastScanEnabled = false; model.SearchValue = "5A 5A"; model.EndAddress = (start + 4).ToString("X");
            await model.FirstScanCommand.ExecuteAsync(null);
            model.SelectedScanType = model.ScanTypes.Single(type => type.Value == MemoryScanType.UnchangedValue); model.SearchValue = "";
            Check(model.NextScanCommand.CanExecute(null), "unchanged AOB rescan is enabled without an unused search pattern");
            await model.NextScanCommand.ExecuteAsync(null);
            Check(model.Results.Count == 3, "WPF AOB history comparison reaches the rescan path");
            Console.WriteLine("PASS WPF hexadecimal fast alignment, leading-zero suffix, captured scope, new search, validation and AOB rescan");
        }
        finally { await model.DisposeAddressTableAsync(); view.DataContext = null; }
    }
    private static void Check(bool condition, string description)
    { if (!condition) throw new InvalidOperationException("FAIL " + description); Console.WriteLine("PASS " + description); }
}
