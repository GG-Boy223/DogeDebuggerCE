using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using DogeDebugger.Core.Search;
using DogeDebugger.Core.Settings;
using DogeDebugger.Debugger.Session;
using DogeDebugger.UI.ViewModels.Panels;
using DogeDebugger.UI.Views.Panels;

internal static class SelectionUiVerification
{
    internal static async Task RunAsync(DebuggerSession session, ulong buffer, string directory,
        Action<FrameworkElement, string, int, int> render)
    {
        SettingsStore settings = new(Path.Combine(directory, "selection-settings.json"));
        settings.Replace(new AppSettings { SavedAddressRefreshIntervalMs = 60000, ValueLockIntervalMs = 60000 });
        MemorySearchViewModel model = new(session, _ => { }, settings);
        MemorySearchView view = new() { DataContext = model };
        try
        {
            session.WriteBytes(buffer, BitConverter.GetBytes(10)); session.WriteBytes(buffer + 8, BitConverter.GetBytes(20)); session.WriteBytes(buffer + 16, BitConverter.GetBytes(30));
            await model.ImportTableXmlAsync($"<CheatTable><CheatEntries><CheatEntry><ID>1</ID><Description>分组</Description><GroupHeader>1</GroupHeader><Options moManualExpandCollapse='1'/><CheatEntries><CheatEntry><ID>2</ID><Description>A</Description><VariableType>4 Bytes</VariableType><Address>{buffer:X}</Address></CheatEntry><CheatEntry><ID>3</ID><Description>B</Description><VariableType>4 Bytes</VariableType><Address>{buffer + 8:X}</Address></CheatEntry></CheatEntries></CheatEntry><CheatEntry><ID>4</ID><Description>C</Description><VariableType>4 Bytes</VariableType><Address>{buffer + 16:X}</Address></CheatEntry></CheatEntries></CheatTable>");
            var list = (ListBox)view.FindName("SavedAddressTree");
            var rows = model.SavedAddresses.OfType<SavedAddressRow>().ToDictionary(row => row.Entry.Id!.Value);
            list.SelectedItems.Add(rows[2]); list.SelectedItems.Add(rows[4]); await model.FlushAddressSelectionAsync();
            Check(list.SelectionMode == SelectionMode.Extended && model.SelectedAddressCount == 2, "WPF address list maintains a real multiple-selection set");
            var result = await model.ExecuteTableScriptAsync("local a=getAddressList(); local s=a.getSelectedRecords(); assert(s[2].ID==2 and s[4].ID==4 and s[1]==nil and s[3]==nil); assert(a.SelectedRecord.ID==4)");
            Check(result.Succeeded, "WPF selections reach Lua sparse arrays and focused row");
            await model.WriteSelectedRecordsAsync("[value+5]");
            Check(rows[2].Value == "15" && rows[4].Value == "35" && rows[3].Value == "20" && list.SelectedItems.Count == 2,
                "one batch value operation updates selected targets and preserves selection through refresh");
            await model.UndoSelectedRecordValuesAsync();
            Check(rows[2].Value == "10" && rows[4].Value == "30" && model.CanUndoSelectedValues, "WPF multi-selection undo preserves separate per-record history");
            await model.UndoSelectedRecordValuesAsync();
            render(view, Path.Combine(directory, "selection-workspace.png"), 1060, 760);
            var container = (ListBoxItem)list.ItemContainerGenerator.ContainerFromItem(rows[2]);
            var right = new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Right) { RoutedEvent = UIElement.PreviewMouseRightButtonDownEvent, Source = container };
            list.RaiseEvent(right); await model.FlushAddressSelectionAsync();
            Check(list.SelectedItems.Count == 2 && model.SelectedSavedAddress == rows[2], "right-click inside a selection keeps the group and updates its focused row");
            await model.ToggleSelectedSavedAddressFrozenCommand.ExecuteAsync(null);
            Check(rows[2].IsFrozen && rows[4].IsFrozen && !rows[3].IsFrozen, "context activation applies to the selected set");
            var checkbox = Descendants<CheckBox>(container).Single();
            checkbox.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            await Until(() => !rows[2].IsFrozen);
            Check(rows[4].IsFrozen, "row checkbox changes only that row while a group is selected");
            await model.SetSelectedRecordsActiveAsync(false);
            model.ToggleRecordExpanded(rows[1]);
            await model.FlushAddressSelectionAsync();
            Check(model.SelectedAddressCount == 2 && list.SelectedItems.Count == 1, "collapsing a parent preserves hidden selected rows without inventing a new UI choice");
            await model.SelectAllAddressRecordsAsync();
            Check(model.SelectedAddressCount == 4 && !rows[1].IsExpanded, "Select All includes hidden descendants without expanding folded groups");
            result = await model.ExecuteTableScriptAsync("getAddressList().SelectedRecord=getAddressList().getMemoryRecordByID(3)");
            Check(result.Succeeded && rows[1].IsExpanded && list.SelectedItems.Count == 1 && list.SelectedItems[0] == rows[3],
                "Lua SelectedRecord expands its ancestor and replaces the visible selection");
            list.SelectedItems.Add(rows[4]); await model.FlushAddressSelectionAsync();
            render(view, Path.Combine(directory, "address-multiselect.png"), 1060, 760);
            await model.DeleteSelectedSavedAddressCommand.ExecuteAsync(null);
            Check(model.SavedAddresses.OfType<SavedAddressRow>().All(row => row.Entry.Id is not (3 or 4)) && model.SelectedAddressCount == 1,
                "batch delete removes the selected rows and focuses a remaining row");
            await model.ExecuteTableScriptAsync("getAddressList().SelectedRecord=nil");
            Check(model.SelectedAddressCount == 0 && list.SelectedItems.Count == 0, "Lua nil selection clears the actual WPF selection");
            Task first = model.SetAddressSelectionAsync([rows[1]], rows[1]);
            Task second = model.SetAddressSelectionAsync([rows[2]], rows[2]);
            await Task.WhenAll(first, second);
            Check(model.SelectedAddressRows.SequenceEqual(new[] { rows[2] }), "rapid UI selection changes keep the newest acknowledged request");
            Console.WriteLine("PASS WPF multi-selection, Lua synchronization, batch edits, focus and hidden-selection preservation");
        }
        finally { await model.DisposeAddressTableAsync(); view.DataContext = null; }
    }
    private static async Task Until(Func<bool> condition)
    {
        for (int i = 0; i < 100 && !condition(); i++) await Task.Delay(10);
        if (!condition()) throw new TimeoutException("Selection UI operation did not complete.");
    }
    private static IEnumerable<T> Descendants<T>(DependencyObject parent) where T : DependencyObject
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        { var child = VisualTreeHelper.GetChild(parent, i); if (child is T typed) yield return typed; foreach (var nested in Descendants<T>(child)) yield return nested; }
    }
    private static void Check(bool condition, string description)
    { if (!condition) throw new InvalidOperationException("FAIL " + description); Console.WriteLine("PASS " + description); }
}
