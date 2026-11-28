using System.Diagnostics;
using System.Threading.Channels;
using DogeDebugger.Core.Process;
using DogeDebugger.Core.Modules;
using DogeDebugger.Debugger.UserMode;

internal static class BreakpointConcurrencyVerification
{
    internal static async Task RunAsync(string fixture)
    {
        using TargetProcess target = new();
        await using UserModeDebugger debugger = new(target);
        Channel<DebuggerPausedEventArgs> pauses = Channel.CreateUnbounded<DebuggerPausedEventArgs>();
        int queued = 0;
        debugger.Paused += (_, args) => pauses.Writer.TryWrite(args);
        debugger.Diagnostic += text => { if (text.StartsWith("Queued breakpoint restoration:")) Interlocked.Increment(ref queued); };
        Check(await debugger.LaunchAsync($"\"{fixture}\""), "launch synchronized breakpoint-concurrency fixture");
        await pauses.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        try
        {
            var module = new ModuleCatalog().Enumerate(target).Single(item => item.IsMainModule);
            var exports = new PeModuleAnalyzer().AnalyzeFile(fixture).Exports.ToDictionary(item => item.Name.TrimStart('_'), item => module.BaseAddress + item.FunctionRva);
            ulong leaf = exports["Leaf"], command = exports["Command"], completed = exports["Completed"];
            Check(debugger.Breakpoints.Add(leaf) && debugger.Breakpoints.UpdateCondition(leaf, "0 == 1"), "install always-false software breakpoint for simultaneous worker hits");
            Check(await debugger.ContinueAsync(), "run synchronized breakpoint fixture");
            for (int round = 1; round <= 4; round++)
            {
                if (!target.TryWriteBytes(command, BitConverter.GetBytes(7))) throw new InvalidOperationException("Cannot start worker round.");
                Stopwatch watch = Stopwatch.StartNew();
                while (BitConverter.ToInt32(target.ReadBytes(completed, 4)) < round)
                {
                    if (pauses.Reader.TryRead(out var unexpected))
                        throw new InvalidOperationException($"Unexpected {unexpected.Reason} in false conditional breakpoint stress at {unexpected.Registers.InstructionPointer:X}.");
                    if (watch.Elapsed > TimeSpan.FromSeconds(40)) throw new TimeoutException("Concurrent breakpoint round stalled.");
                    await Task.Delay(5);
                }
                Check(debugger.Breakpoints.Find(leaf)!.HitCount == round * 512 && debugger.Breakpoints.Find(leaf)!.ConditionMissCount == round * 512,
                    $"all {round * 512} concurrent INT3 hits restored exactly once without exposing internal single steps");
            }
            Console.WriteLine($"INFO queued breakpoint restoration collisions={queued}");
            Check(queued > 0, "stress exercised overlapping per-thread breakpoint continuations");
            Check(debugger.Breakpoints.Remove(leaf), "restore software byte after concurrent hit processing");
            Check(await debugger.BreakAsync(), "pause after concurrent breakpoint workload");
            await pauses.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
            Check(await debugger.TerminateAsync(), "terminate concurrency fixture without suspended peer leakage");
        }
        finally { if (debugger.IsDebugging) await debugger.TerminateAsync(); }
    }
    private static void Check(bool condition, string message)
    { if (!condition) throw new InvalidOperationException("FAIL " + message); Console.WriteLine("PASS " + message); }
}
