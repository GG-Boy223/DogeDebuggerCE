using DogeDebugger.Core.Search;
using DogeDebugger.UI.Services;

namespace DogeDebugger.UI.ViewModels.Panels;

public partial class MemorySearchViewModel
{
    private readonly IAddressEntryClipboard _entryClipboard;
    public async Task CopySelectedEntriesAsync(bool cut = false)
    {
        var entries = SelectedAddressRows.Select(row => row.Entry).ToArray();
        await FlushAddressSelectionAsync();
        try
        {
            var transfer = await _addressTable.PrepareEntryCopyAsync(entries);
            _entryClipboard.WriteText(transfer.Xml);
            if (cut) ApplyBatchResult(await _addressTable.CutEntriesAsync(transfer), "剪切");
            else StatusText = $"已复制 {transfer.EntryCount} 个条目（含子项）。";
        }
        catch (Exception exception)
        {
            if (cut && !_addressTableDisposed) ApplyTableSnapshot(await _addressTable.ReadValuesAsync());
            StatusText = exception.Message;
        }
    }
    public string ReadEntryClipboard() => _entryClipboard.ReadText();
    public async Task PasteEntriesAsync(bool asChild = false, AddressEntryPasteOptions? options = null, string? capturedText = null)
    {
        var target = (SelectedSavedAddress as SavedAddressRow)?.Entry;
        await PasteEntryTextAsync(capturedText, target, asChild ? AddressEntryPlacement.Child : AddressEntryPlacement.After, options);
    }
    public async Task PasteEntryTextAsync(string? capturedText, CheatTableEntry? target, AddressEntryPlacement placement,
        AddressEntryPasteOptions? options = null)
    {
        await FlushAddressSelectionAsync();
        try
        {
            string xml = capturedText ?? _entryClipboard.ReadText();
            ApplyTableSnapshot(await _addressTable.PasteEntriesAsync(xml, target, placement, options));
            StatusText = $"已粘贴 {SelectedAddressCount} 个根条目，子项与设置一并保留。";
        }
        catch (Exception exception) { StatusText = exception.Message; }
    }
    public async Task MoveAddressEntriesAsync(IEnumerable<CheatTableEntry> entries, CheatTableEntry? target, AddressEntryPlacement placement)
    {
        var moved = entries.ToArray();
        await FlushAddressSelectionAsync();
        try { ApplyTableSnapshot(await _addressTable.MoveEntriesAsync(moved, target, placement)); StatusText = "条目顺序与层级已更新。"; }
        catch (Exception exception) { StatusText = exception.Message; }
    }
}
