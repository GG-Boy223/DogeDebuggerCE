using System.Buffers.Binary;
using System.IO;
using System.Text;
using DogeDebugger.Core.Memory;
using DogeDebugger.Core.Modules;
using DogeDebugger.Core.Search;
using DogeDebugger.Debugger.Session;

internal static class GroupScanVerification
{
    private sealed class ProgressSink(Action<MemoryScanProgress> action) : IProgress<MemoryScanProgress>
    { public void Report(MemoryScanProgress value) => action(value); }
    internal static async Task RunAsync(DebuggerSession session)
    {
        VerifyLanguage(session.Target.Is64Bit ? 8 : 4);
        const int size = 2 * 1024 * 1024 + 4096;
        ulong address = session.Target.AllocateMemory(0, size, 0x04);
        Check(address != 0, "allocate grouped scan fixture");
        string folder = Path.Combine(AppContext.BaseDirectory, "group-scan-tests", Guid.NewGuid().ToString("N"));
        DiskScanSettings settings = new(folder);
        try
        {
            VerifyWindows(session, address, settings);
            VerifyDisk(session, address, settings);
            VerifyPointers(session, address + 1024 * 1024, settings);
            VerifyLargePayload(session, address, settings);
            await VerifyLeaseAsync(session, address, settings);
            Check(Directory.GetFiles(folder).Length == 0, "group scans, failures and retired readers release all cache files");
        }
        finally { session.Target.FreeMemory(address); }
    }
    private static bool Matches(string expression, byte[] bytes, int pointerSize = 8, int[]? expectedOffsets = null, GroupPointerMap? pointers = null)
    {
        var pattern = GroupScanPattern.Parse(expression, pointerSize);
        int[] offsets = new int[pattern.Elements.Length];
        bool matched = pattern.TryMatch(bytes, offsets, pointers);
        if (matched && expectedOffsets is not null) Check(offsets.SequenceEqual(expectedOffsets), "group match returns the expected concrete offsets: " + expression);
        return matched;
    }
    private static void VerifyLanguage(int pointerSize)
    {
        var pattern = GroupScanPattern.Parse("BA:1 1:255 2:$1234 4P:-2 F:1.25 D:2.5 W:3 S:'Ab c' SU:'字😀'", pointerSize);
        Check(pattern.BlockAlignment == 1 && pattern.Elements.Length == 8 && pattern.Elements.Count(element => element.Picked) == 1 &&
            pattern.Elements[^1].Size == 6 && pattern.Elements[^1].Kind == MemoryValueKind.Utf16String, "group parser preserves picks, UTF-16 code units, gaps and widths");
        byte[] mixed = new byte[pattern.BlockSize]; mixed[0] = 255;
        BinaryPrimitives.WriteUInt16LittleEndian(mixed.AsSpan(1), 0x1234); BinaryPrimitives.WriteInt32LittleEndian(mixed.AsSpan(3), -2);
        BinaryPrimitives.WriteSingleLittleEndian(mixed.AsSpan(7), 1.25f); BinaryPrimitives.WriteDoubleLittleEndian(mixed.AsSpan(11), 2.5);
        "aB C"u8.CopyTo(mixed.AsSpan(22)); Encoding.Unicode.GetBytes("字😀").CopyTo(mixed, 26);
        byte[] original = mixed.ToArray();
        Check(Matches(pattern.Source, mixed, pointerSize) && original.SequenceEqual(mixed), "ordered mixed groups match without mutating captured target bytes");
        Check(Matches("BA:1 1:257 2:-1 4:1.9", [1, 255, 255, 1, 0, 0, 0]), "CE integer bit truncation and StrToQWordEx decimal truncation are preserved");
        Check(Matches("1R:-2-2 2R:-300--1 4R:20-10 8R:$100000002-$100000000", [254, 0xD4, 0xFE, 15, 0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0]),
            "signed byte/word ranges use the correct widths and reversed qword endpoints retain all 64 bits");
        Check(Matches("FR:1e-2-2e-2 DR:-2.5--1.5", BitConverter.GetBytes(0.015f).Concat(BitConverter.GetBytes(-2.0)).ToArray()),
            "group ranges distinguish exponent signs and negative endpoints from delimiters");
        Check(Matches("F:1.5", BitConverter.GetBytes(1.6f)) == false && Matches("D:1.5", BitConverter.GetBytes(1.6)),
            "ordered floats compare their actual binary value to inclusive decimal tolerance bounds");
        Check(!Matches("BS:8 OOO:A D:1.5", BitConverter.GetBytes(1.6)), "unordered float tolerance excludes its boundary");
        Check(!Matches("BS:4 OOO:U FR:1-2", BitConverter.GetBytes(1f)), "unordered explicit float ranges also exclude endpoints");
        Check(!Matches("F:* 4:1", BitConverter.GetBytes(float.NaN).Concat(BitConverter.GetBytes(0)).ToArray()) &&
            Matches("F:*", BitConverter.GetBytes(float.NaN)), "float wildcard accepts raw nonfinite bytes while other elements still constrain the block");
        Check(Matches("BA:1 BS:3 OOO:U 2:$1111 2:$2211", [17, 17, 34], expectedOffsets: [0, 1]), "unordered elements may overlap bytes when their starts differ");
        Check(!Matches("BS:2 OOO:U 1:1 1:1", [1, 0]), "duplicate group elements require distinct occurrences");
        Check(Matches("BS:2 OOO:U 1:1 1:1", [1, 1], expectedOffsets: [0, 1]), "duplicate group elements select successive matching offsets");
        Check(!Matches("BS:3 OOO:U 1:1 1:2", [0, 1, 2]), "unordered groups require an element anchored at offset zero");
        Check(!Matches("BS:2 OOO:U 1R:1-2 1:1", [1, 2]), "unordered grouping retains CE greedy order rather than inventing backtracking matches");
        byte[] aligned = new byte[12]; aligned[0] = 238; BinaryPrimitives.WriteUInt64LittleEndian(aligned.AsSpan(4), 0x1122334455667788);
        Check(Matches("BS:12 OOO:A 1:238 8:$1122334455667788", aligned, expectedOffsets: [0, 4]), "unordered qwords align to four bytes rather than eight");
        Check(Matches("BA:1 BS:4 OOO:U 2:$2211 1:51", [51, 17, 34, 0], expectedOffsets: [1, 0]) &&
            !Matches("BA:1 BS:4 OOO:A 2:$2211 1:51", [51, 17, 34, 0]), "unordered alignment is relative to the group block");
        Check(GroupScanPattern.Parse("P:*", pointerSize).BlockSize == pointerSize, "pointer elements use target rather than host bitness");
        foreach (string invalid in new[] { "", "4", "BOGUS:1", "BA:0 4:1", "BS:3 4:1", "4R:1", "4R:*", "4X:1", "OOO:X 4:1",
            "BS:8 OOO:A 4:*", "BS:8 OOO:U W:4", "BS:16 OOO:A P:*", "S:'unclosed", "SU:''", "W:-1", "W:1048577", "F:NaN", "8:18446744073709551616" })
            Reject<FormatException>(() => GroupScanPattern.Parse(invalid, pointerSize), "invalid grouped expression is explicit: " + invalid);
        Reject<NotSupportedException>(() => GroupScanPattern.Parse("C(My Type):1", pointerSize), "unregistered custom types cannot silently become standard fields");
        using CancellationTokenSource cancellation = new(); cancellation.Cancel();
        Reject<OperationCanceledException>(() => pattern.TryMatch(mixed, new int[pattern.Elements.Length], token: cancellation.Token), "group matching observes cancellation");
    }
    private static MemoryValueScanOptions Options(ulong address, int bytes, string expression) => new()
    { Kind = MemoryValueKind.Grouped, Value = expression, StartAddress = address, EndAddress = address + (uint)bytes };

    private static void VerifyWindows(DebuggerSession session, ulong address, DiskScanSettings settings)
    {
        const int length = 1024 * 1024 + 32;
        byte[] bytes = Enumerable.Repeat((byte)0xCC, length).ToArray();
        byte[] sequence = [1, 2, 3, 4, 5, 6, 7, 8];
        int[] starts = [4092, 1024 * 1024 - 3, length - 8];
        foreach (int start in starts) sequence.CopyTo(bytes, start);
        session.WriteBytes(address, bytes);
        session.Target.TryChangeMemoryProtection(address + 4096, 4096, 0x02, out uint old);
        try
        {
            var options = Options(address, length, "BA:1 4:$04030201 4:$08070605");
            options.Alignment = 0; options.AddressSuffix = "invalid";
            using var scan = session.ScanValuesToDisk(options, settings);
            Check(scan.Count == 3 && scan.ReadPage(0, 10).Select(row => row.Address).SequenceEqual(starts.Select(start => address + (uint)start)),
                "group BA overrides ordinary fast-scan controls across readable regions, chunk boundaries and the final valid block");
            Check(options.Alignment == 0 && options.AddressSuffix == "invalid", "resolving group BA does not mutate the caller's scan options");
            options.EndAddress--;
            Check(session.ScanValues(options).Matches.Count == 2, "group scan never accepts an incomplete range-tail block");
            options.RequireWritable = true;
            Check(session.ScanValues(options).Matches.Count == 1, "group scan respects region filters before joining adjacent pages");
        }
        finally { session.Target.TryChangeMemoryProtection(address + 4096, 4096, old, out _); }
    }

    private static void VerifyDisk(DebuggerSession session, ulong address, DiskScanSettings settings)
    {
        const int count = 8193, stride = 32;
        byte[] data = new byte[count * stride];
        for (int i = 0; i < count; i++) { BitConverter.TryWriteBytes(data.AsSpan(i * stride), 100); BitConverter.TryWriteBytes(data.AsSpan(i * stride + 12), 200); }
        session.WriteBytes(address, data);
        var options = Options(address, data.Length, "4:100 W:8 4:200"); options.MaximumResults = 10;
        var memory = session.ScanValues(options);
        Check(memory.Truncated && memory.Matches.Count == 10, "legacy grouped scan honors its explicit result capacity");
        using var first = session.ScanValuesToDisk(options, settings);
        Check(first.Count == count && first.GroupPattern!.Elements.Length == 3, "disk group scan stores all matches and the immutable expression");
        Check(session.Target.TryChangeMemoryProtection(address + 4096, 4096, 0x01, out uint protection), "make one previously scanned group page unreadable");
        try
        {
            using var readable = session.RefineDiskValues(first, options, settings);
            Check(readable.Count == count - 128, "group rescan skips an unreadable page and continues with all later readable candidates");
        }
        finally { session.Target.TryChangeMemoryProtection(address + 4096, 4096, protection, out _); }
        foreach (int start in new[] { 0, 255, 256, 257, 8190, 8192, 8193 })
        {
            var page = first.ReadPage(start, 7);
            Check(page.Count == Math.Min(7, count - start) && page.Select((row, i) => row.Address == address + (uint)(start + i) * stride &&
                row.Group!.Offsets.SequenceEqual(new[] { 0, 4, 12 }) && row.Group.GetPickedValues(row.Address)[2].DisplayValue == "200").All(value => value),
                $"group disk sparse paging retains offsets and typed values at result {start}");
        }
        var allEntries = SavedAddressTableCodec.FromGroupMatch(first.ReadPage(0, 1)[0]);
        CheatTableDocument document = new(); document.Entries.AddRange(allEntries);
        Check(CheatTableDocument.Parse(document.Serialize()).Entries.Count == 3 && allEntries[1].Length == 8,
            "default-picked wildcard gap transfers its exact string width without serializing control bytes as XML text");
        ulong last = address + (count - 1) * stride;
        session.WriteBytes(last + 12, new byte[4]); session.WriteBytes(last + 20, BitConverter.GetBytes(200));
        options.Value = "BA:1 BS:24 OOO:A 4P:200 4:100";
        using var next = session.RefineDiskValues(first, options, settings);
        var tail = next.ReadPage(count - 1, 1).Single();
        Check(next.Count == count && tail.Group!.Offsets.SequenceEqual(new[] { 20, 0 }) && tail.PreviousGroup!.Pattern.Elements.Length == 3 &&
            tail.PreviousGroup.Offsets.SequenceEqual(new[] { 0, 4, 12 }) && tail.PreviousValueText.Contains("4[C]:200") && tail.DisplayValue.Contains("4[14]:200"),
            "group rescan may change shape and ordering while preserving old captured values and new offsets");
        var picked = SavedAddressTableCodec.FromGroupMatch(tail);
        Check(picked.Count == 1 && picked[0].VariableType == "4 Bytes" && picked[0].AddressExpression == $"{last:X}+14",
            "picked modifier transfers only the selected concrete field at its matched offset");
        var memoryNext = session.RefineValues(memory.Matches, options);
        Check(memoryNext.Matches.Count == 10 && memoryNext.Matches.All(row => row.Group!.Offsets.SequenceEqual(new[] { 12, 0 })),
            "legacy group rescans share the disk matcher and recompute offsets");
        using var retained = next.Retain(); next.Dispose();
        Check(retained.ReadPage(count - 1, 1)[0].Group!.Pattern.Source == options.Value, "retained group generation keeps both layout metadata and storage alive");
        options.Value = "4:999";
        using var empty = session.RefineDiskValues(retained, options, settings);
        Check(empty.Count == 0 && empty.ReadPage(0, 1).Count == 0, "group rescans return an honest empty generation");
        options.Comparison = MemoryValueComparison.Changed;
        Reject<NotSupportedException>(() => { using var _ = session.RefineDiskValues(retained, options, settings); }, "group history comparisons cannot silently use numeric semantics");
        options.Comparison = MemoryValueComparison.Exact;
        Reject<NotSupportedException>(() => { using var _ = session.RefineDiskValuesAgainst(retained, first, options, settings); }, "group rescan rejects unused saved-value references explicitly");
        options.Value = "4:100 W:8 4:200";
        Reject<IOException>(() => { using var _ = session.ScanValuesToDisk(options, new(settings.Directory, 64)); }, "disk budget failure removes an uncommitted grouped scan");
        using CancellationTokenSource cancellation = new();
        Reject<OperationCanceledException>(() => { using var _ = session.ScanValuesToDisk(options, settings, new ProgressSink(_ => cancellation.Cancel()), cancellation.Token); },
            "cancelled grouped scan deletes temporary storage and does not publish a partial result");
        Check(first.ReadPage(0, 1)[0].Group!.Pattern.Source == "4:100 W:8 4:200", "caller expression changes never reinterpret earlier snapshots");
    }
    private static void VerifyPointers(DebuggerSession session, ulong address, DiskScanSettings settings)
    {
        var module = session.EnumerateModules().Single(item => item.IsMainModule);
        ulong executable = session.EnumerateMemoryRegions().First(region => region.State == 0x1000 && region.IsExecutable).BaseAddress;
        int width = session.Target.Is64Bit ? 8 : 4;
        byte[] bytes = new byte[width * 4];
        ulong[] pointers = [address, module.BaseAddress, executable, 0];
        for (int i = 0; i < pointers.Length; i++) BitConverter.GetBytes(pointers[i]).AsSpan(0, width).CopyTo(bytes.AsSpan(i * width));
        session.WriteBytes(address, bytes);
        foreach ((string expression, long expected) in new[] { ("P:D P:S P:E", 1L), ("P:*", 3L), ("P:0", 1L) })
        {
            var options = Options(address, bytes.Length, $"BA:{width} {expression}");
            using var scan = session.ScanValuesToDisk(options, settings);
            Check(scan.Count == expected, "group pointer classification uses committed target regions: " + expression);
        }
    }
    private static async Task VerifyLeaseAsync(DebuggerSession session, ulong address, DiskScanSettings settings)
    {
        session.WriteBytes(address, BitConverter.GetBytes(123));
        var options = Options(address, 4, "4:123");
        var first = session.ScanValuesToDisk(options, settings);
        using DiskScanVerification.BlockingReadProcess target = new(session.Target);
        MemoryValueScanner scanner = new(new MemoryRegionCatalog(new ModuleCatalog()));
        var task = Task.Run(() => scanner.NextDiskScan(target, first, options, session.Target.SessionIdentity, settings));
        try
        {
            Check(target.Entered.Wait(TimeSpan.FromSeconds(5)), "group rescan leases its source before reading target memory");
            first.Dispose(); options.Value = "4:999";
            Check(File.Exists(first.StoragePath), "in-flight group reader survives source-owner disposal");
        }
        finally { target.Continue.Set(); }
        using var result = await task.WaitAsync(TimeSpan.FromSeconds(5));
        Check(result.Count == 1 && !File.Exists(first.StoragePath) && result.GroupPattern!.Source == "4:123", "group rescan owns immutable expression and releases retired storage after the read");
    }
    private static void VerifyLargePayload(DebuggerSession session, ulong address, DiskScanSettings settings)
    {
        byte[] bytes = new byte[1024 * 1024]; bytes[0] = 167;
        session.WriteBytes(address, bytes);
        var options = Options(address, bytes.Length, "BA:1 1P:167 W:1048575");
        using var first = session.ScanValuesToDisk(options, settings);
        var row = first.ReadPage(0, 1000).Single();
        Check(first.Count == 1 && row.CurrentBytes.Length > 1024 * 1024 && row.Group!.Offsets.SequenceEqual(new[] { 0, 1 }) &&
            row.Group.GetPickedValues(address).Count == 1, "one-MiB group blocks retain their additional offset metadata without violating the variable-record limit");
        options.Value = "BA:1 1P:167";
        using var smaller = session.RefineDiskValues(first, options, settings);
        Check(smaller.Count == 1 && smaller.ReadPage(0, 1)[0].PreviousValueText.Contains("1048575") && smaller.ReadPage(0, 1)[0].CurrentBytes.Length == 5,
            "group rescan can shrink a maximum-width payload while keeping the earlier schema readable");
    }
    private static void Reject<TException>(Action action, string description) where TException : Exception
    {
        try { action(); }
        catch (TException) { Check(true, description); return; }
        throw new InvalidOperationException("FAIL " + description);
    }
    private static void Check(bool condition, string description)
    { if (!condition) throw new InvalidOperationException("FAIL " + description); Console.WriteLine("PASS " + description); }
}
