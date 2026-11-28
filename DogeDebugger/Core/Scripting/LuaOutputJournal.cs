namespace DogeDebugger.Core.Scripting;

public sealed record LuaOutputEntry(long Sequence, DateTimeOffset Timestamp, bool IsError, string Text);
public sealed record LuaOutputSnapshot(long Revision, long DroppedEntries, IReadOnlyList<LuaOutputEntry> Entries);

/// <summary>Bounded per-table output, independent of WPF lifetime and VM callbacks.</summary>
public sealed class LuaOutputJournal
{
    public const int MaximumCharacters = 256 * 1024;
    public const int MaximumEntries = 1024;
    private readonly object _sync = new();
    private readonly Queue<LuaOutputEntry> _entries = [];
    private int _characters;
    private long _sequence, _revision, _dropped;
    internal void Append(string text, bool error)
    {
        if (text.Length == 0) return;
        lock (_sync)
        {
            if (text.Length > MaximumCharacters)
            {
                int start = text.Length - MaximumCharacters;
                if (char.IsLowSurrogate(text[start])) start++;
                text = text[start..];
                _dropped++;
            }
            while (_entries.Count > 0 && (_entries.Count >= MaximumEntries || _characters + text.Length > MaximumCharacters))
            { _characters -= _entries.Dequeue().Text.Length; _dropped++; }
            _entries.Enqueue(new(++_sequence, DateTimeOffset.Now, error, text));
            _characters += text.Length; _revision++;
        }
    }
    public LuaOutputSnapshot Read()
    {
        lock (_sync) return new(_revision, _dropped, _entries.ToArray());
    }
    public void Clear()
    {
        lock (_sync) { _entries.Clear(); _characters = 0; _dropped = 0; _revision++; }
    }
}
