using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using DogeDebugger.UI.ViewModels.Panels;
using DogeDebugger.UI.Views.Dialogs;
using DogeDebugger.Core.Search;

namespace DogeDebugger.UI.Views.Panels;

public partial class MemorySearchView : UserControl
{
    private readonly List<MenuItem> _resultDisplayMenuItems = [];
    private long _resultMenuRevision;
    private async void OnResultMenuOpened(object sender, RoutedEventArgs args)
    {
        if (sender is not ContextMenu menu || DataContext is not MemorySearchViewModel model) return;
        long revision = ++_resultMenuRevision;
        foreach (var item in _resultDisplayMenuItems) menu.Items.Remove(item);
        _resultDisplayMenuItems.Clear();
        await model.RefreshResultDisplayChoicesAsync();
        if (revision != _resultMenuRevision || !menu.IsOpen || !ReferenceEquals(DataContext, model)) return;
        foreach (var choice in model.ResultDisplayTypeChoices)
        {
            MenuItem item = new() { Header = choice.Name, DataContext = choice, IsCheckable = true, IsEnabled = model.CanChangeResultDisplay };
            item.SetBinding(MenuItem.IsCheckedProperty, new Binding(nameof(ResultDisplayTypeChoice.IsSelected)) { Source = choice, Mode = BindingMode.OneWay });
            item.Click += OnResultDisplayTypeClick;
            menu.Items.Add(item); _resultDisplayMenuItems.Add(item);
        }
    }
    private void OnResultDisplayTypeClick(object sender, RoutedEventArgs args)
    {
        if (sender is MenuItem { DataContext: ResultDisplayTypeChoice choice } selected && DataContext is MemorySearchViewModel model)
        {
            model.SelectResultDisplayType(choice);
            selected.GetBindingExpression(MenuItem.IsCheckedProperty)?.UpdateTarget();
            args.Handled = true;
        }
    }
    private void OnResultOppositeRadixClick(object sender, RoutedEventArgs args)
    { if (DataContext is MemorySearchViewModel model) model.SetResultDisplayRadix(true); }
    private void OnResultDefaultDisplayClick(object sender, RoutedEventArgs args)
    { if (DataContext is MemorySearchViewModel model) model.SetResultDisplayRadix(false); }
    private void OnScanSettingsClick(object sender, RoutedEventArgs args)
    {
        if (DataContext is not MemorySearchViewModel { ScanSettingsStore: { } settings }) return;
        SettingsWindow dialog = new(settings, "扫描设置") { Owner = Window.GetWindow(this) };
        dialog.ShowDialog();
    }
    private void OnGroupScanBuilderClick(object sender, RoutedEventArgs args)
    {
        if (DataContext is not MemorySearchViewModel model) return;
        try
        {
            GroupScanBuilder dialog = new(model.SearchValue, model.TargetPointerSize) { Owner = Window.GetWindow(this) };
            if (dialog.ShowDialog() == true) model.SearchValue = dialog.Expression;
        }
        catch (Exception exception) when (exception is FormatException or NotSupportedException or OverflowException)
        { model.StatusText = exception.Message; }
    }
    private async void OnTableLuaClick(object sender, RoutedEventArgs args)
    {
        if (DataContext is not MemorySearchViewModel model) return;
        try
        {
            var document = await model.CloneTableDocumentAsync();
            TableLuaEditor editor = new(document.LuaScript, model.ExecuteTableScriptAsync, model.SaveTableScriptAsync) { Owner = Window.GetWindow(this) };
            editor.AttachOutput(model.TableLuaOutput);
            editor.ShowDialog();
        }
        catch (Exception exception) { model.StatusText = exception.Message; }
    }
    private async void OnTableFilesClick(object sender, RoutedEventArgs args)
    {
        if (DataContext is not MemorySearchViewModel model) return;
        try
        {
            var document = await model.CloneTableDocumentAsync();
            TableFilesWindow dialog = new(document) { Owner = Window.GetWindow(this) };
            if (dialog.ShowDialog() == true) await model.ReplaceTableFilesAsync(dialog.Result);
        }
        catch (Exception exception) { model.StatusText = exception.Message; }
    }
    private async void OnReinterpretTableClick(object sender, RoutedEventArgs args)
    {
        if (DataContext is MemorySearchViewModel model) await model.ReinterpretAddressTableAsync();
    }
    private async void OnRecordActiveClick(object sender, RoutedEventArgs args)
    {
        if (sender is FrameworkElement { DataContext: SavedAddressRow row } && DataContext is MemorySearchViewModel model)
            await model.ToggleRecordAsync(row);
    }
    private void OnRecordExpandClick(object sender, RoutedEventArgs args)
    {
        if (sender is FrameworkElement { DataContext: SavedAddressRow row } && DataContext is MemorySearchViewModel model)
            model.ToggleRecordExpanded(row);
    }
    private void OnRecordDoubleClick(object sender, MouseButtonEventArgs args)
    {
        DependencyObject? source = args.OriginalSource as DependencyObject;
        while (source is not null and not ListBoxItem)
        {
            if (source is Button or CheckBox) return;
            source = System.Windows.Media.VisualTreeHelper.GetParent(source);
        }
        if (source is ListBoxItem)
        {
            if (DataContext is MemorySearchViewModel { SelectedAddressCount: > 1 }) OnWriteRecordClick(sender, args);
            else OnEditRecordClick(sender, args);
        }
    }
    private async void OnEditRecordClick(object sender, RoutedEventArgs args)
    {
        if (DataContext is not MemorySearchViewModel { SelectedSavedAddress: SavedAddressRow row } model) return;
        if (row.IsBeingEdited) { model.StatusText = "此条目正在由脚本编辑，请在 endEdit 后修改。"; return; }
        if (row.Entry.IsGroup || row.Entry.IsScript)
        {
            AddressRecordEditor advanced = new(row.Entry, (key, active) => model.PreviewHotkeySoundAsync(row.Entry, key, active)) { Owner = Window.GetWindow(this) };
            if (advanced.ShowDialog() == true) await model.EditRecordAsync(row, advanced.Result);
            return;
        }
        ManualAddressDialog dialog = new(row.Entry, (draft, token) => model.PreviewAddressAsync(draft, row.Parent?.Entry, token),
            editing: true, pointerSize: model.TargetPointerSize,
            soundPreview: (key, active) => model.PreviewHotkeySoundAsync(row.Entry, key, active), customTypes: await model.GetCustomTypesAsync()) { Owner = Window.GetWindow(this) };
        if (dialog.ShowDialog() == true) await model.EditRecordAsync(row, dialog.Result);
    }
    private async void OnWriteRecordClick(object sender, RoutedEventArgs args)
    {
        if (DataContext is not MemorySearchViewModel { SelectedSavedAddress: SavedAddressRow row } model) return;
        MemoryRecordDropDown list = model.GetRecordDropDown(row);
        var targets = model.SelectedAddressRows.ToArray();
        if (list.Error is not null) { model.StatusText = list.Error; return; }
        string? hint = MemoryRecordValueExpression.IsNumeric(row.Entry)
            ? "可用 2+3*4、(条目描述) 或 [value+1]。活动条目每次冻结会重新计算表达式；整数表达式使用十进制显示。" : null;
        MemoryRecordValueDialog dialog = new(model.SelectedAddressCount > 1 ? $"修改 {model.SelectedAddressCount} 个条目" : row.Description,
            row.FrozenExpression ?? row.Value, list, hint) { Owner = Window.GetWindow(this) };
        if (dialog.ShowDialog() == true) await model.WriteRecordsAsync(targets, dialog.Value);
    }
    private async void OnFreezeModeClick(object sender, RoutedEventArgs args)
    {
        if (DataContext is MemorySearchViewModel { SelectedSavedAddress: SavedAddressRow row } model &&
            sender is MenuItem { Tag: string name } && Enum.TryParse(name, out MemoryFreezeMode mode))
            await model.SetSelectedRecordsActiveAsync(true, mode);
    }
    private async void OnUndoRecordValueClick(object sender, RoutedEventArgs args)
    {
        if (DataContext is MemorySearchViewModel model) await model.UndoSelectedRecordValuesAsync();
    }
    private void OnNewGroupClick(object sender, RoutedEventArgs args) => CreateRecord(new CheatTableEntry { IsGroup = true, Description = "新分组" });
    private void OnNewScriptClick(object sender, RoutedEventArgs args) => CreateRecord(new CheatTableEntry { VariableType = "Auto Assembler Script", Description = "新脚本", Script = "[ENABLE]\n\n[DISABLE]\n" });
    private async void OnAddChildRecordClick(object sender, RoutedEventArgs args)
    {
        if (DataContext is not MemorySearchViewModel { SelectedSavedAddress: SavedAddressRow parent } model) return;
        ManualAddressDialog dialog = new(new CheatTableEntry { Description = "子条目", AddressExpression = "+0",
            InheritedSigned = model.ScanSettingsStore?.Current.ShowValuesAsSigned ?? false },
            (draft, token) => model.PreviewAddressAsync(draft, parent.Entry, token), pointerSize: model.TargetPointerSize, customTypes: await model.GetCustomTypesAsync()) { Owner = Window.GetWindow(this) };
        if (dialog.ShowDialog() == true) await model.AddChildRecordAsync(parent, dialog.Result);
    }
    private void CreateRecord(CheatTableEntry entry)
    {
        if (DataContext is not MemorySearchViewModel model) return;
        AddressRecordEditor dialog = new(entry, (key, active) => model.PreviewHotkeySoundAsync(entry, key, active)) { Owner = Window.GetWindow(this) };
        if (dialog.ShowDialog() == true) model.AddAddressFromSource(new SavedAddressRowSource { Address = 0, TableEntry = dialog.Result });
    }
    public MemorySearchView()
    {
        InitializeComponent();
        // DataGrid columns do not inherit DataContext. Bind through the view
        // so tab reuse and context changes update visibility without handlers.
        BindingOperations.SetBinding(ResultTypeColumn, DataGridColumn.VisibilityProperty,
            new Binding("DataContext.IsAllTypes") { Source = this, Converter = new BooleanToVisibilityConverter() });
        DataContextChanged += (_, _) => ObserveSelection();
        DataContextChanged += (_, _) => ObserveResultViewport();
        Loaded += (_, _) => ObserveResultViewport();
        IsVisibleChanged += (_, _) => ObserveResultViewport();
        Unloaded += (_, _) => { _resultModel?.UnregisterResultViewport(this); _resultModel = null; };
        ResultsGrid.AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler(OnResultViewportScroll));
        Loaded += (_, _) => ObserveSelection();
        Unloaded += (_, _) => { if (_selectionModel is not null) _selectionModel.AddressSelectionChanged -= SynchronizeSelection; _selectionModel = null; };
    }

    private void OnResultsMouseDoubleClick(object sender, MouseButtonEventArgs eventArgs)
    {
        if (DataContext is MemorySearchViewModel viewModel &&
            viewModel.AddSelectedToAddressListCommand.CanExecute(null))
        {
            viewModel.AddSelectedToAddressListCommand.Execute(null);
        }
    }

    private void OnAddSelectedToAddressListClick(
        object sender,
        RoutedEventArgs eventArgs) =>
        ExecuteCommand(static viewModel => viewModel.AddSelectedToAddressListCommand);

    private void OnOpenSelectedResultClick(
        object sender,
        RoutedEventArgs eventArgs) =>
        ExecuteCommand(static viewModel => viewModel.OpenSelectedResultCommand);

    private void OnCopySelectedAddressClick(
        object sender,
        RoutedEventArgs eventArgs) =>
        ExecuteCommand(static viewModel => viewModel.CopySelectedAddressCommand);

    private void OnClearSavedAddressesClick(
        object sender,
        RoutedEventArgs eventArgs) =>
        ExecuteCommand(static viewModel => viewModel.ClearSavedAddressesCommand);

    private void OnOpenSelectedSavedAddressClick(
        object sender,
        RoutedEventArgs eventArgs) =>
        ExecuteCommand(static viewModel => viewModel.OpenSelectedSavedAddressCommand);

    private void OnToggleSelectedSavedAddressClick(
        object sender,
        RoutedEventArgs eventArgs) =>
        ExecuteCommand(static viewModel => viewModel.ToggleSelectedSavedAddressFrozenCommand);

    private void OnCopySelectedSavedAddressClick(
        object sender,
        RoutedEventArgs eventArgs) =>
        ExecuteCommand(static viewModel => viewModel.CopySelectedSavedAddressCommand);

    private void OnDeleteSelectedSavedAddressClick(
        object sender,
        RoutedEventArgs eventArgs) =>
        ExecuteCommand(static viewModel => viewModel.DeleteSelectedSavedAddressCommand);

    private async void OnSavedAddressPreviewMouseRightButtonDown(
        object sender,
        MouseButtonEventArgs eventArgs)
    {
        DependencyObject? source = eventArgs.OriginalSource as DependencyObject;
        while (source is not null and not ListBoxItem)
        {
            source = System.Windows.Media.VisualTreeHelper.GetParent(source);
        }

        if (source is ListBoxItem item)
        {
            eventArgs.Handled = true;
            bool alreadySelected = item.IsSelected;
            if (!item.IsSelected)
            {
                SavedAddressTree.SelectedItems.Clear(); item.IsSelected = true;
            }
            if (DataContext is MemorySearchViewModel model && item.DataContext is SavedAddressRow row)
                await model.SetAddressSelectionAsync(alreadySelected ? model.SelectedAddressRows : SavedAddressTree.SelectedItems.OfType<SavedAddressRow>().ToArray(), row);
        }
    }

    private async void OnAddAddressManuallyClick(
        object sender,
        RoutedEventArgs eventArgs)
    {
        if (DataContext is not MemorySearchViewModel viewModel)
        {
            return;
        }

        CheatTableEntry initial = viewModel.CreateManualAddressDraft();
        ManualAddressDialog dialog = new(initial,
            (draft, token) => viewModel.PreviewAddressAsync(draft, token: token), pointerSize: viewModel.TargetPointerSize,
            soundPreview: (key, active) => viewModel.PreviewHotkeySoundAsync(initial, key, active), customTypes: await viewModel.GetCustomTypesAsync()) { Owner = Window.GetWindow(this) };
        if (dialog.ShowDialog() != true) return;
        try { await viewModel.AddManualAddressAsync(dialog.Result); }
        catch (Exception exception) { viewModel.StatusText = exception.Message; }
    }

    private void ExecuteCommand(
        Func<MemorySearchViewModel, System.Windows.Input.ICommand> commandFactory)
    {
        if (DataContext is not MemorySearchViewModel viewModel)
        {
            return;
        }

        System.Windows.Input.ICommand command = commandFactory(viewModel);
        if (command.CanExecute(null))
        {
            command.Execute(null);
        }
    }
}
