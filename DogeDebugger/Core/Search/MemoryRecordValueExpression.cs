using System.Globalization;

namespace DogeDebugger.Core.Search;

internal sealed record MemoryRecordValueReference(CheatTableEntry Entry, string Value);
internal sealed record PreparedRecordValue(string Text, bool IsLua, bool IsDynamic);

/// <summary>CE's value prepass is distinct from address syntax and Lua syntax.</summary>
internal static class MemoryRecordValueExpression
{
    internal static bool IsNumeric(CheatTableEntry entry) => entry.VariableType.ToUpperInvariant() is
        "BYTE" or "2 BYTES" or "4 BYTES" or "8 BYTES" or "FLOAT" or "DOUBLE" or "CUSTOM";

    internal static PreparedRecordValue Prepare(CheatTableEntry entry, string input, Func<string, MemoryRecordValueReference?>? lookup)
    {
        if (entry.IsString) return new(input, false, false);
        string value = input.Trim();
        bool numeric = IsNumeric(entry);
        if (numeric && value.Length > 65536) throw new FormatException("Value expression exceeds 65536 characters.");
        if (numeric && value.StartsWith('['))
        {
            if (value.Length < 3 || !value.EndsWith(']')) throw new FormatException("Unbalanced Lua value expression.");
            return new(value, true, true);
        }
        if (!numeric)
        {
            if (value.Length > 2 && value[0] == '(' && value[^1] == ')' && lookup?.Invoke(value[1..^1]) is { } reference)
                return new(reference.Value, false, true);
            return new(value, false, false);
        }
        int open = -1;
        bool math = false, replaced = false;
        for (int i = 0; i < value.Length; i++)
        {
            switch (value[i])
            {
                case '(':
                    if (open >= 0) math = true;
                    open = i;
                    break;
                case ')':
                    if (open >= 0 && lookup?.Invoke(value[(open + 1)..i]) is { } reference)
                    {
                        string replacement = ReferenceText(entry, reference);
                        value = value[..open] + replacement + value[(i + 1)..];
                        if (value.Length > 65536) throw new FormatException("Expanded value expression exceeds 65536 characters.");
                        // The substituted value is data. Do not interpret any
                        // parentheses inside it as another description lookup.
                        i = open + replacement.Length - 1;
                        replaced = true;
                    }
                    else math = true;
                    open = -1;
                    break;
                case '+' or '-' or '*' or '/':
                    if (i > 0) math = true;
                    break;
            }
        }
        if (math) return new("[" + value + "]", true, true);
        return new(value, false, replaced);
    }

    private static string ReferenceText(CheatTableEntry destination, MemoryRecordValueReference source)
    {
        string value = source.Value;
        if (!source.Entry.IsHexadecimal) return value;
        if (destination.VariableType.ToUpperInvariant() is "FLOAT" or "DOUBLE" && !destination.IsHexadecimal &&
            ulong.TryParse(value, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out ulong bits))
            return destination.VariableType.Equals("Float", StringComparison.OrdinalIgnoreCase)
                ? BitConverter.Int32BitsToSingle(unchecked((int)bits)).ToString("R", CultureInfo.InvariantCulture)
                : BitConverter.Int64BitsToDouble(unchecked((long)bits)).ToString("R", CultureInfo.InvariantCulture);
        return destination.IsHexadecimal ? value : "0x" + value;
    }
}
