using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using DogeDebugger.Core.Search;
using DogeDebugger.UI.ViewModels.Panels;
using DogeDebugger.UI.Views.Dialogs;

namespace DogeDebugger.UI.Views.Panels;

public partial class MemorySearchView
{
    private sealed record AddressDrag(MemorySearchViewModel Model, CheatTableEntry[] Entries);
    private Point _dragStart;
    private SavedAddressRow? _dragRow;
    private bool _deferSingleSelection, _dragging;
    private AddressDropAdorner? _dropAdorner;
    private AdornerLayer? _dropLayer;
    private async void OnCopyEntries(object sender, RoutedEventArgs args)
    { if (DataContext is MemorySearchViewModel model) await model.CopySelectedEntriesAsync(); }
    private async void OnCutEntries(object sender, RoutedEventArgs args)
    { if (DataContext is MemorySearchViewModel model) await model.CopySelectedEntriesAsync(cut: true); }
    private async void OnPasteEntries(object sender, RoutedEventArgs args)
    { if (DataContext is MemorySearchViewModel model) await model.PasteEntriesAsync(); }
    private async void OnPasteChildren(object sender, RoutedEventArgs args)
    { if (DataContext is MemorySearchViewModel model) await model.PasteEntriesAsync(asChild: true); }
    private async void OnPasteSpecial(object sender, RoutedEventArgs args)
    {
        if (DataContext is not MemorySearchViewModel model) return;
        try
        {
            string xml = model.ReadEntryClipboard();
            var target = (model.SelectedSavedAddress as SavedAddressRow)?.Entry;
            _ = AddressEntryTransferCodec.Parse(xml);
            PasteAddressEntriesDialog dialog = new() { Owner = Window.GetWindow(this) };
            if (dialog.ShowDialog() == true) await model.PasteEntryTextAsync(xml, target, AddressEntryPlacement.After, dialog.Result);
        }
        catch (Exception exception) { model.StatusText = exception.Message; }
    }
    private async void OnMoveToRoot(object sender, RoutedEventArgs args)
    {
        if (DataContext is MemorySearchViewModel model)
            await model.MoveAddressEntriesAsync(model.SelectedAddressRows.Select(row => row.Entry), null, AddressEntryPlacement.RootEnd);
    }
    private static ListBoxItem? RowContainer(DependencyObject? source, bool ignoreInteractive = false)
    {
        while (source is not null && source is not ListBoxItem)
        {
            if (ignoreInteractive && source is Button or CheckBox or TextBox) return null;
            source = source is Visual ? VisualTreeHelper.GetParent(source) : LogicalTreeHelper.GetParent(source);
        }
        return source as ListBoxItem;
    }
    private void OnAddressDragStart(object sender, MouseButtonEventArgs args)
    {
        _dragRow = null; _deferSingleSelection = false;
        if (args.ClickCount != 1 || DataContext is not MemorySearchViewModel model) return;
        var container = RowContainer(args.OriginalSource as DependencyObject, ignoreInteractive: true);
        if (container?.DataContext is not SavedAddressRow row) return;
        _dragStart = args.GetPosition(SavedAddressTree); _dragRow = row;
        if (container.IsSelected && model.SelectedAddressCount > 1 && Keyboard.Modifiers == ModifierKeys.None)
        { _deferSingleSelection = true; args.Handled = true; }
    }
    private async void OnAddressDragMouseUp(object sender, MouseButtonEventArgs args)
    {
        var row = _dragRow; _dragRow = null;
        if (_deferSingleSelection && !_dragging && row is not null && DataContext is MemorySearchViewModel model)
        { _deferSingleSelection = false; await model.SetAddressSelectionAsync([row], row); }
    }
    private void OnAddressDragMove(object sender, MouseEventArgs args)
    {
        if (_dragging || _dragRow is null || args.LeftButton != MouseButtonState.Pressed || DataContext is not MemorySearchViewModel model) return;
        Point point = args.GetPosition(SavedAddressTree);
        if (Math.Abs(point.X - _dragStart.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(point.Y - _dragStart.Y) < SystemParameters.MinimumVerticalDragDistance) return;
        var rows = model.SelectedAddressRows.Contains(_dragRow) ? model.SelectedAddressRows : [_dragRow];
        _dragging = true; _deferSingleSelection = false;
        try { DragDrop.DoDragDrop(SavedAddressTree, new DataObject(typeof(AddressDrag), new AddressDrag(model, rows.Select(row => row.Entry).ToArray())), DragDropEffects.Move); }
        finally { _dragging = false; _dragRow = null; ClearDropIndicator(); }
    }
    private (SavedAddressRow? Row, AddressEntryPlacement Placement, UIElement Element) DropTarget(DragEventArgs args)
    {
        var container = RowContainer(args.OriginalSource as DependencyObject);
        if (container?.DataContext is not SavedAddressRow row) return (null, AddressEntryPlacement.RootEnd, SavedAddressTree);
        double y = args.GetPosition(container).Y;
        return (row, y < container.ActualHeight / 3 ? AddressEntryPlacement.Before : y > container.ActualHeight * 2 / 3
            ? AddressEntryPlacement.After : AddressEntryPlacement.Child, container);
    }
    private static bool InDraggedSubtree(CheatTableEntry target, IEnumerable<CheatTableEntry> entries)
    {
        bool Contains(CheatTableEntry entry) => ReferenceEquals(entry, target) || entry.Children.Any(Contains);
        return entries.Any(Contains);
    }
    private void OnAddressDragOver(object sender, DragEventArgs args)
    {
        args.Handled = true; args.Effects = DragDropEffects.None; ClearDropIndicator();
        if (args.Data.GetData(typeof(AddressDrag)) is not AddressDrag drag || !ReferenceEquals(drag.Model, DataContext)) return;
        var target = DropTarget(args);
        if (target.Row is not null && InDraggedSubtree(target.Row.Entry, drag.Entries)) return;
        args.Effects = DragDropEffects.Move;
        _dropLayer = AdornerLayer.GetAdornerLayer(target.Element);
        if (_dropLayer is not null) { _dropAdorner = new(target.Element, target.Placement); _dropLayer.Add(_dropAdorner); }
        drag.Model.StatusText = target.Placement switch
        {
            AddressEntryPlacement.Before => $"移动到「{target.Row!.Description}」之前",
            AddressEntryPlacement.After => $"移动到「{target.Row!.Description}」之后",
            AddressEntryPlacement.Child => $"移入「{target.Row!.Description}」作为子项",
            _ => "移动到地址表末尾"
        };
    }
    private async void OnAddressDrop(object sender, DragEventArgs args)
    {
        args.Handled = true; ClearDropIndicator();
        if (args.Data.GetData(typeof(AddressDrag)) is not AddressDrag drag || !ReferenceEquals(drag.Model, DataContext)) return;
        var target = DropTarget(args);
        if (target.Row is not null && InDraggedSubtree(target.Row.Entry, drag.Entries)) return;
        await drag.Model.MoveAddressEntriesAsync(drag.Entries, target.Row?.Entry, target.Placement);
    }
    private void OnAddressDragLeave(object sender, DragEventArgs args) => ClearDropIndicator();
    private void ClearDropIndicator()
    { if (_dropAdorner is not null) _dropLayer?.Remove(_dropAdorner); _dropAdorner = null; _dropLayer = null; }
    private sealed class AddressDropAdorner : Adorner
    {
        private readonly AddressEntryPlacement _placement;
        public AddressDropAdorner(UIElement element, AddressEntryPlacement placement) : base(element)
        { _placement = placement; IsHitTestVisible = false; }
        protected override void OnRender(DrawingContext context)
        {
            Pen pen = new(Brushes.DodgerBlue, 2);
            if (_placement is AddressEntryPlacement.Before or AddressEntryPlacement.After)
            {
                double y = _placement == AddressEntryPlacement.Before ? 1 : AdornedElement.RenderSize.Height - 1;
                context.DrawLine(pen, new Point(0, y), new Point(AdornedElement.RenderSize.Width, y));
            }
            else context.DrawRectangle(null, pen, new Rect(new Point(1, 1), new Size(Math.Max(0, AdornedElement.RenderSize.Width - 2), Math.Max(0, AdornedElement.RenderSize.Height - 2))));
        }
    }
}
