using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using DogeDebugger.Core.Process;
using DogeDebugger.Core.Search;
using Microsoft.Win32.SafeHandles;

namespace DogeDebugger.Core.Scripting;

/// <summary>Serialized by the owning address table; no Lua longjmp crosses managed frames.</summary>
internal sealed unsafe partial class NativeLuaExpression : IDisposable
{
    private sealed record CallbackContext(ITargetProcess Process, WeakReference<AddressExpressionResolver> Resolver)
    {
        public LuaTableFileBridge? Files { get; set; }
        public CancellationToken Cancellation { get; set; }
    }
    private readonly LuaHandle _handle;
    private readonly CallbackContext _callbacks;

    private sealed class LuaHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        private GCHandle _context;
        public LuaHandle(nint handle, GCHandle context) : base(true) { SetHandle(handle); _context = context; }
        protected override bool ReleaseHandle()
        {
            Destroy(handle);
            _context.Free();
            return true;
        }
    }

    public NativeLuaExpression(ITargetProcess process, AddressExpressionResolver resolver)
    {
        _callbacks = new CallbackContext(process, new(resolver));
        GCHandle context = GCHandle.Alloc(_callbacks);
        try
        {
            nint state = Create(&ReadValue, &ResolveSymbol, GCHandle.ToIntPtr(context));
            if (state == 0) throw new InvalidOperationException("Unable to create the native Lua expression runtime.");
            _handle = new(state, context);
        }
        catch { context.Free(); throw; }
    }

    public bool TryEvaluate(string expression, CheatTableEntry entry, ulong currentBase, out int value, out string error)
    {
        if (expression.Length > 65536 || expression.Contains('\0'))
        {
            value = 0;
            error = "Offset expression must be at most 65536 characters and contain no NUL characters.";
            return false;
        }
        byte[] message = new byte[2048];
        bool success = Evaluate(_handle, expression, currentBase, entry.Id ?? -1, entry.Description,
            entry.AddressExpression, entry.Offsets.Count, out value, message, message.Length) != 0;
        int length = Array.IndexOf(message, (byte)0);
        error = success ? string.Empty : Encoding.UTF8.GetString(message, 0, length < 0 ? message.Length : length);
        return success;
    }

    public string EvaluateValue(string expression, string oldValue, CheatTableEntry entry, ulong address)
    {
        if (expression.Length > 65536 || expression.Contains('\0') || oldValue.Length > 1024 || oldValue.Contains('\0'))
            throw new FormatException("Invalid value expression length or NUL character.");
        byte[] result = new byte[4096], error = new byte[2048];
        bool success = EvaluateValueNative(_handle, expression, oldValue, address, entry.Id ?? -1, entry.Description,
            entry.AddressExpression, entry.Offsets.Count, result, result.Length, error, error.Length) != 0;
        static string Text(byte[] bytes)
        {
            int length = Array.IndexOf(bytes, (byte)0);
            return Encoding.UTF8.GetString(bytes, 0, length < 0 ? bytes.Length : length);
        }
        if (!success) throw new FormatException(Text(error));
        return Text(result);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int ReadValue(nint user, int kind, ulong address, ulong* value)
    {
        try
        {
            var context = (CallbackContext)GCHandle.FromIntPtr(user).Target!;
            int size = kind switch { 0 => context.Process.Is64Bit ? 8 : 4, 5 => 4, 9 => 8, _ => kind };
            Span<byte> bytes = stackalloc byte[8];
            if (size is not (1 or 2 or 4 or 8) || !context.Process.TryReadBytes(address, bytes[..size])) return 0;
            *value = size switch { 1 => bytes[0], 2 => BinaryPrimitives.ReadUInt16LittleEndian(bytes),
                4 => BinaryPrimitives.ReadUInt32LittleEndian(bytes), _ => BinaryPrimitives.ReadUInt64LittleEndian(bytes) };
            return 1;
        }
        catch (Exception) { return 0; } // Reverse P/Invoke must never unwind into C/Lua.
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int ResolveSymbol(nint user, byte* text, nuint length, ulong* value)
    {
        try
        {
            var context = (CallbackContext)GCHandle.FromIntPtr(user).Target!;
            if (length > 65536 || !context.Resolver.TryGetTarget(out var resolver)) return 0;
            if (!resolver.TryResolve(Encoding.UTF8.GetString(text, checked((int)length)), out ulong address, out _)) return 0;
            *value = address;
            return 1;
        }
        catch (Exception) { return 0; }
    }

    public void Dispose() => _handle.Dispose();

    [LibraryImport("DogeLua", EntryPoint = "dd_lua_create")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial nint Create(delegate* unmanaged[Cdecl]<nint, int, ulong, ulong*, int> read,
        delegate* unmanaged[Cdecl]<nint, byte*, nuint, ulong*, int> symbol, nint user);
    [LibraryImport("DogeLua", EntryPoint = "dd_lua_destroy")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial void Destroy(nint handle);
    [LibraryImport("DogeLua", EntryPoint = "dd_lua_eval", StringMarshalling = StringMarshalling.Utf8)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int Evaluate(LuaHandle handle, string expression, ulong address, long recordId,
        string description, string addressText, int offsetCount, out int value, [Out] byte[] error, int errorSize);
    [LibraryImport("DogeLua", EntryPoint = "dd_lua_eval_value", StringMarshalling = StringMarshalling.Utf8)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int EvaluateValueNative(LuaHandle handle, string expression, string oldValue, ulong address, long recordId,
        string description, string addressText, int offsetCount, [Out] byte[] result, int resultSize, [Out] byte[] error, int errorSize);
}
