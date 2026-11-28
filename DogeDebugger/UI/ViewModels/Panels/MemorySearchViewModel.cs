using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DogeDebugger.Core.Modules;
using DogeDebugger.Core.Search;
using DogeDebugger.Core.Settings;
using DogeDebugger.Core.Shortcuts;
using DogeDebugger.Debugger.Session;
using Microsoft.Win32;

namespace DogeDebugger.UI.ViewModels.Panels;

public partial class MemorySearchViewModel : ObservableObject
{
    private const string AllModulesDisplay = "[全部模块]";

    private readonly DebuggerSession _session;
    private readonly Action<ulong> _navigateToAddress;
    private CancellationTokenSource? _scanCancellation;
    private MemoryValueMatch[]? _undoSnapshot;
    private bool _undoHasSearched, _undoTruncated;
    private long _scanGeneration;
    private readonly DispatcherTimer _savedAddressRefreshTimer;
    private readonly AddressTableRuntime _addressTable;
    private readonly HotkeyFeedbackPlayer _hotkeyFeedback = new();
    private readonly SettingsStore? _tableSettings;
    private bool _addressTableDisposed;
    private readonly Dictionary<CheatTableEntry, SavedAddressRow> _tableRows = [];
    private bool _refreshingAddressTable;
    private bool _byteArrayOptionsSaved;
    private bool _savedIncludeMappedMemory;
    private bool? _savedWritable;
    private bool? _savedExecutable;
    private bool? _savedCopyOnWrite;

    [ObservableProperty]
    private ScanTypeOption _selectedScanType;

    [ObservableProperty]
    private ValueTypeOption _selectedValueType;

    [ObservableProperty]
    private string _searchValue = string.Empty;

    [ObservableProperty]
    private string _searchValueSecondary = string.Empty;

    [ObservableProperty]
    private bool _isHexValue;

    [ObservableProperty]
    private StringEncodingOption _selectedStringEncoding;

    [ObservableProperty]
    private int _customCodePage = 936;

    [ObservableProperty]
    private bool _includeAddressListStrings;

    [ObservableProperty]
    private bool _zeroTerminate;

    [ObservableProperty]
    private bool _ignoreCase;

    [ObservableProperty]
    private int _bitStart;

    [ObservableProperty]
    private int _bitLength;

    [ObservableProperty]
    private string _startAddress = "0";

    [ObservableProperty]
    private string _endAddress = "7FFFFFFFFFFF";

    [ObservableProperty]
    private bool _searchPrivateMemory = true;

    [ObservableProperty]
    private bool _searchImageMemory = true;

    [ObservableProperty]
    private bool _searchMappedMemory;

    [ObservableProperty]
    private bool? _isWritable = true;

    [ObservableProperty]
    private bool? _isExecutable;

    [ObservableProperty]
    private bool? _isCopyOnWrite;

    [ObservableProperty]
    private bool _includeMappedMemory;

    [ObservableProperty]
    private bool _isFastScanEnabled = true;

    [ObservableProperty]
    private int _fastScanAlignmentValue = 4;

    [ObservableProperty]
    private bool _isFastScanAligned = true;

    [ObservableProperty]
    private bool _isFastScanEnding;

    [ObservableProperty]
    private bool _pauseWhileScanning;

    [ObservableProperty]
    private string _selectedModule = AllModulesDisplay;

    [ObservableProperty]
    private bool _isScanning;

    [ObservableProperty]
    private bool _hasSearched;

    [ObservableProperty]
    private bool _isNextScanAvailable;

    [ObservableProperty]
    private bool _isResultTruncated;

    [ObservableProperty]
    private long _resultCount;

    [ObservableProperty]
    private string _statusText = "就绪";

    [ObservableProperty]
    private string _title = "搜索 1";

    [ObservableProperty]
    private MemoryValueMatch? _selectedResult;

    [ObservableProperty]
    private object? _selectedSavedAddress;

    public MemorySearchViewModel(DebuggerSession session, Action<ulong> navigateToAddress)
        : this(session, navigateToAddress, null) { }

    public MemorySearchViewModel(DebuggerSession session, Action<ulong> navigateToAddress, SettingsStore? settings)
        : this(session, navigateToAddress, settings, new DogeDebugger.UI.Services.AddressEntryClipboard()) { }

    public MemorySearchViewModel(DebuggerSession session, Action<ulong> navigateToAddress, SettingsStore? settings,
        DogeDebugger.UI.Services.IAddressEntryClipboard entryClipboard)
    {
        _entryClipboard = entryClipboard;
        _session = session;
        _tableSettings = settings;
        _addressTable = new AddressTableRuntime(session.Target, TimeSpan.FromMilliseconds(settings?.Current.ValueLockIntervalMs ?? 10), settings?.Current.ShowValuesAsSigned ?? false);
        _addressTable.HotkeyFeedback += OnHotkeyFeedback;
        _session.TargetClosing += PrepareAddressTableForTargetCloseAsync;
        _navigateToAddress = navigateToAddress;
        _selectedScanType = ScanTypes[0];
        _selectedValueType = ValueTypes[2];
        _selectedStringEncoding = StringEncodingOptions[0];
        ApplyScanTypePreferences(settings?.Current.ScanAllTypes ?? new());
        ModuleList.Add(AllModulesDisplay);
        _savedAddressRefreshTimer = new DispatcherTimer(
            TimeSpan.FromMilliseconds(settings?.Current.SavedAddressRefreshIntervalMs ?? 100),
            DispatcherPriority.Background,
            (_, _) => RefreshSavedAddressValues(),
            Dispatcher.CurrentDispatcher);
        _savedAddressRefreshTimer.Start();
        if (settings is not null) settings.Changed += OnAddressTableSettingsChanged;
    }

    public IReadOnlyList<ScanTypeOption> ScanTypes { get; } =
    [
        new("精确数值", MemoryScanType.ExactValue),
        new("大于...", MemoryScanType.BiggerThan),
        new("小于...", MemoryScanType.SmallerThan),
        new("介于...", MemoryScanType.ValueBetween),
        new("未知初始值", MemoryScanType.UnknownInitialValue),
        new("增大的值", MemoryScanType.IncreasedValue),
        new("减小的值", MemoryScanType.DecreasedValue),
        new("变化的值", MemoryScanType.ChangedValue),
        new("未变化的值", MemoryScanType.UnchangedValue),
        new("增大了...", MemoryScanType.IncreasedValueBy),
        new("减小了...", MemoryScanType.DecreasedValueBy)
    ];

    public IReadOnlyList<ValueTypeOption> ValueTypes { get; } =
    [
        new("单字节", MemoryValueKind.Byte),
        new("双字节", MemoryValueKind.Int16),
        new("四字节", MemoryValueKind.Int32),
        new("八字节", MemoryValueKind.Int64),
        new("浮点数", MemoryValueKind.Single),
        new("双精度浮点", MemoryValueKind.Double),
        new("字符串", MemoryValueKind.Utf8String),
        new("字节数组 (特征码/AOB)", MemoryValueKind.ByteArray),
        new("全部类型", MemoryValueKind.AllTypes),
        new("分组", MemoryValueKind.Grouped),
        new("二进制（位扫描）", MemoryValueKind.Binary),
        new("自定义类型", MemoryValueKind.Custom)
    ];

    public IReadOnlyList<StringEncodingOption> StringEncodingOptions => StringEncodingCatalog.Options;
    public string ResultStringEncodingText => Results.FirstOrDefault()?.StringFormat is { } format
        ? $"当前结果：{format.DisplayName} · {(format.ZeroTerminate ? "包含零终止符" : "固定字节长度")}" : string.Empty;

    public ObservableCollection<MemoryValueMatch> Results { get; } = [];

    public ObservableCollection<object> SavedAddresses { get; } = [];

    public ObservableCollection<string> ModuleList { get; } = [];

    public Visibility ProcessOverlayVisibility =>
        _session.Target.IsOpen ? Visibility.Collapsed : Visibility.Visible;

    public bool IsSearchValueEnabled => NeedsValue(SelectedScanType.Value);

    public bool IsSecondValueEnabled =>
        SelectedScanType.Value == MemoryScanType.ValueBetween || ScanPercentage && CanUsePercentage;

    public bool IsStringType =>
        SelectedValueType.Value is
            MemoryValueKind.Utf8String or
            MemoryValueKind.Utf16String;

    public bool IsByteArrayType =>
        SelectedValueType.Value == MemoryValueKind.ByteArray;

    public bool IsFloatType =>
        SelectedValueType.Value is
            MemoryValueKind.Single or
            MemoryValueKind.Double;

    public bool IsMappedMemoryOptionVisible =>
        IsByteArrayType || IncludeMappedMemory;

    public bool IsCustomCodePage =>
        IsStringType &&
        SelectedStringEncoding.Value == StringEncodingKind.Custom;

    public bool IsCustomCodePageInvalid =>
        IsCustomCodePage &&
        !StringEncodingCatalog.IsValidCodePage(CustomCodePage);

    public string SearchValueHint => IsBinaryType ? BinaryScanHint : IsGroupType ? GroupScanHint : IsByteArrayType
        ? ByteArrayHint
        : IsStringType
            ? "输入要搜索的字符串"
            : "输入要搜索的数值";

    public string ByteArrayHint =>
        "通配符写 ??（独立分隔时可写 ?）；每 2 位为一个字节，至少要有一个固定字节。\n" +
        "可直接粘贴 IDA / x64dbg / CE / C 数组的写法：48 8B 05、488B05、48-8B-05、\n" +
        "\\x48\\x8B\\x05、0x48, 0x8B、{ 48 8B }，以及“字节串 + xx?? 掩码行”两行式。\n" +
        "支持多行粘贴。";

    public Visibility ByteArrayPlaceholderVisibility =>
        IsByteArrayType && string.IsNullOrEmpty(SearchValue)
            ? Visibility.Visible
            : Visibility.Collapsed;

    public string SecondValue
    {
        get => SearchValueSecondary;
        set => SearchValueSecondary = value;
    }

    public int FastScanAlignment
    {
        get => FastScanAlignmentValue;
        set => FastScanAlignmentValue = value;
    }

    public bool WritableOnly
    {
        get => IsWritable == true;
        set => IsWritable = value ? true : null;
    }

    public bool ExecutableOnly
    {
        get => IsExecutable == true;
        set => IsExecutable = value ? true : null;
    }

    [RelayCommand(CanExecute = nameof(CanFirstScan))]
    private async Task FirstScanAsync()
    {
        if (!TryBuildOptions(out MemoryValueScanOptions? options, out string error))
        {
            StatusText = error;
            return;
        }

        _scanCancellation?.Dispose();
        _scanCancellation = new CancellationTokenSource();
        long generation = ++_scanGeneration;
        CancellationToken scanToken = _scanCancellation.Token;
        IsScanning = true;
        InvalidateLiveScanValues();
        StatusText = "首次扫描中...";
        try
        {
            if (await ExecuteDiskScanAsync(options!, first: true, generation, scanToken)) return;
            MemoryValueScanResult result = await Task.Run(
                    () => _session.ScanValues(options!, scanToken),
                    scanToken)
                .ConfigureAwait(true);
            if (generation != _scanGeneration) return;
            _undoDiskScan?.Dispose(); _undoDiskScan = _diskScan; _diskScan = null; NotifyScanPages();
            _undoSnapshot = Results.ToArray(); _undoHasSearched = HasSearched; _undoTruncated = IsResultTruncated; _undoScanScope = _scanScope; _undoPageOffset = _pageOffset;
            _scanScope = new(options!);
            ApplyResult(result, firstScan: true);
        }
        catch (OperationCanceledException)
        {
            if (generation == _scanGeneration) StatusText = "扫描已取消";
        }
        catch (Exception exception)
        {
            if (generation == _scanGeneration) StatusText = exception.Message;
        }
        finally
        {
            if (generation == _scanGeneration) IsScanning = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanNextScan))]
    private async Task NextScanAsync()
    {
        if (!TryBuildOptions(out MemoryValueScanOptions? options, out string error, refining: true))
        {
            StatusText = error;
            return;
        }

        MemoryValueMatch[] previous = Results.ToArray();
        _scanCancellation?.Dispose();
        _scanCancellation = new CancellationTokenSource();
        long generation = ++_scanGeneration;
        CancellationToken scanToken = _scanCancellation.Token;
        IsScanning = true;
        InvalidateLiveScanValues();
        StatusText = "再次扫描中...";
        try
        {
            if (await ExecuteDiskScanAsync(options!, first: false, generation, scanToken)) return;
            MemoryValueScanResult result = await Task.Run(
                    () => _session.RefineValues(previous, options!, scanToken),
                    scanToken)
                .ConfigureAwait(true);
            if (generation != _scanGeneration) return;
            _undoSnapshot = previous; _undoHasSearched = HasSearched; _undoTruncated = IsResultTruncated; _undoScanScope = _scanScope;
            _undoDiskScan?.Dispose(); _undoDiskScan = null;
            ApplyResult(result, firstScan: false);
        }
        catch (OperationCanceledException)
        {
            if (generation == _scanGeneration) StatusText = "扫描已取消";
        }
        catch (Exception exception)
        {
            if (generation == _scanGeneration) StatusText = exception.Message;
        }
        finally
        {
            if (generation == _scanGeneration) IsScanning = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanCancelScan))]
    private void CancelScan()
    {
        _scanCancellation?.Cancel();
    }

    [RelayCommand(CanExecute = nameof(CanUndoScan))]
    private void UndoScan()
    {
        if (_undoSnapshot is null)
        {
            return;
        }

        _pageCancellation?.Cancel(); _pageCancellation = null; IsScanPageLoading = false;
        _diskScan?.Dispose(); _diskScan = _undoDiskScan; _undoDiskScan = null;
        _pageOffset = _diskScan is not null ? _undoPageOffset : 0;
        _pageHistory.Clear(); _pageHistory.AddRange(_undoPageHistory); _undoPageHistory = [];
        DisplayScanPage(_undoSnapshot);

        ResultCount = _diskScan?.Count ?? Results.Count;
        _scanScope = _undoScanScope;
        HasSearched = _undoHasSearched;
        ScanComparisonText = _undoComparisonText;
        if (!HasSearched) { _savedScans.Clear(); RefreshSavedScanChoices(); }
        IsNextScanAvailable = ResultCount > 0 || _diskScan is { IsRawSnapshot: true, StorageBytes: > 32 };
        SelectedResult = Results.FirstOrDefault();
        IsResultTruncated = _undoTruncated;
        _undoSnapshot = null;
        StatusText = $"已撤销，恢复 {ResultCount:N0} 项";
        OnPropertyChanged(nameof(ResultStringEncodingText));
        NotifyScanPages();
    }

    [RelayCommand]
    private void ResetScan()
    {
        _resultInverseRadix = false;
        _resultDisplayKind = null; _resultDisplayCustom = null;
        _scanGeneration++;
        _scanCancellation?.Cancel();
        ReleaseScanStorage();
        IsScanning = false;
        Results.Clear();
        _undoSnapshot = null;
        _scanScope = null; _undoScanScope = null;
        OnSelectedNumericTypesChanged(SelectedNumericTypes);
        ResultCount = 0;
        HasSearched = false;
        IsNextScanAvailable = false;
        IsResultTruncated = false;
        SelectedResult = null;
        StatusText = "就绪";
        OnPropertyChanged(nameof(ResultStringEncodingText));
    }

    [RelayCommand]
    private void AddSelectedToAddressList()
    {
        if (SelectedResult is null)
        {
            return;
        }

        if (SelectedResult.Kind == MemoryValueKind.Grouped) { AddGroupMatchToAddressList(SelectedResult); return; }

        MemoryValueKind kind = SelectedResult.Kind == MemoryValueKind.AllTypes
            ? MemoryValueKind.Int32
            : SelectedResult.Kind;
        if (SavedAddresses.OfType<SavedAddressRow>().Any(
                row => row.Address == SelectedResult.Address &&
                       (SelectedResult.CustomFormat is { } customFormat
                           ? row.Entry.IsCustom && row.Entry.CustomTypeName.Equals(customFormat.Type.Name, StringComparison.OrdinalIgnoreCase)
                           : SelectedResult.BitFormat is { } bitFormat
                           ? row.ValueKind == MemoryValueKind.Binary && row.Entry.BitStart == SelectedResult.BitStart && row.Entry.BitLength == bitFormat.Length
                           : SelectedResult.StringFormat is { } format
                           ? row.Entry.IsString && MemoryStringFormat.FromEntry(row.Entry) == format
                           : row.ValueKind == kind)))
        {
            StatusText = "该结果已存在于地址列表";
            return;
        }

        CheatTableEntry entry = SavedAddressTableCodec.FromMatch(SelectedResult, IsHexValue);
        entry.SignedOverride = null; // CE addaddress inherits the global record default; display overrides are not record options.
        AddTableEntry(new SavedAddressRow { Entry = entry });
        StatusText = "已添加到地址列表";
    }

    [RelayCommand]
    private void AddAddressManually()
    {
        if (!TryParseAddress(StartAddress, out ulong address))
        {
            StatusText = "起始地址格式无效。";
            return;
        }

        MemoryValueKind kind = SelectedValueType.Value is MemoryValueKind.AllTypes or MemoryValueKind.Grouped
            ? MemoryValueKind.Int32
            : SelectedValueType.Value;
        AddTableEntry(new SavedAddressRow
        {
            Address = address,
            ValueKind = kind,
            Description = string.Empty,
            Value = string.Empty
        });
        StatusText = "已添加手动地址";
    }

    [RelayCommand]
    private async Task ClearSavedAddressesAsync()
    {
        try { ApplyTableSnapshot(await _addressTable.LoadAsync(new CheatTableDocument())); StatusText = "已清空地址表"; }
        catch (MemoryRecordDestructionException exception) { ApplyTableSnapshot(await _addressTable.ReadValuesAsync()); StatusText = exception.Message; }
        catch (Exception exception) { StatusText = exception.Message; }
    }

    [RelayCommand]
    private void OpenSelectedSavedAddress()
    {
        if (SelectedSavedAddress is SavedAddressRow { CanNavigate: true } row)
        {
            _navigateToAddress(row.Address);
        }
    }

    [RelayCommand]
    private async Task ToggleSelectedSavedAddressFrozenAsync()
    {
        if (SelectedSavedAddress is SavedAddressRow row) await SetSelectedRecordsActiveAsync(!row.IsFrozen);
    }

    [RelayCommand]
    private async Task DeleteSelectedSavedAddressAsync()
    {
        var entries = SelectedAddressRows.Select(row => row.Entry).ToArray();
        if (entries.Length == 0) return;
        await FlushAddressSelectionAsync();
        try
        {
            ApplyBatchResult(await _addressTable.RemoveManyAsync(entries), "删除");
        }
        catch (MemoryRecordDestructionException exception) { ApplyTableSnapshot(await _addressTable.ReadValuesAsync()); StatusText = exception.Message; }
        catch (Exception exception) { StatusText = exception.Message; }
    }

    [RelayCommand]
    private void CopySelectedSavedAddress()
    {
        if (SelectedAddressRows.Count > 0)
        {
            Clipboard.SetText(string.Join(Environment.NewLine, SelectedAddressRows.Select(row => row.AddressText)));
            StatusText = "已复制地址";
        }
    }

    [RelayCommand]
    private async Task ImportAddressListAsync()
    {
        OpenFileDialog dialog = new()
        {
            Title = "导入 CE 地址表",
            Filter = "Cheat Engine 表格 (*.CT;*.xml)|*.CT;*.xml|所有文件 (*.*)|*.*",
            CheckFileExists = true,
            Multiselect = false
        };
        if (dialog.ShowDialog() != true) return;
        try
        {
            await ImportTableXmlAsync(await File.ReadAllTextAsync(dialog.FileName, Encoding.UTF8));
        }
        catch (Exception exception) { StatusText = exception.Message; }
    }

    [RelayCommand]
    private async Task ExportAddressListAsync()
    {
        SaveFileDialog dialog = new()
        {
            Title = "导出 CE 地址表",
            Filter = "Cheat Engine 表格 (*.CT)|*.CT|XML 文件 (*.xml)|*.xml",
            DefaultExt = ".CT",
            AddExtension = true,
            FileName = "DogeDebugger.CT"
        };
        if (dialog.ShowDialog() != true) return;
        try
        {
            string xml = await ExportTableXmlAsync();
            string temporary = dialog.FileName + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                await File.WriteAllTextAsync(temporary, xml, new UTF8Encoding(false));
                File.Move(temporary, dialog.FileName, overwrite: true);
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
            int extended = CheatTableDocument.Parse(xml).EnumerateEntries().Count(entry => entry.IsString && entry.StringCodePage is not null);
            StatusText = extended == 0 ? "地址表与元数据已保存" : $"已保存；{extended} 个条目使用扩展字符串编码，原版 CE 不会读取扩展编码元数据。";
        }
        catch (Exception exception) { StatusText = exception.Message; }
    }

    [RelayCommand]
    private void CopySelectedAddress()
    {
        if (SelectedResult is not null)
        {
            Clipboard.SetText(SelectedResult.AddressText);
            StatusText = "已复制地址";
        }
    }

    [RelayCommand]
    private void OpenSelectedResult()
    {
        if (SelectedResult is not null)
        {
            _navigateToAddress(SelectedResult.Address);
        }
    }

    public void RefreshTargetState()
    {
        RefreshGroupPreview();
        OnPropertyChanged(nameof(ProcessOverlayVisibility));
        RefreshModuleList();
        FirstScanCommand.NotifyCanExecuteChanged();
        NextScanCommand.NotifyCanExecuteChanged();
        PrimaryScanCommand.NotifyCanExecuteChanged();
    }

    public void CopyOptionsFrom(MemorySearchViewModel source)
    {
        CopyBitOptionsFrom(source);
        CustomScanTypes = source.CustomScanTypes; _registeredCustomTypes = source._registeredCustomTypes;
        OnPropertyChanged(nameof(CustomScanTypes)); SelectedCustomScanType = source.SelectedCustomScanType;
        SelectedScanType = source.SelectedScanType;
        SelectedValueType = source.SelectedValueType;
        SearchValue = source.SearchValue;
        SearchValueSecondary = source.SearchValueSecondary;
        IsHexValue = source.IsHexValue;
        SelectedStringEncoding = source.SelectedStringEncoding;
        CustomCodePage = source.CustomCodePage;
        IncludeAddressListStrings = source.IncludeAddressListStrings;
        ZeroTerminate = source.ZeroTerminate;
        IgnoreCase = source.IgnoreCase;
        BitStart = source.BitStart;
        BitLength = source.BitLength;
        StartAddress = source.StartAddress;
        EndAddress = source.EndAddress;
        SearchPrivateMemory = source.SearchPrivateMemory;
        SearchImageMemory = source.SearchImageMemory;
        SearchMappedMemory = source.SearchMappedMemory;
        IsWritable = source.IsWritable;
        IsExecutable = source.IsExecutable;
        IsCopyOnWrite = source.IsCopyOnWrite;
        IncludeMappedMemory = source.IncludeMappedMemory;
        IsFastScanEnabled = source.IsFastScanEnabled;
        FastScanAlignmentValue = source.FastScanAlignmentValue;
        IsFastScanEnding = source.IsFastScanEnding;
        IsFastScanAligned = source.IsFastScanAligned;
        FastScanParameter = source.FastScanParameter;
        // Global preferences belong to the destination workspace. Duplicating
        // an older search must not replace newly saved global selections.
        if (_tableSettings is null)
        {
            SelectedNumericTypes = source.SelectedNumericTypes;
            ScanAllCustom = source.ScanAllCustom;
        }
        FloatScanMode = source.FloatScanMode;
        ScanPercentage = source.ScanPercentage;
        PauseWhileScanning = source.PauseWhileScanning;
        SelectedModule = source.SelectedModule;
    }

    public string? ReadValuePreview(ulong address, MemoryValueKind kind)
    {
        if (!_session.Target.IsOpen)
        {
            return null;
        }

        int size = MemoryValueSample.SizeOf(kind);
        if (size <= 0)
        {
            return null;
        }

        try
        {
            byte[] bytes = _session.ReadBytes(address, size);
            return MemoryValueSample.TryCreate(
                    kind,
                    bytes,
                    ignoreCase: false,
                    out MemoryValueSample? sample) &&
                sample is not null
                ? sample.ToDisplayString()
                : null;
        }
        catch
        {
            return null;
        }
    }

    public void AddAddressFromSource(SavedAddressRowSource source)
    {
        ArgumentNullException.ThrowIfNull(source);
        AddTableEntry(new SavedAddressRow { Entry = SavedAddressTableCodec.FromSource(source) });
    }

    private bool CanFirstScan()
    {
        return _session.Target.IsOpen &&
               !IsScanning &&
               !IsAllTypesSelectionInvalid &&
               !IsGroupExpressionInvalid &&
               !IsBitPatternInvalid &&
               CanStartCustomScan &&
               IsByteArraySearchInputValid;
    }

    private bool CanNextScan()
    {
        return _session.Target.IsOpen &&
               !IsScanning &&
               IsNextScanAvailable &&
               !IsGroupExpressionInvalid &&
               !IsBitPatternInvalid &&
               IsByteArraySearchInputValid;
    }

    private bool CanCancelScan()
    {
        return IsScanning;
    }

    private bool CanUndoScan()
    {
        return !IsScanning && _undoSnapshot is not null;
    }

    private bool IsByteArraySearchInputValid =>
        !IsByteArrayType || !NeedsValue(SelectedScanType.Value) ||
        (!string.IsNullOrWhiteSpace(SearchValue) &&
         BytePattern.TryParse(SearchValue, out _, out _));

    private void RefreshModuleList()
    {
        string selected = SelectedModule;
        ModuleList.Clear();
        ModuleList.Add(AllModulesDisplay);

        if (_session.Target.IsOpen)
        {
            try
            {
                foreach (ModuleDescriptor module in _session.EnumerateModules())
                {
                    if (!string.IsNullOrWhiteSpace(module.Name) &&
                        !ModuleList.Contains(module.Name, StringComparer.OrdinalIgnoreCase))
                    {
                        ModuleList.Add(module.Name);
                    }
                }
            }
            catch
            {
                // The target can close between the IsOpen check and module enumeration.
            }
        }

        SelectedModule = ModuleList.Contains(selected, StringComparer.OrdinalIgnoreCase)
            ? selected
            : AllModulesDisplay;
    }

    private async void RefreshSavedAddressValues()
    {
        if (_refreshingAddressTable) return;
        _refreshingAddressTable = true;
        try { ApplyTableSnapshot(await _addressTable.ReadValuesAsync()); }
        catch (Exception exception) { StatusText = exception.Message; }
        finally { _refreshingAddressTable = false; }
    }

    private bool TryBuildOptions(
        out MemoryValueScanOptions? options,
        out string error, bool refining = false)
    {
        options = null;
        error = string.Empty;

        ScanScope? scope = refining ? _scanScope : null;
        ulong startAddress = scope?.Start ?? 0, endAddress = scope?.End ?? 0;
        if (scope is null && !TryParseAddress(StartAddress, out startAddress))
        {
            error = "起始地址格式无效。";
            return false;
        }

        if (scope is null && !TryParseAddress(EndAddress, out endAddress))
        {
            error = "结束地址格式无效。";
            return false;
        }

        if (endAddress < startAddress)
        {
            error = "结束地址不能小于起始地址。";
            return false;
        }

        int alignment = scope?.Alignment ?? 1; string? suffix = scope?.Suffix;
        if (scope is null && !IsGroupType && !TryFastScanFilter(out alignment, out suffix, out error)) return false;
        if (IsGroupType)
        {
            try { _ = GroupScanPattern.Parse(SearchValue, TargetPointerSize); }
            catch (Exception exception) when (exception is FormatException or NotSupportedException or OverflowException)
            { error = exception.Message; return false; }
            alignment = 1; suffix = null;
        }
        if (scope is null && IsAllTypesSelectionInvalid)
        {
            error = "请至少选择一种参与扫描的数值类型。";
            return false;
        }

        if (IsCustomCodePageInvalid)
        {
            error = "代码页无效。";
            return false;
        }

        if (!IsBinaryType && (BitStart < 0 || BitLength < 0 || (long)BitStart + BitLength > 64))
        {
            error = "位起始和位长度必须在 0 到 64 位范围内。";
            return false;
        }

        MemoryScanType scanType = SelectedScanType.Value;
        if (NeedsValue(scanType) && !IsCustomStringScan && (IsStringType ? SearchValue.Length == 0 && !ZeroTerminate : string.IsNullOrWhiteSpace(SearchValue)))
        {
            error = "请输入扫描数值。";
            return false;
        }

        if (IsSecondValueEnabled &&
            string.IsNullOrWhiteSpace(SearchValueSecondary))
        {
            error = "请输入区间结束值。";
            return false;
        }

        if (IsByteArrayType && NeedsValue(scanType) &&
            !BytePattern.TryParse(
                SearchValue,
                out _,
                out error))
        {
            return false;
        }

        Encoding textEncoding = IsStringType
            ? StringEncodingCatalog.Resolve(
                SelectedStringEncoding.Value,
                CustomCodePage)
            : Encoding.UTF8;

        options = new MemoryValueScanOptions
        {
            Kind = SelectedValueType.Value,
            ResultHexadecimal = IsByteArrayType || IsHexValue && CanUseHexInput,
            CustomTypeName = IsCustomScanType ? CurrentCustomType?.Name ?? "" : "",
            IncludedNumericTypes = scope is not null && _diskScan?.IsRawSnapshot != true ? scope.NumericTypes : SelectedNumericTypes,
            IncludeCustomTypes = scope is not null && _diskScan?.IsRawSnapshot != true ? scope.CustomTypes : ScanAllCustom,
            AlignAllTypesNaturally = scope?.NaturalAlignment ?? IsFastScanEnabled,
            FloatMode = FloatScanMode,
            Percentage = ScanPercentage && CanUsePercentage,
            Comparison = ToComparison(scanType),
            Value = IsGroupType || IsBinaryType || IsCustomStringScan || IsCustomFloatScan ? SearchValue : PrepareValue(SearchValue),
            BinaryStringAsDecimal = BinaryStringAsDecimal,
            SecondValue = IsCustomFloatScan ? SearchValueSecondary : PrepareValue(SearchValueSecondary),
            ModuleName = SelectedModule == AllModulesDisplay
                ? null
                : SelectedModule,
            StartAddress = startAddress,
            EndAddress = endAddress,
            Alignment = alignment,
            AddressSuffix = suffix,
            SearchPrivateMemory = SearchPrivateMemory,
            SearchImageMemory = SearchImageMemory,
            SearchMappedMemory = IncludeMappedMemory,
            WritableOnly = false,
            ExecutableOnly = false,
            RequireWritable = IsWritable,
            RequireExecutable = IsExecutable,
            RequireCopyOnWrite = IsCopyOnWrite,
            PauseWhileScanning = PauseWhileScanning,
            IgnoreCase = (IsStringType || IsCustomStringScan) && IgnoreCase,
            TextEncoding = textEncoding,
            IncludeAddressListStrings = IncludeAddressListStrings,
            ZeroTerminate = ZeroTerminate,
            BitStart = BitStart,
            BitLength = BitLength
        };
        return true;
    }

    private string PrepareValue(string value)
    {
        if (IsStringType) return value;
        string normalized = NormalizeValue(value);
        if (!IsHexValue || !CanUseHexInput ||
            IsStringType ||
            IsByteArrayType ||
            string.IsNullOrWhiteSpace(normalized) ||
            normalized.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            return normalized;
        }

        return "0x" + normalized;
    }

    private void ApplyResult(MemoryValueScanResult result, bool firstScan)
    {
        _resultSigned = _tableSettings?.Current.ShowValuesAsSigned ?? false;
        InvalidateLiveScanValues(); _resultTargetIdentity = _session.Target.SessionIdentity;
        Results.Clear();
        IReadOnlyList<ModuleDescriptor> modules = _session.Target.IsOpen
            ? _session.EnumerateModules()
            : [];
        foreach (MemoryValueMatch match in result.Matches)
        {
            match.DisplayAddress = FormatDisplayAddress(match.Address, modules) + match.BitAddressSuffix;
            Results.Add(match);
        }

        ResultCount = result.Matches.Count;
        HasSearched = true;
        IsNextScanAvailable = Results.Count > 0;
        IsResultTruncated = result.Truncated;
        SelectedResult = Results.FirstOrDefault();
        StatusText = result.Truncated
            ? $"已达到扫描结果上限，仅保留 {ResultCount:N0} 项；再次扫描只筛选已保留项，请缩小地址范围。"
            : firstScan
                ? $"首次扫描完成，共 {ResultCount:N0} 项"
                : $"再次扫描完成，剩余 {ResultCount:N0} 项";
        OnPropertyChanged(nameof(ResultStringEncodingText));
    }

    private static string FormatDisplayAddress(
        ulong address,
        IReadOnlyList<ModuleDescriptor> modules)
    {
        foreach (ModuleDescriptor module in modules)
        {
            if (address >= module.BaseAddress &&
                address < module.BaseAddress + module.Size)
            {
                return $"{module.Name}+{address - module.BaseAddress:X}";
            }
        }

        return $"0x{address:X}";
    }

    private static string NormalizeValue(string value)
    {
        return value.Trim();
    }

    private static bool NeedsValue(MemoryScanType scanType)
    {
        return scanType is not (
            MemoryScanType.UnknownInitialValue or
            MemoryScanType.IncreasedValue or
            MemoryScanType.DecreasedValue or
            MemoryScanType.ChangedValue or
            MemoryScanType.UnchangedValue);
    }

    private static MemoryValueComparison ToComparison(MemoryScanType scanType)
    {
        return scanType switch
        {
            MemoryScanType.ExactValue => MemoryValueComparison.Exact,
            MemoryScanType.BiggerThan => MemoryValueComparison.GreaterThan,
            MemoryScanType.SmallerThan => MemoryValueComparison.LessThan,
            MemoryScanType.ValueBetween => MemoryValueComparison.Between,
            MemoryScanType.UnknownInitialValue => MemoryValueComparison.UnknownInitialValue,
            MemoryScanType.IncreasedValue => MemoryValueComparison.Increased,
            MemoryScanType.DecreasedValue => MemoryValueComparison.Decreased,
            MemoryScanType.ChangedValue => MemoryValueComparison.Changed,
            MemoryScanType.UnchangedValue => MemoryValueComparison.Unchanged,
            MemoryScanType.IncreasedValueBy => MemoryValueComparison.IncreasedBy,
            MemoryScanType.DecreasedValueBy => MemoryValueComparison.DecreasedBy,
            _ => throw new ArgumentOutOfRangeException(nameof(scanType))
        };
    }

    private static bool TryParseAddress(string text, out ulong address)
    {
        string value = text.Trim();
        if (value.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            value = value[2..];
        }
        else if (value.StartsWith('$')) value = value[1..];
        else if (value.StartsWith('#')) return ulong.TryParse(value[1..], NumberStyles.None, CultureInfo.InvariantCulture, out address);
        return ulong.TryParse(value, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out address);
    }

    partial void OnSelectedScanTypeChanged(ScanTypeOption value)
    {
        OnPropertyChanged(nameof(IsSearchValueEnabled));
        OnPropertyChanged(nameof(IsSecondValueEnabled));
        OnPropertyChanged(nameof(CanUsePercentage));
        if (!CanUsePercentage) ScanPercentage = false;
        FirstScanCommand.NotifyCanExecuteChanged(); NextScanCommand.NotifyCanExecuteChanged(); PrimaryScanCommand.NotifyCanExecuteChanged();
    }

    partial void OnSelectedValueTypeChanged(ValueTypeOption value)
    {
        if (value.Value == MemoryValueKind.Binary && !IsFastScanEnding) FastScanParameter = "1";
        if (value.Value == MemoryValueKind.Custom && !IsFastScanEnding && SelectedCustomScanType is { } custom)
            FastScanParameter = custom.PreferredAlignment.ToString("X", CultureInfo.InvariantCulture);
        if (value.Value == MemoryValueKind.ByteArray)
        {
            if (!_byteArrayOptionsSaved)
            {
                _savedIncludeMappedMemory = IncludeMappedMemory;
                _savedWritable = IsWritable;
                _savedExecutable = IsExecutable;
                _savedCopyOnWrite = IsCopyOnWrite;
                _byteArrayOptionsSaved = true;
                IncludeMappedMemory = true;
                IsWritable = false;
                IsExecutable = true;
                IsCopyOnWrite = null;
            }
        }
        else if (_byteArrayOptionsSaved)
        {
            IncludeMappedMemory = _savedIncludeMappedMemory;
            IsWritable = _savedWritable;
            IsExecutable = _savedExecutable;
            IsCopyOnWrite = _savedCopyOnWrite;
            _byteArrayOptionsSaved = false;
        }

        OnPropertyChanged(nameof(IsStringType));
        OnPropertyChanged(nameof(IsByteArrayType));
        OnPropertyChanged(nameof(IsFloatType));
        RefreshGroupPreview();
        RefreshBitPreview();
        OnPropertyChanged(nameof(IsAllTypes));
        OnPropertyChanged(nameof(IsAllTypesSelectionInvalid));
        NotifyCustomScanProperties();
        RefreshScanChoices();
        OnPropertyChanged(nameof(IsCustomCodePage));
        OnPropertyChanged(nameof(IsCustomCodePageInvalid));
        OnPropertyChanged(nameof(IsMappedMemoryOptionVisible));
        OnPropertyChanged(nameof(SearchValueHint));
        OnPropertyChanged(nameof(ByteArrayHint));
        OnPropertyChanged(nameof(ByteArrayPlaceholderVisibility));
        FirstScanCommand.NotifyCanExecuteChanged();
        NextScanCommand.NotifyCanExecuteChanged();
        PrimaryScanCommand.NotifyCanExecuteChanged();
    }

    partial void OnSearchValueChanged(string value)
    {
        RefreshGroupPreview();
        RefreshBitPreview();
        OnPropertyChanged(nameof(ByteArrayPlaceholderVisibility));
        FirstScanCommand.NotifyCanExecuteChanged();
        NextScanCommand.NotifyCanExecuteChanged();
        PrimaryScanCommand.NotifyCanExecuteChanged();
    }

    partial void OnSelectedStringEncodingChanged(StringEncodingOption value)
    {
        OnPropertyChanged(nameof(IsCustomCodePage));
        OnPropertyChanged(nameof(IsCustomCodePageInvalid));
    }

    partial void OnSelectedModuleChanged(string value)
    {
        OnPropertyChanged(nameof(IsMappedMemoryOptionVisible));
    }

    partial void OnCustomCodePageChanged(int value) =>
        OnPropertyChanged(nameof(IsCustomCodePageInvalid));

    partial void OnIncludeMappedMemoryChanged(bool value) =>
        OnPropertyChanged(nameof(IsMappedMemoryOptionVisible));

    partial void OnIsScanningChanged(bool value)
    {
        OnPropertyChanged(nameof(IsGroupBuilderEnabled));
        NotifyScanPages();
        if (!value) ScanProgressText = "";
        NotifyFastScanProperties();
        OnPropertyChanged(nameof(IsValueTypeEditable));
        FirstScanCommand.NotifyCanExecuteChanged();
        NextScanCommand.NotifyCanExecuteChanged();
        CancelScanCommand.NotifyCanExecuteChanged();
        UndoScanCommand.NotifyCanExecuteChanged();
    }

    partial void OnIsNextScanAvailableChanged(bool value)
    {
        RefreshScanChoices();
        NextScanCommand.NotifyCanExecuteChanged();
    }

    partial void OnIsFastScanAlignedChanged(bool value)
    {
        if (value)
        {
            IsFastScanEnding = false;
            OnFastScanParameterChanged(FastScanParameter);
        }
        NotifyFastScanProperties();
    }

    partial void OnIsFastScanEndingChanged(bool value)
    {
        if (value)
        {
            IsFastScanAligned = false;
        }
        NotifyFastScanProperties();
    }
}
