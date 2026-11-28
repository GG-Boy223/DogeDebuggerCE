namespace DogeDebugger.Core.Search;

public sealed record SavedScanInfo(string Name, long Count, long StorageBytes, bool IsFirst);

/// <summary>Session-local named snapshots. Names are labels, never filesystem paths.</summary>
public sealed class SavedScanCatalog : IDisposable
{
    public const string FirstName = "First";
    private readonly object _sync = new();
    private readonly Dictionary<string, MemoryScanGeneration> _scans = new(StringComparer.OrdinalIgnoreCase);
    private bool _disposed;

    public IReadOnlyList<SavedScanInfo> Items
    {
        get
        {
            lock (_sync)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                return _scans.Select(item => new SavedScanInfo(item.Key, item.Value.Count, item.Value.StorageBytes,
                    string.Equals(item.Key, FirstName, StringComparison.OrdinalIgnoreCase))).ToArray();
            }
        }
    }
    public void SetFirst(MemoryScanGeneration generation)
    {
        ArgumentNullException.ThrowIfNull(generation);
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var retained = generation.Retain();
            ClearCore(); _scans.Add(FirstName, retained);
        }
    }
    public void Save(string name, MemoryScanGeneration generation)
    {
        ArgumentNullException.ThrowIfNull(generation); name = ValidateName(name);
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_scans.TryGetValue(FirstName, out var first)) throw new InvalidOperationException("请先完成首次扫描。");
            if (first.TargetIdentity != generation.TargetIdentity || first.ProcessId != generation.ProcessId ||
                first.Options.Kind != generation.Options.Kind || first.StringFormat != generation.StringFormat || first.CustomFormat != generation.CustomFormat ||
                (!(first.IsRawSnapshot && first.Options.Kind == MemoryValueKind.AllTypes) &&
                 (first.AllFormat is null ? generation.AllFormat is not null : !first.AllFormat.HasSameTypes(generation.AllFormat))))
                throw new InvalidOperationException("只能保存当前搜索会话中类型一致的扫描结果。");
            if (_scans.ContainsKey(name)) throw new ArgumentException("此名称已存在，请使用另一个名称。", nameof(name));
            _scans.Add(name, generation.Retain());
        }
    }
    public MemoryScanGeneration Acquire(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return _scans.TryGetValue(name, out var scan) ? scan.Retain() : throw new KeyNotFoundException($"扫描基线不存在：{name}");
        }
    }
    public void Rename(string name, string newName)
    {
        name = ValidateName(name); newName = ValidateName(newName);
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_scans.TryGetValue(name, out var scan)) throw new KeyNotFoundException($"扫描基线不存在：{name}");
            if (!string.Equals(name, newName, StringComparison.OrdinalIgnoreCase) && _scans.ContainsKey(newName))
                throw new ArgumentException("此名称已存在，请使用另一个名称。", nameof(newName));
            _scans.Remove(name); _scans.Add(newName, scan);
        }
    }
    public bool Remove(string name)
    {
        name = ValidateName(name);
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_scans.Remove(name, out var scan)) return false;
            scan.Dispose(); return true;
        }
    }
    private static string ValidateName(string name)
    {
        ArgumentNullException.ThrowIfNull(name); name = name.Trim();
        if (name.Length is < 1 or > 128 || name.Any(char.IsControl))
            throw new ArgumentException("基线名称需为 1–128 个字符，且不能包含控制字符。", nameof(name));
        if (new[] { FirstName, "TMP", "UNDO" }.Contains(name, StringComparer.OrdinalIgnoreCase))
            throw new ArgumentException("First、TMP、UNDO 是保留名称，请使用另一个名称。", nameof(name));
        return name;
    }
    public void Clear()
    {
        lock (_sync) { ObjectDisposedException.ThrowIf(_disposed, this); ClearCore(); }
    }
    private void ClearCore()
    { foreach (var scan in _scans.Values) scan.Dispose(); _scans.Clear(); }
    public void Dispose()
    { lock (_sync) { if (_disposed) return; _disposed = true; ClearCore(); } }
}
