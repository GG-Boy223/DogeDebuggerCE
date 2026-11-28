using CommunityToolkit.Mvvm.ComponentModel;
using DogeDebugger.Core.Search;

namespace DogeDebugger.UI.ViewModels.Panels;

public partial class MemorySearchViewModel
{
    [ObservableProperty] private bool _binaryStringAsDecimal = true;
    private bool _copyingBitOptions;
    private string? _bitPatternError;
    private string _bitPatternSummary = "";
    public bool IsBinaryType => SelectedValueType.Value == MemoryValueKind.Binary;
    public bool ShowHexInput => !IsBinaryType;
    public bool IsBitPatternInvalid => IsBinaryType && _bitPatternError is not null;
    public string? BitPatternError => _bitPatternError;
    public string BitPatternSummary => _bitPatternSummary;
    public string BinaryScanHint => "从每个字节的第 0–7 位开始搜索，可跨字节；地址以 ^位号区分。位串右端是最低位，? / * 表示任意一位。";
    public string BitResultSummary => _diskScan?.BitFormat is { } format
        ? $"当前结果：{format.Length} 位 · {(format.AsDecimal ? "十进制" : "二进制")}；输入和显示模式将在再次搜索后应用。" : "";
    private void RefreshBitPreview()
    {
        _bitPatternError = null; _bitPatternSummary = "";
        if (IsBinaryType)
        {
            try
            {
                var pattern = MemoryBitPattern.Parse(SearchValue, BinaryStringAsDecimal);
                _bitPatternSummary = $"{pattern.Format.Length} 位 · 最多跨 {pattern.MaximumBytes} 字节" +
                    (pattern.HasWildcards ? " · 含通配位" : "");
            }
            catch (Exception exception) when (exception is FormatException or ArgumentOutOfRangeException)
            { _bitPatternError = exception.Message; }
        }
        OnPropertyChanged(nameof(IsBinaryType)); OnPropertyChanged(nameof(ShowHexInput)); OnPropertyChanged(nameof(IsBitPatternInvalid));
        OnPropertyChanged(nameof(BitPatternError)); OnPropertyChanged(nameof(BitPatternSummary)); OnPropertyChanged(nameof(BitResultSummary));
        NotifySavedScanCommands();
    }
    partial void OnBinaryStringAsDecimalChanged(bool value)
    {
        if (!_copyingBitOptions && IsBinaryType && !string.IsNullOrWhiteSpace(SearchValue))
        {
            try
            {
                var original = MemoryBitPattern.Parse(SearchValue, !value);
                SearchValue = value ? original.ToDecimalString() : original.PatternText;
            }
            catch (Exception exception) when (exception is FormatException or InvalidOperationException)
            { StatusText = $"未转换输入：{exception.Message}"; }
        }
        RefreshBitPreview(); FirstScanCommand.NotifyCanExecuteChanged(); NextScanCommand.NotifyCanExecuteChanged(); PrimaryScanCommand.NotifyCanExecuteChanged();
    }
    private void CopyBitOptionsFrom(MemorySearchViewModel source)
    {
        // Copy the exact draft without applying an interactive notation conversion.
        _copyingBitOptions = true;
        try { BinaryStringAsDecimal = source.BinaryStringAsDecimal; }
        finally { _copyingBitOptions = false; }
        RefreshBitPreview();
    }
}
