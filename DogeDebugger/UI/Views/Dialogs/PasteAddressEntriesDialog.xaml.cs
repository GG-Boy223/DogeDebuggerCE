using System.Windows;
using DogeDebugger.Core.Search;

namespace DogeDebugger.UI.Views.Dialogs;

public partial class PasteAddressEntriesDialog : Window
{
    public AddressEntryPasteOptions Result { get; private set; } = new();
    public PasteAddressEntriesDialog() => InitializeComponent();
    public bool TryApply()
    {
        try
        {
            Result = new(FindBox.Text, ReplaceBox.Text, AddressEntryTransferCodec.ParseAdjustment(AddressAdjustmentBox.Text),
                AddressEntryTransferCodec.ParseAdjustment(OffsetAdjustmentBox.Text), ChildrenBox.IsChecked == true, RelativeBox.IsChecked == true);
            ErrorText.Text = ""; return true;
        }
        catch (Exception exception) when (exception is FormatException or OverflowException)
        { ErrorText.Text = exception.Message; return false; }
    }
    private void OnConfirm(object sender, RoutedEventArgs args) { if (TryApply()) DialogResult = true; }
}
