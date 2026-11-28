using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DogeDebugger.Debugger.Session;
using DogeDebugger.Core.Settings;

namespace DogeDebugger.UI.ViewModels.Panels;

public partial class MemorySearchWorkspaceViewModel : ObservableObject
{
    private readonly DebuggerSession _session;
    private readonly Action<ulong> _navigateToAddress;
    private readonly SettingsStore? _settings;
    private int _nextTabNumber = 2;

    [ObservableProperty]
    private MemorySearchViewModel _activeTab = null!;

    public MemorySearchWorkspaceViewModel(
        DebuggerSession session,
        Action<ulong> navigateToAddress)
        : this(session, navigateToAddress, null) { }

    public MemorySearchWorkspaceViewModel(DebuggerSession session, Action<ulong> navigateToAddress, SettingsStore? settings)
    {
        _session = session;
        _navigateToAddress = navigateToAddress;
        _settings = settings;

        MemorySearchViewModel firstTab = CreateTab(1);
        Tabs.Add(firstTab);
        ActiveTab = firstTab;
    }

    public ObservableCollection<MemorySearchViewModel> Tabs { get; } = [];

    public bool IsTabStripVisible => Tabs.Count > 1;

    [RelayCommand]
    private void NewTab()
    {
        MemorySearchViewModel tab = CreateTab(_nextTabNumber++);
        tab.CopyOptionsFrom(ActiveTab);
        Tabs.Add(tab);
        ActiveTab = tab;
        OnPropertyChanged(nameof(IsTabStripVisible));
    }

    [RelayCommand]
    private async Task CloseTabAsync(MemorySearchViewModel? tab)
    {
        if (tab is null || Tabs.Count <= 1)
        {
            return;
        }

        int index = Tabs.IndexOf(tab);
        if (index < 0)
        {
            return;
        }

        try { await tab.DisposeAddressTableAsync(); }
        catch (Exception exception) { tab.StatusText = exception.Message; return; }
        Tabs.RemoveAt(index);
        if (ReferenceEquals(ActiveTab, tab))
        {
            ActiveTab = Tabs[Math.Clamp(index, 0, Tabs.Count - 1)];
        }

        OnPropertyChanged(nameof(IsTabStripVisible));
    }

    public void ResetAll()
    {
        foreach (MemorySearchViewModel tab in Tabs)
        {
            tab.ResetScanCommand.Execute(null);
        }
    }

    public async Task CloseAddressTablesAsync()
    {
        foreach (var tab in Tabs) await tab.DisposeAddressTableAsync();
    }

    public void RefreshTargetState()
    {
        foreach (MemorySearchViewModel tab in Tabs)
        {
            tab.RefreshTargetState();
        }
    }

    private MemorySearchViewModel CreateTab(int number)
    {
        return new MemorySearchViewModel(_session, _navigateToAddress, _settings)
        {
            Title = $"搜索 {number}"
        };
    }
}
