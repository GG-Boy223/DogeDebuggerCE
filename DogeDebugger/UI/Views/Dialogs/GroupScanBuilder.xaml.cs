using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Text;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using DogeDebugger.Core.Search;

namespace DogeDebugger.UI.Views.Dialogs;

public sealed record GroupScanFieldType(string Name, string Code);
public partial class GroupScanBuilderRow : ObservableObject
{
    [ObservableProperty] private string _typeCode = "4";
    [ObservableProperty] private string _value = "0";
    [ObservableProperty] private string _secondValue = "";
    [ObservableProperty] private bool _isRange;
    [ObservableProperty] private bool _picked = true;
    public bool CanUseRange => TypeCode is "1" or "2" or "4" or "8" or "F" or "D";
    partial void OnTypeCodeChanged(string value)
    { OnPropertyChanged(nameof(CanUseRange)); if (!CanUseRange) IsRange = false; }
}

public partial class GroupScanBuilder : Window
{
    public static IReadOnlyList<GroupScanFieldType> FieldTypes { get; } =
    [new("单字节", "1"), new("双字节", "2"), new("四字节", "4"), new("八字节", "8"),
     new("浮点数", "F"), new("双精度浮点", "D"), new("UTF-8 字符串", "S"), new("UTF-16 字符串", "SU"), new("指针", "P"), new("通配间隔", "W")];
    public ObservableCollection<GroupScanBuilderRow> Rows { get; } = [];
    public string Expression { get; private set; } = "";
    private readonly int _pointerSize;
    private bool _ready;
    private int? _orderedBlockSize;

    public GroupScanBuilder(string source, int pointerSize)
    {
        _pointerSize = pointerSize;
        // Parse before constructing controls so invalid incoming text remains
        // visible in the caller instead of being replaced by sample rows.
        GroupScanPattern? pattern = string.IsNullOrWhiteSpace(source) ? null : GroupScanPattern.Parse(source, pointerSize);
        InitializeComponent(); ElementsGrid.ItemsSource = Rows;
        if (pattern is null)
        { AddRow(new() { Value = "100" }); AddRow(new() { Value = "200" }); }
        else
        {
            AlignmentBox.Text = pattern.BlockAlignment.ToString(System.Globalization.CultureInfo.InvariantCulture);
            BlockSizeBox.Text = pattern.BlockSize.ToString(System.Globalization.CultureInfo.InvariantCulture);
            UnorderedBox.IsChecked = pattern.OutOfOrder; TypeAlignedBox.IsChecked = pattern.TypeAligned;
            if (!pattern.OutOfOrder && pattern.BlockSize > pattern.Elements.Sum(element => element.Size)) _orderedBlockSize = pattern.BlockSize;
            foreach (var element in pattern.Elements) AddRow(new() { TypeCode = element.TypeCode, Value = element.Value,
                SecondValue = element.SecondValue ?? "", IsRange = element.IsRange, Picked = element.Picked });
        }
        _ready = true; RefreshExpression();
    }
    private void AddRow(GroupScanBuilderRow row)
    { row.PropertyChanged += OnRowChanged; Rows.Add(row); ElementsGrid.SelectedItem = row; }
    private void OnRowChanged(object? sender, PropertyChangedEventArgs args) => RefreshExpression();
    private void OnOptionsChanged(object sender, RoutedEventArgs args) => RefreshExpression();
    private void OnAdd(object sender, RoutedEventArgs args)
    { AddRow(new()); RefreshExpression(); }
    private void OnRemove(object sender, RoutedEventArgs args)
    {
        if (ElementsGrid.SelectedItem is not GroupScanBuilderRow row) return;
        row.PropertyChanged -= OnRowChanged; Rows.Remove(row); RefreshExpression();
    }
    private void Move(int distance)
    {
        if (ElementsGrid.SelectedItem is not GroupScanBuilderRow row) return;
        int index = Rows.IndexOf(row), target = index + distance;
        if (target < 0 || target >= Rows.Count) return;
        Rows.Move(index, target); RefreshExpression();
    }
    private void OnUp(object sender, RoutedEventArgs args) => Move(-1);
    private void OnDown(object sender, RoutedEventArgs args) => Move(1);
    private void RefreshExpression()
    {
        if (!_ready) return;
        try
        {
            if (Rows.Count == 0 || !Rows.Any(row => row.Picked)) throw new FormatException("请至少保留一个要加入地址表的元素。");
            StringBuilder text = new($"BA:{AlignmentBox.Text.Trim()} ");
            if (UnorderedBox.IsChecked == true)
                text.Append("BS:").Append(BlockSizeBox.Text.Trim()).Append(TypeAlignedBox.IsChecked == true ? " OOO:A " : " OOO:U ");
            else if (_orderedBlockSize is { } blockSize) text.Append("BS:").Append(blockSize).Append(' ');
            bool allPicked = Rows.All(row => row.Picked);
            foreach (var row in Rows)
            {
                text.Append(row.TypeCode);
                if (row.IsRange) text.Append('R');
                if (!allPicked && row.Picked) text.Append('P');
                text.Append(':');
                if (row.TypeCode is "S" or "SU") text.Append('\'').Append(row.Value).Append('\'');
                else text.Append(row.Value.Trim());
                if (row.IsRange) text.Append('-').Append(row.SecondValue.Trim());
                text.Append(' ');
            }
            ExpressionBox.Text = text.ToString().TrimEnd();
            var pattern = GroupScanPattern.Parse(ExpressionBox.Text, _pointerSize);
            SummaryText.Text = $"{pattern.Elements.Length} 个元素，块大小 {pattern.BlockSize} 字节，添加 {pattern.Elements.Count(element => element.Picked)} 项；指针宽度 {_pointerSize} 字节。";
            ErrorText.Text = ""; ApplyButton.IsEnabled = true;
        }
        catch (Exception exception) when (exception is FormatException or NotSupportedException or OverflowException)
        { ErrorText.Text = exception.Message; SummaryText.Text = ""; ApplyButton.IsEnabled = false; }
    }
    public bool TryApply()
    {
        RefreshExpression();
        if (!ApplyButton.IsEnabled) return false;
        Expression = ExpressionBox.Text; return true;
    }
    private void OnApply(object sender, RoutedEventArgs args) { if (TryApply()) DialogResult = true; }
}
