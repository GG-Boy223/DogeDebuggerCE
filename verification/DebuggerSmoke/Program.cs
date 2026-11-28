using System.Diagnostics;
using System.IO;
using System.Threading.Channels;
using DogeDebugger.Core.Disassembly;
using DogeDebugger.Core.Modules;
using DogeDebugger.Core.Process;
using DogeDebugger.Core.Memory;
using DogeDebugger.Core.Search;
using DogeDebugger.Debugger.Breakpoints;
using DogeDebugger.Debugger.UserMode;

string fixture = Path.GetFullPath(args[0]);
if (args.Length > 1 && args[1] == "--audio")
{
    TableFeedbackVerification.VerifyNativeOutput();
    return;
}
if (args.Length > 1 && args[1] == "--table-ui")
{
    await AddressTableUiVerification.RunAsync(fixture, Path.GetFullPath(args[2]));
    return;
}
if (args.Length > 1 && args[1] == "--registers")
{
    await ExtendedRegisterVerification.RunAsync(fixture);
    return;
}
if (args.Length > 1 && args[1] == "--breakpoint-stress")
{
    await BreakpointConcurrencyVerification.RunAsync(fixture);
    return;
}
if (args.Length > 1 && args[1] is "--table-lua" or "--record-lua" or "--lua-events" or "--selection" or "--entry-transfer" or "--numeric-scan" or "--fast-scan" or "--disk-scan" or "--variable-scan" or "--saved-scan" or "--all-types" or "--group-scan" or "--bit-scan" or "--custom-types" or "--custom-scan" or "--live-results")
{
    await using var session = new DogeDebugger.Debugger.Session.DebuggerSession();
    if (!await session.LaunchAsync($"\"{fixture}\"")) throw new InvalidOperationException("Table Lua fixture launch failed");
    try
    {
        var module = session.EnumerateModules().Single(m => m.IsMainModule);
        var item = session.AnalyzeModule(module).Exports.Single(e => e.Name.TrimStart('_') == "ScanBytes");
        if (args[1] == "--live-results") { await LiveScanResultsVerification.RunAsync(session); await ResultRadixVerification.RunAsync(session); await ResultDisplayTypeVerification.RunAsync(session); await SignedDisplayVerification.RunAsync(session); }
        else if (args[1] == "--custom-scan") { await CustomScanVerification.RunAsync(session); await AllCustomScanVerification.RunAsync(session); }
        else if (args[1] == "--custom-types") await CustomTypeVerification.RunAsync(session);
        else if (args[1] == "--bit-scan") await BitScanVerification.RunAsync(session);
        else if (args[1] == "--group-scan") await GroupScanVerification.RunAsync(session);
        else if (args[1] == "--all-types") { await AllTypesScanVerification.RunAsync(session); await RawAllTypesVerification.RunAsync(session); }
        else if (args[1] == "--saved-scan") await SavedScanVerification.RunAsync(session);
        else if (args[1] == "--variable-scan") await VariableDiskScanVerification.RunAsync(session);
        else if (args[1] == "--disk-scan") await DiskScanVerification.RunAsync(session);
        else if (args[1] == "--fast-scan") FastScanVerification.Run(session);
        else if (args[1] == "--numeric-scan") NumericScanVerification.Run(session, module.BaseAddress + item.FunctionRva + 0xC000);
        else if (args[1] == "--entry-transfer") await EntryTransferVerification.RunAsync(session, module.BaseAddress + item.FunctionRva + 0xA000);
        else if (args[1] == "--selection") await SelectionVerification.RunAsync(session, module.BaseAddress + item.FunctionRva + 0x8000);
        else if (args[1] == "--lua-events") await LuaEventVerification.RunAsync(session, module.BaseAddress + item.FunctionRva + 0x7000);
        else if (args[1] == "--record-lua") await MemoryRecordLuaVerification.RunAsync(session, module.BaseAddress + item.FunctionRva + 0x6000);
        else await TableLuaVerification.RunAsync(session, module.BaseAddress + item.FunctionRva + 0x5000);
    }
    finally { await session.Debugger.TerminateAsync(); }
    return;
}
using TargetProcess target = new();
await using UserModeDebugger debugger = new(target);
Channel<DebuggerPausedEventArgs> pauses = Channel.CreateUnbounded<DebuggerPausedEventArgs>();
debugger.Paused += (_, e) =>
{
    Console.WriteLine($"PAUSED {e.Reason} code={e.Event.ExceptionCode:X8} ip={e.Registers.InstructionPointer:X} flags={e.Registers.Flags:X}");
    pauses.Writer.TryWrite(e);
};
debugger.Diagnostic += line => { if (line.Contains("failed", StringComparison.OrdinalIgnoreCase)) Console.WriteLine("DIAGNOSTIC " + line); };
debugger.DebugEventReceived += (_, e) =>
{
    if (e.Event.Kind == DebuggerEventKind.OutputDebugString) Console.WriteLine("OUTPUT " + e.Event.Message);
};
int pid = 0;
try
{
    Require(await debugger.LaunchAsync($"\"{fixture}\"").WaitAsync(TimeSpan.FromSeconds(15)), "launch");
    pid = target.ProcessId;
    Require((await pauses.Reader.ReadAsync()).Reason == DebuggerPauseReason.EntryPoint, "launch stops at executable entry point");
    Require(await debugger.ContinueAsync(), "continue from entry point");
    var module = new ModuleCatalog().Enumerate(target).First(m => m.IsMainModule);
    var exports = new PeModuleAnalyzer().AnalyzeFile(fixture).Exports
        .ToDictionary(e => e.Name.TrimStart('_'), e => module.BaseAddress + e.FunctionRva);
    ulong leaf = exports["Leaf"], nested = exports["Nested"], counter = exports["Counter"];
    void Command(int value) => Require(target.TryWriteBytes(exports["Command"], BitConverter.GetBytes(value)), "write command");
    int Read(string name) => BitConverter.ToInt32(target.ReadBytes(exports[name], 4));
    async Task Completed(int count) => await Until(() => Read("Completed") >= count, "target operation completion");
    async Task<DebuggerPausedEventArgs> Pause() => await pauses.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(15));
    async Task<bool> Continue() => await debugger.ContinueAsync().WaitAsync(TimeSpan.FromSeconds(10));

    Require(debugger.Breakpoints.Add(nested), "software breakpoint install");
    Command(1);
    var hit = await Pause();
    Require(hit.Registers.InstructionPointer == nested, "software breakpoint restores IP");
    Require(await debugger.StepIntoAsync(), "step into command");
    var step = await Pause();
    Require(step.Registers.InstructionPointer != nested, "step into advances IP");
    Require(target.ReadBytes(nested, 1)[0] == 0xCC, "software breakpoint rearmed after step into");
    Require(debugger.SetRegisterValue(target.Is64Bit ? "RAX" : "EAX", 0x1234), "register edit");
    Require(debugger.GetCurrentRegisters().GeneralPurposeRegisters[target.Is64Bit ? "RAX" : "EAX"] == 0x1234, "register readback");
    Require(debugger.Breakpoints.Remove(nested), "software breakpoint remove");

    DisassemblerService decoder = new();
    for (int index = 0; index < 24; index++)
    {
        var regs = debugger.GetCurrentRegisters();
        var instruction = decoder.DisassembleOne(target.ReadBytes(regs.InstructionPointer, 16), regs.InstructionPointer, target.Is64Bit)!;
        if (instruction.IsCall)
        {
            Require(await debugger.StepOverAsync(), "step over command");
            step = await Pause();
            Require(step.Registers.InstructionPointer == instruction.Address + (uint)instruction.Length, "step over returns after call");
            break;
        }
        Require(index < 23, "locate nested call");
        Require(await debugger.StepIntoAsync(), "advance to call");
        await Pause();
    }
    var frames = NativeStackUnwinder.Walk(target, debugger.CurrentThreadId);
    Require(frames.Count >= 2 && frames[0].ReturnAddress != 0, "native unwind with local stack allocation");
    ulong expectedReturn = frames[0].ReturnAddress;
    Require(await debugger.StepOutAsync(), "step out command");
    step = await Pause();
    Require(step.Registers.InstructionPointer == expectedReturn, "step out reaches actual caller");
    Require(await Continue(), "continue");
    await Completed(1);

    Require(debugger.HardwareBreakpoints.Add(leaf, BreakpointKind.HardwareExecute), "hardware execute install");
    Require(!debugger.HardwareBreakpoints.Add(counter + 1, BreakpointKind.HardwareWrite, 4), "unaligned hardware range rejected");
    Command(1);
    hit = await Pause();
    Require(hit.Registers.InstructionPointer == leaf, "hardware execute hit");
    Require(await Continue(), "hardware execute resume");
    await Completed(2);
    Require(debugger.HardwareBreakpoints.Find(leaf)!.HitCount == 1, "resume flag prevents hardware retrigger");
    Require(debugger.HardwareBreakpoints.Disable(leaf), "disable hardware slot");
    Require(debugger.HardwareBreakpoints.Add(counter, BreakpointKind.HardwareWrite, target.Is64Bit ? 8 : 4), "hardware data range install");
    Command(1);
    hit = await Pause();
    Require(debugger.HardwareBreakpoints.Find(counter)!.HitCount == 1, "disabled slot maps to correct data breakpoint");
    debugger.HardwareBreakpoints.Clear();
    Require(await Continue(), "data breakpoint continue");
    await Completed(3);

    Command(2);
    hit = await Pause();
    Require(hit.Event.ExceptionCode == 0xE0424242 && hit.Event.FirstChance, "first chance exception");
    Require(await debugger.PassExceptionAsync(), "pass exception command");
    await Completed(4);
    Require(Read("Handled") == 1, "target SEH receives passed exception");

    Require(debugger.Breakpoints.Add(leaf), "conditional breakpoint install");
    Require(debugger.Breakpoints.UpdateCondition(leaf, "0 == 1"), "conditional expression");
    Command(3);
    await Completed(5);
    Require(debugger.Breakpoints.Find(leaf)!.HitCount == 64, "all 64 multithread software hits retained");
    Require(debugger.Breakpoints.Find(leaf)!.ConditionMissCount == 64, "condition miss counts");
    Require(debugger.Breakpoints.Remove(leaf), "conditional breakpoint restore");

    using (InstructionAccessWatchManager watches = new(target, debugger))
    {
        ulong cursor = exports["ReadCounter"];
        InstructionSnapshot? watched = null;
        InstructionMemoryOperand? operand = null;
        for (int index = 0; index < 16; index++)
        {
            var instruction = decoder.DisassembleOne(target.ReadBytes(cursor, 16), cursor, target.Is64Bit)!;
            var operands = InstructionMemoryOperandBuilder.Build(instruction, target.Is64Bit ? 64 : 32,
                AssemblySyntax.Intel, [module]);
            operand = operands.FirstOrDefault(o => InstructionMemoryOperandBuilder.TryResolveAddress(instruction,
                target.Is64Bit ? 64 : 32, o.OperandIndex, new Dictionary<string, ulong>(), out ulong address) && address == counter);
            if (operand is not null) { watched = instruction; break; }
            cursor += (uint)instruction.Length;
        }
        Require(watched is not null && operand is not null, "locate memory operand for access watch");
        byte originalWatchByte = watched!.Bytes[0];
        var watch = watches.Start(watched, operand!, target.Is64Bit ? 64 : 32, 4, 100);
        Require(watch.Success, "instruction access watch start");
        Command(5);
        await Completed(6);
        await Until(() => watches.GetSnapshots().Single().AddressCount == 1, "access watch publishes snapshot");
        var snapshot = watches.GetSnapshots().Single();
        Require(snapshot.TotalRecordCount == 8 && snapshot.Records.Single().Count == 8, "access watch aggregates all eight hits");
        Require(snapshot.Records.Single().ValueReadSucceeded && snapshot.Records.Single().AccessAddress == counter,
            "access watch resolves actual address and reads value");
        Require(!debugger.IsPaused && !pauses.Reader.TryRead(out _), "access watch does not generate UI pauses");
        Require((await watches.StopAsync(watch.WatchId!, InstructionAccessResumeMode.Never)).Success, "access watch stop");
        Require(target.ReadBytes(watched.Address, 1)[0] == originalWatchByte, "access watch restores original instruction");
    }

    var regions = new MemoryRegionCatalog(new ModuleCatalog());
    MemoryValueScanner scanner = new(regions);
    ulong scanBase = exports["ScanBytes"];
    int[] offsets = [0, 1048572, 1048576, 1048640];
    foreach (int offset in offsets) Require(target.TryWriteBytes(scanBase + (uint)offset, [0x12, 0x34, 0x56, 0x78]), "prepare scan value");
    MemoryValueScanOptions scanOptions = new()
    {
        Kind = MemoryValueKind.Int32, Comparison = MemoryValueComparison.Exact, Value = "2018915346",
        Alignment = 4, StartAddress = scanBase, EndAddress = scanBase + 1048644
    };
    var scan = scanner.InitialScan(target, scanOptions);
    Require(scan.Matches.Select(m => m.Address - scanBase).SequenceEqual(offsets.Select(i => (ulong)i)), "numeric chunk boundary alignment and deduplication");
    Require(target.TryWriteBytes(scanBase, BitConverter.GetBytes(2018915347)), "change scan value");
    scanOptions.Comparison = MemoryValueComparison.Increased;
    Require(scanner.NextScan(target, scan.Matches, scanOptions).Matches.Single().Address == scanBase, "next scan increased value");
    var aob = new MemorySearchService(regions).Search(target, new SearchRequest
    {
        Pattern = "12 3? ?? 78", StartAddress = scanBase, EndAddress = scanBase + 1048644
    });
    Require(aob.Matches.Count == 3 && aob.Matches.Last().Address == scanBase + 1048640, "AOB nibble wildcards and final candidate");
    Require(aob.Matches.All(m => m.Bytes.SequenceEqual(new byte[] { 0x12, 0x34, 0x56, 0x78 })), "AOB returns actual matching bytes");
    Require(target.TryWriteBytes(scanBase + 1048574, [0xA1, 0xB2, 0xC3, 0xD4]), "prepare cross-chunk pattern");
    aob = new MemorySearchService(regions).Search(target, new SearchRequest
    {
        Pattern = "A? B2 C3 ?4", StartAddress = scanBase, EndAddress = scanBase + 1048644
    });
    Require(aob.Matches.Count == 1 && aob.Matches[0].Address == scanBase + 1048574, "AOB crossing 1 MB boundary found exactly once");
    Require(new MemorySearchService(regions).Search(target, new SearchRequest
    {
        Pattern = "12 34 56 78", StartAddress = scanBase + 1048640, EndAddress = scanBase + 1048643
    }).Matches.Count == 0, "scan end is exclusive; no out-of-range match");

    Require(await debugger.BreakAsync(), "pause for memory breakpoint setup");
    await Pause();
    ulong guarded = scanBase + 8192;
    ulong pageEnd = (guarded & ~((ulong)Environment.SystemPageSize - 1)) + (uint)Environment.SystemPageSize - 1;
    Require(!debugger.MemoryBreakpoints.Add(pageEnd, 4, MemoryBreakpointAccess.Write), "cross-page memory range rejected");
    Require(debugger.MemoryBreakpoints.Add(guarded, 4, MemoryBreakpointAccess.Write), "page memory breakpoint install");
    Require(await Continue(), "resume page watch");
    Command(6);
    hit = await Pause();
    Require(hit.Reason == DebuggerPauseReason.Breakpoint && debugger.MemoryBreakpoints.Entries.Single().HitCount == 1,
        "page write breakpoint hit");
    Require(await Continue(), "continue page write");
    await Completed(7);
    Command(6);
    hit = await Pause();
    Require(debugger.MemoryBreakpoints.Entries.Single().HitCount == 2, "page watch rearmed after single step");
    Require(debugger.MemoryBreakpoints.Remove(guarded), "remove page breakpoint restores protection");
    Require(await Continue(), "continue after removing page breakpoint");
    await Completed(8);
    Require(target.ReadBytes(guarded, 1)[0] == 2, "guarded instructions both executed");
    debugger.BreakOnFirstChanceExceptions = false;
    Command(2);
    await Completed(9);
    Require(Read("Handled") == 2 && !debugger.IsPaused, "first chance policy passes exception automatically");
    debugger.BreakOnFirstChanceExceptions = true;

    int completedBeforeDetach = Read("Completed");
    Command(4);
    hit = await Pause();
    Require(hit.Reason == DebuggerPauseReason.SystemBreakpoint, "application DebugBreak is visible");
    Require(debugger.Breakpoints.Add(leaf), "breakpoint before detach");
    byte original = debugger.Breakpoints.Find(leaf)!.OriginalByte;
    await debugger.DetachAsync().WaitAsync(TimeSpan.FromSeconds(10));
    Require(!debugger.IsDebugging && !debugger.IsPaused, "detach state");
    Require(target.ReadBytes(leaf, 1)[0] == original, "detach restores original byte");
    Command(1);
    await Completed(completedBeforeDetach + 2);
    Require(await debugger.AttachAsync(pid, "fixture", fixture).WaitAsync(TimeSpan.FromSeconds(15)), "reattach same engine");
    Command(9);
    await Until(() => !debugger.IsDebugging, "natural process exit completes event loop");
    Require(!await debugger.ContinueAsync(), "commands after exit complete without hanging");
    Require(await debugger.LaunchAsync($"\"{fixture}\""), "launch after process exit");
    pid = target.ProcessId;
    await Pause();
    Require(await debugger.TerminateAsync().WaitAsync(TimeSpan.FromSeconds(10)), "terminate paused target");
    Require(!debugger.IsDebugging, "terminate drains exit event");
    Require(await debugger.LaunchAsync($"\"{fixture}\""), "launch for running detach");
    pid = target.ProcessId;
    await Pause();
    Require(await Continue(), "run before detach");
    await debugger.DetachAsync().WaitAsync(TimeSpan.FromSeconds(10));
    using (var detached = Process.GetProcessById(pid))
    {
        Require(!detached.HasExited && !debugger.IsDebugging, "running detach preserves live target");
        detached.Kill();
        await detached.WaitForExitAsync();
    }
    await FeatureVerification.RunAsync(fixture);
    Console.WriteLine("ALL CHECKS PASSED");
}
finally
{
    if (debugger.IsDebugging) await debugger.DetachAsync().WaitAsync(TimeSpan.FromSeconds(10));
    if (pid != 0)
    {
        try { using var process = Process.GetProcessById(pid); if (!process.HasExited) process.Kill(); }
        catch (ArgumentException) { }
    }
}

static void Require(bool condition, string description)
{
    if (!condition) throw new InvalidOperationException("FAIL: " + description);
    Console.WriteLine("PASS " + description);
}

static async Task Until(Func<bool> predicate, string description)
{
    var watch = Stopwatch.StartNew();
    while (!predicate())
    {
        if (watch.Elapsed > TimeSpan.FromSeconds(20)) throw new TimeoutException(description);
        await Task.Delay(10);
    }
    Console.WriteLine("PASS " + description);
}
