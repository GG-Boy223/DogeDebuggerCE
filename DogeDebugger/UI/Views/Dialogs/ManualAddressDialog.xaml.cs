using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using DogeDebugger.Core.Search;

namespace DogeDebugger.UI.Views.Dialogs;

public sealed class ManualPointerOffset(MemoryRecordOffset definition) : ObservableObject
{
    public MemoryRecordOffset Definition { get; } = definition;
    public string Expression
    {
        get => Definition.Expression;
        set { if (Definition.Expression != value) { Definition.Expression = value; OnPropertyChanged(); } }
    }
    private string _preview = "???";
    public string Preview { get => _preview; set => SetProperty(ref _preview, value); }
}

public partial class ManualAddressDialog : Window
{
    private sealed record TypeChoice(string Value, string Label);
    private readonly ObservableCollection<ManualPointerOffset> _offsets = [];
    private readonly Func<CheatTableEntry, CancellationToken, Task<AddressRecordPreview>> _preview;
    private readonly Func<MemoryRecordHotkey, bool, Task>? _soundPreview;
    private readonly DispatcherTimer _timer;
    private readonly CancellationTokenSource _closedToken = new();
    private readonly int _pointerSize;
    private bool _ready, _closed, _reading;
    private bool _signedEdited;
    private long _revision;
    private string _directAddress = "0";
    private ulong? _resolvedAddress;
    private string _lastType = "4 Bytes";
    public CheatTableEntry Result { get; private set; }

    public ManualAddressDialog(CheatTableEntry entry, Func<CheatTableEntry, CancellationToken, Task<AddressRecordPreview>> preview,
        bool editing = false, int pointerSize = 8, Func<MemoryRecordHotkey, bool, Task>? soundPreview = null,
        IReadOnlyList<MemoryCustomTypeInfo>? customTypes = null)
    {
        Result = entry.Clone(); _preview = preview; _pointerSize = pointerSize; _soundPreview = soundPreview;
        InitializeComponent();
        CustomTypeBox.ItemsSource = customTypes ?? [];
        MaxHeight = Math.Min(MaxHeight, Math.Max(340, SystemParameters.WorkArea.Height - 48));
        Title = editing ? "更改地址" : "手动添加地址";
        BitStartBox.ItemsSource = Enumerable.Range(0, 8);
        OffsetsList.ItemsSource = _offsets;
        _timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(350) };
        _timer.Tick += OnPreviewTick;
        ApplyDraft(entry);
        SignedBox.Checked += (_, _) => { if (_ready) _signedEdited = true; };
        SignedBox.Unchecked += (_, _) => { if (_ready) _signedEdited = true; };
        Loaded += (_, _) => { AddressBox.Focus(); AddressBox.SelectAll(); _timer.Start(); };
        Closed += (_, _) =>
        {
            _closed = true; _timer.Stop(); _closedToken.Cancel();
            if (!_reading) _closedToken.Dispose();
            foreach (var row in _offsets) row.PropertyChanged -= OnOffsetChanged;
        };
    }

    private void ApplyDraft(CheatTableEntry entry)
    {
        _ready = false;
        List<TypeChoice> types = [new("Binary", "二进制"), new("Byte", "字节"), new("2 Bytes", "2 字节"),
            new("4 Bytes", "4 字节"), new("8 Bytes", "8 字节"), new("Float", "单浮点数"), new("Double", "双浮点数"),
            new("String", "文本"), new("Array of byte", "字节数组"), new("Custom", "自定义类型")];
        string type = entry.IsString ? "String" : entry.VariableType;
        if (types.All(item => item.Value != type)) types.Add(new(type, type));
        TypeBox.ItemsSource = types; TypeBox.SelectedValue = type; _lastType = type;
        DescriptionBox.Text = entry.Description;
        AddressBox.Text = _directAddress = entry.AddressExpression;
        BaseAddressBox.Text = entry.AddressExpression;
        HexBox.IsChecked = entry.IsHexadecimal; SignedBox.IsChecked = entry.IsSigned;
        _signedEdited = false;
        LengthBox.Text = (type.StartsWith("Array", StringComparison.OrdinalIgnoreCase) ? entry.ByteLength : entry.Length).ToString(CultureInfo.InvariantCulture);
        UnicodeBox.IsChecked = entry.IsUnicode; CodePageBox.IsChecked = entry.UsesCodePage;
        BitStartBox.SelectedItem = entry.BitStart; BitLengthBox.Text = entry.BitLength.ToString(CultureInfo.InvariantCulture);
        BinaryDisplayBox.IsChecked = entry.ShowAsBinary;
        CustomTypeBox.Text = entry.CustomTypeName;
        foreach (var row in _offsets) row.PropertyChanged -= OnOffsetChanged;
        _offsets.Clear();
        foreach (var offset in entry.OffsetDefinitions) InsertOffset(_offsets.Count, offset);
        PointerBox.IsChecked = _offsets.Count != 0;
        _ready = true;
        SetPointerVisibility(); SetTypeVisibility(); InvalidatePreview();
    }

    private void InsertOffset(int index, MemoryRecordOffset definition)
    {
        ManualPointerOffset row = new(definition);
        row.PropertyChanged += OnOffsetChanged;
        _offsets.Insert(index, row);
    }
    private void OnOffsetChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(ManualPointerOffset.Expression)) InvalidatePreview();
    }
    private void OnInputChanged(object sender, RoutedEventArgs args) { if (_ready) InvalidatePreview(); }
    private void InvalidatePreview()
    {
        _revision++; _resolvedAddress = null;
        ValuePreview.Text = "= ???"; ValuePreview.ToolTip = null;
        PreviewError.Visibility = Visibility.Collapsed;
        foreach (var row in _offsets) row.Preview = "???";
        if (PointerBox.IsChecked == true)
        {
            bool ready = _ready; _ready = false; AddressBox.Text = "???"; _ready = ready;
        }
    }
    private void OnTypeChanged(object sender, SelectionChangedEventArgs args)
    {
        if (!_ready) return;
        string type = (string)TypeBox.SelectedValue;
        if (_lastType == "String" && int.TryParse(LengthBox.Text, out int textLength)) Result.Length = textLength;
        if (_lastType.StartsWith("Array", StringComparison.OrdinalIgnoreCase) && int.TryParse(LengthBox.Text, out int byteLength)) Result.ByteLength = byteLength;
        _lastType = type;
        if (type == "String") LengthBox.Text = Result.Length.ToString(CultureInfo.InvariantCulture);
        if (type.StartsWith("Array", StringComparison.OrdinalIgnoreCase)) LengthBox.Text = Result.ByteLength.ToString(CultureInfo.InvariantCulture);
        SetTypeVisibility(); InvalidatePreview();
    }
    private void SetTypeVisibility()
    {
        string type = (string)TypeBox.SelectedValue;
        bool text = type == "String", binary = type == "Binary";
        LengthPanel.Visibility = text || type.StartsWith("Array", StringComparison.OrdinalIgnoreCase) ? Visibility.Visible : Visibility.Collapsed;
        UnicodeBox.Visibility = CodePageBox.Visibility = text ? Visibility.Visible : Visibility.Collapsed;
        NumericOptions.Visibility = text || binary ? Visibility.Collapsed : Visibility.Visible;
        SignedBox.Visibility = type is "Byte" or "2 Bytes" or "4 Bytes" or "8 Bytes" or "Custom" ? Visibility.Visible : Visibility.Collapsed;
        CustomTypePanel.Visibility = type == "Custom" ? Visibility.Visible : Visibility.Collapsed;
        BinaryPanel.Visibility = binary ? Visibility.Visible : Visibility.Collapsed;
        EncodingNote.Visibility = text && Result.StringCodePage.HasValue ? Visibility.Visible : Visibility.Collapsed;
        if (EncodingNote.Visibility == Visibility.Visible) EncodingNote.Text = $"编码：{MemoryStringFormat.FromEntry(Result).DisplayName} · 可在高级设置中更改";
    }
    private void OnEncodingChanged(object sender, RoutedEventArgs args)
    {
        if (!_ready) return;
        _ready = false;
        if (ReferenceEquals(sender, UnicodeBox) && UnicodeBox.IsChecked == true) CodePageBox.IsChecked = false;
        if (ReferenceEquals(sender, CodePageBox) && CodePageBox.IsChecked == true) UnicodeBox.IsChecked = false;
        Result.StringCodePage = null;
        _ready = true; SetTypeVisibility(); InvalidatePreview();
    }
    private void OnPointerChanged(object sender, RoutedEventArgs args)
    {
        if (!_ready) return;
        _ready = false;
        if (PointerBox.IsChecked == true)
        {
            _directAddress = AddressBox.Text;
            BaseAddressBox.Text = _directAddress;
            if (_offsets.Count == 0) InsertOffset(0, new());
        }
        else AddressBox.Text = _resolvedAddress?.ToString("X", CultureInfo.InvariantCulture) ?? _directAddress;
        SetPointerVisibility(); _ready = true; InvalidatePreview();
    }
    private void SetPointerVisibility()
    {
        bool pointer = PointerBox.IsChecked == true;
        PointerPanel.Visibility = pointer ? Visibility.Visible : Visibility.Collapsed;
        AddressBox.IsReadOnly = pointer;
    }
    private void OnAddOffset(object sender, RoutedEventArgs args)
    {
        if (_offsets.Count >= 128) { ErrorText.Text = "指针链最多支持 128 级偏移。"; return; }
        InsertOffset(Keyboard.Modifiers.HasFlag(ModifierKeys.Control) ? _offsets.Count : 0, new());
        InvalidatePreview();
    }
    private void OnRemoveOffset(object sender, RoutedEventArgs args)
    {
        if (_offsets.Count == 0) return;
        int index = Keyboard.Modifiers.HasFlag(ModifierKeys.Control) ? _offsets.Count - 1 : 0;
        _offsets[index].PropertyChanged -= OnOffsetChanged;
        _offsets.RemoveAt(index);
        if (_offsets.Count == 0) PointerBox.IsChecked = false;
        else InvalidatePreview();
    }
    private void OnDecreaseOffset(object sender, RoutedEventArgs args) => AdjustOffset(sender, -1);
    private void OnIncreaseOffset(object sender, RoutedEventArgs args) => AdjustOffset(sender, 1);
    private void AdjustOffset(object sender, int direction)
    {
        if (sender is not FrameworkElement { DataContext: ManualPointerOffset row }) return;
        string text = row.Expression.Trim();
        bool negative = text.StartsWith('-');
        string digits = text.TrimStart('+', '-');
        if (digits.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) digits = digits[2..];
        else if (digits.StartsWith('$')) digits = digits[1..];
        if (!uint.TryParse(digits, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint raw))
        { ErrorText.Text = "加减按钮用于十六进制偏移；表达式可直接在输入框中编辑。"; return; }
        int step = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) ? 1 : Keyboard.Modifiers.HasFlag(ModifierKeys.Control)
            ? _pointerSize == 8 ? 4 : 8 : _offsets.IndexOf(row) == 0 ? 4 : _pointerSize;
        int value = unchecked((negative ? -(int)raw : (int)raw) + direction * step);
        row.Expression = value < 0 ? "-" + (-(long)value).ToString("X", CultureInfo.InvariantCulture) : value.ToString("X", CultureInfo.InvariantCulture);
        ErrorText.Text = string.Empty;
    }

    private CheatTableEntry ReadDraft()
    {
        CheatTableEntry draft = Result.Clone();
        draft.Description = DescriptionBox.Text;
        draft.VariableType = (string)TypeBox.SelectedValue;
        draft.AddressExpression = (PointerBox.IsChecked == true ? BaseAddressBox.Text : AddressBox.Text).Trim();
        if (draft.AddressExpression.Length == 0) throw new FormatException("请填写地址。符号或模块尚未加载时，也可以先保存。 ");
        if (draft.AddressExpression.Contains('\0')) throw new FormatException("地址不能包含 NUL 字符。");
        draft.SetOffsetDefinitions(PointerBox.IsChecked == true ? _offsets.Select(row => row.Definition) : []);
        foreach (var offset in draft.OffsetDefinitions) offset.Validate();
        draft.IsHexadecimal = HexBox.IsChecked == true;
        if (_signedEdited) draft.IsSigned = SignedBox.IsChecked == true;
        if (draft.IsString)
        {
            draft.Length = ReadCount(LengthBox.Text, "文本长度", allowZero: true);
            draft.IsUnicode = UnicodeBox.IsChecked == true; draft.UsesCodePage = CodePageBox.IsChecked == true;
        }
        if (draft.VariableType.StartsWith("Array", StringComparison.OrdinalIgnoreCase)) draft.ByteLength = ReadCount(LengthBox.Text, "字节数", allowZero: true);
        if (draft.VariableType == "Binary")
        {
            draft.BitStart = BitStartBox.SelectedItem is int start ? start : throw new FormatException("起始位必须为 0–7。");
            draft.BitLength = ReadCount(BitLengthBox.Text, "位数", allowZero: false);
            draft.ShowAsBinary = BinaryDisplayBox.IsChecked == true;
        }
        if (draft.IsCustom)
        {
            draft.CustomTypeName = CustomTypeBox.Text.Trim();
            if (draft.CustomTypeName.Length == 0) throw new FormatException("请选择或填写自定义类型名称。");
        }
        else _ = MemoryRecordValueCodec.ByteCount(draft);
        return draft;
    }
    private static int ReadCount(string text, string field, bool allowZero)
    {
        if (!int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int value) || value < (allowZero ? 0 : 1))
            throw new FormatException($"{field}必须填写{(allowZero ? "非负" : "正")}整数。");
        return value;
    }
    public bool TryApply()
    {
        try { Result = ReadDraft(); ErrorText.Text = string.Empty; return true; }
        catch (Exception exception) when (exception is FormatException or OverflowException or ArgumentException or NotSupportedException)
        { ErrorText.Text = exception.Message; return false; }
    }
    public async Task RefreshPreviewAsync()
    {
        if (!_ready || _closed || _reading) return;
        long revision = _revision;
        _reading = true;
        try
        {
            AddressRecordPreview result = await _preview(ReadDraft(), _closedToken.Token);
            if (_closed || revision != _revision) return;
            _ready = false;
            _resolvedAddress = result.Address;
            if (PointerBox.IsChecked == true) AddressBox.Text = result.Address?.ToString("X", CultureInfo.InvariantCulture) ?? "???";
            ValuePreview.Text = "= " + result.Value; ValuePreview.ToolTip = result.Value;
            foreach (var step in result.Steps)
                if (step.OffsetIndex >= 0 && step.OffsetIndex < _offsets.Count)
                    _offsets[step.OffsetIndex].Preview = step.Error is not null ? $"[{step.PointerAddress:X}] → ???"
                        : $"[{step.PointerAddress:X}] → {step.PointerValue:X} → {step.Address:X}";
            PreviewError.Text = result.Error ?? string.Empty;
            PreviewError.Visibility = result.Error is null ? Visibility.Collapsed : Visibility.Visible;
        }
        catch (OperationCanceledException) when (_closedToken.IsCancellationRequested) { }
        catch (Exception exception)
        {
            if (!_closed && revision == _revision) { PreviewError.Text = exception.Message; PreviewError.Visibility = Visibility.Visible; }
        }
        finally { _ready = true; _reading = false; if (_closed) _closedToken.Dispose(); }
    }
    private async void OnPreviewTick(object? sender, EventArgs args) => await RefreshPreviewAsync();
    private void OnSave(object sender, RoutedEventArgs args) { if (TryApply()) DialogResult = true; }
    private void OnAdvanced(object sender, RoutedEventArgs args)
    {
        if (!TryApply()) return;
        AddressRecordEditor editor = new(Result, _soundPreview) { Owner = this };
        if (editor.ShowDialog() != true) return;
        Result = editor.Result;
        if (Result.IsGroup || Result.IsScript) DialogResult = true;
        else ApplyDraft(Result);
    }
}
