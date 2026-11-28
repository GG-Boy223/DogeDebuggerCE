using System.IO;
using System.Windows;
using System.Windows.Controls;
using DogeDebugger.Core.Search;
using DogeDebugger.Core.Settings;
using DogeDebugger.Debugger.Session;
using DogeDebugger.UI.ViewModels.Panels;
using DogeDebugger.UI.Views.Panels;

internal static class SavedScanUiVerification
{
    internal static async Task RunAsync(DebuggerSession session, string directory, Action<FrameworkElement, string, int, int> render)
    {
        const int count = 8193;
        ulong address = session.Target.AllocateMemory(0, count * 4, 0x04);
        byte[] payload = new byte[count * 4];
        for (int i = 0; i < count; i++) BitConverter.TryWriteBytes(payload.AsSpan(i * 4), 10);
        session.WriteBytes(address, payload);
        MemorySearchViewModel model = new(session, _ => { }, new SettingsStore(Path.Combine(directory, "saved-scan-settings.json")));
        MemorySearchView view = new() { DataContext = model };
        try
        {
            model.StartAddress = address.ToString("X"); model.EndAddress = (address + count * 4).ToString("X");
            model.SelectedScanType = model.ScanTypes.Single(item => item.Value == MemoryScanType.UnknownInitialValue);
            await model.FirstScanCommand.ExecuteAsync(null);
            Check(model.ResultCount == count && model.ScanReferences.Count == 2 && model.SelectedScanReference!.Name is null,
                "WPF first scan automatically retains a first baseline and defaults to comparing the previous scan");
            model.SavedScanName = "完整基线"; model.SaveScanCommand.Execute(null);
            Check(model.ScanReferences.Count == 3 && model.SelectedScanReference is { Name: null },
                "saving a named scan preserves all candidates without silently changing comparison selection");
            ulong restored = address + 2000 * 4, increased = address + (count - 1) * 4;
            session.WriteBytes(restored, BitConverter.GetBytes(20)); session.WriteBytes(increased, BitConverter.GetBytes(20));
            model.SelectedScanType = model.ScanTypes.Single(item => item.Value == MemoryScanType.ChangedValue);
            await model.NextScanCommand.ExecuteAsync(null);
            Check(model.ResultCount == 2, "WPF narrows the full candidate set before named comparison");
            model.SavedScanName = "变化到 20"; model.SaveScanCommand.Execute(null);
            session.WriteBytes(restored, BitConverter.GetBytes(10)); session.WriteBytes(increased, BitConverter.GetBytes(30));
            var selector = (ComboBox)view.FindName("ScanReferenceCombo");
            selector.SelectedItem = model.ScanReferences.Single(item => item.IsFirst);
            Check(model.SelectedScanReference!.IsFirst, "actual WPF baseline selector updates the scan model");
            model.SelectedScanType = model.ScanTypes.Single(item => item.Value == MemoryScanType.UnchangedValue);
            await model.NextScanCommand.ExecuteAsync(null);
            Check(model.ResultCount == 1 && model.Results[0].Address == restored && model.Results[0].PreviousValueText == "10" &&
                model.ScanComparisonText.Contains("首次"), "WPF compare-first returns a restored value outside the initial visible page");
            model.UndoScanCommand.Execute(null);
            Check(model.ResultCount == 2 && model.ScanReferences.Count == 4 && model.ScanComparisonText.Contains("上次"),
                "scan undo restores the prior page and comparison caption while retaining first and named snapshots");
            selector.SelectedItem = model.ScanReferences.Single(item => item.Name == "变化到 20");
            model.SelectedScanType = model.ScanTypes.Single(item => item.Value == MemoryScanType.IncreasedValueBy); model.SearchValue = "10";
            await model.NextScanCommand.ExecuteAsync(null);
            Check(model.ResultCount == 1 && model.Results[0].Address == increased && model.Results[0].PreviousValueText == "20",
                "WPF increased-by uses the selected saved baseline");
            model.SavedScanName = "窄基线"; model.SaveScanCommand.Execute(null);
            model.SavedScanName = "命名基线 / 阶段 20"; model.RenameSavedScanCommand.Execute(null);
            Check(model.SelectedScanReference!.Name == "命名基线 / 阶段 20" && model.ScanReferences.All(item => item.Name != "变化到 20"),
                "WPF rename preserves the selected historical generation");
            model.SavedScanName = "First"; model.RenameSavedScanCommand.Execute(null);
            Check(model.StatusText.Contains("保留") && model.SelectedScanReference.Name == "命名基线 / 阶段 20",
                "WPF reserved-name error preserves the existing named reference");
            model.SavedScanName = "命名基线 / 阶段 20";
            var expander = (Expander)view.FindName("SavedScanExpander");
            expander.IsExpanded = true;
            view.Measure(new Size(1120, 900)); view.Arrange(new Rect(0, 0, 1120, 900)); view.UpdateLayout();
            // WPF UI animates content translation for 333 ms. Inspect the
            // settled state, not an intermediate frame clipped by the template.
            await Task.Delay(450);
            render(view, Path.Combine(directory, "saved-scan-reference.png"), 1120, 900);
            Check(selector.ActualWidth > 200 && ReferenceEquals(selector.SelectedItem, model.SelectedScanReference),
                "saved reference controls fit the scan sidebar and retain visible selection");
            var content = (Border)expander.Template.FindName("ContentPresenterBorder", expander);
            Check(Math.Abs(content.RenderTransform.Value.OffsetY) < 0.5 && content.ActualHeight > 100,
                "expanded baseline instructions and actions are fully visible after the control animation");
            expander.IsExpanded = false; await Task.Delay(300);
            render(view, Path.Combine(directory, "saved-scan-reference-compact.png"), 1120, 900);
            model.UndoScanCommand.Execute(null);
            selector.SelectedItem = model.ScanReferences.Single(item => item.Name == "窄基线");
            model.SelectedScanType = model.ScanTypes.Single(item => item.Value == MemoryScanType.UnchangedValue);
            await model.NextScanCommand.ExecuteAsync(null);
            Check(model.ResultCount == 2 && model.Results.All(row => row.DisplayValue == "20") && model.StatusText.Contains("不包含地址"),
                "missing saved candidates leave the UI result generation intact and display a precise error");
            model.DeleteSavedScanCommand.Execute(null);
            Check(model.SelectedScanReference!.Name is null && !model.DeleteSavedScanCommand.CanExecute(null),
                "deleting the selected bookmark returns future comparisons to the previous scan");
            int names = model.ScanReferences.Count;
            model.SavedScanName = "完整基线"; model.SaveScanCommand.Execute(null);
            Check(model.ScanReferences.Count == names && model.StatusText.Contains("已存在"), "duplicate baseline save cannot replace existing values");
            selector.SelectedItem = model.ScanReferences.Single(item => item.IsFirst);
            Check(!model.RenameSavedScanCommand.CanExecute(null) && !model.DeleteSavedScanCommand.CanExecute(null),
                "first snapshot remains protected in the management controls");
            Task pending = model.NextScanCommand.ExecuteAsync(null);
            Check(!model.CanChooseScanReference && !model.SaveScanCommand.CanExecute(null), "baseline controls lock while a scan is in flight");
            model.ResetScanCommand.Execute(null); await pending;
            Check(model.ScanReferences.Count == 1 && model.Results.Count == 0 && !model.HasDiskScan && model.StatusText == "就绪",
                "reset removes all named baselines and discards an in-flight comparison result");
            model.SelectedScanType = model.ScanTypes.Single(item => item.Value == MemoryScanType.UnknownInitialValue);
            await model.FirstScanCommand.ExecuteAsync(null); model.SavedScanName = "撤销首扫"; model.SaveScanCommand.Execute(null);
            model.UndoScanCommand.Execute(null);
            Check(!model.HasSearched && model.ScanReferences.Count == 1 && !model.HasDiskScan,
                "undoing the first scan releases its automatic and named snapshots");
            Console.WriteLine("PASS WPF saved scan comparison, full-set retention, rename, delete, undo and reset");
        }
        finally { await model.DisposeAddressTableAsync(); view.DataContext = null; session.Target.FreeMemory(address); }
    }
    private static void Check(bool condition, string description)
    { if (!condition) throw new InvalidOperationException("FAIL " + description); Console.WriteLine("PASS " + description); }
}
