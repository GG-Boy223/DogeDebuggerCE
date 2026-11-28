using System.IO;
using DogeDebugger.Core.Modules;
using DogeDebugger.Core.Search;
using DogeDebugger.Core.Scripting.AutoAssembler;
using DogeDebugger.Core.Symbols;
using DogeDebugger.Core.Trace;
using DogeDebugger.Debugger.Scripting;
using DogeDebugger.Debugger.Session;
using DogeDebugger.Debugger.Trace;

internal static class FeatureVerification
{
    internal static async Task RunAsync(string fixture)
    {
        await ExtendedRegisterVerification.RunAsync(fixture);
        await BreakpointConcurrencyVerification.RunAsync(fixture);
        await using DebuggerSession session = new();
        Check(await session.LaunchAsync($"\"{fixture}\""), "session launch");
        try
        {
            var module = session.EnumerateModules().Single(m => m.IsMainModule);
            var exports = new PeModuleAnalyzer().AnalyzeFile(fixture).Exports
                .ToDictionary(e => e.Name.TrimStart('_'), e => module.BaseAddress + e.FunctionRva);
            ulong buffer = exports["ScanBytes"];
            await AddressTableVerification.RunAsync(session, module, exports);
            await TableLuaVerification.RunAsync(session, buffer + 0x5000);
            await MemoryRecordLuaVerification.RunAsync(session, buffer + 0x6000);
            await LuaEventVerification.RunAsync(session, buffer + 0x7000);
            await SelectionVerification.RunAsync(session, buffer + 0x8000);
            await EntryTransferVerification.RunAsync(session, buffer + 0xA000);
            NumericScanVerification.Run(session, buffer + 0xC000);
            FastScanVerification.Run(session);
            await DiskScanVerification.RunAsync(session);
            await VariableDiskScanVerification.RunAsync(session);
            await SavedScanVerification.RunAsync(session);
            await AllTypesScanVerification.RunAsync(session);
            await GroupScanVerification.RunAsync(session);
            await BitScanVerification.RunAsync(session);
            await CustomTypeVerification.RunAsync(session);
            await CustomScanVerification.RunAsync(session);
            await AllCustomScanVerification.RunAsync(session);
            await RawAllTypesVerification.RunAsync(session);
            await LiveScanResultsVerification.RunAsync(session);
            await ResultRadixVerification.RunAsync(session);
            await ResultDisplayTypeVerification.RunAsync(session);
            await SignedDisplayVerification.RunAsync(session);
            using (NativeSymbolService symbols = new())
            {
                var result = symbols.Refresh(session.Target, [module], Path.GetDirectoryName(fixture));
                Check(result.LoadedModuleCount == 1, "load local PDB");
                Check(symbols.TryGetFunction(exports["Nested"], out var symbol) && symbol!.FunctionName.Contains("Nested"), "resolve native symbol name");
                Check(symbols.TryGetLine(exports["Nested"], out var line) && line!.Line > 0, "resolve native source line");
            }

            var pointers = session.ScanPointers(new PointerScanOptions
            {
                TargetAddress = buffer + 72, MaximumDepth = 1, MaximumOffset = 16,
                MaximumResults = 1000, Alignment = session.Target.Is64Bit ? 8 : 4
            });
            Check(pointers.Chains.Any(c => c.BaseAddress == exports["ScanPointer"] && c.Offsets.SequenceEqual(new[] { 8 })), "pointer scan finds module base plus offset");
            var rescanned = session.RescanPointers(pointers, new PointerScanRescanOptions { Target = buffer + 72 });
            Check(rescanned.Chains.Any(c => c.BaseAddress == exports["ScanPointer"]), "pointer rescan validates chain");
            var twoLevels = new PointerScanResult { Chains = [new PointerChain
            {
                BaseAddress = exports["ScanPointer2"], ModuleName = module.Name,
                ModuleOffset = exports["ScanPointer2"] - module.BaseAddress, Offsets = [0, 8]
            }] };
            Check(session.RescanPointers(twoLevels, new PointerScanRescanOptions { Target = buffer + 72 }).Chains.Count == 1,
                "multilevel pointer rescan follows offsets from root to leaf");

            AutoAssemblerSymbolResolver resolver = new(session.Target, session.EnumerateModules);
            resolver.RegisterSymbol("scratch", buffer + 512);
            AutoAssemblerEngine assembler = new(session.Target, resolver);
            const string script = "[ENABLE]\nassert(scratch,00 00 00 00)\nscratch:\ndb 11 22 33 44\n[DISABLE]\nscratch:\ndb 00 00 00 00";
            Check(assembler.Validate(script).Success, "auto assembler validates script");
            var enabled = assembler.Execute(script, true);
            Check(enabled.Success, "auto assembler enable: " + enabled.ErrorMessage);
            Check(session.ReadBytes(buffer + 512, 4).SequenceEqual(new byte[] { 0x11, 0x22, 0x33, 0x44 }), "auto assembler writes target bytes");
            Check(assembler.Execute(script, false).Success && session.ReadBytes(buffer + 512, 4).All(b => b == 0), "auto assembler disable restores bytes");
            var rejected = assembler.Execute("scratch:\ndb AA BB CC DD\nnot_a_valid_instruction", true);
            Check(!rejected.Success && session.ReadBytes(buffer + 512, 4).All(b => b == 0), "assembler failure rolls back prior writes");
            Check(assembler.Execute("{\ncomment on multiple lines\n}\nscratch:\ndb 00 00 00 00", true).Success,
                "assembler preserves multiline comment state");

            LuaDebuggerScriptHost lua = new(session);
            var luaResult = await lua.ExecuteAsync($"assert(write_bytes({buffer + 512}, '01020304')); assert(read_integer({buffer + 512}, 4) == 67305985); print('lua-ok')");
            Check(luaResult.Succeeded && luaResult.OutputText.Contains("lua-ok"), "Lua target memory read/write");
            Task<LuaScriptExecutionResult> endless = lua.StartAsync("while true do end");
            await Task.Delay(50);
            Check((await lua.StopAsync().WaitAsync(TimeSpan.FromSeconds(3))).Succeeded, "Lua stop interrupts an infinite VM loop");
            Check(!(await endless.WaitAsync(TimeSpan.FromSeconds(3))).Succeeded, "cancelled Lua reports failure");
            Check((await lua.ExecuteAsync("print('reusable')")).Succeeded, "Lua interpreter reusable after stop");

            TraceController trace = new(session);
            TaskCompletionSource<TraceSession> completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
            trace.Completed += value => completion.TrySetResult(value);
            Check(await trace.StartAsync(new TraceStopCondition { Type = TraceStopType.StepCount, MaxSteps = 8 }, TraceMode.StepInto) is null,
                "trace starts");
            TraceSession captured = await completion.Task.WaitAsync(TimeSpan.FromSeconds(15));
            Check(captured.Steps.Count == 8 && captured.StopReason == "StepCount", "trace records requested instruction count");
            Check(captured.Steps.All(s => s.Registers.Count > 0 && !string.IsNullOrWhiteSpace(s.DisassemblyText)), "trace contains real registers and instructions");
        }
        finally
        {
            if (session.Debugger.IsDebugging) await session.Debugger.TerminateAsync().WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    private static void Check(bool success, string description)
    {
        if (!success) throw new InvalidOperationException("FAIL " + description);
        Console.WriteLine("PASS " + description);
    }
}
