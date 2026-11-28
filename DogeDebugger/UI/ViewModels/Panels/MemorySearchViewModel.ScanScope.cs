using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DogeDebugger.Core.Search;

namespace DogeDebugger.UI.ViewModels.Panels;

public partial class MemorySearchViewModel
{
    private sealed record ScanScope(ulong Start, ulong End, int Alignment, string? Suffix,
        MemoryScanNumericTypes NumericTypes, bool NaturalAlignment, bool CustomTypes)
    {
        public ScanScope(MemoryValueScanOptions options) : this(options.StartAddress, options.EndAddress, options.Alignment,
            options.AddressSuffix, options.IncludedNumericTypes, options.AlignAllTypesNaturally, options.IncludeCustomTypes) { }
    }
    private ScanScope? _scanScope, _undoScanScope;
    private bool _synchronizingFastParameter;
    [ObservableProperty] private string _fastScanParameter = "4";
    public bool IsScanScopeEditable => !HasSearched && !IsScanning;
    public string PrimaryScanText => HasSearched ? "新的搜索" : "首次搜索";
    private bool CanPrimaryScan() => !IsScanning && (HasSearched || CanFirstScan());
    [RelayCommand(CanExecute = nameof(CanPrimaryScan))]
    private async Task PrimaryScanAsync()
    { if (HasSearched) ResetScan(); else await FirstScanAsync(); }
    public bool IsFastScanParameterEnabled => IsScanScopeEditable && IsFastScanEnabled;
    public string FastScanParameterHint => IsFastScanEnding ? "地址末位（十六进制），例如 0、00、1F；前导零参与匹配。"
        : "地址对齐（十六进制），例如 3、4、10（16 字节）。";
    public string? FastScanParameterError => IsGroupType || !IsFastScanEnabled || TryFastScanFilter(out _, out _, out string error) ? null : error;
    public bool IsFastScanParameterInvalid => FastScanParameterError is not null;
    private bool TryFastScanFilter(out int alignment, out string? suffix, out string error)
    {
        alignment = 1; suffix = null; error = "";
        if (!IsFastScanEnabled) return true;
        string text = FastScanParameter.Trim();
        try
        {
            if (IsFastScanEnding)
            {
                _ = MemoryScanAddressFilter.EndingWith(text); suffix = text;
            }
            else
            {
                if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) text = text[2..];
                else if (text.StartsWith('$')) text = text[1..];
                if (!int.TryParse(text, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out alignment) || alignment <= 0)
                    throw new FormatException("对齐需填写 1–7FFFFFFF 的十六进制正整数。");
            }
            return true;
        }
        catch (Exception exception) when (exception is FormatException or ArgumentOutOfRangeException)
        { error = exception.Message; return false; }
    }
    partial void OnFastScanParameterChanged(string value)
    {
        if (!_synchronizingFastParameter && IsFastScanEnabled && !IsFastScanEnding && TryFastScanFilter(out int alignment, out _, out _))
        {
            _synchronizingFastParameter = true;
            FastScanAlignmentValue = alignment;
            _synchronizingFastParameter = false;
        }
        NotifyFastScanProperties();
    }
    partial void OnFastScanAlignmentValueChanged(int value)
    {
        if (_synchronizingFastParameter) return;
        _synchronizingFastParameter = true;
        FastScanParameter = value.ToString("X", CultureInfo.InvariantCulture);
        _synchronizingFastParameter = false;
        NotifyFastScanProperties();
    }
    partial void OnIsFastScanEnabledChanged(bool value)
    { if (value) OnFastScanParameterChanged(FastScanParameter); else NotifyFastScanProperties(); }
    private void NotifyFastScanProperties()
    {
        OnPropertyChanged(nameof(AllTypesAlignmentHint));
        OnPropertyChanged(nameof(ShowFastScanHint));
        OnPropertyChanged(nameof(IsScanScopeEditable)); OnPropertyChanged(nameof(IsFastScanParameterEnabled));
        OnPropertyChanged(nameof(PrimaryScanText)); PrimaryScanCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(FastScanParameterHint)); OnPropertyChanged(nameof(FastScanParameterError)); OnPropertyChanged(nameof(IsFastScanParameterInvalid));
    }
}
