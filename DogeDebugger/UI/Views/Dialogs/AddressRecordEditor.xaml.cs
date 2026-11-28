using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Collections.ObjectModel;
using DogeDebugger.Core.Search;
using DogeDebugger.UI.ViewModels.Panels;

namespace DogeDebugger.UI.Views.Dialogs;

public partial class AddressRecordEditor : Window
{
    private bool _signedEdited;
    private sealed record HotkeyActionChoice(MemoryRecordHotkeyAction Value, string Label);
    public CheatTableEntry Result { get; }
    private readonly ObservableCollection<MemoryRecordHotkey> _hotkeys = [];
    private readonly ObservableCollection<MemoryRecordOffset> _offsets = [];
    private readonly Func<MemoryRecordHotkey, bool, Task>? _soundPreview;
    public AddressRecordEditor(CheatTableEntry entry) : this(entry, null) { }
    public AddressRecordEditor(CheatTableEntry entry, Func<MemoryRecordHotkey, bool, Task>? soundPreview)
    {
        _soundPreview = soundPreview;
        Result = entry.Clone();
        InitializeComponent();
        List<string> types = ["Byte", "2 Bytes", "4 Bytes", "8 Bytes", "Float", "Double", "String", "Array of byte", "Binary", "Custom", "Auto Assembler Script", "Group"];
        if (!types.Contains(entry.VariableType)) types.Add(entry.VariableType);
        TypeBox.ItemsSource = types;
        TypeBox.SelectedItem = entry.IsGroup ? "Group" : entry.VariableType;
        DescriptionBox.Text = entry.Description;
        CustomTypeNameBox.Text = entry.CustomTypeName;
        AddressBox.Text = entry.AddressExpression;
        foreach (var offset in entry.OffsetDefinitions) _offsets.Add(offset);
        OffsetsGrid.ItemsSource = _offsets;
        LengthBox.Text = (entry.VariableType.StartsWith("Array", StringComparison.OrdinalIgnoreCase) ? entry.ByteLength : entry.Length).ToString(CultureInfo.InvariantCulture);
        HexBox.IsChecked = entry.IsHexadecimal;
        SignedBox.IsChecked = entry.IsSigned;
        SignedBox.Checked += (_, _) => _signedEdited = true;
        SignedBox.Unchecked += (_, _) => _signedEdited = true;
        StringEncodingBox.ItemsSource = StringEncodingCatalog.Options;
        string? storedPage = (string?)entry.ToXml().Element("DogeStringEncoding")?.Attribute("CodePage");
        StringCodePageBox.Text = storedPage ?? "936";
        StringEncodingBox.SelectedValue = storedPage is not null
            ? int.TryParse(storedPage, out int codePage) ? StringEncodingCatalog.KindForCodePage(codePage) : StringEncodingKind.Custom
            : entry.IsUnicode ? StringEncodingKind.Utf16 : entry.UsesCodePage ? StringEncodingKind.SystemAnsi : StringEncodingKind.Utf8;
        BinaryDisplayBox.IsChecked = entry.ShowAsBinary;
        ZeroBox.IsChecked = entry.ZeroTerminate;
        BitStartBox.Text = entry.BitStart.ToString(CultureInfo.InvariantCulture);
        BitLengthBox.Text = entry.BitLength.ToString(CultureInfo.InvariantCulture);
        ScriptBox.Text = entry.Script;
        ActivateChildrenBox.IsChecked = entry.HasOption("moActivateChildrenAsWell") || entry.HasOption("moBindActivation");
        DeactivateChildrenBox.IsChecked = entry.HasOption("moDeactivateChildrenAsWell") || entry.HasOption("moBindActivation");
        RecursiveWriteBox.IsChecked = entry.HasOption("moRecursiveSetValue");
        HideChildrenBox.IsChecked = entry.HasOption("moHideChildren");
        AlwaysHideBox.IsChecked = entry.HasOption("moAlwaysHideChildren");
        ManualExpandBox.IsChecked = entry.HasOption("moManualExpandCollapse");
        AllowManualExpandBox.IsChecked = entry.HasOption("moAllowManualCollapseAndExpand");
        DropDownBox.Text = entry.DropDownList ?? "";
        DropDownLinkBox.Text = entry.DropDownLink;
        DropDownReadOnlyBox.IsChecked = entry.DropDownReadOnly;
        DropDownDescriptionOnlyBox.IsChecked = entry.DropDownDescriptionOnly;
        DropDownDisplayBox.IsChecked = entry.DisplayAsDropDownItem;
        foreach (var key in entry.Hotkeys) _hotkeys.Add(key);
        HotkeysGrid.ItemsSource = _hotkeys;
        HotkeyActionColumn.ItemsSource = new HotkeyActionChoice[]
        {
            new(MemoryRecordHotkeyAction.ToggleActivation, "切换激活"),
            new(MemoryRecordHotkeyAction.ToggleAllowIncrease, "切换冻结 · 允许增大"),
            new(MemoryRecordHotkeyAction.ToggleAllowDecrease, "切换冻结 · 允许减小"),
            new(MemoryRecordHotkeyAction.Activate, "激活"),
            new(MemoryRecordHotkeyAction.Deactivate, "停用"),
            new(MemoryRecordHotkeyAction.SetValue, "设置值"),
            new(MemoryRecordHotkeyAction.IncreaseValue, "增加值"),
            new(MemoryRecordHotkeyAction.DecreaseValue, "减少值")
        };
        Loaded += (_, _) => DescriptionBox.Focus();
    }

    private void OnTypeChanged(object sender, SelectionChangedEventArgs args)
    {
        if (ScriptExpander is null) return;
        string? type = (TypeBox.SelectedItem as string)?.ToUpperInvariant();
        CustomTypePanel.Visibility = type == "CUSTOM" ? Visibility.Visible : Visibility.Collapsed;
        ScriptExpander.IsExpanded = type == "AUTO ASSEMBLER SCRIPT";
        if (type == "AUTO ASSEMBLER SCRIPT") EditorTabs.SelectedItem = ScriptTab;
        AddressBox.IsEnabled = type != "AUTO ASSEMBLER SCRIPT";
        OffsetsTab.IsEnabled = AddressBox.IsEnabled;
        LengthBox.IsEnabled = type is "STRING" or "UNICODE STRING" or "CODEPAGE STRING" or "ARRAY OF BYTE" or "ARRAY OF BYTES";
        BitStartBox.IsEnabled = BitLengthBox.IsEnabled = type == "BINARY";
        StringEncodingBox.IsEnabled = ZeroBox.IsEnabled = type is "STRING" or "UNICODE STRING" or "CODEPAGE STRING";
        StringCodePageBox.IsEnabled = StringEncodingBox.IsEnabled && StringEncodingBox.SelectedValue is StringEncodingKind.Custom;
        BinaryDisplayBox.IsEnabled = type == "BINARY";
        StringEncodingPanel.Visibility = EncodingHint.Visibility = ZeroBox.Visibility = StringEncodingBox.IsEnabled ? Visibility.Visible : Visibility.Collapsed;
        BitFieldsPanel.Visibility = BinaryDisplayBox.Visibility = type == "BINARY" ? Visibility.Visible : Visibility.Collapsed;
        HexBox.IsEnabled = SignedBox.IsEnabled = !StringEncodingBox.IsEnabled;
    }

    private void OnSave(object sender, RoutedEventArgs args)
    {
        if (TryApply()) DialogResult = true;
    }
    private void OnStringEncodingChanged(object sender, SelectionChangedEventArgs args)
    {
        if (StringCodePageBox is null || EncodingHint is null) return;
        StringCodePageBox.IsEnabled = StringEncodingBox.IsEnabled && StringEncodingBox.SelectedValue is StringEncodingKind.Custom;
        if (StringEncodingBox.SelectedValue is StringEncodingKind kind && kind != StringEncodingKind.Custom)
            StringCodePageBox.Text = StringEncodingCatalog.Resolve(kind, 936).CodePage.ToString(CultureInfo.InvariantCulture);
        EncodingHint.Text = StringEncodingBox.SelectedValue is StringEncodingKind.Utf8 or StringEncodingKind.Utf16 or StringEncodingKind.SystemAnsi
            ? "UTF-16 长度按 16 位单元，其他原生编码按字节。"
            : "此编码使用扩展元数据，原版 CE 不会读取；UTF-32 长度按 32 位单元，其他按对应编码单位。";
    }

    public bool TryApply()
    {
        try
        {
            if (!HotkeysGrid.CommitEdit(DataGridEditingUnit.Cell, true) || !HotkeysGrid.CommitEdit(DataGridEditingUnit.Row, true))
                throw new FormatException("请先修正热键表中的输入错误。 ");
            string type = (string)TypeBox.SelectedItem;
            Result.Description = DescriptionBox.Text;
            Result.IsGroup = type == "Group";
            if (!Result.IsGroup) Result.VariableType = type;
            Result.AddressExpression = AddressBox.Text.Trim();
            if (!OffsetsGrid.CommitEdit(DataGridEditingUnit.Cell, true) || !OffsetsGrid.CommitEdit(DataGridEditingUnit.Row, true))
                throw new FormatException("请先修正指针偏移表中的输入错误。");
            foreach (var offset in _offsets) offset.Validate();
            Result.SetOffsetDefinitions(_offsets);
            Result.IsHexadecimal = HexBox.IsChecked == true;
            if (_signedEdited) Result.IsSigned = SignedBox.IsChecked == true;
            Result.ShowAsBinary = BinaryDisplayBox.IsChecked == true;
            Result.ZeroTerminate = ZeroBox.IsChecked == true;
            if (Result.IsString)
            {
                var encodingKind = (StringEncodingKind)StringEncodingBox.SelectedValue;
                int custom = encodingKind == StringEncodingKind.Custom ? int.Parse(StringCodePageBox.Text, CultureInfo.InvariantCulture) : 936;
                int selectedPage = StringEncodingCatalog.Resolve(encodingKind, custom).CodePage;
                new MemoryStringFormat(selectedPage, Result.ZeroTerminate).ApplyTo(Result);
                if (encodingKind == StringEncodingKind.SystemAnsi)
                {
                    Result.StringCodePage = null;
                    Result.IsUnicode = false;
                    Result.UsesCodePage = true;
                }
                Result.Length = int.Parse(LengthBox.Text, CultureInfo.InvariantCulture);
            }
            if (type.ToUpperInvariant() is "ARRAY OF BYTE" or "ARRAY OF BYTES") Result.ByteLength = int.Parse(LengthBox.Text, CultureInfo.InvariantCulture);
            if (type.Equals("Binary", StringComparison.OrdinalIgnoreCase))
            {
                Result.BitStart = int.Parse(BitStartBox.Text, CultureInfo.InvariantCulture);
                Result.BitLength = int.Parse(BitLengthBox.Text, CultureInfo.InvariantCulture);
            }
            if (Result.IsScript) Result.Script = ScriptBox.Text;
            Result.SetOption("moActivateChildrenAsWell", ActivateChildrenBox.IsChecked == true);
            Result.SetOption("moDeactivateChildrenAsWell", DeactivateChildrenBox.IsChecked == true);
            Result.SetOption("moBindActivation", false);
            Result.SetOption("moRecursiveSetValue", RecursiveWriteBox.IsChecked == true);
            Result.SetOption("moHideChildren", HideChildrenBox.IsChecked == true && AlwaysHideBox.IsChecked != true);
            Result.SetOption("moAlwaysHideChildren", AlwaysHideBox.IsChecked == true);
            Result.SetOption("moManualExpandCollapse", ManualExpandBox.IsChecked == true);
            Result.SetOption("moAllowManualCollapseAndExpand", AllowManualExpandBox.IsChecked == true);
            Result.SetDropDown(DropDownBox.Text, DropDownReadOnlyBox.IsChecked == true,
                DropDownDescriptionOnlyBox.IsChecked == true, DropDownDisplayBox.IsChecked == true);
            Result.DropDownLink = DropDownLinkBox.Text.Trim();
            foreach (var hotkey in _hotkeys) hotkey.Validate();
            Result.SetHotkeys(_hotkeys);
            if (Result.IsCustom)
            {
                Result.CustomTypeName = CustomTypeNameBox.Text.Trim();
                if (Result.CustomTypeName.Length == 0) throw new FormatException("请输入自定义类型名称。");
            }
            else if (!Result.IsGroup && !Result.IsScript) _ = MemoryRecordValueCodec.ByteCount(Result);
            ErrorText.Text = string.Empty;
            return true;
        }
        catch (Exception exception) when (exception is FormatException or OverflowException or ArgumentException or NotSupportedException)
        {
            ErrorText.Text = exception.Message;
            return false;
        }
    }

    private void OnAddHotkey(object sender, RoutedEventArgs args) => _hotkeys.Add(new MemoryRecordHotkey
    {
        KeysText = "17 + 117", Action = MemoryRecordHotkeyAction.ToggleActivation, Description = "切换激活"
    });
    private void OnRemoveHotkey(object sender, RoutedEventArgs args)
    {
        if (HotkeysGrid.SelectedItem is MemoryRecordHotkey key) _hotkeys.Remove(key);
    }
    private void OnEditHotkeySound(object sender, RoutedEventArgs args)
    {
        if (HotkeysGrid.SelectedItem is not MemoryRecordHotkey key) { ErrorText.Text = "请先选择一个热键。"; return; }
        if (!HotkeysGrid.CommitEdit(DataGridEditingUnit.Cell, true) || !HotkeysGrid.CommitEdit(DataGridEditingUnit.Row, true)) return;
        HotkeySoundEditor dialog = new(key, _soundPreview) { Owner = this };
        if (dialog.ShowDialog() == true)
        {
            int index = _hotkeys.IndexOf(key);
            _hotkeys[index] = dialog.Result;
            HotkeysGrid.SelectedItem = dialog.Result;
        }
    }
    private void OnOpenOffsets(object sender, RoutedEventArgs args) => EditorTabs.SelectedItem = OffsetsTab;
    private void OnAddOffset(object sender, RoutedEventArgs args)
    {
        var offset = new MemoryRecordOffset();
        _offsets.Add(offset);
        OffsetsGrid.SelectedItem = offset;
    }
    private void OnRemoveOffset(object sender, RoutedEventArgs args)
    {
        if (OffsetsGrid.SelectedItem is MemoryRecordOffset offset) _offsets.Remove(offset);
    }
    private void OnMoveOffsetUp(object sender, RoutedEventArgs args) => MoveOffset(-1);
    private void OnMoveOffsetDown(object sender, RoutedEventArgs args) => MoveOffset(1);
    private void MoveOffset(int direction)
    {
        int index = OffsetsGrid.SelectedIndex;
        if (index >= 0 && index + direction >= 0 && index + direction < _offsets.Count) _offsets.Move(index, index + direction);
    }
}
