using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using DogeDebugger.Debugger.UserMode;

namespace DogeDebugger.UI.ViewModels.Panels;

public sealed record ExtendedRegisterRow(ExtendedRegister Register, bool IsChanged)
{
    public uint ThreadId { get; init; }
    public long PauseId { get; init; }
    public string Name => Register.Name;
    public string HexValue => Register.HexValue;
    public string Kind => Register.Kind;
    public int BitWidth => Register.BitWidth;
    public string Lanes => Register.Group == 1 ? Register.Format(RegisterElementFormat.Float80)
        : Register.Group is >= 2 and <= 4 ? Register.Float32Text : string.Empty;
}
public partial class ExtendedRegistersViewModel(UserModeDebugger debugger) : ObservableObject
{
    private readonly Dictionary<string, byte[]> _previous = new(StringComparer.OrdinalIgnoreCase);
    private IReadOnlyList<ExtendedRegisterRow> _all = [];
    private uint _threadId;
    public ObservableCollection<ExtendedRegisterRow> Registers { get; } = [];
    public IReadOnlyList<string> Groups { get; } = ["全部", "控制", "x87", "SSE", "AVX", "AVX-512", "掩码"];
    [ObservableProperty] private string _selectedGroup = "全部";
    [ObservableProperty] private string _statusText = "暂停后读取扩展寄存器。";
    [ObservableProperty] private ExtendedRegisterRow? _selectedRegister;

    public void Refresh() => RefreshCore();

    private bool RefreshCore()
    {
        var snapshot = debugger.GetExtendedRegisters();
        if (snapshot.Error is not null) { Clear(); StatusText = snapshot.Error; return false; }
        if (_threadId != snapshot.ThreadId) _previous.Clear();
        _threadId = snapshot.ThreadId;
        _all = snapshot.Registers.Select(register => new ExtendedRegisterRow(register,
            _previous.TryGetValue(register.Name, out byte[]? old) && !old.AsSpan().SequenceEqual(register.Bytes.AsSpan()))
            { ThreadId = snapshot.ThreadId, PauseId = snapshot.PauseId }).ToArray();
        _previous.Clear();
        foreach (var row in _all) _previous[row.Name] = row.Register.Bytes.ToArray();
        ApplyFilter();
        StatusText = snapshot.Warning ?? $"{snapshot.Registers.Count} 个寄存器 · XSTATE 0x{snapshot.EnabledFeatures:X} · 低位元素在前";
        return true;
    }
    public bool Write(ExtendedRegisterRow row, byte[] bytes)
    {
        if (!debugger.SetExtendedRegisterValue(row.ThreadId, row.PauseId, row.Name, bytes, out string? error)) { StatusText = error ?? "寄存器写入失败。"; return false; }
        if (!RefreshCore()) { StatusText = $"{row.Name} 已写入，但重新读取失败：{StatusText}"; return false; }
        StatusText = $"{row.Name} 已写入并重新读取。";
        return true;
    }
    public void Clear()
    {
        Invalidate(); _previous.Clear(); _threadId = 0;
    }
    public void Invalidate()
    {
        // Running values cannot be edited, but the last stop remains the
        // comparison baseline until the thread or target changes.
        Registers.Clear(); _all = []; SelectedRegister = null;
        StatusText = "暂停后读取扩展寄存器。";
    }
    partial void OnSelectedGroupChanged(string value) => ApplyFilter();
    private void ApplyFilter()
    {
        string? selected = SelectedRegister?.Name;
        Registers.Clear();
        foreach (var row in _all.Where(row => SelectedGroup == "全部" || row.Kind == SelectedGroup)) Registers.Add(row);
        SelectedRegister = Registers.FirstOrDefault(row => row.Name == selected);
    }
}
