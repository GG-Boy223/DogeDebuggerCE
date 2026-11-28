using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using DogeDebugger.Debugger.Breakpoints;

namespace DogeDebugger.UI.Views.Dialogs;

public partial class MemoryBreakpointWindow : Window
{
    private readonly MemoryBreakpointManager _manager;

    public MemoryBreakpointWindow(MemoryBreakpointManager manager)
    {
        InitializeComponent();
        _manager = manager;
        _manager.Changed += OnChanged;
        Closed += (_, _) => _manager.Changed -= OnChanged;
        Refresh();
    }

    private void OnChanged() => Dispatcher.BeginInvoke(Refresh);
    private void Refresh() => BreakpointGrid.ItemsSource = _manager.Entries;

    private void OnAdd(object sender, RoutedEventArgs args)
    {
        string text = AddressBox.Text.Trim();
        if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) text = text[2..];
        if (!ulong.TryParse(text, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out ulong address) ||
            !int.TryParse(SizeBox.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int size))
        {
            StatusText.Text = "请输入有效的十六进制地址与十进制长度。";
            return;
        }
        var access = Enum.Parse<MemoryBreakpointAccess>(((ComboBoxItem)AccessBox.SelectedItem).Tag.ToString()!);
        StatusText.Text = _manager.Add(address, size, access)
            ? "断点已创建。继续运行后将在匹配的访问处暂停。"
            : "创建失败：请先暂停调试器，检查范围未跨页、页面可访问且没有重复断点。";
    }

    private void OnRemove(object sender, RoutedEventArgs args)
    {
        if (BreakpointGrid.SelectedItem is MemoryBreakpointEntry entry)
            StatusText.Text = _manager.Remove(entry.Address) ? "断点已删除，页面保护已恢复。" : "删除失败，请先暂停目标。";
    }

    private void OnClose(object sender, RoutedEventArgs args) => Close();
}
