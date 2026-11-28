using System.Windows;
using DogeDebugger.Core.Search;

namespace DogeDebugger.UI.Views.Dialogs;

public partial class HotkeySoundEditor : Window
{
    private sealed record ModeChoice(MemoryRecordSoundMode Value, string Label);
    private readonly Func<MemoryRecordHotkey, bool, Task>? _preview;
    public MemoryRecordHotkey Result { get; }
    public HotkeySoundEditor(MemoryRecordHotkey key, Func<MemoryRecordHotkey, bool, Task>? preview = null)
    {
        Result = new MemoryRecordHotkey(key.ToXml());
        _preview = preview;
        InitializeComponent();
        ModeChoice[] choices = [new(MemoryRecordSoundMode.TableFile, "表内 WAV 文件"), new(MemoryRecordSoundMode.Speech, "默认语音朗读"), new(MemoryRecordSoundMode.EnglishSpeech, "英语朗读")];
        ActivateMode.ItemsSource = choices; DeactivateMode.ItemsSource = choices;
        ActivateMode.SelectedValue = Result.ActivateSoundMode; DeactivateMode.SelectedValue = Result.DeactivateSoundMode;
        ActivateText.Text = Result.ActivateSound; DeactivateText.Text = Result.DeactivateSound;
        PreviewActivate.IsEnabled = PreviewDeactivate.IsEnabled = preview is not null;
    }
    public bool TryApply()
    {
        if (ActivateText.Text.Length > 32768 || DeactivateText.Text.Length > 32768 || ActivateText.Text.Contains('\0') || DeactivateText.Text.Contains('\0'))
        { ErrorText.Text = "声音文本最多 32768 个字符，不能包含 NUL。"; return false; }
        Result.ActivateSound = ActivateText.Text;
        Result.DeactivateSound = DeactivateText.Text;
        Result.ActivateSoundMode = (MemoryRecordSoundMode)ActivateMode.SelectedValue;
        Result.DeactivateSoundMode = (MemoryRecordSoundMode)DeactivateMode.SelectedValue;
        ErrorText.Text = string.Empty;
        return true;
    }
    private void OnSave(object sender, RoutedEventArgs args) { if (TryApply()) DialogResult = true; }
    private async Task PreviewAsync(bool active)
    {
        if (!TryApply() || _preview is null) return;
        try { await _preview(Result, active); }
        catch (Exception exception) { ErrorText.Text = exception.Message; }
    }
    private async void OnPreviewActivate(object sender, RoutedEventArgs args) => await PreviewAsync(true);
    private async void OnPreviewDeactivate(object sender, RoutedEventArgs args) => await PreviewAsync(false);
}
