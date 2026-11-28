using System.IO;
using System.Windows;
using DogeDebugger.Core.Search;
using DogeDebugger.Core.Settings;
using DogeDebugger.Debugger.Session;
using DogeDebugger.UI.ViewModels.Panels;
using DogeDebugger.UI.Views.Panels;

internal static class DiskScanUiVerification
{
    internal static async Task RunAsync(DebuggerSession session, string directory, Action<FrameworkElement, string, int, int> render)
    {
        const int count = 250000;
        ulong address = session.Target.AllocateMemory(0, count * 4, 0x04);
        byte[] bytes = new byte[count * 4];
        for (int i = 0; i < count; i++) BitConverter.TryWriteBytes(bytes.AsSpan(i * 4), i);
        session.WriteBytes(address, bytes);
        MemorySearchViewModel model = new(session, _ => { }, new SettingsStore(Path.Combine(directory, "disk-scan-settings.json")));
        MemorySearchView view = new() { DataContext = model };
        try
        {
            model.StartAddress = address.ToString("X"); model.EndAddress = (address + count * 4).ToString("X");
            model.SelectedScanType = model.ScanTypes.Single(item => item.Value == MemoryScanType.UnknownInitialValue);
            await model.FirstScanCommand.ExecuteAsync(null);
            Check(model.ResultCount == count && model.Results.Count == 1000 && model.HasDiskScan && !model.IsResultTruncated,
                "WPF displays one page while retaining the complete unknown candidate count");
            model.ScanResultPosition = "200001"; await model.GoToScanResultCommand.ExecuteAsync(null);
            Check(model.Results[0].Address == address + 800000 && model.Results[0].DisplayValue == "200000" && model.ScanPageText.StartsWith("200,001"),
                "WPF can navigate far beyond the old 100000-result cap");
            render(view, Path.Combine(directory, "disk-scan-page.png"), 1060, 760);
            session.WriteBytes(address + 800000, BitConverter.GetBytes(900000));
            session.WriteBytes(address + 123 * 4, BitConverter.GetBytes(700000));
            model.SelectedScanType = model.ScanTypes.Single(item => item.Value == MemoryScanType.ChangedValue);
            await model.NextScanCommand.ExecuteAsync(null);
            Check(model.ResultCount == 2 && model.Results.Select(item => item.Address).SequenceEqual(new[] { address + 123 * 4, address + 800000 }),
                "WPF rescan includes matches both inside and outside the displayed page");
            model.UndoScanCommand.Execute(null);
            Check(model.ResultCount == count && model.HasDiskScan && model.Results[0].DisplayValue == "200000", "scan undo restores the full prior disk generation and the user's previous page");
            await model.ShowScanPageAsync(0);
            Check(model.Results[123].DisplayValue == "123", "restored generation still supplies original values on other pages");
            await model.ShowScanPageAsync(count - 10);
            Check(model.Results.Count == 10 && !model.NextScanPageCommand.CanExecute(null), "last disk page exposes only remaining records");
            await model.PreviousScanPageCommand.ExecuteAsync(null);
            Check(model.Results.Count == 1000, "previous-page command reads the stored generation");
            string priorPage = model.ScanPageText;
            model.ScanResultPosition = "0"; await model.GoToScanResultCommand.ExecuteAsync(null);
            Check(model.ScanPageText == priorPage && model.StatusText.Contains("序号"), "invalid result jump preserves the current page with a visible error");
            Task pendingPage = model.ShowScanPageAsync(200000);
            model.ResetScanCommand.Execute(null);
            await pendingPage;
            Check(!model.HasDiskScan && model.ResultCount == 0 && !model.NextScanPageCommand.CanExecute(null), "new search releases current and undo generations and disables paging");
            model.SelectedScanType = model.ScanTypes.Single(item => item.Value == MemoryScanType.UnknownInitialValue);
            Task running = model.FirstScanCommand.ExecuteAsync(null); model.ResetScanCommand.Execute(null); await running;
            Check(!model.HasDiskScan && model.Results.Count == 0 && model.StatusText == "就绪", "reset during disk creation discards its late generation and page");
            Console.WriteLine("PASS WPF complete disk baseline, large-result paging, full rescan, undo and reset cleanup");
        }
        finally { await model.DisposeAddressTableAsync(); view.DataContext = null; }
    }
    private static void Check(bool condition, string description)
    { if (!condition) throw new InvalidOperationException("FAIL " + description); Console.WriteLine("PASS " + description); }
}
