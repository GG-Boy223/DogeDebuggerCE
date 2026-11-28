namespace DogeDebugger.Core.Search;

public sealed partial class MemoryScanGeneration
{
    // An owner and each retained snapshot have independent disposal states.
    // Each releases one storage reference only after its own readers finish.
    private sealed class SharedScanStorage(System.IO.FileStream file)
    {
        private int _owners = 1;
        internal void Retain() => Interlocked.Increment(ref _owners);
        internal void Release() { if (Interlocked.Decrement(ref _owners) == 0) file.Dispose(); }
    }

    private MemoryScanGeneration(MemoryScanGeneration source)
    {
        Options = source.Options.Snapshot(); TargetIdentity = source.TargetIdentity; ProcessId = source.ProcessId;
        IsRawSnapshot = source.IsRawSnapshot; HasVariableValues = source.HasVariableValues; StringFormat = source.StringFormat;
        GroupPattern = source.GroupPattern; PreviousGroupPattern = source.PreviousGroupPattern;
        BitFormat = source.BitFormat; PreviousBitFormat = source.PreviousBitFormat;
        CustomFormat = source.CustomFormat;
        AllFormat = source.AllFormat; _allKeys = source._allKeys;
        Count = source.Count; ScannedBytes = source.ScannedBytes; StorageBytes = source.StorageBytes; StoragePath = source.StoragePath;
        _file = source._file; _storage = source._storage;
        _blocks = source._blocks; _kinds = source._kinds; _filter = source._filter; _typeFilters = source._typeFilters;
        _maximumBytes = source._maximumBytes; _smallestWidth = source._smallestWidth;
        _numericIndex = source._numericIndex; _variableIndex = source._variableIndex; _variableAddresses = source._variableAddresses;
        _sealed = true;
        _storage.Retain();
    }

    /// <summary>Retains the committed snapshot without copying its file or index. Dispose the returned owner independently.</summary>
    public MemoryScanGeneration Retain()
    {
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_sealed) throw new InvalidOperationException("Uncommitted scan generation.");
            return new(this);
        }
    }
}
