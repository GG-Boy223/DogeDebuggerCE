using System.ComponentModel;
using System.Runtime.InteropServices;

namespace DogeDebugger.Debugger.UserMode;

public sealed partial class UserModeDebugger
{
    public ExtendedRegisterSnapshot GetExtendedRegisters()
    {
        ExtendedRegisterSnapshot result = ExtendedRegisterSnapshot.Unavailable("The debugger must be paused on a live thread.");
        ExecutePausedMutation(() =>
        {
            using DebugThreadHandle thread = new(NativeDebuggerMethods.OpenThread(NativeDebuggerMethods.ThreadGetContext, false, _currentThreadId));
            if (thread.IsInvalid)
            {
                result = ExtendedRegisterSnapshot.Unavailable(new Win32Exception(Marshal.GetLastWin32Error()).Message);
                return false;
            }
            try { result = ExtendedRegisterNative.Read(thread.DangerousGetHandle(), !_target.Is64Bit) with { ThreadId = _currentThreadId, PauseId = _pauseId }; }
            catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
            { result = ExtendedRegisterSnapshot.Unavailable(exception.Message); }
            return result.Error is null;
        });
        return result;
    }

    public bool SetExtendedRegisterValue(string name, ReadOnlySpan<byte> value, out string? error)
        => SetExtendedRegisterValue(_currentThreadId, name, value, out error);

    public bool SetExtendedRegisterValue(uint expectedThread, string name, ReadOnlySpan<byte> value, out string? error)
        => SetExtendedRegisterValueCore(expectedThread, null, name, value, out error);

    public bool SetExtendedRegisterValue(uint expectedThread, long expectedPause, string name, ReadOnlySpan<byte> value, out string? error)
        => SetExtendedRegisterValueCore(expectedThread, expectedPause, name, value, out error);

    private bool SetExtendedRegisterValueCore(uint expectedThread, long? expectedPause, string name, ReadOnlySpan<byte> value, out string? error)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 15 || name.Any(c => !char.IsAsciiLetterOrDigit(c)) || value.Length is < 1 or > 64)
        { error = "Invalid register name or value width."; return false; }
        byte[] bytes = value.ToArray();
        string normalized = name.Trim().ToUpperInvariant();
        if (normalized.StartsWith("FP", StringComparison.Ordinal)) normalized = "ST" + normalized[2..];
        string? failure = "The debugger must be paused on a live thread.";
        bool success = ExecutePausedMutation(() =>
        {
            if (expectedThread != _currentThreadId) { failure = "The selected thread changed; refresh registers before editing."; return false; }
            if (expectedPause.HasValue && expectedPause != _pauseId) { failure = "The target resumed since this register was captured; reopen the editor at the current pause."; return false; }
            using DebugThreadHandle thread = new(NativeDebuggerMethods.OpenThread(NativeDebuggerMethods.ThreadGetContext | NativeDebuggerMethods.ThreadSetContext, false, _currentThreadId));
            if (thread.IsInvalid) { failure = new Win32Exception(Marshal.GetLastWin32Error()).Message; return false; }
            try { failure = ExtendedRegisterNative.Write(thread.DangerousGetHandle(), !_target.Is64Bit, normalized, bytes); }
            catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
            { failure = exception.Message; }
            return failure is null;
        });
        error = success ? null : failure;
        return success;
    }
}
