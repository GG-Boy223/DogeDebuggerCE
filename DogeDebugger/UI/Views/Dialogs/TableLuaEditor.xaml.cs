using System.ComponentModel;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using System.Text;
using DogeDebugger.Core.Scripting;
using DogeDebugger.Debugger.Scripting;

namespace DogeDebugger.UI.Views.Dialogs;

public partial class TableLuaEditor : Window
{
    private readonly Func<string, CancellationToken, Task<LuaScriptExecutionResult>> _execute;
    private readonly Func<string, Task> _save;
    private CancellationTokenSource? _cancellation;
    private Task? _work;
    private bool _closing, _allowClose;
    private LuaOutputJournal? _journal;
    private DispatcherTimer? _outputTimer;
    private long _outputRevision = -1;
    public TableLuaEditor(string source, Func<string, CancellationToken, Task<LuaScriptExecutionResult>> execute, Func<string, Task> save)
    {
        _execute = execute; _save = save; InitializeComponent(); SourceBox.Text = source;
    }
    public void AttachOutput(LuaOutputJournal journal)
    {
        _outputTimer?.Stop(); _journal = journal; _outputRevision = -1;
        _outputTimer = new(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(150) };
        _outputTimer.Tick += (_, _) => RefreshOutput();
        Closed += (_, _) => _outputTimer?.Stop();
        RefreshOutput(); _outputTimer.Start();
    }
    public void RefreshOutput()
    {
        if (_journal is null) return;
        var snapshot = _journal.Read();
        if (snapshot.Revision == _outputRevision) return;
        _outputRevision = snapshot.Revision;
        StringBuilder text = new();
        if (snapshot.DroppedEntries > 0) text.AppendLine($"较早的 {snapshot.DroppedEntries} 条输出已截断或移出日志。");
        foreach (var entry in snapshot.Entries)
        {
            if (entry.IsError) text.Append("[错误] ");
            text.Append(entry.Text);
            if (!entry.Text.EndsWith('\n')) text.AppendLine();
        }
        OutputBox.Text = text.ToString(); OutputBox.ScrollToEnd();
    }
    public Task ExecuteScriptAsync()
    {
        if (_work is { IsCompleted: false }) return _work;
        return _work = ExecuteCoreAsync();
    }
    private async Task ExecuteCoreAsync()
    {
        _cancellation = new(); SetBusy(true); if (_journal is null) OutputBox.Clear(); StatusText.Text = "正在执行…";
        try
        {
            var result = await _execute(SourceBox.Text, _cancellation.Token);
            if (_journal is null) OutputBox.Text = result.OutputText + (result.Succeeded ? "" : Environment.NewLine + result.ErrorText);
            else RefreshOutput();
            StatusText.Text = result.Succeeded ? $"执行完成 · {result.Duration.TotalMilliseconds:N0} ms" : "执行未完成，详情见输出。";
        }
        catch (OperationCanceledException) { StatusText.Text = "执行已取消。"; }
        catch (Exception exception)
        {
            if (_journal is null) OutputBox.Text = exception.Message;
            else { _journal.Append(exception.Message, true); RefreshOutput(); }
            StatusText.Text = "执行失败。";
        }
        finally { _cancellation.Dispose(); _cancellation = null; SetBusy(false); }
    }
    public async Task SaveScriptAsync()
    {
        if (_work is { IsCompleted: false }) return;
        try { await _save(SourceBox.Text); StatusText.Text = "脚本已保存到当前表，导出 CT 时一并保存。"; }
        catch (Exception exception) { StatusText.Text = exception.Message; }
    }
    private void SetBusy(bool busy)
    {
        RunButton.IsEnabled = SaveButton.IsEnabled = CustomTypeExampleButton.IsEnabled = !busy;
        StopButton.IsEnabled = busy; SourceBox.IsReadOnly = busy;
    }
    private async void OnRun(object sender, RoutedEventArgs args) => await ExecuteScriptAsync();
    public void InsertCustomTypeExample()
    {
        if (_work is { IsCompleted: false }) return;
        SourceBox.AppendText("\n" + """
            -- 2-byte big-endian integer. Change the name before adding another type.
            registerCustomTypeLua('Big Endian 16', 2,
              function(b1, b2, address)
                return (b1 << 8) | b2
              end,
              function(value, address)
                return (value >> 8) & 255, value & 255
              end)
            print('Registered Big Endian 16; choose Custom in the address editor.')
            """ + "\n");
        SourceBox.CaretIndex = SourceBox.Text.Length; SourceBox.ScrollToEnd();
        StatusText.Text = "示例已插入。执行后，可在手动地址的自定义类型列表中选择。";
    }
    private void OnCustomTypeExample(object sender, RoutedEventArgs args) => InsertCustomTypeExample();
    private async void OnSave(object sender, RoutedEventArgs args) => await SaveScriptAsync();
    private void OnStop(object sender, RoutedEventArgs args) { _cancellation?.Cancel(); StatusText.Text = "正在停止…"; }
    private void OnClearOutput(object sender, RoutedEventArgs args)
    { if (_journal is not null) { _journal.Clear(); RefreshOutput(); } else OutputBox.Clear(); }
    private async void OnKeyDown(object sender, KeyEventArgs args)
    {
        if (args.Key == Key.F5) { args.Handled = true; await ExecuteScriptAsync(); }
        else if (args.Key == Key.S && Keyboard.Modifiers.HasFlag(ModifierKeys.Control)) { args.Handled = true; await SaveScriptAsync(); }
        else if (args.Key == Key.Escape) { args.Handled = true; Close(); }
    }
    private async void OnClosing(object? sender, CancelEventArgs args)
    {
        if (_allowClose || _work is not { IsCompleted: false } pending) return;
        args.Cancel = true;
        if (_closing) return;
        _closing = true; _cancellation?.Cancel();
        await pending; _allowClose = true; Close();
    }
}
