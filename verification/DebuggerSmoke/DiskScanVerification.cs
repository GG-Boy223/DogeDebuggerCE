using System.Diagnostics;
using System.IO;
using System.ComponentModel;
using DogeDebugger.Core.Process;
using DogeDebugger.Core.Memory;
using DogeDebugger.Core.Modules;
using DogeDebugger.Core.Search;
using DogeDebugger.Debugger.Session;

internal static class DiskScanVerification
{
    internal sealed class BlockingReadProcess(ITargetProcess target) : ITargetProcess
    {
        public readonly ManualResetEventSlim Entered = new();
        public readonly ManualResetEventSlim Continue = new();
        private bool _blocked;
        public int ProcessId => target.ProcessId;
        public string ProcessName => target.ProcessName;
        public string FilePath => target.FilePath;
        public IntPtr Handle => target.Handle;
        public bool IsOpen => target.IsOpen;
        public bool Is64Bit => target.Is64Bit;
        public bool HasMemory => target.HasMemory;
        public bool IsDebugging => target.IsDebugging;
        public event PropertyChangedEventHandler? PropertyChanged { add => target.PropertyChanged += value; remove => target.PropertyChanged -= value; }
        public event Action<ITargetProcess>? Opened { add => target.Opened += value; remove => target.Opened -= value; }
        public event Action? Closed { add => target.Closed += value; remove => target.Closed -= value; }
        public event Action? DebuggerAttached { add => target.DebuggerAttached += value; remove => target.DebuggerAttached -= value; }
        public event Action? DebuggerDetached { add => target.DebuggerDetached += value; remove => target.DebuggerDetached -= value; }
        public bool Open(int id, string name, string path) => throw new NotSupportedException();
        public bool OpenFromHandle(int id, string name, string path, IntPtr handle) => throw new NotSupportedException();
        public void Close() => throw new NotSupportedException();
        public void Dispose() { Entered.Dispose(); Continue.Dispose(); }
        public bool TryReadBytes(ulong address, Span<byte> bytes) => ReadBytesPartial(address, bytes) == bytes.Length;
        public byte[] ReadBytes(ulong address, int size) { byte[] bytes = new byte[size]; return bytes[..ReadBytesPartial(address, bytes)]; }
        public bool TryWriteBytes(ulong address, ReadOnlySpan<byte> bytes) => target.TryWriteBytes(address, bytes);
        public int ReadBytesPartial(ulong address, Span<byte> bytes)
        {
            if (!_blocked) { _blocked = true; Entered.Set(); if (!Continue.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException("Read lease fixture was not released."); }
            return target.ReadBytesPartial(address, bytes);
        }
    }
    private sealed class ProgressSink(Action<MemoryScanProgress> action) : IProgress<MemoryScanProgress>
    { public void Report(MemoryScanProgress value) => action(value); }
    internal static async Task RunAsync(DebuggerSession session)
    {
        const int bytes = 4 * 1024 * 1024, count = bytes / 4;
        ulong address = session.Target.AllocateMemory(0, bytes + 4096, 0x04);
        Check(address != 0, "allocate million-candidate disk snapshot fixture");
        byte[] content = new byte[bytes];
        for (int i = 0; i < count; i++) BitConverter.TryWriteBytes(content.AsSpan(i * 4, 4), 123);
        Check(session.WriteBytes(address, content), "populate complete disk snapshot source");
        string folder = Path.Combine(AppContext.BaseDirectory, "disk-scan-tests", Guid.NewGuid().ToString("N"));
        DiskScanSettings settings = new(folder);
        MemoryValueScanOptions options = new() { Kind = MemoryValueKind.Int32, Comparison = MemoryValueComparison.UnknownInitialValue,
            StartAddress = address, EndAddress = address + bytes, Alignment = 4, MaximumResults = 10 };
        List<MemoryScanProgress> progress = [];
        var watch = Stopwatch.StartNew(); long before = GC.GetAllocatedBytesForCurrentThread();
        var baseline = session.ScanValuesToDisk(options, settings, new ProgressSink(progress.Add));
        long allocation = GC.GetAllocatedBytesForCurrentThread() - before;
        try
        {
            Check(baseline.IsRawSnapshot && baseline.Count == count && baseline.StorageBytes < bytes + 4096,
                "unknown initial disk scan retains every candidate in compact raw blocks despite MaximumResults=10");
            Check(allocation < 12 * 1024 * 1024, "unknown snapshot allocation is proportional to blocks instead of candidate count");
            Console.WriteLine($"INFO disk raw candidates={baseline.Count} storage={baseline.StorageBytes} allocation={allocation} elapsed-ms={watch.Elapsed.TotalMilliseconds:F1}");
            Check(progress.Count >= 2 && progress[^1].Completed == progress[^1].Total && progress[^1].Matches == count,
                "disk scan progress finishes with full candidate count");
            var lastPage = baseline.ReadPage(count - 3, 10);
            Check(lastPage.Count == 3 && lastPage[2].Address == address + bytes - 4 && lastPage.All(m => m.DisplayValue == "123"),
                "raw snapshot paging reaches addresses beyond the previous 100000-result limit");
            Check(baseline.ReadPage(count, 10).Count == 0, "page starting at total count is empty");
            options.StartAddress = 0; options.Alignment = 1;
            Check(baseline.ReadPage(1, 1).Single().Address == address + 4, "mutating caller options cannot alter an already committed snapshot");
            options.StartAddress = address; options.Alignment = 4; options.Comparison = MemoryValueComparison.Changed;
            ulong[] changed = [address + 200000 * 4, address + bytes - 4];
            foreach (ulong location in changed) session.WriteBytes(location, BitConverter.GetBytes(456));
            using var next = session.RefineDiskValues(baseline, options, settings);
            var matches = next.ReadPage(0, 10);
            Check(next.Count == 2 && !next.IsRawSnapshot && matches.Select(m => m.Address).SequenceEqual(changed) &&
                matches.All(m => m.PreviousValueText == "123" && m.DisplayValue == "456"),
                "full-baseline rescan finds changed addresses never loaded in the visible page");
            Check(baseline.ReadPage(200000, 1).Single().DisplayValue == "123", "committed old generation remains immutable after target changes and refinement");
            using var unchanged = session.RefineDiskValues(next, new() { Kind = MemoryValueKind.Int32, Comparison = MemoryValueComparison.Unchanged,
                StartAddress = address, EndAddress = address + bytes }, settings);
            Check(unchanged.Count == 2 && unchanged.ReadPage(0, 10).All(m => m.PreviousValueText == "456"),
                "later disk generations compare against the last generation values");
            var cancellation = new CancellationTokenSource(); int files = Directory.GetFiles(folder).Length;
            try
            {
                using var cancelled = session.RefineDiskValues(baseline, options, settings,
                    new ProgressSink(p => { if (p.Completed > 0) cancellation.Cancel(); }), cancellation.Token);
                throw new Exception("Cancelled disk generation was published.");
            }
            catch (OperationCanceledException)
            { Check(Directory.GetFiles(folder).Length == files && baseline.ReadPage(0, 1).Count == 1, "cancellation deletes only the unfinished generation and preserves prior baseline"); }
            cancellation.Dispose();
            try { using var failed = session.ScanValuesToDisk(baseline.OptionsForTest(), new(folder, 100)); throw new Exception("Budget did not fail."); }
            catch (IOException) { Check(Directory.GetFiles(folder).Length == files, "disk budget failure deletes the partial file without replacing prior results"); }
            options.Comparison = MemoryValueComparison.Exact; options.Value = "123";
            using var exact = session.ScanValuesToDisk(options, settings);
            Check(exact.Count == count - 2 && exact.StorageBytes == 32 + exact.Count * 32 && exact.ReadPage(100000, 10).Count == 10,
                "large exact-value result set streams every hit to fixed-width disk records");
            options.Comparison = MemoryValueComparison.UnknownInitialValue; options.Kind = MemoryValueKind.AllTypes;
            options.EndAddress = address + 32; options.Alignment = 1;
            using var all = session.ScanValuesToDisk(options, settings);
            var reference = session.ScanValues(new() { Kind = MemoryValueKind.AllTypes, Comparison = MemoryValueComparison.UnknownInitialValue,
                StartAddress = address, EndAddress = address + 32, Alignment = 1, MaximumResults = 1000 });
            var allValues = all.ReadPage(0, 1000);
            Check(all.Count == reference.Matches.Count && allValues.Select(m => (m.Address, m.Kind, m.DisplayValue)).SequenceEqual(reference.Matches.Select(m => (m.Address, m.Kind, m.DisplayValue))),
                "AllTypes raw paging preserves address/type ordering and exact widths");
            options.Kind = MemoryValueKind.Int32; options.Alignment = 1; options.AddressSuffix = "00"; options.EndAddress = address + bytes;
            using var suffix = session.ScanValuesToDisk(options, settings);
            Check(suffix.Count == bytes / 256 && suffix.ReadPage(1000, 10).All(m => (m.Address & 255) == 0),
                "raw disk indexing includes the original suffix filter beyond the first page");
            MemoryValueScanner scanner = new(new MemoryRegionCatalog(new ModuleCatalog()));
            try { using var invalid = scanner.NextDiskScan(session.Target, baseline, options, Guid.NewGuid(), settings); throw new Exception("Wrong target generation accepted."); }
            catch (InvalidOperationException) { Check(true, "disk baseline rejects a different target session identity"); }
            options.AddressSuffix = null; options.Kind = MemoryValueKind.Double;
            try { using var invalid = session.RefineDiskValues(baseline, options, settings); throw new Exception("Different type accepted."); }
            catch (InvalidOperationException) { Check(true, "disk rescan rejects a changed interpretation type"); }
            using CancellationTokenSource cancelledPage = new(); cancelledPage.Cancel();
            try { baseline.ReadPage(0, 1000, cancelledPage.Token); throw new Exception("Cancelled page returned."); }
            catch (OperationCanceledException) { Check(true, "page reads observe cancellation before disk traversal"); }
            var concurrentPages = await Task.WhenAll(Task.Run(() => baseline.ReadPage(100, 500)), Task.Run(() => baseline.ReadPage(900000, 500)));
            Check(concurrentPages[0][0].Address == address + 400 && concurrentPages[1][0].Address == address + 3600000,
                "independent random-access pages do not share a mutable file position");
        }
        finally { baseline.Dispose(); }
        Check(!File.Exists(baseline.StoragePath), "disposing a raw generation closes and deletes its owned temporary file");
        try { baseline.ReadPage(0, 1); throw new Exception("Disposed generation remained readable."); }
        catch (ObjectDisposedException) { Check(true, "disposed scan generation reports its lifetime explicitly"); }
        Check(Directory.GetFiles(folder).Length == 0, "all committed and failed scan generation files are released");
        VerifyCrossPage(session, folder);
        VerifyBoundaryAndFailure(session, folder);
        await VerifyReaderLease(session, folder, address);
        Check(Directory.GetFiles(folder).Length == 0, "all additional disk lifetime fixtures release their files");
    }
    private static async Task VerifyReaderLease(DebuggerSession session, string folder, ulong address)
    {
        var options = new MemoryValueScanOptions { Kind = MemoryValueKind.Int32, Comparison = MemoryValueComparison.UnknownInitialValue,
            StartAddress = address, EndAddress = address + 4096, Alignment = 4 };
        using var baseline = session.ScanValuesToDisk(options, new(folder));
        using BlockingReadProcess target = new(session.Target);
        MemoryValueScanner scanner = new(new MemoryRegionCatalog(new ModuleCatalog()));
        options.Comparison = MemoryValueComparison.Unchanged;
        Task<MemoryScanGeneration> scanning = Task.Run(() => scanner.NextDiskScan(target, baseline, options, session.Target.SessionIdentity, new(folder)));
        try
        {
            Check(target.Entered.Wait(TimeSpan.FromSeconds(5)), "rescan acquired a live lease before entering target memory reads");
            baseline.Dispose();
            Check(File.Exists(baseline.StoragePath), "disposing a generation defers file closure until its active reader finishes");
        }
        finally { target.Continue.Set(); }
        using var result = await scanning.WaitAsync(TimeSpan.FromSeconds(5));
        Check(result.Count == 1024 && !File.Exists(baseline.StoragePath), "leased rescan completes correctly and releases the retired file afterward");
    }
    private static void VerifyCrossPage(DebuggerSession session, string folder)
    {
        ulong allocation = session.Target.AllocateMemory(0, 4 * 4096, 0x04);
        ulong location = allocation + 4096 - 4;
        session.WriteBytes(location, BitConverter.GetBytes(34567.125));
        var options = new MemoryValueScanOptions { Kind = MemoryValueKind.Double, Comparison = MemoryValueComparison.Exact, Value = "34567.125",
            StartAddress = allocation, EndAddress = allocation + 4 * 4096, Alignment = 1 };
        using var previous = session.ScanValuesToDisk(options, new(folder));
        Check(previous.Count == 1, "exact disk fixture records a cross-page value");
        session.Target.TryChangeMemoryProtection(allocation + 2 * 4096, 4096, 0x01, out uint protection);
        try
        {
            options.Comparison = MemoryValueComparison.Unchanged;
            using var next = session.RefineDiskValues(previous, options, new(folder));
            Check(next.Count == 1 && next.ReadPage(0, 1)[0].Address == location,
                "rescan retries a complete cross-page candidate when a later inaccessible page breaks the cache read");
        }
        finally { session.Target.TryChangeMemoryProtection(allocation + 2 * 4096, 4096, protection, out _); }
    }
    private static void VerifyBoundaryAndFailure(DebuggerSession session, string folder)
    {
        ulong allocation = session.Target.AllocateMemory(0, 1024 * 1024 + 32, 0x04);
        ulong crossing = allocation + 1024 * 1024 - 3;
        session.WriteBytes(crossing, BitConverter.GetBytes(9876.25));
        var options = new MemoryValueScanOptions { Kind = MemoryValueKind.Double, Comparison = MemoryValueComparison.UnknownInitialValue,
            StartAddress = allocation, EndAddress = allocation + 1024 * 1024 + 32, Alignment = 1 };
        using var raw = session.ScanValuesToDisk(options, new(folder));
        Check(raw.ReadPage(1024 * 1024 - 3, 1)[0].DisplayValue == "9876.25", "raw page indexing reconstructs a value crossing the 1 MiB storage block");
        session.WriteBytes(crossing, BitConverter.GetBytes(double.NaN));
        options.Comparison = MemoryValueComparison.Changed;
        using var materialized = session.RefineDiskValues(raw, options, new(folder));
        Check(materialized.ReadPage(0, 100).All(value => value.Address != crossing), "raw snapshot keeps bit patterns but materialized float results still exclude NaN");
        options.Comparison = MemoryValueComparison.Exact; options.Value = "0"; options.Kind = MemoryValueKind.UInt64; options.Alignment = 8;
        options.EndAddress = allocation + 8;
        session.WriteBytes(allocation, BitConverter.GetBytes(ulong.MaxValue)); options.Value = ulong.MaxValue.ToString();
        using var unsigned = session.ScanValuesToDisk(options, new(folder));
        Check(unsigned.ReadPage(0, 1)[0].DisplayValue == ulong.MaxValue.ToString(), "disk page formatting preserves full unsigned integer values");
        try { using var external = File.Open(unsigned.StoragePath, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete); throw new Exception("Cache allowed external mutation."); }
        catch (IOException) { Check(true, "committed scan files deny concurrent external writes"); }
        try { unsigned.ReadPage(-1, 1); throw new Exception("Negative page index accepted."); }
        catch (ArgumentOutOfRangeException) { Check(true, "negative disk result indices fail explicitly"); }
        string blocker = Path.Combine(folder, "not-a-directory"); File.WriteAllText(blocker, "fixture", new System.Text.UTF8Encoding(false));
        try
        {
            try { using var failed = session.ScanValuesToDisk(options, new(blocker)); throw new Exception("Invalid storage directory accepted."); }
            catch (IOException) { Check(unsigned.ReadPage(0, 1).Count == 1, "storage creation failure leaves the existing baseline readable"); }
        }
        finally { File.Delete(blocker); }
    }
    private static MemoryValueScanOptions OptionsForTest(this MemoryScanGeneration source) => new()
    { Kind = MemoryValueKind.Int32, Comparison = MemoryValueComparison.UnknownInitialValue, StartAddress = source.ReadPage(0, 1)[0].Address,
      EndAddress = source.ReadPage(0, 1)[0].Address + 4096, Alignment = 4 };
    private static void Check(bool condition, string message)
    { if (!condition) throw new InvalidOperationException("FAIL " + message); Console.WriteLine("PASS " + message); }
}
