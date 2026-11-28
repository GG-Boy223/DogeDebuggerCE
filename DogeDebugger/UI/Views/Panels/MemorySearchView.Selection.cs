using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using DogeDebugger.UI.ViewModels.Panels;

namespace DogeDebugger.UI.Views.Panels;

public partial class MemorySearchView
{
    private MemorySearchViewModel? _selectionModel;
    private bool _synchronizingSelection;
    private SavedAddressRow? _lastFocusedRow;
    private void ObserveSelection()
    {
        if (_selectionModel is not null) _selectionModel.AddressSelectionChanged -= SynchronizeSelection;
        _selectionModel = DataContext as MemorySearchViewModel;
        if (_selectionModel is not null) _selectionModel.AddressSelectionChanged += SynchronizeSelection;
        SynchronizeSelection();
    }
    private void SynchronizeSelection()
    {
        if (_selectionModel is null || _synchronizingSelection) return;
        _synchronizingSelection = true;
        try
        {
            var selected = _selectionModel.SelectedAddressRows.Where(row => SavedAddressTree.Items.Contains(row)).ToHashSet();
            foreach (var row in SavedAddressTree.SelectedItems.OfType<SavedAddressRow>().Where(row => !selected.Contains(row)).ToArray())
                SavedAddressTree.SelectedItems.Remove(row);
            foreach (var row in selected) if (!SavedAddressTree.SelectedItems.Contains(row)) SavedAddressTree.SelectedItems.Add(row);
            if (_selectionModel.SelectedSavedAddress is SavedAddressRow focused && SavedAddressTree.Items.Contains(focused))
            {
                if (!ReferenceEquals(_lastFocusedRow, focused)) SavedAddressTree.ScrollIntoView(focused);
                _lastFocusedRow = focused;
            }
            else _lastFocusedRow = null;
        }
        finally { _synchronizingSelection = false; }
    }
    private async void OnAddressSelectionChanged(object sender, SelectionChangedEventArgs args)
    {
        if (_synchronizingSelection || DataContext is not MemorySearchViewModel model || model.IsApplyingTableSnapshot ||
            !ReferenceEquals(SavedAddressTree.DataContext, model)) return;
        var rows = SavedAddressTree.SelectedItems.OfType<SavedAddressRow>().ToArray();
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Control) && !Keyboard.Modifiers.HasFlag(ModifierKeys.Shift))
            rows = rows.Concat(model.SelectedAddressRows.Where(row => !SavedAddressTree.Items.Contains(row))).Distinct().ToArray();
        SavedAddressRow? focused = args.AddedItems.OfType<SavedAddressRow>().LastOrDefault()
            ?? (model.SelectedSavedAddress is SavedAddressRow current && rows.Contains(current) ? current : rows.LastOrDefault());
        await model.SetAddressSelectionAsync(rows, focused);
    }
    private async void OnAddressKeyDown(object sender, KeyEventArgs args)
    {
        if (DataContext is not MemorySearchViewModel model) return;
        if (args.Key == Key.A && Keyboard.Modifiers == ModifierKeys.Control) { args.Handled = true; await model.SelectAllAddressRecordsAsync(); }
        else if (args.Key == Key.Delete) { args.Handled = true; await model.DeleteSelectedSavedAddressCommand.ExecuteAsync(null); }
        else if (args.Key == Key.Space) { args.Handled = true; await model.ToggleSelectedSavedAddressFrozenCommand.ExecuteAsync(null); }
        else if (args.Key == Key.Enter) { args.Handled = true; OnWriteRecordClick(sender, args); }
        else if (args.Key == Key.Z && Keyboard.Modifiers == ModifierKeys.Control)
        { args.Handled = true; await model.UndoSelectedRecordValuesAsync(); }
        else if (args.Key == Key.C && Keyboard.Modifiers == ModifierKeys.Control)
        { args.Handled = true; await model.CopySelectedEntriesAsync(); }
        else if (args.Key == Key.X && Keyboard.Modifiers == ModifierKeys.Control)
        { args.Handled = true; await model.CopySelectedEntriesAsync(cut: true); }
        else if (args.Key == Key.V && Keyboard.Modifiers == ModifierKeys.Control)
        { args.Handled = true; await model.PasteEntriesAsync(); }
        else if (args.Key == Key.V && Keyboard.Modifiers == (ModifierKeys.Control | ModifierKeys.Shift))
        { args.Handled = true; OnPasteSpecial(sender, args); }
    }
}
