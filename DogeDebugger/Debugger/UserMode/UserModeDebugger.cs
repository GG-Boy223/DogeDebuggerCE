using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Channels;
using DogeDebugger.Core.Disassembly;
using DogeDebugger.Core.Process;
using DogeDebugger.Debugger.Breakpoints;

namespace DogeDebugger.Debugger.UserMode;

public sealed partial class UserModeDebugger : IAsyncDisposable
{
    private const uint ExceptionBreakpoint = 0x80000003;
    private const uint ExceptionSingleStep = 0x80000004;
    private const uint Wow64Breakpoint = 0x4000001F;
    private const uint Wow64SingleStep = 0x4000001E;

    private static bool IsBreakpointException(uint code) => code is ExceptionBreakpoint or Wow64Breakpoint;
    private static bool IsSingleStepException(uint code) => code is ExceptionSingleStep or Wow64SingleStep;
    private const uint ContextI386 = 0x00010000;
    private const uint ContextControl = 0x00000001;
    private const uint ContextInteger = 0x00000002;
    private const uint ContextDebugRegisters = 0x00000010;

    private readonly TargetProcess _target;
    private readonly DisassemblerService _disassembler = new();
    private readonly BreakpointConditionEvaluator _breakpointConditionEvaluator;
    private readonly Channel<DebuggerCommand> _commands;
    private readonly CancellationTokenSource _shutdown = new();
    private TaskCompletionSource<bool> _firstPause =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private Task? _eventLoop;
    private volatile bool _attached;
    private volatile bool _paused;
    private bool _expectInitialAttachBreakpoint;
    private bool _breakRequested;
    private bool _disposed;
    private uint _currentThreadId;
    private long _pauseId;
    private ulong _currentInstructionPointer;
    private sealed record BreakpointContinuation(PostBreakpointAction Action, ulong Target, ulong StackPointer);
    private readonly Dictionary<uint, BreakpointContinuation> _breakpointContinuations = [];
    private uint _steppingOwner;
    private ulong _pendingStepStackPointer;
    private bool _suppressBreakpointWithSingleStep;
    private int _eventLoopThreadId;
    private bool _processExited;
    private ulong _launchEntryPoint;
    private bool _launchAtEntry;
    private uint _guardStepThreadId;
    private NativeDebuggerMethods.DebugEvent? _pendingEvent;
    private readonly Dictionary<uint, DebugThreadHandle> _suspendedPeers = [];
    private readonly Dictionary<uint, BreakpointEntry[]> _hardwareSlots = [];

    public UserModeDebugger(TargetProcess target)
    {
        _target = target;
        _breakpointConditionEvaluator = new BreakpointConditionEvaluator(target);
        _commands = Channel.CreateUnbounded<DebuggerCommand>(
            new UnboundedChannelOptions
            {
                SingleReader = true,
                SingleWriter = false,
                AllowSynchronousContinuations = false
            });
        Breakpoints = new SoftwareBreakpointManager(target);
        HardwareBreakpoints = new HardwareBreakpointManager
        {
            ValidateTarget = (address, size) => _attached &&
                (_target.Is64Bit || (address <= uint.MaxValue && size <= 4))
        };
        MemoryBreakpoints = new MemoryBreakpointManager(target, ExecutePausedMutation);
        HardwareBreakpoints.Changed += ScheduleHardwareBreakpoints;
    }

    public TargetProcess Target => _target;

    public SoftwareBreakpointManager Breakpoints { get; }

    public HardwareBreakpointManager HardwareBreakpoints { get; }
    public MemoryBreakpointManager MemoryBreakpoints { get; }
    public bool BreakOnFirstChanceExceptions { get; set; } = true;
    public bool WasLaunched { get; private set; }

    public bool IsDebugging => _attached;

    public bool IsPaused => _paused;

    public uint CurrentThreadId => _currentThreadId;

    public ulong CurrentInstructionPointer => _currentInstructionPointer;

    public RegisterSnapshot GetCurrentRegisters() =>
        _currentThreadId == 0
            ? new RegisterSnapshot()
            : GetRegisters(_currentThreadId);

    public string? ValidateBreakpointCondition(string condition) =>
        BreakpointConditionEvaluator.ValidateSyntax(condition);

    internal void ReportDiagnostic(string message) =>
        Diagnostic?.Invoke(message);

    public bool SetCurrentInstructionPointer(ulong instructionPointer)
    {
        if (!_attached || !_paused || _currentThreadId == 0 || instructionPointer == 0 ||
            (!_target.Is64Bit && instructionPointer > uint.MaxValue))
        {
            return false;
        }

        if (!TrySetInstructionPointer(
                _currentThreadId,
                instructionPointer))
        {
            Diagnostic?.Invoke(
                $"Set instruction pointer failed: 0x{instructionPointer:X}");
            return false;
        }

        _currentInstructionPointer = instructionPointer;
        RaiseStateChanged();
        return true;
    }

    public bool SetRegisterValue(string name, ulong value)
    {
        if (!_attached || !_paused || _currentThreadId == 0 ||
            string.IsNullOrWhiteSpace(name) || (!_target.Is64Bit && value > uint.MaxValue))
        {
            return false;
        }

        string register = name.Trim().TrimStart('$').ToUpperInvariant();
        if (register is "IP" or "RIP" or "EIP")
        {
            return SetCurrentInstructionPointer(value);
        }

        using DebugThreadHandle handle = new(
            NativeDebuggerMethods.OpenThread(
                NativeDebuggerMethods.ThreadGetContext |
                NativeDebuggerMethods.ThreadSetContext,
                inheritHandle: false,
                _currentThreadId));
        if (handle.IsInvalid)
        {
            return false;
        }

        if (_target.Is64Bit)
        {
            unsafe
            {
                NativeDebuggerMethods.Context64 context = new()
                {
                    ContextFlags = NativeDebuggerMethods.ContextAmd64 |
                                   ContextControl |
                                   ContextInteger
                };
                if (!NativeDebuggerMethods.GetThreadContext(
                        handle.DangerousGetHandle(),
                        &context))
                {
                    return false;
                }

                switch (register)
                {
                    case "RAX": context.Rax = value; break;
                    case "RBX": context.Rbx = value; break;
                    case "RCX": context.Rcx = value; break;
                    case "RDX": context.Rdx = value; break;
                    case "RSI": context.Rsi = value; break;
                    case "RDI": context.Rdi = value; break;
                    case "RBP": context.Rbp = value; break;
                    case "RSP": context.Rsp = value; break;
                    case "R8": context.R8 = value; break;
                    case "R9": context.R9 = value; break;
                    case "R10": context.R10 = value; break;
                    case "R11": context.R11 = value; break;
                    case "R12": context.R12 = value; break;
                    case "R13": context.R13 = value; break;
                    case "R14": context.R14 = value; break;
                    case "R15": context.R15 = value; break;
                    case "EFLAGS":
                    case "RFLAGS":
                    case "FLAGS": context.EFlags = (uint)(value & 0x00240FD5) | 2; break;
                    default: return false;
                }

                return NativeDebuggerMethods.SetThreadContext(
                    handle.DangerousGetHandle(),
                    &context);
            }
        }

        unsafe
        {
            NativeDebuggerMethods.Context32 context = new()
            {
                ContextFlags = ContextI386 |
                               ContextControl |
                               ContextInteger
            };
            if (!NativeDebuggerMethods.Wow64GetThreadContext(
                    handle.DangerousGetHandle(),
                    &context))
            {
                return false;
            }

            switch (register)
            {
                case "EAX": context.Eax = checked((uint)value); break;
                case "EBX": context.Ebx = checked((uint)value); break;
                case "ECX": context.Ecx = checked((uint)value); break;
                case "EDX": context.Edx = checked((uint)value); break;
                case "ESI": context.Esi = checked((uint)value); break;
                case "EDI": context.Edi = checked((uint)value); break;
                case "EBP": context.Ebp = checked((uint)value); break;
                case "ESP": context.Esp = checked((uint)value); break;
                case "EFLAGS":
                case "FLAGS": context.EFlags = (uint)(value & 0x00240FD5) | 2; break;
                default: return false;
            }

            return NativeDebuggerMethods.Wow64SetThreadContext(
                handle.DangerousGetHandle(),
                &context);
        }
    }

    public event EventHandler<DebuggerPausedEventArgs>? Paused;

    public event EventHandler<DebuggerEventEventArgs>? DebugEventReceived;

    public event Func<BreakpointFilterRequestEventArgs, CancellationToken, ValueTask<bool>>?
        BreakpointFilterRequested;

    public event Func<InternalBreakpointHitEventArgs, bool>? InternalBreakpointHit;

    public event EventHandler<DebuggerStateChangedEventArgs>? StateChanged;

    public event Action<string>? Diagnostic;

    public event Action<BreakpointEntry, uint>? HardwareBreakpointHit;

    public async Task<bool> AttachAsync(
        int processId,
        string processName,
        string filePath,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        if (_attached || _eventLoop is { IsCompleted: false })
        {
            return false;
        }

        if (processId <= 0 || (_target.IsOpen && _target.ProcessId != processId))
        {
            return false;
        }

        if (!_target.IsOpen && !_target.Open(processId, processName, filePath))
        {
            return false;
        }

        ResetFirstPauseSignal();
        _eventLoop = Task.Run(
            () => RunEventLoopOnDedicatedThread(
                () => AttachLoopAsync(processId, _shutdown.Token)),
            CancellationToken.None);

        try
        {
            Task firstPauseTask = _firstPause.Task.WaitAsync(cancellationToken);
            Task completedTask = await Task.WhenAny(firstPauseTask, _eventLoop)
                .ConfigureAwait(false);
            if (completedTask == _eventLoop)
            {
                await _eventLoop.ConfigureAwait(false);
                return _attached;
            }

            await firstPauseTask.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            await DetachAsync(CancellationToken.None).ConfigureAwait(false);
            throw;
        }

        return _attached;
    }

    public async Task<bool> LaunchAsync(
        string commandLine,
        string? workingDirectory = null,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ArgumentException.ThrowIfNullOrWhiteSpace(commandLine);
        if (_attached || _eventLoop is { IsCompleted: false })
        {
            return false;
        }

        ResetFirstPauseSignal();
        _eventLoop = Task.Run(
            () => RunEventLoopOnDedicatedThread(
                () => LaunchLoopAsync(commandLine, workingDirectory, _shutdown.Token)),
            CancellationToken.None);

        try
        {
            Task firstPauseTask = _firstPause.Task.WaitAsync(cancellationToken);
            Task completedTask = await Task.WhenAny(firstPauseTask, _eventLoop)
                .ConfigureAwait(false);
            if (completedTask == _eventLoop)
            {
                await _eventLoop.ConfigureAwait(false);
                return _attached;
            }

            await firstPauseTask.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            await DetachAsync(CancellationToken.None).ConfigureAwait(false);
            throw;
        }

        return _attached;
    }

    private async Task AttachLoopAsync(int processId, CancellationToken cancellationToken)
    {
        WasLaunched = false;
        _launchAtEntry = false;
        _launchEntryPoint = 0;
        try
        {
            if (!NativeDebuggerMethods.DebugActiveProcess(checked((uint)processId)))
            {
                Diagnostic?.Invoke(
                    $"DebugActiveProcess failed: {Marshal.GetLastWin32Error()}");
                return;
            }

            NativeDebuggerMethods.DebugSetProcessKillOnExit(false);
            _expectInitialAttachBreakpoint = true;
            _target.MarkDebuggerAttached();
            _attached = true;
            RaiseStateChanged();
            await EventLoopAsync(cancellationToken);
        }
        catch (Exception exception)
        {
            Diagnostic?.Invoke($"Attach loop failed: {exception}");
            _attached = false;
        }
    }

    private async Task LaunchLoopAsync(
        string commandLine,
        string? workingDirectory,
        CancellationToken cancellationToken)
    {
        _launchAtEntry = true;
        _launchEntryPoint = 0;
        NativeDebuggerMethods.StartupInfo startupInfo = new()
        {
            Size = Marshal.SizeOf<NativeDebuggerMethods.StartupInfo>()
        };

        if (!NativeDebuggerMethods.CreateProcessW(
                applicationName: null,
                commandLine,
                IntPtr.Zero,
                IntPtr.Zero,
                inheritHandles: false,
                NativeDebuggerMethods.DebugOnlyThisProcess |
                NativeDebuggerMethods.CreateUnicodeEnvironment,
                IntPtr.Zero,
                workingDirectory,
                ref startupInfo,
                out NativeDebuggerMethods.ProcessInformation processInformation))
        {
            Diagnostic?.Invoke($"CreateProcessW failed: {Marshal.GetLastWin32Error()}");
            return;
        }

        try
        {
            int processId = checked((int)processInformation.ProcessId);
            string name = string.Empty;
            if (!_target.OpenFromHandle(
                    processId,
                    name,
                    string.Empty,
                    processInformation.Process))
            {
                throw new Win32Exception(
                    Marshal.GetLastWin32Error(),
                    "Could not open the launched process.");
            }

            NativeDebuggerMethods.CloseHandle(processInformation.Thread);
            processInformation.Thread = IntPtr.Zero;
            processInformation.Process = IntPtr.Zero; // ownership transferred to TargetProcess
            NativeDebuggerMethods.DebugSetProcessKillOnExit(false);
            _expectInitialAttachBreakpoint = true;
            _target.MarkDebuggerAttached();
            _attached = true;
            Diagnostic?.Invoke(
                $"CreateProcess: pid={processId}, tid={processInformation.ThreadId}, debug={_attached}");
            WasLaunched = true;
            RaiseStateChanged();
            await EventLoopAsync(cancellationToken);
        }
        catch (Exception exception)
        {
            NativeDebuggerMethods.CloseHandle(processInformation.Process);
            NativeDebuggerMethods.CloseHandle(processInformation.Thread);
            Diagnostic?.Invoke($"Launch loop failed: {exception}");
            _attached = false;
        }
    }

    public Task<bool> ContinueAsync(CancellationToken cancellationToken = default) =>
        SendCommandAsync(DebuggerCommandKind.Continue, cancellationToken);

    public Task<bool> PassExceptionAsync(CancellationToken cancellationToken = default) =>
        SendCommandAsync(DebuggerCommandKind.PassException, cancellationToken);

    public Task<bool> BreakAsync(CancellationToken cancellationToken = default) =>
        SendCommandAsync(DebuggerCommandKind.Break, cancellationToken);

    public Task<bool> StepIntoAsync(CancellationToken cancellationToken = default) =>
        SendCommandAsync(DebuggerCommandKind.StepInto, cancellationToken);

    public Task<bool> StepOverAsync(CancellationToken cancellationToken = default) =>
        SendCommandAsync(DebuggerCommandKind.StepOver, cancellationToken);

    public Task<bool> StepOutAsync(CancellationToken cancellationToken = default) =>
        SendCommandAsync(DebuggerCommandKind.StepOut, cancellationToken);

    public async Task<bool> TerminateAsync(CancellationToken cancellationToken = default)
    {
        bool terminated = await SendCommandAsync(DebuggerCommandKind.Terminate, cancellationToken).ConfigureAwait(false);
        if (terminated && _eventLoop is not null) await _eventLoop.WaitAsync(cancellationToken).ConfigureAwait(false);
        return terminated;
    }

    public async Task DetachAsync(CancellationToken cancellationToken = default)
    {
        if (!_attached)
        {
            return;
        }

        if (!_paused)
        {
            TaskCompletionSource<bool> paused = new(TaskCreationOptions.RunContinuationsAsynchronously);
            void OnPause(object? sender, DebuggerPausedEventArgs args) => paused.TrySetResult(true);
            Paused += OnPause;
            try
            {
                if (!_paused && await BreakAsync(cancellationToken).ConfigureAwait(false))
                    await Task.WhenAny(paused.Task, _eventLoop!).WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            finally { Paused -= OnPause; }
            if (!_attached) return;
        }

        bool detached = await SendCommandAsync(DebuggerCommandKind.Detach, cancellationToken)
            .ConfigureAwait(false);
        if (!detached && _attached)
        {
            throw new Win32Exception("The debugger could not safely detach from the target.");
        }

        if (_eventLoop is not null)
        {
            await _eventLoop.ConfigureAwait(false);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        await DetachAsync(CancellationToken.None).ConfigureAwait(false);
        if (_eventLoop is not null) await _eventLoop.ConfigureAwait(false);
        Breakpoints.Dispose();
        HardwareBreakpoints.Changed -= ScheduleHardwareBreakpoints;
        HardwareBreakpoints.Dispose();
        _shutdown.Cancel();
        _shutdown.Dispose();
        _disposed = true;
        GC.SuppressFinalize(this);
    }

    private async Task<bool> SendCommandAsync(
        DebuggerCommandKind kind,
        CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        if (!_attached)
        {
            return false;
        }

        TaskCompletionSource<bool> completion = new(
            TaskCreationOptions.RunContinuationsAsynchronously);
        DebuggerCommand command = new(kind, completion);
        await _commands.Writer.WriteAsync(command, cancellationToken).ConfigureAwait(false);
        Task finished = await Task.WhenAny(completion.Task, _eventLoop!).WaitAsync(cancellationToken)
            .ConfigureAwait(false);
        if (finished != completion.Task)
        {
            return false;
        }
        return await completion.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    private void ResetFirstPauseSignal() =>
        _firstPause = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);

    private void SignalFirstPause() =>
        _firstPause.TrySetResult(true);

    /// <summary>
    /// Runs the debugger event loop on one dedicated thread. Windows requires
    /// WaitForDebugEvent and ContinueDebugEvent for a debugged process to be
    /// called from the thread that owns the debug event; letting async
    /// continuations hop between thread-pool threads makes ContinueDebugEvent
    /// fail with ERROR_INVALID_HANDLE. A single-threaded synchronization
    /// context keeps every continuation on the owning thread.
    /// </summary>
    private static void RunEventLoopOnDedicatedThread(Func<Task> loopFactory)
    {
        SynchronizationContext? previous = SynchronizationContext.Current;
        DebuggerLoopSynchronizationContext context = new();
        SynchronizationContext.SetSynchronizationContext(context);
        try
        {
            Task loop = loopFactory();
            _ = loop.ContinueWith(
                _ => context.Complete(),
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
            context.Run();
            loop.GetAwaiter().GetResult();
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
        }
    }

    private async Task EventLoopAsync(CancellationToken cancellationToken)
    {
        _eventLoopThreadId = Environment.CurrentManagedThreadId;
        _processExited = false;
        try
        {
            while (!cancellationToken.IsCancellationRequested && _attached)
            {
                while (_commands.Reader.TryRead(out DebuggerCommand runningCommand))
                {
                    await HandleRunningCommandAsync(runningCommand, cancellationToken);
                }

                if (!_attached)
                {
                    break;
                }

                if (!NativeDebuggerMethods.WaitForDebugEventEx(
                        out NativeDebuggerMethods.DebugEvent debugEvent,
                        milliseconds: 50))
                {
                    int error = Marshal.GetLastWin32Error();
                    if (error is not 0 and not 121 and not 258)
                    {
                        Diagnostic?.Invoke($"WaitForDebugEvent failed: {error}");
                        _attached = false;
                        break;
                    }

                    continue;
                }

                Diagnostic?.Invoke(
                    $"DebugEvent: code={(uint)debugEvent.Code}, pid={debugEvent.ProcessId}, tid={debugEvent.ThreadId}");
                _pendingEvent = debugEvent;
                DebuggerEventRecord record = CreateEventRecord(debugEvent);
                DebugEventReceived?.Invoke(this, new DebuggerEventEventArgs { Event = record });

                bool shouldPause = HandleDebugEvent(
                    debugEvent,
                    out DebuggerPauseReason pauseReason,
                    out uint continueStatus);

                if (shouldPause &&
                    await ShouldSuppressBreakpointAsync(
                        record,
                        debugEvent,
                        cancellationToken))
                {
                    if (_suppressBreakpointWithSingleStep)
                    {
                        _suppressBreakpointWithSingleStep = false;
                        BeginBreakpointContinuation(debugEvent.ThreadId, PostBreakpointAction.Continue);
                    }
                    else
                    {
                        RearmSoftwareBreakpoints();
                    }

                    if (!ContinueDebugEvent(
                            debugEvent.ProcessId,
                            debugEvent.ThreadId,
                            continueStatus))
                    {
                        return;
                    }

                    continue;
                }

                if (shouldPause)
                {
                    Interlocked.Increment(ref _pauseId);
                    _paused = true;
                    _currentThreadId = debugEvent.ThreadId;
                    RegisterSnapshot registers = GetRegisters(debugEvent.ThreadId);
                    _currentInstructionPointer = registers.InstructionPointer;
                    RaiseStateChanged();

                    Paused?.Invoke(
                        this,
                        new DebuggerPausedEventArgs
                        {
                            Reason = pauseReason,
                            Event = record,
                            Registers = registers
                        });
                    SignalFirstPause();

                    bool continued = await WaitForPausedCommandAsync(
                            debugEvent,
                            continueStatus,
                            cancellationToken);
                    if (!continued)
                    {
                        return;
                    }

                    _paused = false;
                    RaiseStateChanged();
                }
                else
                {
                    if (!ContinueDebugEvent(
                            debugEvent.ProcessId,
                            debugEvent.ThreadId,
                            continueStatus))
                    {
                        return;
                    }
                }

                if (debugEvent.Code == NativeDebuggerMethods.DebugEventCode.ExitProcess)
                {
                    _processExited = true;
                    break;
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        finally
        {
            foreach (uint thread in _breakpointContinuations.Keys) SetTrapFlag(thread, enabled: false);
            _breakpointContinuations.Clear(); _steppingOwner = 0;
            ResumePeerThreads();
            MemoryBreakpoints.Reset(restore: !_processExited && _target.IsOpen);
            Breakpoints.Reset(restore: !_processExited && _target.IsOpen);
            HardwareBreakpoints.Clear();
            if (_attached && !_processExited)
            {
                if (_pendingEvent is { } pendingEvent)
                {
                    SetTrapFlag(pendingEvent.ThreadId, enabled: false);
                    uint code = pendingEvent.Union.Exception.ExceptionRecord.ExceptionCode;
                    uint status = pendingEvent.Code != NativeDebuggerMethods.DebugEventCode.Exception ||
                        IsBreakpointException(code) || IsSingleStepException(code) || _guardStepThreadId != 0
                            ? NativeDebuggerMethods.DbContinue : NativeDebuggerMethods.DbExceptionNotHandled;
                    ContinueDebugEvent(pendingEvent.ProcessId, pendingEvent.ThreadId, status);
                }
                NativeDebuggerMethods.DebugActiveProcessStop((uint)_target.ProcessId);
            }
            _guardStepThreadId = 0;
            _hardwareSlots.Clear();
            _currentThreadId = 0;
            _currentInstructionPointer = 0;
            _breakRequested = false;
            _eventLoopThreadId = 0;
            _attached = false;
            _paused = false;
            while (_commands.Reader.TryRead(out DebuggerCommand pending))
            {
                pending.Completion.TrySetResult(false);
            }
            Diagnostic?.Invoke("Debug event loop exited.");
            _target.MarkDebuggerDetached();
            if (_processExited) _target.Close();
            RaiseStateChanged();
        }
    }

    private async Task<bool> WaitForPausedCommandAsync(
        NativeDebuggerMethods.DebugEvent debugEvent,
        uint initialContinueStatus,
        CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            DebuggerCommand command = await _commands.Reader.ReadAsync(cancellationToken);

            if (command.Kind == DebuggerCommandKind.MutatePausedState)
            {
                try { command.Completion.TrySetResult(command.Mutation!()); }
                catch (Exception exception) { command.Completion.TrySetException(exception); }
                continue;
            }

            if (command.Kind == DebuggerCommandKind.Terminate)
            {
                bool terminated = TerminateTarget();
                if (terminated)
                {
                    ContinueDebugEvent(debugEvent.ProcessId, debugEvent.ThreadId,
                        NativeDebuggerMethods.DbContinue);
                }
                command.Completion.TrySetResult(terminated);
                if (terminated) return true;
                continue;
            }

            if (command.Kind == DebuggerCommandKind.ApplyHardwareBreakpoints)
            {
                ApplyHardwareBreakpoints();
                command.Completion.TrySetResult(true);
                continue;
            }

            // Breaking an already-paused debuggee is a successful no-op; the
            // pending debug event must stay pending until a resume command.
            if (command.Kind == DebuggerCommandKind.Break)
            {
                command.Completion.TrySetResult(true);
                continue;
            }

            ResumePlan plan = new(initialContinueStatus, ResumeMode.Continue, 0);
            bool handled = command.Kind switch
            {
                DebuggerCommandKind.Continue => TryBuildContinuePlan(
                    debugEvent,
                    out plan),
                DebuggerCommandKind.PassException => TryBuildPassExceptionPlan(debugEvent, out plan),
                DebuggerCommandKind.StepInto => TryBuildStepIntoPlan(
                    debugEvent,
                    out plan),
                DebuggerCommandKind.StepOver => TryBuildStepOverPlan(
                    debugEvent,
                    out plan),
                DebuggerCommandKind.StepOut => TryBuildStepOutPlan(
                    debugEvent,
                    out plan),
                DebuggerCommandKind.Detach => TryDetach(
                    debugEvent,
                    command,
                    out _),
                _ => false
            };

            if (!handled)
            {
                command.Completion.TrySetResult(false);
            }

            if (command.Kind == DebuggerCommandKind.Detach && handled)
            {
                command.Completion.TrySetResult(handled);
                return false;
            }

            if (!handled)
            {
                continue;
            }

            ApplyResumePlan(debugEvent, plan);
            bool continued = ContinueDebugEvent(
                debugEvent.ProcessId,
                debugEvent.ThreadId,
                plan.ContinueStatus);
            for (int attempt = 1; !continued && attempt <= 2; attempt++)
            {
                int error = Marshal.GetLastWin32Error();
                Diagnostic?.Invoke(
                    $"ContinueDebugEvent failed: error={error}; retry {attempt}/2");
                Thread.Sleep(10 * attempt);
                continued = ContinueDebugEvent(
                    debugEvent.ProcessId,
                    debugEvent.ThreadId,
                    plan.ContinueStatus);
            }

            if (!continued)
            {
                Diagnostic?.Invoke(
                    $"ContinueDebugEvent retry failed: error={Marshal.GetLastWin32Error()}");
                command.Completion.TrySetResult(false);
                return false;
            }

            command.Completion.TrySetResult(true);
            return true;
        }

        return false;
    }

    private static bool TryBuildContinuePlan(
        NativeDebuggerMethods.DebugEvent debugEvent,
        out ResumePlan plan)
    {
        plan = new ResumePlan(
            NativeDebuggerMethods.DbContinue,
            ResumeMode.Continue,
            debugEvent.ThreadId);
        return true;
    }

    private static bool TryBuildPassExceptionPlan(
        NativeDebuggerMethods.DebugEvent debugEvent,
        out ResumePlan plan)
    {
        plan = new ResumePlan(NativeDebuggerMethods.DbExceptionNotHandled,
            ResumeMode.Continue, debugEvent.ThreadId);
        return debugEvent.Code == NativeDebuggerMethods.DebugEventCode.Exception &&
               !IsSingleStepException(debugEvent.Union.Exception.ExceptionRecord.ExceptionCode) &&
               !IsBreakpointException(debugEvent.Union.Exception.ExceptionRecord.ExceptionCode);
    }

    private bool TryBuildStepIntoPlan(
        NativeDebuggerMethods.DebugEvent debugEvent,
        out ResumePlan plan)
    {
        plan = new ResumePlan(
            NativeDebuggerMethods.DbContinue,
            ResumeMode.StepInto,
            debugEvent.ThreadId);
        return true;
    }

    private bool TryBuildStepOverPlan(
        NativeDebuggerMethods.DebugEvent debugEvent,
        out ResumePlan plan)
    {
        RegisterSnapshot registers = GetRegisters(debugEvent.ThreadId);
        ulong address = registers.InstructionPointer;
        Span<byte> bytes = stackalloc byte[16];
        if (!_target.TryReadBytes(address, bytes))
        {
            plan = default;
            return false;
        }

        InstructionSnapshot? instruction = _disassembler.DisassembleOne(
            bytes,
            address,
            _target.Is64Bit);
        if (instruction is null)
        {
            plan = default;
            return false;
        }

        plan = new ResumePlan(
            NativeDebuggerMethods.DbContinue,
            instruction.IsCall ? ResumeMode.StepOverCall : ResumeMode.StepInto,
            debugEvent.ThreadId,
            address + checked((uint)instruction.Length));
        return true;
    }

    private bool TryBuildStepOutPlan(
        NativeDebuggerMethods.DebugEvent debugEvent,
        out ResumePlan plan)
    {
        RegisterSnapshot registers = GetRegisters(debugEvent.ThreadId);
        if (!NativeStackUnwinder.TryGetReturnAddress(_target, debugEvent.ThreadId,
                out ulong returnAddress))
        {
            Diagnostic?.Invoke("Step out requires a valid unwind frame; no return address was found.");
            plan = default;
            return false;
        }

        plan = new ResumePlan(
            NativeDebuggerMethods.DbContinue,
            ResumeMode.StepOutReturn,
            debugEvent.ThreadId,
            returnAddress);
        return true;
    }

    private bool TryDetach(
        NativeDebuggerMethods.DebugEvent debugEvent,
        DebuggerCommand command,
        out ResumePlan plan)
    {
        if (!MemoryBreakpoints.Reset(restore: true))
        {
            plan = default;
            return false;
        }
        Breakpoints.RestoreAll();
        HardwareBreakpoints.Clear();
        SetTrapFlag(debugEvent.ThreadId, enabled: false);
        ClearBreakpointContinuations();
        ResumePeerThreads();
        plan = default;
        if (!ContinueDebugEvent(
            debugEvent.ProcessId,
            debugEvent.ThreadId,
            IsBreakpointException(debugEvent.Union.Exception.ExceptionRecord.ExceptionCode) ||
            IsSingleStepException(debugEvent.Union.Exception.ExceptionRecord.ExceptionCode) || _guardStepThreadId != 0
                ? NativeDebuggerMethods.DbContinue : NativeDebuggerMethods.DbExceptionNotHandled) ||
            !NativeDebuggerMethods.DebugActiveProcessStop(debugEvent.ProcessId))
        {
            Diagnostic?.Invoke($"Detach failed: {Marshal.GetLastWin32Error()}");
            return false;
        }
        _attached = false;
        _paused = false;
        _target.MarkDebuggerDetached();
        return true;
    }

    private void ApplyResumePlan(
        NativeDebuggerMethods.DebugEvent debugEvent,
        ResumePlan plan)
    {
        SoftwareBreakpointManager manager = Breakpoints;
        bool atSoftwareBreakpoint =
            manager.Find(_currentInstructionPointer) is { IsEnabled: true, IsArmed: false };
        atSoftwareBreakpoint |= _guardStepThreadId == debugEvent.ThreadId || _breakpointContinuations.Count > 0;

        if (plan.Mode == ResumeMode.Continue)
        {
            if (atSoftwareBreakpoint)
            {
                BeginBreakpointContinuation(debugEvent.ThreadId, PostBreakpointAction.Continue);
                return;
            }

            RearmSoftwareBreakpoints();
            return;
        }

        _pendingStepStackPointer = GetRegisters(debugEvent.ThreadId).StackPointer;

        if (atSoftwareBreakpoint)
        {
            var action = plan.Mode switch
            {
                ResumeMode.StepInto => PostBreakpointAction.Pause,
                ResumeMode.StepOverCall => PostBreakpointAction.StepOverCall,
                ResumeMode.StepOutReturn => PostBreakpointAction.StepOut,
                _ => PostBreakpointAction.Continue
            };
            BeginBreakpointContinuation(debugEvent.ThreadId, action, plan.TargetAddress, _pendingStepStackPointer);
            return;
        }

        switch (plan.Mode)
        {
            case ResumeMode.StepInto:
                SetTrapFlag(debugEvent.ThreadId, enabled: true);
                break;

            case ResumeMode.StepOverCall:
            case ResumeMode.StepOutReturn:
                if (!AddStepBreakpoint(plan.TargetAddress, debugEvent.ThreadId, _pendingStepStackPointer))
                {
                    SetTrapFlag(debugEvent.ThreadId, enabled: true);
                }
                break;
        }
    }

    private bool HandleDebugEvent(
        NativeDebuggerMethods.DebugEvent debugEvent,
        out DebuggerPauseReason pauseReason,
        out uint continueStatus)
    {
        pauseReason = default;
        continueStatus = NativeDebuggerMethods.DbContinue;

        switch (debugEvent.Code)
        {
            case NativeDebuggerMethods.DebugEventCode.CreateProcess:
                CloseDebugEventHandle(debugEvent.Union.CreateProcess.File);
                _target.MarkDebuggerAttached();
                if (_launchAtEntry)
                {
                    ulong entry = unchecked((ulong)debugEvent.Union.CreateProcess.StartAddress.ToInt64());
                    if (entry != 0 && Breakpoints.Add(entry, temporary: true)) _launchEntryPoint = entry;
                }
                return false;

            case NativeDebuggerMethods.DebugEventCode.LoadDll:
                CloseDebugEventHandle(debugEvent.Union.LoadDll.File);
                return false;

            case NativeDebuggerMethods.DebugEventCode.CreateThread:
                ApplyHardwareBreakpoints(debugEvent.ThreadId);
                if (_steppingOwner != 0 && debugEvent.ThreadId != _steppingOwner) SuspendPeer(debugEvent.ThreadId);
                return false;

            case NativeDebuggerMethods.DebugEventCode.Exception:
                return HandleException(debugEvent, out pauseReason, out continueStatus);

            case NativeDebuggerMethods.DebugEventCode.ExitProcess:
                _processExited = true;
                return false;
            case NativeDebuggerMethods.DebugEventCode.ExitThread:
                _hardwareSlots.Remove(debugEvent.ThreadId);
                if (_suspendedPeers.Remove(debugEvent.ThreadId, out var exited)) exited.Dispose();
                if (_breakpointContinuations.Remove(debugEvent.ThreadId)) AdvanceBreakpointContinuations();
                return false;

            default:
                return false;
        }
    }

    private bool HandleException(
        NativeDebuggerMethods.DebugEvent debugEvent,
        out DebuggerPauseReason pauseReason,
        out uint continueStatus)
    {
        continueStatus = NativeDebuggerMethods.DbContinue;
        NativeDebuggerMethods.ExceptionRecord exception =
            debugEvent.Union.Exception.ExceptionRecord;
        ulong exceptionAddress = exception.ExceptionAddress;

        if (exception.ExceptionCode == 0x80000001 && exception.NumberParameters >= 2)
        {
            unsafe
            {
                if (MemoryBreakpoints.HandleGuard(exception.ExceptionInformation[1], exception.ExceptionInformation[0],
                        exceptionAddress, debugEvent.ThreadId, out bool matched))
                {
                    _guardStepThreadId = debugEvent.ThreadId;
                    SuspendPeerThreads(_steppingOwner != 0 ? _steppingOwner : debugEvent.ThreadId);
                    SetTrapFlag(debugEvent.ThreadId, enabled: true);
                    if (!matched && !_breakpointContinuations.ContainsKey(debugEvent.ThreadId))
                    {
                        BeginBreakpointContinuation(debugEvent.ThreadId, PostBreakpointAction.Continue);
                    }
                    pauseReason = DebuggerPauseReason.Breakpoint;
                    return matched;
                }
            }
        }

        if (IsBreakpointException(exception.ExceptionCode))
        {
            // WOW64 has native-loader and 32-bit-loader startup breaks. Only
            // the latter belongs to the context exposed by Wow64GetThreadContext.
            if (!_target.Is64Bit && exceptionAddress > uint.MaxValue && _expectInitialAttachBreakpoint)
            {
                if (!_launchAtEntry)
                {
                    _expectInitialAttachBreakpoint = false;
                    SignalFirstPause();
                }
                pauseReason = default;
                return false;
            }
            if (Breakpoints.HandleHit(exceptionAddress, out BreakpointEntry? breakpoint) &&
                breakpoint is not null)
            {
                if (!TrySetInstructionPointer(
                        debugEvent.ThreadId,
                        breakpoint.Address))
                {
                    Diagnostic?.Invoke(
                        $"Restore breakpoint instruction pointer failed: " +
                        $"0x{breakpoint.Address:X}");
                }

                _currentInstructionPointer = breakpoint.Address;

                if (breakpoint.IsTemporary)
                {
                    if (breakpoint.TemporaryThreadId != 0 &&
                        (breakpoint.TemporaryThreadId != debugEvent.ThreadId ||
                         GetRegisters(debugEvent.ThreadId).StackPointer < breakpoint.MinimumStackPointer))
                    {
                        BeginBreakpointContinuation(debugEvent.ThreadId, PostBreakpointAction.Continue);
                        pauseReason = default;
                        return false;
                    }
                    Breakpoints.Remove(breakpoint.Address);
                    RearmSoftwareBreakpoints();
                    pauseReason = breakpoint.Address == _launchEntryPoint
                        ? DebuggerPauseReason.EntryPoint : DebuggerPauseReason.SingleStep;
                    if (breakpoint.Address == _launchEntryPoint) _launchEntryPoint = 0;
                    return true;
                }

                pauseReason = DebuggerPauseReason.Breakpoint;
                return true;
            }

            pauseReason = DebuggerPauseReason.SystemBreakpoint;
            if (_expectInitialAttachBreakpoint)
            {
                // Attach-time process breakpoints are transport noise, not a
                // user-visible pause. Release the attach waiter and continue
                // so the UI can select the primary module entry point.
                _expectInitialAttachBreakpoint = false;
                if (!_launchAtEntry) SignalFirstPause();
                return _launchAtEntry && _launchEntryPoint == 0;
            }

            if (_breakRequested)
            {
                _breakRequested = false;
                pauseReason = DebuggerPauseReason.UserBreak;
                return true;
            }

            // An application INT3 / DebugBreak is a real stop, including those
            // emitted by assertions. CREATE_THREAD events are handled separately.
            return true;
        }

        if (IsSingleStepException(exception.ExceptionCode))
        {
            return HandleSingleStep(debugEvent, out pauseReason);
        }

        continueStatus = NativeDebuggerMethods.DbExceptionNotHandled;
        pauseReason = DebuggerPauseReason.Exception;
        return debugEvent.Union.Exception.FirstChance == 0 || BreakOnFirstChanceExceptions;
    }

    private bool HandleSingleStep(
        NativeDebuggerMethods.DebugEvent debugEvent,
        out DebuggerPauseReason pauseReason)
    {
        // DR6 must be consumed before any SetThreadContext call: writing a
        // debug-register context may clear the CPU's breakpoint status.
        bool hardwareHit = TryHandleHardwareBreakpoint(debugEvent.ThreadId, out bool suppressHardware);
        SetTrapFlag(debugEvent.ThreadId, enabled: false);
        if (_guardStepThreadId == debugEvent.ThreadId)
        {
            _guardStepThreadId = 0;
            if (!MemoryBreakpoints.Rearm())
            {
                Diagnostic?.Invoke("Could not rearm a page breakpoint; execution remains paused.");
                ResumePeerThreads();
                pauseReason = DebuggerPauseReason.Exception;
                return true;
            }
        }
        pauseReason = hardwareHit ? DebuggerPauseReason.Breakpoint : DebuggerPauseReason.SingleStep;

        bool ownedStep = _breakpointContinuations.Remove(debugEvent.ThreadId, out var continuation);
        PostBreakpointAction action = continuation?.Action ?? PostBreakpointAction.None;
        if (ownedStep || _breakpointContinuations.Count == 0) AdvanceBreakpointContinuations();

        if (hardwareHit && !suppressHardware)
        {
            return true;
        }

        if (action is PostBreakpointAction.StepOverCall or PostBreakpointAction.StepOut)
        {
            ulong address = continuation!.Target;
            if (address != 0 &&
                AddStepBreakpoint(address, debugEvent.ThreadId, continuation.StackPointer))
            {
                return false;
            }

            Diagnostic?.Invoke($"Could not install the step completion breakpoint at 0x{address:X}.");
            return true;
        }

        return action != PostBreakpointAction.Continue && (!hardwareHit || !suppressHardware);
    }

    private async ValueTask<bool> ShouldSuppressBreakpointAsync(
        DebuggerEventRecord record,
        NativeDebuggerMethods.DebugEvent debugEvent,
        CancellationToken cancellationToken)
    {
        if (record.Kind != DebuggerEventKind.Exception ||
            !IsBreakpointException(record.ExceptionCode))
        {
            return false;
        }

        BreakpointEntry? breakpoint = null;
        ulong breakpointAddress = 0;
        if (Breakpoints.TryResolveHit(record.Address, out breakpoint) &&
            breakpoint is not null)
        {
            breakpointAddress = breakpoint.Address;
        }
        if (breakpoint is { IsInternal: true } &&
            InternalBreakpointHit is not null)
        {
            InternalBreakpointHitEventArgs internalHit = new()
            {
                Address = breakpointAddress,
                OwnerId = breakpoint.InternalOwnerId,
                ThreadId = debugEvent.ThreadId,
                Registers = GetRegisters(debugEvent.ThreadId)
            };
            foreach (Delegate handler in InternalBreakpointHit.GetInvocationList())
            {
                if (handler is not Func<InternalBreakpointHitEventArgs, bool> internalHandler)
                {
                    continue;
                }

                if (internalHandler(internalHit))
                {
                    _suppressBreakpointWithSingleStep = true;
                    return true;
                }
            }
        }

        if (breakpoint is not null &&
            !string.IsNullOrWhiteSpace(breakpoint.Condition))
        {
            BreakpointConditionResult condition =
                _breakpointConditionEvaluator.Evaluate(
                    breakpoint,
                    GetRegisters(debugEvent.ThreadId));
            Breakpoints.SetConditionError(
                breakpoint.Address,
                condition.HasError);
            if (condition.HasError)
            {
                Diagnostic?.Invoke(
                    $"Breakpoint condition error @ 0x{breakpoint.Address:X}: " +
                    condition.ErrorMessage);
                return false;
            }

            if (!condition.ShouldBreak)
            {
                Breakpoints.RecordConditionMiss(breakpoint.Address);
                _suppressBreakpointWithSingleStep = true;
                return true;
            }
        }

        if (BreakpointFilterRequested is null)
        {
            return false;
        }

        BreakpointFilterRequestEventArgs request = new()
        {
            Address = breakpointAddress,
            ProcessId = debugEvent.ProcessId,
            ThreadId = debugEvent.ThreadId,
            InstructionPointer = record.Address
        };

        foreach (Delegate handler in BreakpointFilterRequested.GetInvocationList())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (handler is not Func<BreakpointFilterRequestEventArgs, CancellationToken, ValueTask<bool>>
                filter)
            {
                continue;
            }

            try
            {
                if (await filter(request, cancellationToken))
                {
                    _suppressBreakpointWithSingleStep = breakpoint is not null;
                    return true;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                Diagnostic?.Invoke($"Breakpoint filter failed: {exception}");
            }
        }

        return false;
    }

    private async Task HandleRunningCommandAsync(
        DebuggerCommand command,
        CancellationToken cancellationToken)
    {
        switch (command.Kind)
        {
            case DebuggerCommandKind.Terminate:
                command.Completion.TrySetResult(TerminateTarget());
                break;
            case DebuggerCommandKind.ApplyHardwareBreakpoints:
                ApplyHardwareBreakpoints();
                command.Completion.TrySetResult(true);
                break;
            case DebuggerCommandKind.Break:
                bool breakRequested = _target.IsOpen &&
                                      NativeDebuggerMethods.DebugBreakProcess(_target.Handle);
                _breakRequested = breakRequested;
                if (!breakRequested)
                {
                    Diagnostic?.Invoke(
                        $"DebugBreakProcess failed: error={Marshal.GetLastWin32Error()}");
                }

                command.Completion.TrySetResult(breakRequested);
                break;

            case DebuggerCommandKind.Detach:
                if (!MemoryBreakpoints.Reset(restore: true))
                {
                    command.Completion.TrySetResult(false);
                    return;
                }
                Breakpoints.RestoreAll();
                HardwareBreakpoints.Clear();
                ClearBreakpointContinuations();
                ResumePeerThreads();
                if (!NativeDebuggerMethods.DebugActiveProcessStop(checked((uint)_target.ProcessId)))
                {
                    command.Completion.TrySetResult(false);
                    return;
                }

                _attached = false;
                _target.MarkDebuggerDetached();
                command.Completion.TrySetResult(true);
                await Task.Yield();
                break;

            default:
                command.Completion.TrySetResult(false);
                break;
        }
    }

    private RegisterSnapshot GetRegisters(uint threadId)
    {
        using DebugThreadHandle handle = new(
            NativeDebuggerMethods.OpenThread(
                NativeDebuggerMethods.ThreadGetContext |
                NativeDebuggerMethods.ThreadQueryInformation,
                inheritHandle: false,
                threadId));

        if (handle.IsInvalid)
        {
            return new RegisterSnapshot();
        }

        if (_target.Is64Bit)
        {
            unsafe
            {
                NativeDebuggerMethods.Context64 context = new()
                {
                    ContextFlags = NativeDebuggerMethods.ContextAmd64 |
                                   ContextControl | ContextInteger | ContextDebugRegisters
                };
                if (!NativeDebuggerMethods.GetThreadContext(
                        handle.DangerousGetHandle(),
                        &context))
                {
                    return new RegisterSnapshot();
                }

                return new RegisterSnapshot
                {
                    InstructionPointer = context.Rip,
                    StackPointer = context.Rsp,
                    FramePointer = context.Rbp,
                    Flags = context.EFlags,
                    GeneralPurposeRegisters = new Dictionary<string, ulong>(
                        StringComparer.OrdinalIgnoreCase)
                    {
                        ["RAX"] = context.Rax,
                        ["RCX"] = context.Rcx,
                        ["RDX"] = context.Rdx,
                        ["RBX"] = context.Rbx,
                        ["RSP"] = context.Rsp,
                        ["RBP"] = context.Rbp,
                        ["RSI"] = context.Rsi,
                        ["RDI"] = context.Rdi,
                        ["R8"] = context.R8,
                        ["R9"] = context.R9,
                        ["R10"] = context.R10,
                        ["R11"] = context.R11,
                        ["R12"] = context.R12,
                        ["R13"] = context.R13,
                        ["R14"] = context.R14,
                        ["R15"] = context.R15,
                        ["RIP"] = context.Rip
                    }
                };
            }
        }

        unsafe
        {
            NativeDebuggerMethods.Context32 context = new()
            {
                ContextFlags = ContextI386 |
                               ContextControl |
                               ContextInteger |
                               ContextDebugRegisters
            };
            if (!NativeDebuggerMethods.Wow64GetThreadContext(
                    handle.DangerousGetHandle(),
                    &context))
            {
                return new RegisterSnapshot();
            }

            return new RegisterSnapshot
            {
                InstructionPointer = context.Eip,
                StackPointer = context.Esp,
                FramePointer = context.Ebp,
                Flags = context.EFlags,
                GeneralPurposeRegisters = new Dictionary<string, ulong>(
                    StringComparer.OrdinalIgnoreCase)
                {
                    ["EAX"] = context.Eax,
                    ["ECX"] = context.Ecx,
                    ["EDX"] = context.Edx,
                    ["EBX"] = context.Ebx,
                    ["ESP"] = context.Esp,
                    ["EBP"] = context.Ebp,
                    ["ESI"] = context.Esi,
                    ["EDI"] = context.Edi,
                    ["EIP"] = context.Eip
                }
            };
        }
    }

    private bool TrySetInstructionPointer(
        uint threadId,
        ulong instructionPointer)
    {
        using DebugThreadHandle handle = new(
            NativeDebuggerMethods.OpenThread(
                NativeDebuggerMethods.ThreadGetContext |
                NativeDebuggerMethods.ThreadSetContext,
                inheritHandle: false,
                threadId));

        if (handle.IsInvalid)
        {
            return false;
        }

        if (_target.Is64Bit)
        {
            unsafe
            {
                NativeDebuggerMethods.Context64 context = new()
                {
                    ContextFlags = NativeDebuggerMethods.ContextAmd64 |
                                   ContextControl |
                                   ContextInteger |
                                   ContextDebugRegisters
                };
                if (NativeDebuggerMethods.GetThreadContext(
                        handle.DangerousGetHandle(),
                        &context))
                {
                    context.Rip = instructionPointer;
                    return NativeDebuggerMethods.SetThreadContext(
                        handle.DangerousGetHandle(),
                        &context);
                }
            }

            return false;
        }

        unsafe
        {
            NativeDebuggerMethods.Context32 context = new()
            {
                ContextFlags = ContextI386 |
                               ContextControl |
                               ContextInteger |
                               ContextDebugRegisters
            };
            if (NativeDebuggerMethods.Wow64GetThreadContext(
                    handle.DangerousGetHandle(),
                    &context))
            {
                context.Eip = checked((uint)instructionPointer);
                return NativeDebuggerMethods.Wow64SetThreadContext(
                    handle.DangerousGetHandle(),
                    &context);
            }
        }

        return false;
    }

    private void SetTrapFlag(uint threadId, bool enabled)
    {
        using DebugThreadHandle handle = new(
            NativeDebuggerMethods.OpenThread(
                NativeDebuggerMethods.ThreadGetContext |
                NativeDebuggerMethods.ThreadSetContext,
                inheritHandle: false,
                threadId));

        if (handle.IsInvalid)
        {
            return;
        }

        if (_target.Is64Bit)
        {
            unsafe
            {
                NativeDebuggerMethods.Context64 context = new()
                {
                    ContextFlags = NativeDebuggerMethods.ContextAmd64 |
                                   ContextControl |
                                   ContextInteger |
                                   ContextDebugRegisters
                };
                if (NativeDebuggerMethods.GetThreadContext(
                        handle.DangerousGetHandle(),
                        &context))
                {
                    context.EFlags = enabled
                        ? context.EFlags | 0x100
                        : context.EFlags & ~0x100u;
                    if (!NativeDebuggerMethods.SetThreadContext(
                            handle.DangerousGetHandle(),
                            &context))
                    {
                        Diagnostic?.Invoke(
                            $"Set trap flag failed for thread {threadId}.");
                    }
                }
            }

            return;
        }

        unsafe
        {
            NativeDebuggerMethods.Context32 context = new()
            {
                ContextFlags = ContextI386 |
                               ContextControl
            };
            if (NativeDebuggerMethods.Wow64GetThreadContext(
                    handle.DangerousGetHandle(),
                    &context))
            {
                context.EFlags = enabled
                    ? context.EFlags | 0x100u
                    : context.EFlags & ~0x100u;
                if (!NativeDebuggerMethods.Wow64SetThreadContext(
                        handle.DangerousGetHandle(),
                        &context))
                {
                    Diagnostic?.Invoke(
                        $"Set trap flag failed for thread {threadId}.");
                }
            }
        }
    }

    private void ApplyHardwareBreakpoints()
    {
        if (!_attached || !_target.IsOpen)
        {
            return;
        }

        try
        {
            using System.Diagnostics.Process process =
                System.Diagnostics.Process.GetProcessById(_target.ProcessId);
            foreach (System.Diagnostics.ProcessThread thread in process.Threads)
            {
                ApplyHardwareBreakpoints(checked((uint)thread.Id));
            }
        }
        catch (Exception exception)
        {
            Diagnostic?.Invoke($"Apply hardware breakpoints failed: {exception.Message}");
        }
    }

    private void ApplyHardwareBreakpoints(uint threadId)
    {
        BreakpointEntry[] active = HardwareBreakpoints.Entries
            .Where(static entry => entry.IsEnabled)
            .Where(entry => _target.Is64Bit || (entry.Size <= 4 && entry.Address <= uint.MaxValue))
            .Take(4)
            .ToArray();

        using DebugThreadHandle handle = new(
            NativeDebuggerMethods.OpenThread(
                NativeDebuggerMethods.ThreadGetContext |
                NativeDebuggerMethods.ThreadSetContext |
                NativeDebuggerMethods.ThreadSuspendResume,
                inheritHandle: false,
                threadId));
        if (handle.IsInvalid)
        {
            return;
        }

        // Context reads/writes on running threads have undefined results. Keep
        // our suspend count balanced even when a thread exits during the update.
        if (NativeDebuggerMethods.SuspendThread(handle.DangerousGetHandle()) == uint.MaxValue)
        {
            return;
        }

        try
        {
            if (_target.Is64Bit)
            {
                unsafe
                {
                    NativeDebuggerMethods.Context64 context = new()
                    {
                        ContextFlags = NativeDebuggerMethods.ContextAmd64 |
                                       ContextControl |
                                       ContextInteger |
                                       ContextDebugRegisters
                    };
                    if (!NativeDebuggerMethods.GetThreadContext(
                            handle.DangerousGetHandle(),
                            &context))
                    {
                        return;
                    }

                    ApplyHardwareBreakpoints64(ref context, active);
                    if (NativeDebuggerMethods.SetThreadContext(
                        handle.DangerousGetHandle(),
                        &context))
                    {
                        _hardwareSlots[threadId] = active;
                    }
                }

                return;
            }

            unsafe
            {
                NativeDebuggerMethods.Context32 context = new()
                {
                    ContextFlags = ContextI386 |
                                   ContextControl |
                                   ContextInteger |
                                   ContextDebugRegisters
                };
                if (!NativeDebuggerMethods.Wow64GetThreadContext(
                        handle.DangerousGetHandle(),
                        &context))
                {
                    return;
                }

                ApplyHardwareBreakpoints32(ref context, active);
                if (NativeDebuggerMethods.Wow64SetThreadContext(
                    handle.DangerousGetHandle(),
                    &context))
                {
                    _hardwareSlots[threadId] = active;
                }
            }
        }
        finally
        {
            NativeDebuggerMethods.ResumeThread(handle.DangerousGetHandle());
        }
    }

    private unsafe void ApplyHardwareBreakpoints64(
        ref NativeDebuggerMethods.Context64 context,
        BreakpointEntry[] active)
    {
        context.Dr0 = 0;
        context.Dr1 = 0;
        context.Dr2 = 0;
        context.Dr3 = 0;
        ulong dr7 = 0;
        for (int index = 0; index < active.Length; index++)
        {
            ulong address = active[index].Address;
            switch (index)
            {
                case 0:
                    context.Dr0 = address;
                    break;
                case 1:
                    context.Dr1 = address;
                    break;
                case 2:
                    context.Dr2 = address;
                    break;
                case 3:
                    context.Dr3 = address;
                    break;
            }

            dr7 |= 1UL << (index * 2);
            uint rw = active[index].Kind switch
            {
                BreakpointKind.HardwareWrite => 1u,
                BreakpointKind.HardwareRead or
                    BreakpointKind.HardwareReadWrite => 3u,
                _ => 0u
            };
            dr7 |= (ulong)rw << (16 + (index * 4));
            dr7 |= (ulong)EncodeHardwareLength(active[index].Size) << (18 + index * 4);
        }

        context.Dr7 = dr7;
    }

    private unsafe void ApplyHardwareBreakpoints32(
        ref NativeDebuggerMethods.Context32 context,
        BreakpointEntry[] active)
    {
        context.Dr0 = 0;
        context.Dr1 = 0;
        context.Dr2 = 0;
        context.Dr3 = 0;
        uint dr7 = 0;
        for (int index = 0; index < active.Length; index++)
        {
            uint address = checked((uint)active[index].Address);
            switch (index)
            {
                case 0:
                    context.Dr0 = address;
                    break;
                case 1:
                    context.Dr1 = address;
                    break;
                case 2:
                    context.Dr2 = address;
                    break;
                case 3:
                    context.Dr3 = address;
                    break;
            }

            dr7 |= 1u << (index * 2);
            uint rw = active[index].Kind switch
            {
                BreakpointKind.HardwareWrite => 1u,
                BreakpointKind.HardwareRead or
                    BreakpointKind.HardwareReadWrite => 3u,
                _ => 0u
            };
            dr7 |= rw << (16 + (index * 4));
            dr7 |= EncodeHardwareLength(active[index].Size) << (18 + index * 4);
        }

        context.Dr7 = dr7;
    }

    private bool TryHandleHardwareBreakpoint(uint threadId, out bool suppressHardwareBreakpoint)
    {
        suppressHardwareBreakpoint = false;
        ulong status = ReadDebugStatus(threadId) & 0xFUL;
        if (status == 0 || !_hardwareSlots.TryGetValue(threadId, out BreakpointEntry[]? slots))
            return false;

        bool handled = false;
        bool shouldPause = false;
        bool needsResumeFlag = false;
        RegisterSnapshot? registers = null;
        for (int slot = 0; slot < slots.Length; slot++)
        {
            if ((status & (1UL << slot)) == 0) continue;
            BreakpointEntry breakpoint = slots[slot];
            handled = true;
            HardwareBreakpoints.RecordHit(breakpoint.Address);
            HardwareBreakpointHit?.Invoke(breakpoint, threadId);
            needsResumeFlag |= breakpoint.Kind == BreakpointKind.HardwareExecute;
            if (string.IsNullOrWhiteSpace(breakpoint.Condition))
            {
                shouldPause = true;
                continue;
            }

            registers ??= GetRegisters(threadId);
            BreakpointConditionResult condition = _breakpointConditionEvaluator.Evaluate(breakpoint, registers);
            breakpoint.HasConditionError = condition.HasError;
            if (condition.HasError)
            {
                Diagnostic?.Invoke($"Hardware breakpoint condition error @ 0x{breakpoint.Address:X}: {condition.ErrorMessage}");
                shouldPause = true;
            }
            else if (condition.ShouldBreak)
            {
                shouldPause = true;
            }
            else
            {
                HardwareBreakpoints.RecordConditionMiss(breakpoint.Address);
            }
        }

        ClearDebugStatus(threadId);
        if (needsResumeFlag) SetResumeFlag(threadId);
        suppressHardwareBreakpoint = handled && !shouldPause;
        return handled;
    }

    private ulong ReadDebugStatus(uint threadId)
    {
        using DebugThreadHandle handle = new(
            NativeDebuggerMethods.OpenThread(
                NativeDebuggerMethods.ThreadGetContext |
                NativeDebuggerMethods.ThreadSetContext,
                inheritHandle: false,
                threadId));
        if (handle.IsInvalid)
        {
            return 0;
        }

        if (_target.Is64Bit)
        {
            unsafe
            {
                NativeDebuggerMethods.Context64 context = new()
                {
                    ContextFlags = NativeDebuggerMethods.ContextAmd64 |
                                   ContextDebugRegisters
                };
                return NativeDebuggerMethods.GetThreadContext(
                        handle.DangerousGetHandle(),
                        &context)
                    ? context.Dr6
                    : 0;
            }
        }

        unsafe
        {
            NativeDebuggerMethods.Context32 context = new()
            {
                ContextFlags = ContextI386 | ContextDebugRegisters
            };
            return NativeDebuggerMethods.Wow64GetThreadContext(
                    handle.DangerousGetHandle(),
                    &context)
                ? context.Dr6
                : 0;
        }
    }

    private void ClearDebugStatus(uint threadId)
    {
        using DebugThreadHandle handle = new(
            NativeDebuggerMethods.OpenThread(
                NativeDebuggerMethods.ThreadGetContext |
                NativeDebuggerMethods.ThreadSetContext,
                inheritHandle: false,
                threadId));
        if (handle.IsInvalid)
        {
            return;
        }

        if (_target.Is64Bit)
        {
            unsafe
            {
                NativeDebuggerMethods.Context64 context = new()
                {
                    ContextFlags = NativeDebuggerMethods.ContextAmd64 |
                                   ContextDebugRegisters
                };
                if (!NativeDebuggerMethods.GetThreadContext(
                        handle.DangerousGetHandle(),
                        &context))
                {
                    return;
                }

                context.Dr6 = 0;
                NativeDebuggerMethods.SetThreadContext(
                    handle.DangerousGetHandle(),
                    &context);
            }

            return;
        }

        unsafe
        {
            NativeDebuggerMethods.Context32 context = new()
            {
                ContextFlags = ContextI386 | ContextDebugRegisters
            };
            if (!NativeDebuggerMethods.Wow64GetThreadContext(
                    handle.DangerousGetHandle(),
                    &context))
            {
                return;
            }

            context.Dr6 = 0;
            NativeDebuggerMethods.Wow64SetThreadContext(
                handle.DangerousGetHandle(),
                &context);
        }
    }

    private DebuggerEventRecord CreateEventRecord(
        NativeDebuggerMethods.DebugEvent debugEvent)
    {
        ulong address = 0;
        uint exceptionCode = 0;
        bool firstChance = false;
        string? message = null;

        switch (debugEvent.Code)
        {
            case NativeDebuggerMethods.DebugEventCode.Exception:
                NativeDebuggerMethods.ExceptionRecord exception =
                    debugEvent.Union.Exception.ExceptionRecord;
                address = exception.ExceptionAddress;
                exceptionCode = exception.ExceptionCode;
                firstChance = debugEvent.Union.Exception.FirstChance != 0;
                break;

            case NativeDebuggerMethods.DebugEventCode.CreateProcess:
                address = unchecked((ulong)debugEvent.Union.CreateProcess.ImageBase.ToInt64());
                break;

            case NativeDebuggerMethods.DebugEventCode.LoadDll:
                address = unchecked((ulong)debugEvent.Union.LoadDll.BaseOfDll.ToInt64());
                message = TryReadDebugString(
                    debugEvent.Union.LoadDll.ImageName,
                    debugEvent.Union.LoadDll.Unicode != 0,
                    int.MaxValue);
                break;

            case NativeDebuggerMethods.DebugEventCode.UnloadDll:
                address = unchecked((ulong)debugEvent.Union.UnloadDll.BaseOfDll.ToInt64());
                break;

            case NativeDebuggerMethods.DebugEventCode.OutputDebugString:
                message = TryReadDebugString(
                    debugEvent.Union.OutputDebugString.DebugStringData,
                    debugEvent.Union.OutputDebugString.Unicode != 0,
                    debugEvent.Union.OutputDebugString.DebugStringLength);
                break;
        }

        return new DebuggerEventRecord
        {
            Kind = debugEvent.Code switch
            {
                NativeDebuggerMethods.DebugEventCode.CreateProcess => DebuggerEventKind.CreateProcess,
                NativeDebuggerMethods.DebugEventCode.ExitProcess => DebuggerEventKind.ExitProcess,
                NativeDebuggerMethods.DebugEventCode.CreateThread => DebuggerEventKind.CreateThread,
                NativeDebuggerMethods.DebugEventCode.ExitThread => DebuggerEventKind.ExitThread,
                NativeDebuggerMethods.DebugEventCode.LoadDll => DebuggerEventKind.LoadModule,
                NativeDebuggerMethods.DebugEventCode.UnloadDll => DebuggerEventKind.UnloadModule,
                NativeDebuggerMethods.DebugEventCode.OutputDebugString => DebuggerEventKind.OutputDebugString,
                NativeDebuggerMethods.DebugEventCode.Rip => DebuggerEventKind.Rip,
                _ => DebuggerEventKind.Exception
            },
            ProcessId = debugEvent.ProcessId,
            ThreadId = debugEvent.ThreadId,
            Address = address,
            ExceptionCode = exceptionCode,
            FirstChance = firstChance,
            Message = message
        };
    }

    private string? TryReadDebugString(IntPtr pointer, bool unicode, int characterCount)
    {
        if (pointer == IntPtr.Zero || characterCount == 0)
        {
            return null;
        }

        int maximumCharacters = unicode ? 16_384 : 32_768;
        int effectiveCharacterCount = characterCount == int.MaxValue
            ? maximumCharacters
            : Math.Min(characterCount, maximumCharacters);
        int byteCount = checked(effectiveCharacterCount * (unicode ? 2 : 1));
        byte[] bytes = _target.ReadBytes(unchecked((ulong)pointer.ToInt64()), byteCount);
        if (bytes.Length == 0)
        {
            return null;
        }

        if (unicode)
        {
            int length = bytes.Length / 2;
            string value = Encoding.Unicode.GetString(bytes);
            int terminator = value.IndexOf('\0');
            return terminator >= 0 ? value[..terminator] : value;
        }

        int asciiTerminator = Array.IndexOf(bytes, (byte)0);
        int asciiLength = asciiTerminator >= 0 ? asciiTerminator : bytes.Length;
        return Encoding.UTF8.GetString(bytes, 0, asciiLength);
    }

    private static void CloseDebugEventHandle(IntPtr handle)
    {
        if (handle != IntPtr.Zero)
        {
            NativeDebuggerMethods.CloseHandle(handle);
        }
    }

    private void RaiseStateChanged()
    {
        StateChanged?.Invoke(
            this,
            new DebuggerStateChangedEventArgs
            {
                IsDebugging = _attached,
                IsPaused = _paused
            });
    }

    private async Task StopEventLoopAsync()
    {
        _shutdown.Cancel();
        if (_eventLoop is not null)
        {
            try
            {
                await _eventLoop.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
        }

        Breakpoints.RestoreAll();
        _attached = false;
        _paused = false;
        _target.MarkDebuggerDetached();
        RaiseStateChanged();
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
    }

    private enum DebuggerCommandKind
    {
        Continue,
        PassException,
        ApplyHardwareBreakpoints,
        MutatePausedState,
        Terminate,
        Break,
        StepInto,
        StepOver,
        StepOut,
        Detach
    }

    private enum ResumeMode
    {
        Continue,
        StepInto,
        StepOverCall,
        StepOutReturn
    }

    private enum PostBreakpointAction
    {
        None,
        Continue,
        Pause,
        StepOverCall,
        StepOut
    }

    private readonly record struct DebuggerCommand(
        DebuggerCommandKind Kind,
        TaskCompletionSource<bool> Completion,
        Func<bool>? Mutation = null);

    private readonly record struct ResumePlan(
        uint ContinueStatus,
        ResumeMode Mode,
        uint ThreadId,
        ulong TargetAddress = 0);

    /// <summary>
    /// Minimal single-threaded synchronization context used to run the
    /// debugger event loop on one dedicated thread.
    /// </summary>
    private sealed class DebuggerLoopSynchronizationContext : SynchronizationContext
    {
        private readonly int _ownerThreadId = Environment.CurrentManagedThreadId;
        private readonly System.Collections.Concurrent.BlockingCollection<
            (SendOrPostCallback Callback, object? State)> _queue = [];

        public override void Post(SendOrPostCallback callback, object? state)
        {
            if (!_queue.IsAddingCompleted)
            {
                _queue.Add((callback, state));
            }
        }

        public override void Send(SendOrPostCallback callback, object? state)
        {
            if (Environment.CurrentManagedThreadId == _ownerThreadId)
            {
                callback(state);
                return;
            }

            Post(callback, state);
        }

        public void Complete()
        {
            if (!_queue.IsAddingCompleted)
            {
                _queue.CompleteAdding();
            }
        }

        public void Run()
        {
            foreach ((SendOrPostCallback callback, object? state) in
                     _queue.GetConsumingEnumerable())
            {
                callback(state);
            }
        }
    }
}
