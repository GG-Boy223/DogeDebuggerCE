using DogeDebugger.Core.Process;

namespace DogeDebugger.Core.Search;

public sealed partial class AddressTableRuntime
{
    private bool _defaultSigned;
    public AddressTableRuntime(TargetProcess target, TimeSpan? freezeInterval, bool defaultSigned)
        : this(target, freezeInterval) => _defaultSigned = defaultSigned;

    public Task<AddressTableSnapshot> SetDefaultSignedAsync(bool signed, CancellationToken token = default) => RunAsync(() =>
    {
        _defaultSigned = signed;
        foreach (var entry in Document.EnumerateEntries()) entry.InheritedSigned = signed;
        // Display updates must not perform a freeze write. Subsequent freeze
        // ticks compare the original captured bytes using the new effective sign.
        return Refresh(false);
    }, token);
}
