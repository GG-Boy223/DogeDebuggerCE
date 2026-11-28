using System.Windows;
using DogeDebugger.Core.Search;

namespace DogeDebugger.UI.Views.Dialogs;

public partial class MemoryRecordValueDialog : Window
{
    private readonly MemoryRecordDropDown _list;
    private sealed record Choice(string Value, string Label);
    public string Value { get; private set; } = string.Empty;

    public MemoryRecordValueDialog(string description, string current, MemoryRecordDropDown list)
        : this(description, current, list, null) { }

    public MemoryRecordValueDialog(string description, string current, MemoryRecordDropDown list, string? expressionHint)
    {
        InitializeComponent();
        _list = list;
        Heading.Text = description;
        Hint.Text = list.ReadOnly ? "此条目限制为预设选项。" : list.Choices.Count > 0 ? "选择预设选项，或输入实际数值。" : "输入要写入的值。";
        if (!list.ReadOnly && expressionHint is not null) Hint.Text += Environment.NewLine + expressionHint;
        ChoicesBox.IsEditable = !list.ReadOnly;
        Choice[] choices = list.Choices.Select(c => new Choice(c.Value, list.DescriptionOnly ? c.Description : c.Label)).ToArray();
        ChoicesBox.ItemsSource = choices;
        ChoicesBox.SelectedItem = choices.FirstOrDefault(c => c.Value.Equals(current, StringComparison.OrdinalIgnoreCase));
        if (ChoicesBox.SelectedItem is null && !list.ReadOnly) ChoicesBox.Text = current;
        ErrorText.Text = list.Error;
    }

    private void OnConfirm(object sender, RoutedEventArgs args)
    {
        if (TryAccept()) DialogResult = true;
    }

    public bool TryAccept()
    {
        if (_list.Error is not null) return false;
        if (ChoicesBox.SelectedItem is Choice choice && (!_list.ReadOnly ? ChoicesBox.Text == choice.Label : true))
        {
            if (choice.Value == "*" && _list.ReadOnly && _list.DescriptionOnly && _list.DisplayAsItem)
            {
                ErrorText.Text = "此项只用于显示未匹配的数值，不能写入。";
                return false;
            }
            Value = choice.Value;
        }
        else if (_list.ReadOnly) { ErrorText.Text = "请选择一个有效选项。"; return false; }
        else Value = ChoicesBox.Text;
        ErrorText.Text = string.Empty;
        return true;
    }
}
