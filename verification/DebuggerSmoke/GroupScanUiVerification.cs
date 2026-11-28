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

internal static class GroupScanUiVerification
{
    internal static async Task RunAsync(DebuggerSession session, string directory, Action<FrameworkElement, string, int, int> render)
    {
        ulong address = session.Target.AllocateMemory(0, 4096, 0x04);
        if (address == 0) throw new InvalidOperationException("Cannot allocate group UI fixture.");
        byte[] data = new byte[1024];
        for (int i = 0; i < 64; i++) { BitConverter.TryWriteBytes(data.AsSpan(i * 16), 100); BitConverter.TryWriteBytes(data.AsSpan(i * 16 + 4), 200); }
        session.WriteBytes(address, data);
        MemorySearchViewModel model = new(session, _ => { }, new SettingsStore(Path.Combine(directory, "group-settings.json")));
        MemorySearchView view = new() { DataContext = model };
        try
        {
            model.StartAddress = address.ToString("X"); model.EndAddress = (address + 1024).ToString("X");
            model.IsHexValue = true; model.FastScanParameter = "ZZ";
            model.SelectedValueType = model.ValueTypes.Single(type => type.Value == MemoryValueKind.Grouped);
            Check(model.IsGroupExpressionInvalid && !model.FirstScanCommand.CanExecute(null) && model.AvailableScanTypes.Count == 1 &&
                !model.CanUseHexInput && !model.ShowFastScanControls, "group UI restricts comparison choices and reports missing expression before scanning");
            GroupScanBuilder builder = new("4P:100 4:200", model.TargetPointerSize);
            try
            {
                render((FrameworkElement)builder.Content, Path.Combine(directory, "group-builder-ordered.png"), 820, 560);
                Check(builder.Rows.Count == 2 && builder.Rows[0].Picked && !builder.Rows[1].Picked && builder.TryApply(),
                    "group builder loads existing picked fields without changing their selection");
                model.SearchValue = builder.Expression;
                builder.Rows[1].IsRange = true; builder.Rows[1].SecondValue = "220";
                Check(builder.TryApply() && builder.Expression.Contains("4R:200-220"), "builder numeric range controls generate a valid CE modifier");
                builder.Rows[1].IsRange = false;
                ((CheckBox)builder.FindName("UnorderedBox")).IsChecked = true;
                ((TextBox)builder.FindName("BlockSizeBox")).Text = "12";
                builder.Rows[0].Value = "200"; builder.Rows[1].Value = "100";
                Check(builder.TryApply() && builder.Expression.Contains("OOO:U"), "loaded ordered builder can switch to explicit unordered mode");
                ((CheckBox)builder.FindName("TypeAlignedBox")).IsChecked = true;
                Check(builder.TryApply() && builder.Expression.Contains("OOO:A"), "builder toggles unordered type alignment through its actual checkbox");
                await Task.Delay(450);
                render((FrameworkElement)builder.Content, Path.Combine(directory, "group-builder-unordered.png"), 820, 560);
                builder.Rows[0].Picked = false;
                Check(!builder.TryApply(), "builder refuses an ambiguous empty picked set instead of implicitly picking all");
                builder.Rows[0].Picked = true;
                builder.Rows[0].Value = "*";
                Check(!builder.TryApply() && ((TextBlock)builder.FindName("ErrorText")).Text.Contains("通配"), "unordered wildcard errors appear directly inside the generator");
                builder.Rows[0].Value = "200";
            }
            finally { builder.Close(); }
            render(view, Path.Combine(directory, "group-scan-ready.png"), 1060, 900);
            var input = (TextBox)view.FindName("SearchValueInput"); input.Text = "BA:4 4P:100 4:200";
            Check(model.SearchValue == input.Text && !model.IsGroupExpressionInvalid && model.GroupExpressionSummary.Contains("添加 1 项"),
                "group expression text updates validation and picked-field summary through WPF binding");
            await model.FirstScanCommand.ExecuteAsync(null);
            Check(model.ResultCount == 64 && model.HasDiskScan && model.Results.All(row => row.Group!.Offsets.SequenceEqual(new[] { 0, 4 })) &&
                !model.ShowSavedScanControls && !model.SaveScanCommand.CanExecute(null),
                "group UI scans all results despite stale hexadecimal/fast-scan controls and hides inapplicable value baselines");
            input.Text = "BA:4 BS:12 OOO:A 4P:200 4:100";
            await model.NextScanCommand.ExecuteAsync(null);
            Check(model.ResultCount == 64 && model.Results[0].Group!.Offsets.SequenceEqual(new[] { 4, 0 }),
                "WPF group rescan accepts a changed expression and recomputes element positions");
            input.Text = "4P:999";
            Check(model.IsGroupDraftChanged && model.GroupResultExpression.Contains("OOO:A"), "group UI distinguishes edited input from the expression that produced current results");
            model.SelectedResult = model.Results[0]; model.AddSelectedToAddressListCommand.Execute(null);
            Stopwatch wait = Stopwatch.StartNew();
            while (!model.SavedAddresses.OfType<SavedAddressRow>().Any())
            {
                if (wait.Elapsed > TimeSpan.FromSeconds(3)) throw new TimeoutException("Grouped address-table transfer: " + model.StatusText);
                await Task.Delay(10);
            }
            var row = model.SavedAddresses.OfType<SavedAddressRow>().Single();
            Check(row.Address == address + 4 && row.Entry.VariableType == "4 Bytes" && !row.Entry.IsSigned && row.Value == "200",
                "group transfer uses the captured picked field and actual offset after the input expression changes");
            render(view, Path.Combine(directory, "group-scan-results.png"), 1060, 900);
            model.UndoScanCommand.Execute(null);
            Check(model.ResultCount == 64 && model.Results[0].Group!.Offsets.SequenceEqual(new[] { 0, 4 }), "undo restores the earlier group expression metadata and result offsets");
            input.Text = "4:* OOO:A";
            Check(model.IsGroupExpressionInvalid && !model.NextScanCommand.CanExecute(null), "invalid group edits cannot start a rescan or discard current results");
            model.ResetScanCommand.Execute(null); input.Text = "4:999";
            await model.FirstScanCommand.ExecuteAsync(null);
            Check(model.HasSearched && model.ResultCount == 0 && model.PrimaryScanText == "新的搜索", "empty group scan retains a valid new-search workflow");
            model.UndoScanCommand.Execute(null);
            Check(!model.HasSearched && model.FirstScanCommand.CanExecute(null), "undo of the first group generation returns to editable scan state");
            Console.WriteLine("PASS WPF group expression builder, validation, scan/refine, captured transfer, undo and empty results");
        }
        finally { await model.DisposeAddressTableAsync(); view.DataContext = null; session.Target.FreeMemory(address); }
    }
    private static void Check(bool condition, string description)
    { if (!condition) throw new InvalidOperationException("FAIL " + description); Console.WriteLine("PASS " + description); }
}
