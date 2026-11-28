using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using DogeDebugger.Debugger.Breakpoints;

namespace DogeDebugger.UI.Views.Dialogs;

public partial class HardwareBreakpointDialog : Window
{
    private readonly MainViewModel _viewModel;

    public HardwareBreakpointDialog(MainViewModel viewModel)
    {
        _viewModel = viewModel;
        InitializeComponent();
        AddressBox.Text = viewModel.SelectedInstructionAddress == 0 ? string.Empty : $"{viewModel.SelectedInstructionAddress:X}";
        EightBytes.IsEnabled = viewModel.IsTarget64Bit;
        SizeBox.IsEnabled = false;
        Loaded += (_, _) => { AddressBox.Focus(); AddressBox.SelectAll(); };
    }

    private void OnKindChanged(object sender, SelectionChangedEventArgs args)
    {
        if (SizeBox is null) return;
        SizeBox.IsEnabled = KindBox.SelectedIndex != 0;
        if (!SizeBox.IsEnabled) SizeBox.SelectedIndex = 0;
    }

    private void OnCreate(object sender, RoutedEventArgs args)
    {
        string text = AddressBox.Text.Trim();
        if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) text = text[2..];
        if (!ulong.TryParse(text, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out ulong address) || address == 0)
        {
            ErrorText.Text = "请输入有效的十六进制地址。";
            return;
        }

        string? error = _viewModel.ValidateBreakpointCondition(ConditionBox.Text);
        if (!string.IsNullOrWhiteSpace(ConditionBox.Text) && error is not null)
        {
            ErrorText.Text = error;
            return;
        }

        BreakpointKind kind = KindBox.SelectedIndex switch
        {
            1 => BreakpointKind.HardwareWrite,
            2 => BreakpointKind.HardwareReadWrite,
            _ => BreakpointKind.HardwareExecute
        };
        int size = int.Parse(((ComboBoxItem)SizeBox.SelectedItem).Tag.ToString()!, CultureInfo.InvariantCulture);
        if (_viewModel.AddHardwareBreakpointAtAddress(address, kind, size, ConditionBox.Text))
            DialogResult = true;
        else
            ErrorText.Text = _viewModel.StatusText;
    }
}
