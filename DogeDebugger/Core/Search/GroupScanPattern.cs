using System.Collections.Immutable;
using System.Globalization;
using System.Text;

namespace DogeDebugger.Core.Search;

[Flags]
public enum GroupPointerKind { None = 0, Static = 1, Dynamic = 2, Executable = 4 }

public sealed record GroupScanElement
{
    public string TypeCode { get; internal init; } = "";
    public string SourceCommand { get; internal init; } = "";
    public MemoryValueKind Kind { get; internal init; }
    public int Size { get; internal init; }
    public int OrderedOffset { get; internal init; }
    public string Value { get; internal init; } = "";
    public string? SecondValue { get; internal init; }
    public bool Picked { get; internal init; }
    public bool Wildcard { get; internal init; }
    public bool Signed { get; internal init; }
    public GroupPointerKind PointerKind { get; internal init; }
    internal ulong IntegerValue { get; init; }
    internal ulong IntegerSecond { get; init; }
    internal double Minimum { get; init; }
    internal double Maximum { get; init; }
    internal ImmutableArray<byte> Text { get; init; } = [];
    public bool IsRange => SecondValue is not null;
    public string Command => TypeCode + (IsRange ? "R" : "") + (Picked ? "P" : "");
}

/// <summary>Immutable CE group expression, compiled once per scan generation.</summary>
public sealed partial class GroupScanPattern
{
    public const int MaximumBlockSize = 1024 * 1024;
    public const int MaximumElements = 1024;
    internal const int MaximumPayloadSize = MaximumBlockSize + MaximumElements * 4;
    public string Source { get; }
    public int PointerSize { get; }
    public int BlockSize { get; }
    public int BlockAlignment { get; }
    public bool OutOfOrder { get; }
    public bool TypeAligned { get; }
    public ImmutableArray<GroupScanElement> Elements { get; }
    internal int PayloadSize { get; }
    internal bool RequiresPointerMap => Elements.Any(element => element.PointerKind != GroupPointerKind.None);

    private GroupScanPattern(string source, int pointerSize, int blockSize, int blockAlignment,
        bool outOfOrder, bool typeAligned, ImmutableArray<GroupScanElement> elements)
    {
        Source = source; PointerSize = pointerSize; BlockSize = blockSize; BlockAlignment = blockAlignment;
        OutOfOrder = outOfOrder; TypeAligned = typeAligned; Elements = elements;
        PayloadSize = checked(elements.Length * 4 + elements.Sum(element => element.Size));
    }

    public static GroupScanPattern Parse(string source, int pointerSize)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (pointerSize is not (4 or 8)) throw new ArgumentOutOfRangeException(nameof(pointerSize));
        if (source.Length > MaximumBlockSize * 2) throw new FormatException("分组表达式过长。");
        List<GroupScanElement> elements = [];
        int alignment = 4, blockSize = 0, total = 0;
        bool unordered = false, aligned = false;
        foreach (string token in Tokenize(source))
        {
            int colon = FindColon(token);
            if (colon <= 0) throw new FormatException($"分组字段缺少类型或冒号：{token}");
            string command = token[..colon].ToUpperInvariant(), value = token[(colon + 1)..];
            if (command == "BA") { alignment = PositiveSize(value, int.MaxValue, "BA 块对齐"); continue; }
            if (command == "BS") { blockSize = PositiveSize(value, MaximumBlockSize, "BS 块大小"); continue; }
            if (command == "OOO")
            {
                unordered = true;
                aligned = value.ToUpperInvariant() switch { "A" => true, "U" => false, _ => throw new FormatException("OOO 只接受 A（按类型对齐）或 U（逐字节）。") };
                continue;
            }
            if (elements.Count == MaximumElements) throw new FormatException($"分组最多包含 {MaximumElements} 个元素。");
            var element = ParseElement(command, value, pointerSize, total) with { SourceCommand = command };
            total = checked(total + element.Size);
            if (total > MaximumBlockSize) throw new FormatException("分组元素总长度不能超过 1 MiB。");
            elements.Add(element);
        }
        if (elements.Count == 0) throw new FormatException("请至少输入一个分组元素，例如 4:100 4:200。");
        if (blockSize == 0) blockSize = total;
        if ((!unordered && blockSize < total) || elements.Any(element => element.Size > blockSize))
            throw new FormatException("块大小不足以容纳分组元素。");
        if (unordered && elements.Any(element => element.Wildcard))
            throw new FormatException("CE 无序分组不允许通配元素、空值、W 间隔或通配指针。");
        if (!elements.Any(element => element.Picked))
            for (int i = 0; i < elements.Count; i++) elements[i] = elements[i] with { Picked = true };
        return new(source.Trim(), pointerSize, blockSize, alignment, unordered, aligned, elements.ToImmutableArray());
    }

    private static GroupScanElement ParseElement(string command, string value, int pointerSize, int offset)
    {
        if (command.StartsWith('C')) throw new NotSupportedException("分组自定义类型需要自定义类型注册器；当前不能执行 C(...) 元素。");
        string type = command.StartsWith("SU", StringComparison.Ordinal) ? "SU" : command[..1];
        int size = type switch { "1" => 1, "2" => 2, "4" or "F" => 4, "8" or "D" => 8, "P" => pointerSize, "S" or "SU" or "W" => 0,
            _ => throw new FormatException($"未知分组类型：{command}") };
        string modifiers = command[type.Length..];
        if (modifiers.Any(c => c is not ('R' or 'P')) || modifiers.Count(c => c == 'R') > 1 || modifiers.Count(c => c == 'P') > 1)
            throw new FormatException($"无效分组修饰符：{command}");
        bool range = modifiers.Contains('R'), picked = modifiers.Contains('P');
        if (type is "S" or "SU" or "W")
        {
            if (range) throw new FormatException("字符串和间隔不接受范围修饰符 R。");
            if (type == "W") size = PositiveSize(value, MaximumBlockSize, "W 间隔");
            else
            {
                if (value.StartsWith('\''))
                {
                    if (value.Length < 2 || !value.EndsWith('\'')) throw new FormatException("字符串引号不完整。");
                    value = value[1..^1];
                }
                if (value.Contains('\'')) throw new FormatException("分组字符串暂不接受嵌入的单引号。");
                size = (type == "SU" ? Encoding.Unicode : Encoding.UTF8).GetByteCount(value);
                if (size == 0) throw new FormatException("字符串元素不能为空；使用 W:N 指定通配间隔。");
            }
            return new() { TypeCode = type, Kind = type == "SU" ? MemoryValueKind.Utf16String : MemoryValueKind.Utf8String,
                Size = size, OrderedOffset = offset, Value = value, Picked = picked, Wildcard = type == "W",
                Text = type == "W" ? [] : (type == "SU" ? Encoding.Unicode : Encoding.UTF8).GetBytes(value).ToImmutableArray() };
        }
        bool wildcard = value is "" or "*";
        if (range && wildcard) throw new FormatException("范围元素必须提供两个端点。");
        GroupPointerKind pointer = GroupPointerKind.None;
        if (type == "P")
        {
            pointer = value.ToUpperInvariant() switch { "S" => GroupPointerKind.Static, "D" => GroupPointerKind.Dynamic,
                "E" => GroupPointerKind.Executable, "" or "*" => GroupPointerKind.Static | GroupPointerKind.Dynamic, _ => GroupPointerKind.None };
            if (range) throw new FormatException("指针范围请使用 4R 或 8R；P 接受常量、*、S、D、E。");
            wildcard = pointer != GroupPointerKind.None;
        }
        bool floating = type is "F" or "D";
        string first = value; string? second = null;
        if (range) (first, second) = SplitRange(value, floating);
        bool signed = !floating && (first.StartsWith('-') || second?.StartsWith('-') == true);
        ulong integer = 0, integer2 = 0; double min = 0, max = 0;
        if (!wildcard)
        {
            if (floating)
            {
                double number = Float(first);
                if (second is not null) { min = number; max = Float(second); if (min > max) (min, max) = (max, min); }
                else
                {
                    int dot = first.IndexOfAny(['.', ',']); int precision = dot < 0 ? 0 : first.Length - dot - 1;
                    if (precision > 37) throw new FormatException("分组浮点数的小数精度不能超过 37 位。");
                    double tolerance = Math.Pow(10, -precision); min = number - tolerance; max = number + tolerance;
                }
            }
            else
            {
                integer = Integer(first) & Mask(size);
                if (second is not null)
                {
                    integer2 = Integer(second) & Mask(size);
                    if (signed ? SignedInteger(integer, size) > SignedInteger(integer2, size) : integer > integer2)
                        (integer, integer2) = (integer2, integer);
                }
            }
        }
        MemoryValueKind kind = floating ? type == "F" ? MemoryValueKind.Single : MemoryValueKind.Double : (size, signed) switch
        { (1, false) => MemoryValueKind.Byte, (1, true) => MemoryValueKind.SByte, (2, false) => MemoryValueKind.UInt16,
            (2, true) => MemoryValueKind.Int16, (4, false) => MemoryValueKind.UInt32, (4, true) => MemoryValueKind.Int32,
            (8, false) => MemoryValueKind.UInt64, _ => MemoryValueKind.Int64 };
        return new() { TypeCode = type, Kind = kind, Size = size, OrderedOffset = offset, Value = first, SecondValue = second,
            Picked = picked, Wildcard = wildcard, Signed = signed, PointerKind = pointer,
            IntegerValue = integer, IntegerSecond = integer2, Minimum = min, Maximum = max };
    }

    private static (string, string) SplitRange(string text, bool floating)
    {
        for (int i = 1; i + 1 < text.Length; i++)
        {
            if (text[i] != '-') continue;
            string first = text[..i], second = text[(i + 1)..];
            try
            {
                if (floating) { _ = Float(first); _ = Float(second); }
                else { _ = Integer(first); _ = Integer(second); }
                return (first, second);
            }
            catch (FormatException) { } // A minus may belong to a sign or exponent, not the range delimiter.
        }
        throw new FormatException($"范围需要两个有效端点，例如 4R:10-20 或 4R:-10--2：{text}");
    }
    private static ulong Mask(int size) => size == 8 ? ulong.MaxValue : (1UL << (size * 8)) - 1;
    internal static long SignedInteger(ulong value, int size) => size switch
    { 1 => unchecked((sbyte)value), 2 => unchecked((short)value), 4 => unchecked((int)value), _ => unchecked((long)value) };
    private static double Float(string text)
    {
        if (!double.TryParse(text.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out double number) || !double.IsFinite(number))
            throw new FormatException($"无效有限浮点数：{text}");
        return number;
    }
    private static ulong Integer(string text)
    {
        bool negative = text.StartsWith('-'); string digits = negative ? text[1..] : text.TrimStart('+');
        bool hex = digits.StartsWith('$') || digits.StartsWith("0x", StringComparison.OrdinalIgnoreCase);
        if (hex) digits = digits.StartsWith('$') ? digits[1..] : digits[2..];
        if (ulong.TryParse(digits, hex ? NumberStyles.AllowHexSpecifier : NumberStyles.None, CultureInfo.InvariantCulture, out ulong value) &&
            (!negative || value <= 1UL << 63)) return negative ? unchecked(0UL - value) : value;
        // StrToQWordEx accepts decimal floating literals by truncating toward zero.
        if (!hex && decimal.TryParse(text.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out decimal number))
        {
            number = decimal.Truncate(number);
            if (number >= long.MinValue && number <= ulong.MaxValue) return number < 0 ? unchecked((ulong)(long)number) : (ulong)number;
        }
        throw new FormatException($"无效 64 位整数：{text}");
    }
    private static int PositiveSize(string text, int maximum, string label)
    {
        ulong value = Integer(text);
        if (value == 0 || value > (uint)maximum || text.IndexOfAny(['.', ',']) >= 0) throw new FormatException($"{label} 必须是 1–{maximum} 的整数。");
        return (int)value;
    }
    private static int FindColon(string token)
    {
        int depth = 0;
        for (int i = 0; i < token.Length; i++)
        { if (token[i] == '(') depth++; else if (token[i] == ')') depth--; else if (token[i] == ':' && depth == 0) return i; }
        return -1;
    }
    private static IEnumerable<string> Tokenize(string source)
    {
        int start = 0, depth = 0; bool quoted = false;
        for (int i = 0; i < source.Length; i++)
        {
            char c = source[i];
            if (c == '\'') quoted = !quoted;
            else if (!quoted && c == '(') depth++;
            else if (!quoted && c == ')') { if (--depth < 0) throw new FormatException("分组表达式括号不匹配。"); }
            if (!quoted && depth == 0 && char.IsWhiteSpace(c))
            { if (i > start) yield return source[start..i]; start = i + 1; }
        }
        if (quoted || depth != 0) throw new FormatException("分组表达式的引号或括号不完整。");
        if (start < source.Length) yield return source[start..];
    }
}
