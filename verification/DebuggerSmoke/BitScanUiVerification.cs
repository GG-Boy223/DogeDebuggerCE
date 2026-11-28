using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using DogeDebugger.Core.Search;
using DogeDebugger.Core.Settings;
using DogeDebugger.Debugger.Session;
using DogeDebugger.UI.ViewModels.Panels;
using DogeDebugger.UI.Views.Dialogs;
using DogeDebugger.UI.Views.Panels;

internal static class BitScanUiVerification
{
    internal static async Task RunAsync(DebuggerSession session, string directory, Action<FrameworkElement, string, int, int> render)
    {
        ulong address = session.Target.AllocateMemory(0, 4096, 0x04);
        if (address == 0) throw new InvalidOperationException("Cannot allocate binary UI fixture.");
        session.WriteBytes(address, new byte[4096]);
        SettingsStore settings = new(Path.Combine(directory, "bit-scan-settings.json"));
        MemorySearchViewModel model = new(session, _ => { }, settings);
        MemorySearchView view = new() { DataContext = model };
        try
        {
            model.StartAddress = address.ToString("X"); model.EndAddress = (address + 512).ToString("X");
            model.IsHexValue = true;
            model.SelectedValueType = model.ValueTypes.Single(type => type.Value == MemoryValueKind.Binary);
            Check(model.BinaryStringAsDecimal && model.FastScanParameter == "1" && !model.CanUseHexInput && model.AvailableScanTypes.Count == 1 &&
                model.IsBitPatternInvalid && !model.FirstScanCommand.CanExecute(null), "binary UI defaults to decimal input and bytewise candidate scanning with exact-only choices");
            render(view, Path.Combine(directory, "bit-scan-empty.png"), 1060, 900);
            var input = (TextBox)view.FindName("SearchValueInput"); var decimalBox = (CheckBox)view.FindName("BinaryDecimalCheck");
            input.Text = "27"; decimalBox.IsChecked = false;
            Check(model.SearchValue == "11011" && model.BitPatternSummary.StartsWith("5 位"), "binary notation switch converts decimal text to a value-preserving bit string");
            decimalBox.IsChecked = true;
            Check(model.SearchValue == "27", "decimal notation switch converts an exact bit string back without signed overflow");
            decimalBox.IsChecked = false; input.Text = "10??01"; decimalBox.IsChecked = true;
            Check(model.SearchValue == "10??01" && model.IsBitPatternInvalid && model.StatusText.Contains("没有唯一"),
                "wildcard notation switch preserves the source and reports that no unique decimal value exists");
            decimalBox.IsChecked = false; input.Text = "0";
            await model.FirstScanCommand.ExecuteAsync(null);
            Check(model.ResultCount == 4096 && model.Results.Count == 1000 && model.Results[0].DisplayAddress.EndsWith("^0") &&
                model.Results[7].DisplayAddress.EndsWith("^7") && !model.ShowSavedScanControls && model.BitResultSummary.Contains("1 位"),
                "WPF binary scan retains all bit positions and shows address caret suffixes without irrelevant historical-reference controls");
            model.ScanResultPosition = "4096"; await model.GoToScanResultCommand.ExecuteAsync(null);
            Check(model.Results.Count == 1 && model.Results[0].Address == address + 511 && model.Results[0].BitStart == 7,
                "binary result navigation reaches the last bit rather than treating result numbers as byte offsets");
            session.WriteBytes(address + 511, [0x80]); input.Text = "1";
            await model.NextScanCommand.ExecuteAsync(null);
            Check(model.ResultCount == 1 && model.Results[0].BitStart == 7 && model.Results[0].PreviousValueText == "0", "binary UI rescan filters the complete off-page bit candidate set");
            session.WriteBytes(address + 511, [0x81]); await model.NextScanCommand.ExecuteAsync(null);
            Check(model.ResultCount == 1 && model.Results[0].BitStart == 7, "WPF rescan cannot add a new matching bit in the same byte");
            model.UndoScanCommand.Execute(null);
            Check(model.ResultCount == 1 && model.Results[0].PreviousValueText == "0", "binary undo restores the previous bit snapshot and value history");
            model.ResetScanCommand.Execute(null);
            model.EndAddress = (address + 2).ToString("X"); session.WriteBytes(address, [0xB0, 0x01]); input.Text = "0011011";
            await model.FirstScanCommand.ExecuteAsync(null);
            Check(model.ResultCount == 1 && model.Results[0].DisplayValue == "0011011" && model.Results[0].BitStart == 4,
                "binary found-list values preserve leading zero width and cross-byte start position");
            decimalBox.IsChecked = true;
            Check(model.SearchValue == "27" && model.Results[0].DisplayValue == "0011011" && model.BitResultSummary.Contains("7 位"),
                "changing input notation leaves the captured result format intact until rescan");
            model.AddSelectedToAddressListCommand.Execute(null);
            await Until(() => model.SavedAddresses.OfType<SavedAddressRow>().Count() == 1, "binary result transfer");
            var row = model.SavedAddresses.OfType<SavedAddressRow>().Single();
            Check(row.Entry.VariableType == "Binary" && row.Entry.BitStart == 4 && row.Entry.BitLength == 7 && row.Entry.ShowAsBinary &&
                row.Value == "11011" && row.AddressText.EndsWith("^4"), "bit transfer retains captured format while address-table display keeps CE unpadded binary semantics");
            model.AddSelectedToAddressListCommand.Execute(null);
            Check(model.StatusText.Contains("已存在") && model.SavedAddresses.Count == 1, "adding the same address/start/length bitfield is deduplicated");
            await model.WriteRecordValueAsync(row, "0000101");
            Check(session.ReadBytes(address, 2).SequenceEqual(new byte[] { 0x50, 0 }), "editing a scanned binary table record writes the selected bits");
            var restored = CheatTableDocument.Parse(await model.ExportTableXmlAsync()).Entries.Single();
            Check(restored.BitStart == 4 && restored.BitLength == 7 && restored.ShowAsBinary, "WPF table export preserves the binary record definition");
            ManualAddressDialog editor = new(row.Entry, (draft, token) => model.PreviewAddressAsync(draft, null, token), editing: true, pointerSize: model.TargetPointerSize);
            try
            {
                Check((int)((ComboBox)editor.FindName("BitStartBox")).SelectedItem == 4 && ((TextBox)editor.FindName("BitLengthBox")).Text == "7" &&
                    editor.TryApply() && editor.Result.BitLength == 7, "ordinary address editor opens the transferred cross-byte bitfield without reinterpretation");
                render((FrameworkElement)editor.Content, Path.Combine(directory, "bit-record-editor.png"), 540, 400);
            }
            finally { editor.Close(); }
            render(view, Path.Combine(directory, "bit-scan-cross-byte.png"), 1060, 900);
            model.ResetScanCommand.Execute(null); decimalBox.IsChecked = false; input.Text = "?";
            await model.FirstScanCommand.ExecuteAsync(null);
            model.SelectedResult = model.Results.First(match => match.BitStart == 0 && match.Address == address); model.AddSelectedToAddressListCommand.Execute(null);
            await Until(() => model.SavedAddresses.Count == 2, "first neighboring bit transfer");
            model.SelectedResult = model.Results.First(match => match.BitStart == 1 && match.Address == address); model.AddSelectedToAddressListCommand.Execute(null);
            await Until(() => model.SavedAddresses.Count == 3, "second neighboring bit transfer");
            Check(model.SavedAddresses.OfType<SavedAddressRow>().Count(item => item.Address == address) == 3,
                "same byte supports separate bit starts and widths in the address list");
            model.ResetScanCommand.Execute(null); input.Text = "10??01";
            MemorySearchViewModel copy = new(session, _ => { }, settings);
            try { copy.CopyOptionsFrom(model); Check(!copy.BinaryStringAsDecimal && copy.SearchValue == "10??01" && !copy.IsBitPatternInvalid, "duplicating a bit scan preserves wildcard input without mode-conversion side effects"); }
            finally { await copy.DisposeAddressTableAsync(); }
            input.Text = "102";
            Check(model.IsBitPatternInvalid && !model.FirstScanCommand.CanExecute(null), "invalid bit text disables scanning and remains editable");
            input.Text = "1111111111111111"; await model.FirstScanCommand.ExecuteAsync(null);
            Check(model.HasSearched && model.ResultCount == 0, "empty binary result retains a valid new-search state");
            model.UndoScanCommand.Execute(null);
            Check(!model.HasSearched && model.IsScanScopeEditable, "undoing first binary scan releases storage and unlocks scope");
            input.Text = "?"; await model.FirstScanCommand.ExecuteAsync(null);
            render(view, Path.Combine(directory, "bit-scan-results.png"), 860, 900);
            Console.WriteLine("PASS WPF binary input, conversion, full-result paging, rescan, transfer, edit, deduplication and undo");
        }
        finally { await model.DisposeAddressTableAsync(); view.DataContext = null; session.Target.FreeMemory(address); }
    }
    private static async Task Until(Func<bool> condition, string operation)
    {
        Stopwatch watch = Stopwatch.StartNew();
        while (!condition()) { if (watch.Elapsed > TimeSpan.FromSeconds(3)) throw new TimeoutException(operation); await Task.Delay(10); }
    }
    private static void Check(bool condition, string description)
    { if (!condition) throw new InvalidOperationException("FAIL " + description); Console.WriteLine("PASS " + description); }
}
