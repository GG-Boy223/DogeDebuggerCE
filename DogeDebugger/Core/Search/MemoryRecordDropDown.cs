namespace DogeDebugger.Core.Search;

public sealed record MemoryRecordChoice(string Value, string Description)
{
    public string Label => $"{Value} : {Description}";
}

public sealed record MemoryRecordDropDown(IReadOnlyList<MemoryRecordChoice> Choices,
    bool ReadOnly, bool DescriptionOnly, bool DisplayAsItem, string? Error = null)
{
    public static MemoryRecordDropDown Resolve(CheatTableDocument document, CheatTableEntry entry)
    {
        HashSet<CheatTableEntry> visited = [];
        while (!string.IsNullOrEmpty(entry.DropDownLink))
        {
            if (!visited.Add(entry)) return new([], false, false, false, "Dropdown links form a cycle.");
            CheatTableEntry? next = document.EnumerateEntries().FirstOrDefault(record =>
                record.Description.Equals(entry.DropDownLink, StringComparison.OrdinalIgnoreCase));
            if (next is null) return new([], false, false, false, $"Dropdown record not found: {entry.DropDownLink}.");
            entry = next;
        }
        List<MemoryRecordChoice> choices = [];
        foreach (string line in (entry.DropDownList ?? "").Replace("\r\n", "\n").Split('\n'))
        {
            if (line.Length == 0) continue;
            int colon = line.IndexOf(':');
            choices.Add(colon < 0 ? new("", line) : new(line[..colon], line[(colon + 1)..]));
        }
        return new(choices, entry.DropDownReadOnly, entry.DropDownDescriptionOnly, entry.DisplayAsDropDownItem);
    }

    public string Format(string rawValue)
    {
        if (!DisplayAsItem || Choices.Count == 0) return rawValue;
        MemoryRecordChoice? choice = Choices.FirstOrDefault(c => c.Value.Equals(rawValue, StringComparison.OrdinalIgnoreCase));
        if (choice is not null) return DescriptionOnly ? choice.Description : $"{rawValue} : {choice.Description}";
        return ReadOnly && DescriptionOnly ? Choices.LastOrDefault(c => c.Value == "*")?.Description ?? rawValue : rawValue;
    }
}
