using System.ComponentModel;
using System.Runtime.InteropServices;
using DogeDebugger.Debugger.Breakpoints;

namespace DogeDebugger.Debugger.UserMode;

public sealed partial class UserModeDebugger
{
    private bool AddStepBreakpoint(ulong address, uint threadId, ulong stackPointer)
    {
        if (Breakpoints.Find(address) is { IsEnabled: true }) return true;
        if (!Breakpoints.Add(address, temporary: true)) return false;
        BreakpointEntry entry = Breakpoints.Find(address)!;
        entry.TemporaryThreadId = threadId;
        entry.MinimumStackPointer = stackPointer;
        return true;
    }

    private bool ContinueDebugEvent(uint processId, uint threadId, uint status)
    {
        bool success = NativeDebuggerMethods.ContinueDebugEvent(processId, threadId, status);
        if (success) _pendingEvent = null;
        return success;
    }

    private bool TerminateTarget()
    {
        using DebugThreadHandle process = new(Core.Native.NativeMethods.OpenProcess(
            Core.Native.NativeMethods.ProcessTerminate, false, _target.ProcessId));
        return !process.IsInvalid && NativeDebuggerMethods.TerminateProcess(process.DangerousGetHandle(), 0);
    }

    private bool ExecutePausedMutation(Func<bool> mutation)
    {
        if (!_attached || !_paused) return false;
        if (Environment.CurrentManagedThreadId == _eventLoopThreadId) return mutation();
        TaskCompletionSource<bool> completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _commands.Writer.TryWrite(new(DebuggerCommandKind.MutatePausedState, completion, mutation));
        Task.WhenAny(completion.Task, _eventLoop!).GetAwaiter().GetResult();
        return completion.Task.IsCompleted && completion.Task.GetAwaiter().GetResult();
    }

    private static uint EncodeHardwareLength(int size) => size switch
    {
        1 => 0,
        2 => 1,
        4 => 3,
        8 => 2,
        _ => throw new ArgumentOutOfRangeException(nameof(size))
    };

    private void ScheduleHardwareBreakpoints()
    {
        if (!_attached || _processExited)
        {
            return;
        }

        if (Environment.CurrentManagedThreadId == _eventLoopThreadId)
        {
            ApplyHardwareBreakpoints();
            return;
        }

        TaskCompletionSource<bool> completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _commands.Writer.TryWrite(new DebuggerCommand(DebuggerCommandKind.ApplyHardwareBreakpoints, completion));
        // The public manager's synchronous Add/Enable contract means the caller
        // may resume or modify the target immediately after this event returns.
        Task.WhenAny(completion.Task, _eventLoop!).GetAwaiter().GetResult();
    }

    private void SuspendPeerThreads(uint steppingThread)
    {
        // INT3 temporarily replaces a process-wide byte. While that byte is
        // restored, other threads must not run past it before the TF event.
        using System.Diagnostics.Process process =
            System.Diagnostics.Process.GetProcessById(_target.ProcessId);
        foreach (System.Diagnostics.ProcessThread thread in process.Threads)
        {
            if ((uint)thread.Id == steppingThread)
            {
                continue;
            }

            SuspendPeer((uint)thread.Id);
        }
        if (_suspendedPeers.Remove(steppingThread, out var resumed))
        { NativeDebuggerMethods.ResumeThread(resumed.DangerousGetHandle()); resumed.Dispose(); }
        _steppingOwner = steppingThread;
    }

    private void SuspendPeer(uint threadId)
    {
        if (_suspendedPeers.ContainsKey(threadId)) return;
        DebugThreadHandle handle = new(NativeDebuggerMethods.OpenThread(NativeDebuggerMethods.ThreadSuspendResume, false, threadId));
        if (!handle.IsInvalid && NativeDebuggerMethods.SuspendThread(handle.DangerousGetHandle()) != uint.MaxValue)
            _suspendedPeers.Add(threadId, handle);
        else handle.Dispose();
    }
    private void BeginBreakpointContinuation(uint threadId, PostBreakpointAction action, ulong target = 0, ulong stackPointer = 0)
    {
        _breakpointContinuations[threadId] = new(action, target, stackPointer);
        if (_breakpointContinuations.Count > 1)
            Diagnostic?.Invoke($"Queued breakpoint restoration: thread={threadId}, pending={_breakpointContinuations.Count}.");
        // More than one INT3 can already be queued when Windows reports the
        // first. Keep every thread's TF completion rather than overwriting it.
        if (_steppingOwner == 0 || !_breakpointContinuations.ContainsKey(_steppingOwner)) _steppingOwner = threadId;
        SuspendPeerThreads(_steppingOwner);
        SetTrapFlag(threadId, enabled: true);
    }
    private void RearmSoftwareBreakpoints()
    { if (_breakpointContinuations.Count == 0) Breakpoints.ArmAll(); }
    private void ClearBreakpointContinuations()
    {
        foreach (uint thread in _breakpointContinuations.Keys) SetTrapFlag(thread, enabled: false);
        _breakpointContinuations.Clear(); _steppingOwner = 0;
    }
    private void AdvanceBreakpointContinuations()
    {
        if (_breakpointContinuations.Count > 0)
        {
            SuspendPeerThreads(_breakpointContinuations.Keys.First());
            return;
        }
        _steppingOwner = 0;
        Breakpoints.ArmAll(); ResumePeerThreads();
    }

    private void ResumePeerThreads()
    {
        foreach (DebugThreadHandle handle in _suspendedPeers.Values)
        {
            NativeDebuggerMethods.ResumeThread(handle.DangerousGetHandle());
            handle.Dispose();
        }

        _suspendedPeers.Clear();
    }

    private unsafe void SetResumeFlag(uint threadId)
    {
        using DebugThreadHandle handle = new(NativeDebuggerMethods.OpenThread(
            NativeDebuggerMethods.ThreadGetContext | NativeDebuggerMethods.ThreadSetContext,
            false, threadId));
        bool success;
        if (_target.Is64Bit)
        {
            NativeDebuggerMethods.Context64 context = new()
            {
                ContextFlags = NativeDebuggerMethods.ContextAmd64 | ContextControl
            };
            success = NativeDebuggerMethods.GetThreadContext(handle.DangerousGetHandle(), &context);
            context.EFlags |= 0x10000;
            success = success && NativeDebuggerMethods.SetThreadContext(handle.DangerousGetHandle(), &context);
        }
        else
        {
            NativeDebuggerMethods.Context32 context = new() { ContextFlags = ContextI386 | ContextControl };
            success = NativeDebuggerMethods.Wow64GetThreadContext(handle.DangerousGetHandle(), &context);
            context.EFlags |= 0x10000;
            success = success && NativeDebuggerMethods.Wow64SetThreadContext(handle.DangerousGetHandle(), &context);
        }

        if (!success)
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not set the hardware breakpoint resume flag.");
        }
    }
}
