using System.IO;
using System.Windows;
using DogeDebugger.Core.Search;
using Microsoft.Win32;

namespace DogeDebugger.UI.Views.Dialogs;

public partial class TableFilesWindow : Window
{
    private bool _busy;
    private sealed record Row(string Name, string Encoding, int StoredLength, string Persistence);
    public CheatTableDocument Result { get; }
    public TableFilesWindow(CheatTableDocument document)
    {
        Result = document.Clone();
        InitializeComponent();
        RefreshRows();
    }
    private void RefreshRows() => FilesGrid.ItemsSource = Result.Files.Select(file => new Row(file.Name, file.Encoding, file.ToXml().Value.Length, file.DoNotSave ? "仅本次使用" : "随 CT 保存")).ToArray();
    public void AddFile(string name, byte[] bytes, bool replace = false) { Result.PutFile(name, bytes, replace); RefreshRows(); }
    public byte[] ExportFile(string name) => Result.ReadFile(name);
    public void RemoveFile(string name) { Result.RemoveFile(name); RefreshRows(); }
    private async Task ImportAsync(bool replace)
    {
        if (_busy) return;
        string? selected = (FilesGrid.SelectedItem as Row)?.Name;
        if (replace && selected is null) { ErrorText.Text = "请选择要替换的文件。"; return; }
        OpenFileDialog dialog = new() { Title = replace ? "替换表内文件" : "添加表内文件", Filter = "所有文件 (*.*)|*.*", CheckFileExists = true };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            _busy = true;
            IsEnabled = false;
            if (new FileInfo(dialog.FileName).Length > CheatTableFileCodec.MaximumFileBytes) throw new InvalidDataException("文件超过 64 MiB 上限。");
            byte[] bytes = await File.ReadAllBytesAsync(dialog.FileName);
            string name = replace ? selected! : Path.GetFileName(dialog.FileName);
            await Task.Run(() => Result.PutFile(name, bytes, replace));
            RefreshRows(); ErrorText.Text = string.Empty;
        }
        catch (Exception exception) { ErrorText.Text = exception.Message; }
        finally { _busy = false; IsEnabled = true; }
    }
    private async void OnAdd(object sender, RoutedEventArgs args) => await ImportAsync(false);
    private async void OnReplace(object sender, RoutedEventArgs args) => await ImportAsync(true);
    private async void OnExport(object sender, RoutedEventArgs args)
    {
        if (FilesGrid.SelectedItem is not Row row) return;
        SaveFileDialog dialog = new() { Title = "导出表内文件", FileName = Path.GetFileName(row.Name), Filter = "所有文件 (*.*)|*.*" };
        if (dialog.ShowDialog(this) != true) return;
        string temporary = dialog.FileName + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            byte[] bytes = await Task.Run(() => ExportFile(row.Name));
            await File.WriteAllBytesAsync(temporary, bytes);
            File.Move(temporary, dialog.FileName, overwrite: true);
            ErrorText.Text = string.Empty;
        }
        catch (Exception exception) { ErrorText.Text = exception.Message; }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
    private void OnRemove(object sender, RoutedEventArgs args) { if (FilesGrid.SelectedItem is Row row) RemoveFile(row.Name); }
    private void OnSave(object sender, RoutedEventArgs args) { if (!_busy) DialogResult = true; }
}
