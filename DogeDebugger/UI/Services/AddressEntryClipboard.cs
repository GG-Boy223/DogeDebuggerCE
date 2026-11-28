using System.Windows;

namespace DogeDebugger.UI.Services;

public interface IAddressEntryClipboard
{
    string ReadText();
    void WriteText(string text);
}

public sealed class AddressEntryClipboard : IAddressEntryClipboard
{
    public string ReadText() => Clipboard.GetText(TextDataFormat.UnicodeText);
    public void WriteText(string text) => Clipboard.SetText(text, TextDataFormat.UnicodeText);
}
