using System.Windows;
using System.Windows.Controls;
using DogeDebugger.Debugger.UserMode;

namespace DogeDebugger.UI.Views.Dialogs;

public partial class ExtendedRegisterEditor : Window
{
    private sealed record Choice(RegisterElementFormat Format, string Label);
    private RegisterElementFormat _format;
    private bool _ready;
    private string _lastFormattedText = string.Empty;
    public byte[] Bytes { get; private set; }
    public ExtendedRegisterEditor(ExtendedRegister register)
    {
        Bytes = register.Bytes.ToArray();
        InitializeComponent();
        Heading.Text = $"{register.Name} · {register.BitWidth} 位";
        List<Choice> formats = [new(RegisterElementFormat.Hexadecimal, "原始十六进制")];
        formats.Add(new(RegisterElementFormat.HexBytes, "Byte · 十六进制"));
        if (Bytes.Length % 2 == 0) formats.Add(new(RegisterElementFormat.HexWords, "Word · 十六进制"));
        if (Bytes.Length % 4 == 0) formats.Add(new(RegisterElementFormat.HexDwords, "Dword · 十六进制"));
        if (Bytes.Length % 8 == 0) formats.Add(new(RegisterElementFormat.HexQwords, "Qword · 十六进制"));
        if (Bytes.Length == 10) formats.Add(new(RegisterElementFormat.Float80, "x87 Float80"));
        if (Bytes.Length % 4 == 0) formats.AddRange([new(RegisterElementFormat.Float32, "Float32"), new(RegisterElementFormat.Signed32, "Int32"), new(RegisterElementFormat.Unsigned32, "UInt32")]);
        if (Bytes.Length % 8 == 0) formats.AddRange([new(RegisterElementFormat.Float64, "Float64"), new(RegisterElementFormat.Signed64, "Int64"), new(RegisterElementFormat.Unsigned64, "UInt64")]);
        FormatBox.ItemsSource = formats; FormatBox.SelectedValue = RegisterElementFormat.Hexadecimal;
        ValueBox.Text = register.HexValue;
        _lastFormattedText = ValueBox.Text;
        _ready = true;
    }
    private void OnFormatChanged(object sender, SelectionChangedEventArgs args)
    {
        if (!_ready) return;
        var next = (RegisterElementFormat)FormatBox.SelectedValue;
        try
        {
            byte[] parsed = ValueBox.Text == _lastFormattedText ? Bytes : ExtendedRegisterCodec.ParseEdit(ValueBox.Text, Bytes, _format);
            ValueBox.Text = ExtendedRegisterCodec.Format(parsed, next);
            _lastFormattedText = ValueBox.Text;
            _format = next; Bytes = parsed; ErrorText.Text = string.Empty;
        }
        catch (Exception exception) when (exception is FormatException or OverflowException or ArgumentException)
        {
            ErrorText.Text = exception.Message;
            _ready = false; FormatBox.SelectedValue = _format; _ready = true;
        }
    }
    public bool TryApply()
    {
        try
        {
            if (ValueBox.Text != _lastFormattedText) Bytes = ExtendedRegisterCodec.ParseEdit(ValueBox.Text, Bytes, _format);
            _lastFormattedText = ValueBox.Text;
            ErrorText.Text = string.Empty; return true;
        }
        catch (Exception exception) when (exception is FormatException or OverflowException or ArgumentException)
        { ErrorText.Text = exception.Message; return false; }
    }
    private void OnSave(object sender, RoutedEventArgs args) { if (TryApply()) DialogResult = true; }
}
