using System.Globalization;
using DogeDebugger.Core.Modules;
using DogeDebugger.Core.Process;
using DogeDebugger.Core.Scripting;

namespace DogeDebugger.Core.Search;

public sealed record PointerResolutionStep(int OffsetIndex, ulong PointerAddress, ulong? PointerValue, int? Offset, ulong? Address, string? Error);

/// <summary>Resolves CT addresses and owns target-bound dynamic-offset state.</summary>
public sealed class AddressExpressionResolver : IDisposable
{
    private readonly ITargetProcess process;
    private readonly Func<IReadOnlyList<ModuleDescriptor>> modules;
    private readonly Func<string, ulong?>? symbolLookup;
    private readonly TimeProvider _clock;
    private readonly Dictionary<CheatTableEntry, OffsetCache> _offsets = [];
    private readonly HashSet<CheatTableEntry> _evaluating = [];
    private readonly HashSet<CheatTableEntry> _evaluatingOffsets = [];
    internal bool IsEvaluating(CheatTableEntry entry) => _evaluating.Contains(entry) || _evaluatingOffsets.Contains(entry);
    private NativeLuaExpression? _lua;
    internal Func<CheatTableDocument>? TableDocument { get; set; }
    internal LuaMemoryRecordBridge? MemoryRecords { get; set; }
    internal LuaOutputJournal? Output { get; set; }
    private NativeLuaExpression Lua
    {
        get
        {
            _lua ??= new NativeLuaExpression(process, this);
            _lua.BindOutput();
            if (TableDocument is not null) _lua.BindFiles(TableDocument);
            if (MemoryRecords is not null) _lua.BindRecords();
            return _lua;
        }
    }
    internal DogeDebugger.Debugger.Scripting.LuaScriptExecutionResult ExecuteTableScript(string source, CancellationToken token) => Lua.Execute(source, token);
    internal MemoryCustomType GetCustomType(string name) => Lua.GetCustomType(name);
    internal IReadOnlyList<MemoryCustomTypeInfo> GetCustomTypes() => Lua.GetCustomTypes();
    internal IDisposable PinCustomScan(MemoryCustomType type, CancellationToken token) => Lua.PinCustomScan(type, token);
    internal bool InvokeRecordEvent(CheatTableEntry entry, bool active, bool before, bool current)
        => _lua is null || MemoryRecords is null || _lua.InvokeRecordEvent(MemoryRecords.Id(entry), active, before, current);
    internal void InvokeRecordDestroy(CheatTableEntry entry)
    {
        if (_lua is not null && MemoryRecords is not null) _lua.InvokeRecordDestroy(MemoryRecords.Id(entry));
    }
    internal void ForgetRecordCallbacks(CheatTableEntry entry)
    {
        if (_lua is not null && MemoryRecords?.ExistingId(entry) is > 0 and var id) _lua.ForgetRecordCallbacks(id);
    }
    private sealed record OffsetCache(int Revision, OffsetState[] States);
    private sealed class OffsetState(MemoryRecordOffset definition)
    {
        public MemoryRecordOffset Definition { get; } = definition;
        public bool Evaluated, Forced;
        public long Timestamp;
        public int Value;
        public string? Error;
    }

    public AddressExpressionResolver(ITargetProcess process, Func<IReadOnlyList<ModuleDescriptor>> modules,
        Func<string, ulong?>? symbolLookup = null) : this(process, modules, symbolLookup, TimeProvider.System) { }

    public AddressExpressionResolver(ITargetProcess process, Func<IReadOnlyList<ModuleDescriptor>> modules,
        Func<string, ulong?>? symbolLookup, TimeProvider clock)
    {
        this.process = process; this.modules = modules; this.symbolLookup = symbolLookup; _clock = clock;
    }

    public void Forget(CheatTableEntry entry) => _offsets.Remove(entry);
    public void RequestFullRefresh()
    {
        foreach (var state in _offsets.Values.SelectMany(cache => cache.States))
            if (state.Error is not null || state.Definition.UpdateOnFullRefresh) state.Forced = true;
    }
    public void Clear()
    {
        _offsets.Clear();
        _lua?.Dispose();
        _lua = null;
    }
    public void Dispose() => Clear();
    internal string EvaluateValue(string expression, string currentValue, CheatTableEntry entry, ulong address)
    {
        if (!_evaluating.Add(entry)) throw new FormatException("Recursive MemoryRecord expression.");
        try
        {
            return Lua.EvaluateValue(expression, currentValue, entry, address);
        }
        catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException or InvalidOperationException)
        {
            throw new NotSupportedException("Native Lua value runtime is unavailable: " + exception.Message, exception);
        }
        finally { _evaluating.Remove(entry); }
    }
    public bool TryResolve(string expression, out ulong address, out string error, ulong? parentAddress = null)
    {
        try
        {
            string source = expression.Trim();
            if (source.Length == 0) throw new FormatException("Address expression is empty.");
            if (source[0] is '+' or '-')
            {
                if (parentAddress is null) throw new FormatException("Relative address requires a resolved parent.");
                source = $"{parentAddress:X}" + source;
            }
            Parser parser = new(this, source);
            address = parser.Parse();
            if (!process.Is64Bit && address > uint.MaxValue) throw new OverflowException("Address exceeds the x86 address space.");
            error = string.Empty;
            return true;
        }
        catch (Exception exception) when (exception is FormatException or OverflowException or InvalidOperationException)
        {
            address = 0;
            error = exception.Message;
            return false;
        }
    }

    public bool TryResolve(CheatTableEntry entry, out ulong address, out string error, ulong? parentAddress = null)
        => TryResolveCore(entry, out address, out error, parentAddress, null);

    public bool TryResolveWithSteps(CheatTableEntry entry, out ulong address, out string error,
        ICollection<PointerResolutionStep> steps, ulong? parentAddress = null)
        => TryResolveCore(entry, out address, out error, parentAddress, steps);

    private bool TryResolveCore(CheatTableEntry entry, out ulong address, out string error, ulong? parentAddress,
        ICollection<PointerResolutionStep>? steps)
    {
        if (!TryResolve(entry.AddressExpression, out address, out error, parentAddress)) return false;
        OffsetState[] states;
        try
        {
            if (!_offsets.TryGetValue(entry, out var cache) || cache.Revision != entry.OffsetRevision)
            {
                var definitions = entry.OffsetDefinitions;
                if (definitions.Count > 128) throw new FormatException("Pointer chain exceeds 128 offsets.");
                foreach (var definition in definitions) definition.Validate();
                _offsets[entry] = cache = new(entry.OffsetRevision, definitions.Select(d => new OffsetState(d)).ToArray());
            }
            states = cache.States;
        }
        catch (Exception exception) when (exception is FormatException or OverflowException)
        {
            address = 0; error = exception.Message; return false;
        }
        for (int index = states.Length - 1; index >= 0; index--)
        {
            ulong pointerAddress = address;
            if (!TryReadPointer(address, out ulong pointer))
            {
                error = $"Unreadable pointer at 0x{address:X}.";
                steps?.Add(new(index, pointerAddress, null, null, null, error));
                address = 0;
                return false;
            }
            if (pointer == 0)
            {
                address = 0;
                error = "Pointer chain contains a null pointer.";
                steps?.Add(new(index, pointerAddress, pointer, null, null, error));
                return false;
            }
            if (!TryOffset(entry, states[index], pointer, out int delta, out error))
            {
                error = $"Offset {index}: {error}";
                steps?.Add(new(index, pointerAddress, pointer, null, null, error));
                address = 0;
                return false;
            }
            if (!TryAdd(pointer, delta, out address) || (!process.Is64Bit && address > uint.MaxValue))
            {
                address = 0;
                error = "Pointer offset overflows the target address space.";
                steps?.Add(new(index, pointerAddress, pointer, delta, null, error));
                return false;
            }
            steps?.Add(new(index, pointerAddress, pointer, delta, address, null));
        }
        return true;
    }

    private bool TryOffset(CheatTableEntry entry, OffsetState state, ulong currentBase, out int value, out string error)
    {
        if (_evaluatingOffsets.Contains(entry)) { value = 0; error = "Recursive MemoryRecord offset expression."; return false; }
        string text = state.Definition.Expression.Trim();
        bool negative = text.StartsWith('-');
        string digits = text.StartsWith('-') || text.StartsWith('+') ? text[1..] : text;
        NumberStyles style = NumberStyles.AllowHexSpecifier;
        if (digits.StartsWith('#')) { style = NumberStyles.None; digits = digits[1..]; }
        else if (digits.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) digits = digits[2..];
        else if (digits.StartsWith('$')) digits = digits[1..];
        if (ulong.TryParse(digits, style, CultureInfo.InvariantCulture, out ulong raw))
        {
            value = unchecked((int)(negative ? 0UL - raw : raw));
            error = string.Empty;
            return true;
        }
        long now = _clock.GetTimestamp();
        if (!state.Forced && state.Evaluated &&
            (state.Definition.UpdateOnFullRefresh && state.Error is null || state.Definition.IntervalMilliseconds is int interval &&
                _clock.GetElapsedTime(state.Timestamp, now).TotalMilliseconds < interval))
        {
            value = state.Value; error = state.Error ?? string.Empty; return state.Error is null;
        }
        state.Forced = false;
        state.Evaluated = true;
        state.Timestamp = now;
        state.Value = 0;
        try
        {
            try
            {
                state.Value = unchecked((int)new Parser(this, text, wrapArithmetic: true).Parse());
                state.Error = null;
            }
            catch (Exception exception) when (exception is FormatException or OverflowException or InvalidOperationException)
            {
                if (!_evaluatingOffsets.Add(entry)) throw new FormatException("Recursive MemoryRecord offset expression.");
                try { state.Error = Lua.TryEvaluate(text, entry, currentBase, out state.Value, out string luaError) ? null : luaError; }
                finally { _evaluatingOffsets.Remove(entry); }
            }
        }
        catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException or InvalidOperationException or FormatException)
        {
            state.Error = exception.Message;
        }
        value = state.Value;
        error = state.Error ?? string.Empty;
        return state.Error is null;
    }

    private bool TryReadPointer(ulong address, out ulong value)
    {
        Span<byte> bytes = stackalloc byte[8];
        int size = process.Is64Bit ? 8 : 4;
        bool read = address != 0 && process.TryReadBytes(address, bytes[..size]);
        value = !read ? 0 : size == 8 ? BitConverter.ToUInt64(bytes) : BitConverter.ToUInt32(bytes);
        return read;
    }

    private static bool TryAdd(ulong address, long offset, out ulong result)
    {
        if (offset >= 0 && address <= ulong.MaxValue - (ulong)offset) { result = address + (ulong)offset; return true; }
        if (offset < 0 && address >= (ulong)-offset) { result = address - (ulong)-offset; return true; }
        result = 0;
        return false;
    }

    private ulong ResolveAtom(string token, bool quoted)
    {
        ulong? symbol = symbolLookup?.Invoke(token);
        if (symbol.HasValue) return symbol.Value;
        ModuleDescriptor? module = modules().FirstOrDefault(m => m.Name.Equals(token, StringComparison.OrdinalIgnoreCase));
        if (module is not null) return module.BaseAddress;
        if (quoted) throw new FormatException($"Module or symbol is not loaded: {token}.");
        NumberStyles style = NumberStyles.AllowHexSpecifier;
        if (token.StartsWith('#')) { style = NumberStyles.None; token = token[1..]; }
        else if (token.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) token = token[2..];
        else if (token.StartsWith('$')) token = token[1..];
        if (ulong.TryParse(token, style, CultureInfo.InvariantCulture, out ulong value)) return value;
        throw new FormatException($"Unresolved address symbol: {token}.");
    }

    private sealed class Parser(AddressExpressionResolver resolver, string source, bool wrapArithmetic = false)
    {
        private int _position;
        public ulong Parse()
        {
            ulong result = Sum(0);
            WhiteSpace();
            if (_position != source.Length) throw new FormatException($"Unexpected address token at {_position + 1}.");
            return result;
        }
        private ulong Sum(int depth)
        {
            if (depth > 64) throw new FormatException("Address expression nesting exceeds 64 levels.");
            ulong value = Product(depth);
            while (true)
            {
                WhiteSpace();
                if (_position == source.Length || source[_position] is not ('+' or '-')) return value;
                char operation = source[_position++];
                ulong operand = Product(depth);
                value = wrapArithmetic ? operation == '+' ? unchecked(value + operand) : unchecked(value - operand)
                    : operation == '+' ? checked(value + operand) : checked(value - operand);
            }
        }
        private ulong Product(int depth)
        {
            ulong value = Atom(depth);
            while (true)
            {
                WhiteSpace();
                if (_position == source.Length || source[_position] != '*') return value;
                _position++;
                ulong operand = Atom(depth);
                value = wrapArithmetic ? unchecked(value * operand) : checked(value * operand);
            }
        }
        private ulong Atom(int depth)
        {
            WhiteSpace();
            if (_position == source.Length) throw new FormatException("Missing address operand.");
            char first = source[_position++];
            if (first is '+' or '-')
            {
                if (depth >= 64) throw new FormatException("Address expression nesting exceeds 64 levels.");
                ulong operand = Atom(depth + 1);
                return first == '+' ? operand : wrapArithmetic ? unchecked(0UL - operand) : checked(0UL - operand);
            }
            if (first is '[' or '(')
            {
                ulong value = Sum(depth + 1);
                WhiteSpace();
                if (_position == source.Length || source[_position++] != (first == '[' ? ']' : ')'))
                    throw new FormatException("Unbalanced address expression.");
                if (first == '(') return value;
                if (!resolver.TryReadPointer(value, out ulong pointer)) throw new InvalidOperationException($"Unreadable pointer at 0x{value:X}.");
                return pointer;
            }
            bool quoted = first == '"';
            int start = quoted ? _position : --_position;
            if (quoted)
            {
                while (_position < source.Length && source[_position] != '"') _position++;
                if (_position == source.Length) throw new FormatException("Unterminated module name.");
                return resolver.ResolveAtom(source[start.._position++], true);
            }
            while (_position < source.Length && !char.IsWhiteSpace(source[_position]) && source[_position] is not ('+' or '-' or '*' or '[' or ']' or '(' or ')')) _position++;
            if (start == _position) throw new FormatException("Invalid address operand.");
            return resolver.ResolveAtom(source[start.._position], false);
        }
        private void WhiteSpace() { while (_position < source.Length && char.IsWhiteSpace(source[_position])) _position++; }
    }
}
