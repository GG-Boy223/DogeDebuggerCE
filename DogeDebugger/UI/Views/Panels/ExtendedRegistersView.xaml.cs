using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using DogeDebugger.UI.ViewModels.Panels;
using DogeDebugger.UI.Views.Dialogs;

namespace DogeDebugger.UI.Views.Panels;

public partial class ExtendedRegistersView : UserControl
{
    public ExtendedRegistersView() => InitializeComponent();
    private void OnRefresh(object sender, RoutedEventArgs args) { if (DataContext is ExtendedRegistersViewModel model) model.Refresh(); }
    private void OnEdit(object sender, RoutedEventArgs args)
    {
        if (DataContext is not ExtendedRegistersViewModel { SelectedRegister: { } row } model) return;
        ExtendedRegisterEditor dialog = new(row.Register) { Owner = Window.GetWindow(this) };
        if (dialog.ShowDialog() == true) model.Write(row, dialog.Bytes);
    }
    private void OnKeyDown(object sender, KeyEventArgs args) { if (args.Key == Key.Enter) { OnEdit(sender, args); args.Handled = true; } }
    private void OnRightClick(object sender, MouseButtonEventArgs args)
    {
        if (args.OriginalSource is DependencyObject source && ItemsControl.ContainerFromElement(RegistersGrid, source) is DataGridRow row)
            RegistersGrid.SelectedItem = row.Item;
    }
    private void OnCopy(object sender, RoutedEventArgs args)
    {
        if (DataContext is not ExtendedRegistersViewModel { SelectedRegister: { } row } model) return;
        try { Clipboard.SetText(row.HexValue); }
        catch (Exception exception) { model.StatusText = exception.Message; }
    }
}
