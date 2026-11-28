using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using DogeDebugger.Core.Search;
using DogeDebugger.Core.Settings;
using DogeDebugger.Debugger.Session;
using DogeDebugger.UI.Services;
using DogeDebugger.UI.ViewModels.Panels;
using DogeDebugger.UI.Views.Dialogs;
using DogeDebugger.UI.Views.Panels;

internal static class EntryTransferUiVerification
{
    private sealed class Clipboard : IAddressEntryClipboard
    {
        public string Text = ""; public bool FailWrite;
        public string ReadText() => Text;
        public void WriteText(string text) { if (FailWrite) throw new InvalidOperationException("clipboard busy"); Text = text; }
    }
    internal static async Task RunAsync(DebuggerSession session, ulong buffer, string directory, Action<FrameworkElement, string, int, int> render)
    {
        Clipboard clipboard = new();
        SettingsStore settings = new(Path.Combine(directory, "transfer-settings.json"));
        settings.Replace(new AppSettings { SavedAddressRefreshIntervalMs = 60000, ValueLockIntervalMs = 60000 });
        MemorySearchViewModel model = new(session, _ => { }, settings, clipboard);
        MemorySearchView view = new() { DataContext = model };
        try
        {
            session.WriteBytes(buffer, BitConverter.GetBytes(100));
            await model.ImportTableXmlAsync($"<CheatTable><CheatEntries><CheatEntry><ID>1</ID><Description>原始分组</Description><GroupHeader>1</GroupHeader><Options moManualExpandCollapse='1'/><CheatEntries><CheatEntry><ID>2</ID><Description>生命值</Description><VariableType>4 Bytes</VariableType><Address>{buffer:X}</Address></CheatEntry></CheatEntries></CheatEntry><CheatEntry><ID>3</ID><Description>目标分组</Description><GroupHeader>1</GroupHeader></CheatEntry></CheatEntries></CheatTable>");
            var group = model.SavedAddresses.OfType<SavedAddressRow>().Single(r => r.Entry.Id == 1);
            var child = model.SavedAddresses.OfType<SavedAddressRow>().Single(r => r.Entry.Id == 2);
            var target = model.SavedAddresses.OfType<SavedAddressRow>().Single(r => r.Entry.Id == 3);
            await model.SetAddressSelectionAsync([group, child], group);
            var list = (ListBox)view.FindName("SavedAddressTree");
            var copyMenu = list.ContextMenu.Items.OfType<MenuItem>().Single(item => (string)item.Header == "复制条目");
            copyMenu.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            for (int i = 0; i < 100 && clipboard.Text.Length == 0; i++) await Task.Delay(10);
            Check(AddressEntryTransferCodec.Parse(clipboard.Text).Count == 1 && clipboard.Text.Contains("生命值"), "WPF entry copy exports the selected subtree through the clipboard adapter");
            await model.SetAddressSelectionAsync([target], target);
            await model.PasteEntriesAsync(asChild: true);
            var pastedGroup = model.SelectedAddressRows.Single();
            Check(pastedGroup.Parent?.Entry == target.Entry && pastedGroup.Children.Single().Value == "100", "paste-as-child appears expanded with live values in the existing address list");
            await model.MoveAddressEntriesAsync([pastedGroup.Entry], group.Entry, AddressEntryPlacement.Before);
            Check(model.SavedAddresses.OfType<SavedAddressRow>().First().Entry == pastedGroup.Entry, "structural moves reorder the actual WPF list");
            await model.SetAddressSelectionAsync([child], child);
            clipboard.FailWrite = true;
            await model.CopySelectedEntriesAsync(cut: true);
            Check(model.SavedAddresses.OfType<SavedAddressRow>().Any(r => r.Entry == child.Entry) && model.StatusText == "clipboard busy",
                "failed clipboard write prevents the cut deletion phase");
            clipboard.FailWrite = false;
            await model.ToggleRecordAsync(child);
            await model.CopySelectedEntriesAsync(cut: true);
            Check(!model.SavedAddresses.OfType<SavedAddressRow>().Any(r => r.Entry == child.Entry) && clipboard.Text.Contains("生命值"),
                "cut writes the clipboard then removes the live source row");
            await model.SetAddressSelectionAsync([target], target); await model.PasteEntriesAsync();
            Check(model.SelectedAddressRows.Single().Parent is null && !model.SelectedAddressRows.Single().IsFrozen,
                "ordinary paste restores a cut value as an inactive sibling");
            PasteAddressEntriesDialog special = new();
            ((TextBox)special.FindName("FindBox")).Text = "生命";
            ((TextBox)special.FindName("ReplaceBox")).Text = "护盾";
            ((TextBox)special.FindName("AddressAdjustmentBox")).Text = "invalid";
            Check(!special.TryApply(), "special paste rejects invalid hexadecimal adjustments");
            ((TextBox)special.FindName("AddressAdjustmentBox")).Text = "4";
            Check(special.TryApply(), "special paste accepts a valid adjustment");
            render((FrameworkElement)special.Content, Path.Combine(directory, "paste-special.png"), 470, 450);
            await model.PasteEntriesAsync(options: special.Result); special.Close();
            Check(model.SelectedAddressRows.Single().Description == "护盾值" && model.SelectedAddressRows.Single().Address == buffer + 4,
                "special paste applies input options to actual displayed definitions");
            render(view, Path.Combine(directory, "entry-transfer.png"), 1060, 760);
            var panel = (FrameworkElement)view.FindName("AddressTablePanel"); ((Panel)panel.Parent).Children.Remove(panel);
            Grid capture = new() { DataContext = model, Resources = view.Resources }; capture.Children.Add(panel);
            render(capture, Path.Combine(directory, "entry-transfer.png"), 1060, 400);
            clipboard.Text = "ordinary non-table clipboard text";
            int count = model.SavedAddresses.Count;
            await model.PasteEntriesAsync();
            Check(model.SavedAddresses.Count == count && model.StatusText.Length > 0, "invalid clipboard paste leaves the current list intact and reports the cause");
            Console.WriteLine("PASS WPF entry clipboard, cut failure ordering, paste placement, special paste and hierarchy moves");
        }
        finally { await model.DisposeAddressTableAsync(); view.DataContext = null; }
    }
    private static void Check(bool condition, string description)
    { if (!condition) throw new InvalidOperationException("FAIL " + description); Console.WriteLine("PASS " + description); }
}
