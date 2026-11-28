using System.Diagnostics;
using System.IO;
using System.Text;
using DogeDebugger.Core.Search;
using DogeDebugger.Debugger.Session;
using DogeDebugger.Core.Memory;
using DogeDebugger.Core.Modules;

internal static class VariableDiskScanVerification
{
    private sealed class ProgressSink(Action<MemoryScanProgress> report) : IProgress<MemoryScanProgress>
    { public void Report(MemoryScanProgress value) => report(value); }
    internal static async Task RunAsync(DebuggerSession session)
    {
        string directory = Path.Combine(AppContext.BaseDirectory, "variable-scan-tests", Guid.NewGuid().ToString("N"));
        DiskScanSettings settings = new(directory);
        const int total = 150000;
        ulong address = session.Target.AllocateMemory(0, total * 8 + 4 * 1024 * 1024, 0x04);
        Check(address != 0, "allocate large variable-width disk fixture");
        byte[] payload = new byte[total * 8];
        for (int i = 0; i < total; i++) { payload[i * 8] = 0xAA; payload[i * 8 + 1] = (byte)i; payload[i * 8 + 2] = 0xCC; }
        session.WriteBytes(address, payload);
        var options = new MemoryValueScanOptions { Kind = MemoryValueKind.ByteArray, Value = "AA ?? C?", StartAddress = address,
            EndAddress = address + (uint)payload.Length, Alignment = 8, MaximumResults = 5 };
        long before = GC.GetAllocatedBytesForCurrentThread(); Stopwatch watch = Stopwatch.StartNew();
        using (var first = session.ScanValuesToDisk(options, settings))
        {
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Check(first.Count == total && first.HasVariableValues && first.StorageBytes == 32 + total * 27L,
                "AOB disk scan retains every hit and stores shared initial bytes once");
            Check(allocated < 12 * 1024 * 1024, "variable result writer avoids allocating one object per hit");
            Console.WriteLine($"INFO variable disk count={first.Count} bytes={first.StorageBytes} allocation={allocated} elapsed-ms={watch.Elapsed.TotalMilliseconds:F1}");
            var far = first.ReadPage(120000, 5);
            Check(far.Count == 5 && far[0].Address == address + 120000 * 8 && far[0].CurrentBytes.SequenceEqual(new byte[] { 0xAA, (byte)(120000 & 255), 0xCC }),
                "sparse disk index locates an AOB page beyond the old result cap");
            Check(first.ReadPage(255, 3).Select(m => m.Address).SequenceEqual(new[] { address + 255 * 8, address + 256 * 8, address + 257 * 8 }),
                "variable page traversal crosses a sparse-index boundary in order");
            ulong changed = address + 120000 * 8;
            session.WriteBytes(changed, [0xAA, 0x11, 0xDD, 0xEF, 0x42]);
            options.Comparison = MemoryValueComparison.Changed; options.Value = "";
            using var next = session.RefineDiskValues(first, options, settings);
            var match = next.ReadPage(0, 10).Single();
            Check(next.Count == 1 && match.Address == changed && match.PreviousBytes.SequenceEqual(far[0].CurrentBytes) && match.DisplayValue == "AA 11 DD",
                "AOB full-baseline rescan preserves exact old/current payloads off the visible page");
            options.Comparison = MemoryValueComparison.Exact; options.Value = "AA 11 DD EF 42";
            using var grown = session.RefineDiskValues(next, options, settings);
            match = grown.ReadPage(0, 1).Single();
            Check(match.PreviousBytes.Length == 3 && match.CurrentBytes.Length == 5 && match.PreviousValueText == "AA 11 DD" && match.DisplayValue == "AA 11 DD EF 42",
                "AOB record stores independent previous and current widths when the pattern grows");
            options.Value = "AA";
            using var shrunk = session.RefineDiskValues(grown, options, settings);
            match = shrunk.ReadPage(0, 1).Single();
            Check(match.PreviousBytes.Length == 5 && match.CurrentBytes.Length == 1 && match.DisplayValue == "AA",
                "AOB pattern shrink preserves the longer previous value");
            match.CurrentBytes[0] = 0;
            Check(shrunk.ReadPage(0, 1)[0].CurrentBytes[0] == 0xAA, "page consumers cannot mutate the stored baseline through returned arrays");
            options.Comparison = MemoryValueComparison.NotEqual; options.Value = "AA ?? C?";
            using var different = session.RefineDiskValues(first, options, settings);
            Check(different.Count == 1 && different.ReadPage(0, 1)[0].Address == changed, "AOB not-equal disk comparison retains nibble wildcard semantics");
            int files = Directory.GetFiles(directory).Length;
            using CancellationTokenSource cancel = new();
            try
            {
                using var unused = session.RefineDiskValues(first, options, settings, new ProgressSink(p => { if (p.Completed > 0) cancel.Cancel(); }), cancel.Token);
                throw new Exception("Cancellation was ignored.");
            }
            catch (OperationCanceledException) { Check(files == Directory.GetFiles(directory).Length && first.ReadPage(0, 1).Count == 1, "cancelled variable rescan deletes only its uncommitted file"); }
            options.Comparison = MemoryValueComparison.Exact;
            try { using var unused = session.ScanValuesToDisk(options, new(directory, 100)); throw new Exception("Disk budget ignored."); }
            catch (IOException) { Check(files == Directory.GetFiles(directory).Length, "variable record payloads count against disk budget before append"); }
        }
        await VerifyEncodings(session, address + 2 * 1024 * 1024, settings);
        VerifyLongValues(session, settings);
        VerifyPatterns(session, address, settings);
        VerifyCrossBlock(session, address + 3 * 1024 * 1024, settings);
        await VerifyLease(session, address, settings);
        Check(Directory.GetFiles(directory).Length == 0, "all variable scan generations release their temporary files");
    }
    private static async Task VerifyEncodings(DebuggerSession session, ulong address, DiskScanSettings settings)
    {
        (int Page, string Value)[] cases = [(65001, "中A😀"), (1200, "中A😀"), (1201, "中A😀"), (12000, "中A😀"), (12001, "中A😀"),
            (936, "中文"), (54936, "中😀"), (950, "中文"), (932, "日本"), (51949, "한국"), (28591, "café"), (1252, "café"), (20127, "Doge"), (1251, "Привет")];
        await using AddressTableRuntime table = new(session.Target, TimeSpan.FromSeconds(60));
        foreach (var (page, text) in cases)
        {
            MemoryStringFormat format = new(page, true);
            byte[] bytes = format.EncodeSearch(text);
            session.WriteBytes(address, new byte[128]); session.WriteBytes(address, bytes);
            var options = new MemoryValueScanOptions { Kind = MemoryValueKind.Utf8String, Value = text, TextEncoding = format.GetEncoding(),
                ZeroTerminate = true, StartAddress = address, EndAddress = address + 128 };
            using var first = session.ScanValuesToDisk(options, settings);
            var match = first.ReadPage(0, 1).Single();
            Check(first.Count == 1 && match.StringFormat == format && match.DisplayValue == text && match.CurrentBytes.SequenceEqual(bytes),
                $"CP{page} disk result retains encoding, terminator and actual captured bytes");
            var entry = SavedAddressTableCodec.FromMatch(match);
            var state = await table.AddAsync(entry);
            Check(state.Records[entry].Value == text && MemoryStringFormat.FromEntry(entry) == format, $"CP{page} disk page transfers its original interpretation to a real address record");
            options.TextEncoding = Encoding.ASCII;
            if (page != 20127) Reject(() => session.RefineDiskValues(first, options, settings), $"CP{page} disk rescan rejects an encoding change");
            options.TextEncoding = format.GetEncoding(); options.Value = text + "Z";
            byte[] expanded = format.EncodeSearch(options.Value); session.WriteBytes(address, expanded);
            using var next = session.RefineDiskValues(first, options, settings);
            match = next.ReadPage(0, 1).Single();
            Check(match.PreviousBytes.Length == bytes.Length && match.CurrentBytes.Length == expanded.Length && match.PreviousValueText == text && match.DisplayValue == text + "Z",
                $"CP{page} variable-length rescan stores both complete string versions");
            options.Value = ""; options.Comparison = MemoryValueComparison.Unchanged;
            using var unchanged = session.RefineDiskValues(next, options, settings);
            Check(unchanged.Count == 1 && unchanged.ReadPage(0, 1)[0].CurrentBytes.Length == expanded.Length,
                $"CP{page} history scan uses the current stored width without a new search string");
            options.ZeroTerminate = false;
            Reject(() => session.RefineDiskValues(next, options, settings), $"CP{page} disk rescan rejects a terminator policy change");
        }
        session.WriteBytes(address, "doge\0"u8);
        var ignore = new MemoryValueScanOptions { Kind = MemoryValueKind.Utf8String, TextEncoding = Encoding.UTF8, Value = "DOGE", IgnoreCase = true,
            ZeroTerminate = true, StartAddress = address, EndAddress = address + 5 };
        using var matched = session.ScanValuesToDisk(ignore, settings);
        Check(matched.ReadPage(0, 1).Single().DisplayValue == "doge", "ignore-case disk search retains actual casing instead of the query bytes");
        session.WriteBytes(address, "DOGE\0"u8); ignore.Comparison = MemoryValueComparison.Unchanged; ignore.Value = "";
        using var same = session.RefineDiskValues(matched, ignore, settings);
        Check(same.Count == 1, "ignore-case unchanged disk rescan compares decoded text");
        session.WriteBytes(address, [0xFF, 0xFE, 0xFF, 0xFF, 0]); ignore.Comparison = MemoryValueComparison.Changed;
        using var invalid = session.RefineDiskValues(matched, ignore, settings);
        Check(invalid.Count == 0, "malformed encoded bytes are excluded instead of decoded as replacement characters");
        ignore.Comparison = MemoryValueComparison.Exact; ignore.Value = "";
        session.WriteBytes(address, [0]); ignore.EndAddress = address + 1;
        using var empty = session.ScanValuesToDisk(ignore, settings);
        Check(empty.Count == 1 && empty.ReadPage(0, 1)[0].DisplayValue == "", "empty terminated string has a real one-byte disk payload");
    }
    private static void VerifyLongValues(DebuggerSession session, DiskScanSettings settings)
    {
        const int width = 600000, total = 12;
        ulong address = session.Target.AllocateMemory(0, width * total, 0x04);
        byte[] pattern = Enumerable.Repeat((byte)'X', width).ToArray();
        for (int i = 0; i < total; i++) session.WriteBytes(address + (ulong)(i * width), pattern);
        var options = new MemoryValueScanOptions { Kind = MemoryValueKind.Utf8String, Value = new string('X', width), TextEncoding = Encoding.ASCII,
            StartAddress = address, EndAddress = address + width * total, AddressSuffix = null, Alignment = 1 };
        // A stride equals the payload size, aligned to the absolute address.
        // Start at a matching absolute multiple to avoid overlapping megabyte strings.
        ulong aligned = address + ((ulong)width - address % (ulong)width) % (ulong)width;
        options.StartAddress = aligned; options.Alignment = width;
        using var scan = session.ScanValuesToDisk(options, settings);
        var page = scan.ReadPage(0, 1000);
        Check(scan.Count >= 11 && page.Count < scan.Count && page.Sum(m => m.CurrentBytes.Length + m.PreviousBytes.Length) <= MemoryScanGeneration.MaximumPagePayloadBytes,
            "long string pages stop at the payload budget without truncating the stored result set");
        var remaining = scan.ReadPage(page.Count, 1000);
        Check(page.Count + remaining.Count == scan.Count && remaining[0].Address > page[^1].Address, "next page resumes exactly after a payload-limited page");
        Check(page[0].CurrentBytes.Length == width && page[0].DisplayValue.Length == width, "long string result content is preserved without display truncation");
    }
    private static void VerifyPatterns(DebuggerSession session, ulong address, DiskScanSettings settings)
    {
        byte[] data = Enumerable.Range(0, 2048).Select(i => (byte)((i * 17 + i / 5) & 255)).ToArray();
        session.WriteBytes(address, data);
        foreach (string pattern in new[] { "?? ??", "?1 ??", "A? ?B", "12", "00 ?? 11" })
        foreach (int alignment in new[] { 1, 3, 17 })
        {
            var options = new MemoryValueScanOptions { Kind = MemoryValueKind.ByteArray, Value = pattern, Alignment = alignment,
                StartAddress = address + 1, EndAddress = address + (uint)data.Length, MaximumResults = 10000 };
            using var disk = session.ScanValuesToDisk(options, settings);
            var list = session.ScanValues(options);
            var page = disk.ReadPage(0, 10000);
            Check(disk.Count == list.Matches.Count && page.Select(m => (m.Address, m.DisplayValue)).SequenceEqual(list.Matches.Select(m => (m.Address, m.DisplayValue))),
                $"disk and list AOB paths agree for {pattern}, alignment {alignment}");
        }
        session.WriteBytes(address, "AAA\0"u8);
        var overlap = new MemoryValueScanOptions { Kind = MemoryValueKind.Utf8String, Value = "AA", StartAddress = address, EndAddress = address + 3 };
        using var repeated = session.ScanValuesToDisk(overlap, settings);
        Check(repeated.Count == 2, "disk string search retains overlapping matches");
        session.WriteBytes(address, Enumerable.Repeat((byte)'A', 64).ToArray());
        overlap.EndAddress = address + 64; overlap.AddressSuffix = "0";
        using var suffix = session.ScanValuesToDisk(overlap, settings);
        Check(suffix.Count == 4 && suffix.ReadPage(0, 10).All(match => (match.Address & 15) == 0),
            "optimized disk string search honors absolute suffix filtering when intermediate matches are unaligned");
        overlap.AddressSuffix = null; overlap.IgnoreCase = true; overlap.Value = "aa"; overlap.Alignment = 3;
        using var folded = session.ScanValuesToDisk(overlap, settings);
        Check(folded.ReadPage(0, 100).Select(m => m.Address).SequenceEqual(Enumerable.Range(0, 63).Select(i => address + (uint)i).Where(location => location % 3 == 0)),
            "decoded ignore-case disk strings obey non-power-of-two candidate alignment");
        overlap.Comparison = MemoryValueComparison.UnknownInitialValue;
        Reject(() => session.ScanValuesToDisk(overlap, settings), "unknown initial string scan still requires a defined width");
    }
    private static void VerifyCrossBlock(DebuggerSession session, ulong address, DiskScanSettings settings)
    {
        ulong allocation = session.Target.AllocateMemory(0, 2 * 1024 * 1024 + 4096, 0x04);
        ulong crossing = allocation + 1024 * 1024 - 3;
        byte[] bytes = "Doge跨块"u8.ToArray();
        session.WriteBytes(crossing, bytes);
        session.WriteBytes(allocation + 2 * 1024 * 1024, bytes);
        var options = new MemoryValueScanOptions { Kind = MemoryValueKind.Utf8String, Value = "Doge跨块",
            StartAddress = allocation, EndAddress = allocation + 2 * 1024 * 1024 + (uint)bytes.Length };
        using var first = session.ScanValuesToDisk(options, settings);
        Check(first.Count == 2 && first.ReadPage(0, 10).Select(row => row.Address).SequenceEqual(new[] { crossing, allocation + 2 * 1024 * 1024 }),
            "variable disk scan finds cross-block and exact-end string matches once each");
        options.EndAddress--; options.Comparison = MemoryValueComparison.Unchanged;
        using var bounded = session.RefineDiskValues(first, options, settings);
        Check(bounded.Count == 1 && bounded.ReadPage(0, 1)[0].Address == crossing, "variable rescan rejects a value extending one byte beyond the requested end");
        session.WriteBytes(address, [0xFF, 0xFE, 0xFD, 0xFC, 0x41, 0x42, 0x43, 0x44]);
        var notEqual = new MemoryValueScanOptions { Kind = MemoryValueKind.Utf8String, Value = "ZZZZ", Comparison = MemoryValueComparison.NotEqual,
            StartAddress = address, EndAddress = address + 8, Alignment = 4, TextEncoding = Encoding.UTF8 };
        using var valid = session.ScanValuesToDisk(notEqual, settings);
        Check(valid.Count == 1 && valid.ReadPage(0, 1)[0].DisplayValue == "ABCD", "case-sensitive not-equal disk strings still reject malformed encoding");
        session.WriteBytes(address, [1, 0, 2, 0, 3, 0]);
        var binary = new MemoryValueScanOptions { Kind = MemoryValueKind.ByteArray, Value = "01 00 02 00 03 00", StartAddress = address, EndAddress = address + 6 };
        using var zeros = session.ScanValuesToDisk(binary, settings);
        Check(zeros.ReadPage(0, 1)[0].CurrentBytes.SequenceEqual(new byte[] { 1, 0, 2, 0, 3, 0 }), "embedded NUL bytes are retained in variable AOB records");
        using CancellationTokenSource pageCancellation = new(); pageCancellation.Cancel();
        try { zeros.ReadPage(0, 1, pageCancellation.Token); throw new Exception("Page cancellation ignored."); }
        catch (OperationCanceledException) { Check(true, "variable page reader observes cancellation before payload decoding"); }
    }
    private static async Task VerifyLease(DebuggerSession session, ulong address, DiskScanSettings settings)
    {
        session.WriteBytes(address, "Lease\0"u8);
        var options = new MemoryValueScanOptions { Kind = MemoryValueKind.Utf8String, Value = "Lease", ZeroTerminate = true,
            StartAddress = address, EndAddress = address + 6 };
        using var first = session.ScanValuesToDisk(options, settings);
        using DiskScanVerification.BlockingReadProcess target = new(session.Target);
        MemoryValueScanner scanner = new(new MemoryRegionCatalog(new ModuleCatalog()));
        options.Comparison = MemoryValueComparison.Unchanged;
        var running = Task.Run(() => scanner.NextDiskScan(target, first, options, session.Target.SessionIdentity, settings));
        try
        {
            Check(target.Entered.Wait(TimeSpan.FromSeconds(5)), "variable rescan acquires its payload-reader lease before target access");
            first.Dispose();
            Check(File.Exists(first.StoragePath), "reset defers variable-file deletion while an existing reader is active");
        }
        finally { target.Continue.Set(); }
        using var result = await running.WaitAsync(TimeSpan.FromSeconds(5));
        Check(result.Count == 1 && result.ReadPage(0, 1)[0].DisplayValue == "Lease" && !File.Exists(first.StoragePath),
            "variable leased read finishes and releases the retired file without dangling payload memory");
    }
    private static void Reject(Func<MemoryScanGeneration> action, string message)
    {
        try { using var result = action(); }
        catch (Exception exception) when (exception is InvalidOperationException or NotSupportedException or ArgumentException or FormatException)
        { Check(true, message); return; }
        throw new InvalidOperationException("FAIL " + message);
    }
    private static void Check(bool condition, string message)
    { if (!condition) throw new InvalidOperationException("FAIL " + message); Console.WriteLine("PASS " + message); }
}
