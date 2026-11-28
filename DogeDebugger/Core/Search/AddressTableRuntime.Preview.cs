namespace DogeDebugger.Core.Search;

public sealed record AddressRecordPreview(ulong? Address, string Value, string? Error, IReadOnlyList<PointerResolutionStep> Steps);

public sealed partial class AddressTableRuntime
{
    public async Task<AddressRecordPreview> PreviewAsync(CheatTableEntry draft, CheatTableEntry? parent = null, CancellationToken token = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        CheatTableEntry copy = draft.Clone();
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return await Task.Run(() =>
            {
                BindTarget();
                copy.InheritedSigned = _defaultSigned;
                List<PointerResolutionStep> steps = [];
                if (!_boundTarget.IsOpen) return new AddressRecordPreview(null, "???", "尚未打开目标进程。", steps);
                long generation = _boundGeneration;
                try
                {
                    ulong? parentAddress = PreviewParent(parent);
                    if (!_addresses!.TryResolveWithSteps(copy, out ulong address, out string error, steps, parentAddress))
                        return new AddressRecordPreview(null, "???", error, steps);
                    var custom = copy.IsCustom ? _addresses.GetCustomType(copy.CustomTypeName) : null;
                    int size = custom?.Info.ByteSize ?? MemoryRecordValueCodec.ByteCount(copy);
                    byte[] bytes = _boundTarget.ReadBytes(address, size);
                    if (generation != Volatile.Read(ref _generation))
                        return new AddressRecordPreview(null, "???", "目标已切换，正在重新读取。", []);
                    if (bytes.Length != size) return new AddressRecordPreview(address, "???", $"无法读取地址 {address:X} 的 {size} 个字节。", steps);
                    return new AddressRecordPreview(address, custom is null ? MemoryRecordValueCodec.Decode(copy, bytes) : custom.Read(bytes, address, copy), null, steps);
                }
                catch (Exception exception) when (exception is FormatException or OverflowException or ArgumentException or NotSupportedException or InvalidOperationException)
                { return new AddressRecordPreview(null, "???", exception.Message, steps); }
                finally { _addresses?.Forget(copy); }
            }, token).ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }

    private ulong? PreviewParent(CheatTableEntry? parent)
    {
        if (parent is null) return null;
        RequireEntry(parent);
        List<CheatTableEntry> path = [];
        bool Find(CheatTableEntry current)
        {
            path.Add(current);
            if (ReferenceEquals(current, parent)) return true;
            foreach (var child in current.Children) if (Find(child)) return true;
            path.RemoveAt(path.Count - 1);
            return false;
        }
        foreach (var root in Document.Entries) if (Find(root)) break;
        ulong? address = null;
        foreach (var entry in path)
        {
            if (InheritsParentAddress(entry)) continue;
            if (!_addresses!.TryResolve(entry, out ulong resolved, out string error, address)) throw new FormatException(error);
            address = resolved;
        }
        return address;
    }
}
