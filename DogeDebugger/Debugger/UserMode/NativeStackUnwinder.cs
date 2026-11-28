using System.Runtime.InteropServices;
using DogeDebugger.Core.Process;
using DogeDebugger.Core.Symbols;

namespace DogeDebugger.Debugger.UserMode;

public readonly record struct NativeStackFrame(ulong InstructionPointer, ulong StackPointer, ulong ReturnAddress);

/// <summary>Uses Windows unwind metadata, including x64 functions without an RBP chain.</summary>
public static class NativeStackUnwinder
{
    public static bool TryGetReturnAddress(TargetProcess target, uint threadId, out ulong address)
    {
        address = Walk(target, threadId, 1).FirstOrDefault().ReturnAddress;
        return address != 0;
    }

    public static unsafe IReadOnlyList<NativeStackFrame> Walk(ITargetProcess target, uint threadId, int maxFrames = 128)
    {
        if (!target.IsOpen || threadId == 0 || maxFrames < 1)
        {
            return [];
        }

        using DebugThreadHandle thread = new(NativeDebuggerMethods.OpenThread(
            NativeDebuggerMethods.ThreadGetContext | NativeDebuggerMethods.ThreadQueryInformation,
            false, threadId));
        // Use a distinct handle as DbgHelp's session key, so source-symbol refresh
        // and stack walking cannot clean up each other's symbol session.
        using DebugThreadHandle process = new(Core.Native.NativeMethods.OpenProcess(
            Core.Native.NativeMethods.ProcessQueryInformation | Core.Native.NativeMethods.ProcessVirtualMemoryRead,
            false, target.ProcessId));
        if (thread.IsInvalid || process.IsInvalid)
        {
            return [];
        }

        byte* storage = stackalloc byte[sizeof(NativeDebuggerMethods.Context64) + 15];
        void* context = (void*)(((nuint)storage + 15) & ~(nuint)15);
        StackFrame64 frame = default;
        if (target.Is64Bit)
        {
            NativeDebuggerMethods.Context64* registers = (NativeDebuggerMethods.Context64*)context;
            *registers = new() { ContextFlags = NativeDebuggerMethods.ContextAmd64 | 3 };
            if (!NativeDebuggerMethods.GetThreadContext(thread.DangerousGetHandle(), registers)) return [];
            frame.Pc = new(registers->Rip);
            frame.Stack = new(registers->Rsp);
            frame.Frame = new(registers->Rbp);
        }
        else
        {
            NativeDebuggerMethods.Context32* registers = (NativeDebuggerMethods.Context32*)context;
            *registers = new() { ContextFlags = 0x10003 };
            if (!NativeDebuggerMethods.Wow64GetThreadContext(thread.DangerousGetHandle(), registers)) return [];
            frame.Pc = new(registers->Eip);
            frame.Stack = new(registers->Esp);
            frame.Frame = new(registers->Ebp);
        }

        lock (DbgHelpSynchronization.Gate)
        {
            IntPtr processHandle = process.DangerousGetHandle();
            if (!Core.Symbols.NativeMethods.SymInitializeW(processHandle, null, true)) return [];
            try
            {
                List<NativeStackFrame> result = [];
                HashSet<(ulong, ulong)> visited = [];
                for (int index = 0; index < Math.Min(maxFrames, 1024); index++)
                {
                    if (!StackWalk64(target.Is64Bit ? 0x8664u : 0x14cu, processHandle,
                            thread.DangerousGetHandle(), ref frame, context, IntPtr.Zero,
                            FunctionTable, ModuleBase, IntPtr.Zero) ||
                        frame.Pc.Offset == 0 || !visited.Add((frame.Pc.Offset, frame.Stack.Offset)))
                    {
                        break;
                    }

                    result.Add(new(frame.Pc.Offset, frame.Stack.Offset, frame.Return.Offset));
                }

                return result;
            }
            finally
            {
                Core.Symbols.NativeMethods.SymCleanup(processHandle);
            }
        }
    }

    // Layouts match ADDRESS64 / STACKFRAME64 in the Windows SDK. The trailing
    // 112-byte KDHELP64 is opaque to a user-mode debugger but must be present.
    [StructLayout(LayoutKind.Sequential)]
    private struct Address64(ulong offset)
    {
        public ulong Offset = offset;
        public ushort Segment = 0;
        public uint Mode = 3;
    }

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct StackFrame64
    {
        public Address64 Pc, Return, Frame, Stack, BackingStore;
        public IntPtr FunctionTableEntry;
        public fixed ulong Parameters[4];
        public int Far, Virtual;
        public fixed ulong Reserved[3];
        public fixed byte KdHelp[112];
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate IntPtr FunctionTableCallback(IntPtr process, ulong address);
    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate ulong ModuleBaseCallback(IntPtr process, ulong address);
    private static readonly FunctionTableCallback FunctionTable = SymFunctionTableAccess64;
    private static readonly ModuleBaseCallback ModuleBase = SymGetModuleBase64;

    [DllImport("dbghelp.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern unsafe bool StackWalk64(uint machine, IntPtr process, IntPtr thread,
        ref StackFrame64 frame, void* context, IntPtr readMemory, FunctionTableCallback functionTable,
        ModuleBaseCallback moduleBase, IntPtr translateAddress);

    [DllImport("dbghelp.dll")]
    private static extern IntPtr SymFunctionTableAccess64(IntPtr process, ulong address);
    [DllImport("dbghelp.dll")]
    private static extern ulong SymGetModuleBase64(IntPtr process, ulong address);
}
