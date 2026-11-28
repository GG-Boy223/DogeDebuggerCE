using System.IO;
using System.Text;
using System.Windows;
using DogeDebugger.Core.Search;
using DogeDebugger.Core.Settings;
using DogeDebugger.Debugger.Session;
using DogeDebugger.UI.ViewModels.Panels;
using DogeDebugger.UI.Views.Panels;

internal static class VariableDiskScanUiVerification
{
    internal static async Task RunAsync(DebuggerSession session, string directory, Action<FrameworkElement, string, int, int> render)
    {
        const int count = 120000;
        ulong address = session.Target.AllocateMemory(0, count * 16, 0x04);
        byte[] content = new byte[count * 16];
        for (int i = 0; i < count; i++) Encoding.UTF8.GetBytes("Doge").CopyTo(content, i * 16);
        session.WriteBytes(address, content);
        MemorySearchViewModel model = new(session, _ => { }, new SettingsStore(Path.Combine(directory, "variable-disk-settings.json")));
        MemorySearchView view = new() { DataContext = model };
        try
        {
            model.SelectedValueType = model.ValueTypes.Single(item => item.Value == MemoryValueKind.Utf8String);
            model.SelectedStringEncoding = model.StringEncodingOptions.Single(item => item.Value == StringEncodingKind.Utf8);
            model.ZeroTerminate = true; model.SearchValue = "Doge";
            model.StartAddress = address.ToString("X"); model.EndAddress = (address + count * 16).ToString("X");
            model.FastScanAlignmentValue = 16;
            await model.FirstScanCommand.ExecuteAsync(null);
            Check(model.HasDiskScan && model.ResultCount == count && model.Results.Count == 1000 && model.Results[0].StringFormat == new MemoryStringFormat(65001, true),
                "WPF string scan retains the complete disk result set with captured encoding");
            model.ScanResultPosition = "110001"; await model.GoToScanResultCommand.ExecuteAsync(null);
            Check(model.Results[0].Address == address + 110000 * 16 && model.ResultStringEncodingText.Contains("UTF-8"), "far string page keeps encoding status and original byte positions");
            model.SelectedResult = model.Results[0]; model.AddSelectedToAddressListCommand.Execute(null);
            await Until(() => model.SavedAddresses.OfType<SavedAddressRow>().Any(row => row.Address == address + 110000 * 16));
            Check(model.SavedAddresses.OfType<SavedAddressRow>().Single().Value == "Doge", "adding a paged string result uses its stored interpretation");
            session.WriteBytes(address + 17 * 16, "Roge\0"u8); session.WriteBytes(address + 110000 * 16, "Loge\0"u8);
            model.SelectedScanType = model.ScanTypes.Single(item => item.Value == MemoryScanType.ChangedValue); model.SearchValue = "";
            await model.NextScanCommand.ExecuteAsync(null);
            Check(model.ResultCount == 2 && model.Results[0].PreviousValueText == "Doge" && model.Results[0].DisplayValue == "Roge" && model.Results[1].DisplayValue == "Loge",
                "WPF string changed rescan evaluates all disk candidates and shows real prior/current text");
            model.UndoScanCommand.Execute(null);
            Check(model.ResultCount == count && model.Results[0].Address == address + 110000 * 16 && model.Results[0].DisplayValue == "Doge", "variable result undo restores the original page and payloads");
            render(view, Path.Combine(directory, "variable-disk-page.png"), 1060, 760);
            model.ResetScanCommand.Execute(null);
            model.SelectedValueType = model.ValueTypes.Single(item => item.Value == MemoryValueKind.ByteArray);
            model.IsWritable = null; model.IsExecutable = null; model.SearchValue = "?? 6F 67 65";
            await model.FirstScanCommand.ExecuteAsync(null);
            Check(model.ResultCount == count && model.HasDiskScan, "WPF AOB scan uses complete disk storage instead of the old list cap");
            await model.ShowScanPageAsync(110000);
            Check(model.Results[0].CurrentBytes.SequenceEqual("Loge"u8.ToArray()), "wildcard AOB page stores actual matched bytes");
            session.WriteBytes(address + 110000 * 16, "Lost!"u8);
            model.SearchValue = "4C 6F 73 74 21";
            await model.NextScanCommand.ExecuteAsync(null);
            Check(model.ResultCount == 1 && model.Results[0].PreviousBytes.Length == 4 && model.Results[0].CurrentBytes.Length == 5,
                "WPF AOB rescan supports a changed pattern width with full previous bytes");
            model.SelectedResult = model.Results[0]; model.AddSelectedToAddressListCommand.Execute(null);
            await Until(() => model.SavedAddresses.OfType<SavedAddressRow>().Any(row => row.Entry.VariableType == "Array of byte"));
            Check(model.SavedAddresses.OfType<SavedAddressRow>().Single(row => row.Entry.VariableType == "Array of byte").Value == "4C 6F 73 74 21",
                "paged variable AOB result transfers its complete width to the address table");
            model.ResetScanCommand.Execute(null);
            const int longWidth = 600000;
            ulong longAddress = session.Target.AllocateMemory(0, longWidth * 12, 0x04);
            byte[] longPayload = Enumerable.Repeat((byte)'Q', longWidth).ToArray();
            for (int i = 0; i < 12; i++) session.WriteBytes(longAddress + (ulong)(i * longWidth), longPayload);
            ulong aligned = longAddress + ((ulong)longWidth - longAddress % longWidth) % longWidth;
            model.SelectedValueType = model.ValueTypes.Single(item => item.Value == MemoryValueKind.Utf8String);
            model.SelectedStringEncoding = model.StringEncodingOptions.Single(item => item.Value == StringEncodingKind.Ascii);
            model.ZeroTerminate = false; model.SearchValue = new string('Q', longWidth);
            model.StartAddress = aligned.ToString("X"); model.EndAddress = (longAddress + longWidth * 12).ToString("X");
            model.FastScanAlignmentValue = longWidth;
            await model.FirstScanCommand.ExecuteAsync(null);
            int firstPageCount = model.Results.Count;
            Check(model.ResultCount > firstPageCount && firstPageCount > 0 && firstPageCount < 1000,
                "long-result UI page uses the byte budget instead of allocating 1000 giant strings");
            await model.NextScanPageCommand.ExecuteAsync(null);
            Check(model.Results[0].Address == aligned + (ulong)(firstPageCount * longWidth),
                "next-page command advances by actual displayed rows after payload limiting");
            await model.PreviousScanPageCommand.ExecuteAsync(null);
            Check(model.Results[0].Address == aligned && model.Results.Count == firstPageCount,
                "previous-page history returns to the exact payload-limited page boundary");
            model.ResetScanCommand.Execute(null);
            Console.WriteLine("PASS WPF complete string/AOB disk scans, far pages, history, variable widths and address-table transfer");
        }
        finally { await model.DisposeAddressTableAsync(); view.DataContext = null; }
    }
    private static async Task Until(Func<bool> condition)
    {
        for (int i = 0; i < 200 && !condition(); i++) await Task.Delay(10);
        if (!condition()) throw new TimeoutException("Variable disk UI did not update.");
    }
    private static void Check(bool condition, string message)
    { if (!condition) throw new InvalidOperationException("FAIL " + message); Console.WriteLine("PASS " + message); }
}
