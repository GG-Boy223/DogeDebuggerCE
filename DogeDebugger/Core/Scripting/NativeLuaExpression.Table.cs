using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using DogeDebugger.Core.Search;
using DogeDebugger.Debugger.Scripting;

namespace DogeDebugger.Core.Scripting;

internal sealed unsafe partial class NativeLuaExpression
{
    private bool _outputBound;
    internal void BindOutput()
    {
        if (_outputBound) return;
        BindOutputNative(_handle, &EmitOutput); _outputBound = true;
    }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void EmitOutput(nint user, byte* bytes, nuint length, int error)
    {
        try
        {
            var context = (CallbackContext)GCHandle.FromIntPtr(user).Target!;
            if (context.Resolver.TryGetTarget(out var resolver) && resolver.Output is { } journal)
                journal.Append(Encoding.UTF8.GetString(bytes, checked((int)length)), error != 0);
        }
        catch (Exception) { } // A diagnostic sink must never unwind across the native ABI.
    }
    internal void InvokeRecordDestroy(long id)
    {
        byte[] error = new byte[2048];
        if (RecordDestroyNative(_handle, id, error, error.Length) == 0) throw new FormatException(BufferText(error));
    }
    internal void BindRecords() => BindRecordsNative(_handle, &RecordOperation);
    internal void ForgetRecordCallbacks(long id) => ForgetRecordNative(_handle, id);
    internal bool InvokeRecordEvent(long id, bool active, bool before, bool current)
    {
        byte[] error = new byte[2048];
        if (RecordEventNative(_handle, id, active ? 1 : 0, before ? 1 : 0, current ? 1 : 0, out int allowed, error, error.Length) == 0)
            throw new FormatException(BufferText(error));
        return allowed != 0;
    }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int RecordOperation(nint user, int operation, long id, long argument, long second,
        byte* input, int inputSize, byte* output, int capacity, long* result, byte* error, int errorSize)
    {
        try
        {
            var context = (CallbackContext)GCHandle.FromIntPtr(user).Target!;
            if ((MemoryRecordOperation)operation != MemoryRecordOperation.ReleaseText) context.Cancellation.ThrowIfCancellationRequested();
            if (!context.Resolver.TryGetTarget(out var resolver) || resolver.MemoryRecords is null) throw new ObjectDisposedException("AddressList");
            *result = resolver.MemoryRecords.Invoke((MemoryRecordOperation)operation, id, argument, second,
                new ReadOnlySpan<byte>(input, inputSize), new Span<byte>(output, capacity));
            return 1;
        }
        catch (Exception exception)
        {
            if (errorSize > 0)
            {
                Span<byte> target = new(error, errorSize);
                Encoding.UTF8.GetEncoder().Convert(exception.Message.AsSpan(), target[..^1], false, out _, out int written, out _);
                target[written] = 0;
            }
            return 0;
        }
    }
    internal void BindFiles(Func<CheatTableDocument> document)
    {
        if (_callbacks.Files is not null) return;
        var resolverReference = _callbacks.Resolver;
        _callbacks.Files = new(() => resolverReference.TryGetTarget(out var resolver) && resolver.TableDocument is { } provider
            ? provider() : throw new ObjectDisposedException("Address table"));
        BindFilesNative(_handle, &FileOperation, &IsCancelled);
    }
    internal LuaScriptExecutionResult Execute(string source, CancellationToken cancellation)
    {
        if (source.Length > 1024 * 1024 || source.Contains('\0')) throw new FormatException("Table Lua source must be at most 1 MiB of characters and contain no NUL.");
        byte[] output = new byte[65536], error = new byte[2048];
        Stopwatch watch = Stopwatch.StartNew();
        bool success;
        int outputLength;
        _callbacks.Cancellation = cancellation;
        try { success = ExecuteNative(_handle, source, output, output.Length, out outputLength, error, error.Length) != 0; }
        finally { _callbacks.Cancellation = default; }
        return new() { Succeeded = success, OutputText = Encoding.UTF8.GetString(output, 0, outputLength), ErrorText = BufferText(error), Duration = watch.Elapsed };
    }
    private static string BufferText(byte[] bytes)
    {
        int end = Array.IndexOf(bytes, (byte)0);
        return Encoding.UTF8.GetString(bytes, 0, end < 0 ? bytes.Length : end);
    }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int IsCancelled(nint user)
        => ((CallbackContext)GCHandle.FromIntPtr(user).Target!).Cancellation.IsCancellationRequested ? 1 : 0;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FileOperation(nint user, int operation, long id, long argument, long second,
        byte* input, int inputSize, byte* output, int capacity, long* result, byte* error, int errorSize)
    {
        try
        {
            var context = (CallbackContext)GCHandle.FromIntPtr(user).Target!;
            context.Cancellation.ThrowIfCancellationRequested();
            *result = context.Files!.Invoke((TableFileOperation)operation, id, argument, second,
                new ReadOnlySpan<byte>(input, inputSize), new Span<byte>(output, capacity));
            return 1;
        }
        catch (Exception exception)
        {
            // Report only after returning to C: lua_error must not unwind a
            // reverse-P/Invoke frame. Bound UTF-8 conversion also cannot throw.
            if (errorSize > 0)
            {
                Span<byte> target = new(error, errorSize);
                Encoding.UTF8.GetEncoder().Convert(exception.Message.AsSpan(), target[..^1], false, out _, out int written, out _);
                target[written] = 0;
            }
            return 0;
        }
    }
    [LibraryImport("DogeLua", EntryPoint = "dd_lua_bind_files")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial void BindFilesNative(LuaHandle host,
        delegate* unmanaged[Cdecl]<nint, int, long, long, long, byte*, int, byte*, int, long*, byte*, int, int> callback,
        delegate* unmanaged[Cdecl]<nint, int> cancelled);
    [LibraryImport("DogeLua", EntryPoint = "dd_lua_bind_records")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial void BindRecordsNative(LuaHandle host,
        delegate* unmanaged[Cdecl]<nint, int, long, long, long, byte*, int, byte*, int, long*, byte*, int, int> callback);
    [LibraryImport("DogeLua", EntryPoint = "dd_lua_record_event")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int RecordEventNative(LuaHandle host, long id, int active, int before, int current, out int allowed, [Out] byte[] error, int errorSize);
    [LibraryImport("DogeLua", EntryPoint = "dd_lua_forget_record")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial void ForgetRecordNative(LuaHandle host, long id);
    [LibraryImport("DogeLua", EntryPoint = "dd_lua_record_destroy")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int RecordDestroyNative(LuaHandle host, long id, [Out] byte[] error, int errorSize);
    [LibraryImport("DogeLua", EntryPoint = "dd_lua_bind_output")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial void BindOutputNative(LuaHandle host, delegate* unmanaged[Cdecl]<nint, byte*, nuint, int, void> output);
    [LibraryImport("DogeLua", EntryPoint = "dd_lua_execute", StringMarshalling = StringMarshalling.Utf8)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int ExecuteNative(LuaHandle host, string source, [Out] byte[] output, int outputSize, out int outputLength, [Out] byte[] error, int errorSize);
}
