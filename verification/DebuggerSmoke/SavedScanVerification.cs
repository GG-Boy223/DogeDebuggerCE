using System.Diagnostics;
using System.IO;
using System.Text;
using DogeDebugger.Core.Memory;
using DogeDebugger.Core.Modules;
using DogeDebugger.Core.Search;
using DogeDebugger.Debugger.Session;

internal static class SavedScanVerification
{
    internal static async Task RunAsync(DebuggerSession session)
    {
        string folder = Path.Combine(AppContext.BaseDirectory, "saved-scan-tests", Guid.NewGuid().ToString("N"));
        DiskScanSettings settings = new(folder);
        const int size = 4 * 1024 * 1024;
        ulong address = session.Target.AllocateMemory(0, size + 4096, 0x04);
        Check(address != 0, "allocate saved-reference fixture");
        try
        {
            VerifyRaw(session, address, size, settings);
            VerifyFixed(session, address, settings);
            VerifyAllTypes(session, address, settings);
            VerifyVariable(session, address, settings);
            VerifyStrings(session, address, settings);
            VerifyCatalog(session, address, settings);
            await VerifyLifetimeAsync(session, address, settings);
            Check(Directory.GetFiles(folder).Length == 0, "all saved snapshots, reader leases and failed generations release their files");
        }
        finally { session.Target.FreeMemory(address); }
    }

    private static MemoryValueScanOptions Numeric(ulong address, int bytes) => new()
    { Kind = MemoryValueKind.Int32, Comparison = MemoryValueComparison.UnknownInitialValue, StartAddress = address, EndAddress = address + (uint)bytes, Alignment = 4 };
    private static void VerifyRaw(DebuggerSession session, ulong address, int size, DiskScanSettings settings)
    {
        var options = Numeric(address, size);
        session.WriteBytes(address, new byte[size]);
        using var first = session.ScanValuesToDisk(options, settings);
        ulong[] locations = [address + 200000 * 4, address + (uint)size - 4];
        foreach (ulong location in locations) session.WriteBytes(location, BitConverter.GetBytes(10));
        options.Comparison = MemoryValueComparison.Changed;
        using var candidates = session.RefineDiskValues(first, options, settings);
        Check(candidates.Count == 2, "saved scan begins with a narrowed current candidate set");
        session.WriteBytes(locations[0], BitConverter.GetBytes(0));
        session.WriteBytes(address + 4, BitConverter.GetBytes(10));
        options.Comparison = MemoryValueComparison.Unchanged;
        long allocation = GC.GetAllocatedBytesForCurrentThread(); var watch = Stopwatch.StartNew();
        using var compared = session.RefineDiskValuesAgainst(candidates, first, options, settings);
        allocation = GC.GetAllocatedBytesForCurrentThread() - allocation;
        Check(compared.Count == 1 && compared.ReadPage(0, 1)[0].Address == locations[0] && compared.ReadPage(0, 1)[0].PreviousValueText == "0",
            "first-scan comparison uses the original value without resurrecting discarded candidates");
        Check(allocation < 8 * 1024 * 1024, "sparse raw reference lookup does not allocate the million-entry baseline");
        Console.WriteLine($"INFO saved raw baseline={first.Count} candidates={candidates.Count} allocation={allocation} elapsed-ms={watch.Elapsed.TotalMilliseconds:F1}");
        using var normal = session.RefineDiskValues(candidates, options, settings);
        Check(normal.Count == 1 && normal.ReadPage(0, 1)[0].Address == locations[1], "existing rescan API still compares against the last generation");
        int files = Directory.GetFiles(settings.Directory!).Length;
        Reject<InvalidOperationException>(() => { using var _ = session.RefineDiskValuesAgainst(first, candidates, options, settings); },
            "a narrower saved reference fails explicitly instead of substituting zeros or skipping absent addresses");
        Check(Directory.GetFiles(settings.Directory!).Length == files && first.ReadPage(0, 1).Count == 1,
            "missing reference failure deletes only the unpublished result");
        var partialOptions = Numeric(locations[0], 4);
        using (var partial = session.ScanValuesToDisk(partialOptions, settings))
        {
            partialOptions = Numeric(address, size);
            int partialFiles = Directory.GetFiles(settings.Directory!).Length;
            Reject<InvalidOperationException>(() => { using var _ = session.RefineDiskValuesAgainst(candidates, partial, partialOptions, settings); },
                "a missing reference after an earlier match aborts the entire comparison");
            Check(Directory.GetFiles(settings.Directory!).Length == partialFiles,
                "partially written saved-reference results are deleted on a later missing candidate");
        }
        using CancellationTokenSource cancelled = new(); cancelled.Cancel();
        Reject<OperationCanceledException>(() => { using var _ = session.RefineDiskValuesAgainst(candidates, first, options, settings, token: cancelled.Token); },
            "saved-reference refinement honors pre-cancellation");
        Reject<IOException>(() => { using var _ = session.RefineDiskValuesAgainst(candidates, first, options, new(settings.Directory, 32)); },
            "saved-reference storage budget failure preserves both inputs");
        Check(Directory.GetFiles(settings.Directory!).Length == files, "cancelled and budget-limited comparisons leave no partial files");
        // Raw blocks overlap by look-ahead bytes. Membership belongs to the
        // candidate's original primary block, including a cross-block value.
        options = Numeric(address, 1024 * 1024 + 32); options.Kind = MemoryValueKind.Double; options.Alignment = 1;
        ulong crossing = address + 1024 * 1024 - 3;
        session.WriteBytes(crossing, BitConverter.GetBytes(1234.5));
        using var raw = session.ScanValuesToDisk(options, settings);
        options.Comparison = MemoryValueComparison.Exact; options.Value = "1234.5";
        using var one = session.RefineDiskValues(raw, options, settings);
        options.Comparison = MemoryValueComparison.Unchanged;
        using var crossed = session.RefineDiskValuesAgainst(one, raw, options, settings);
        Check(crossed.ReadPage(0, 10).Any(row => row.Address == crossing), "saved raw lookup preserves values across the 1 MiB boundary");
        options = Numeric(address, 4096); options.AddressSuffix = "00";
        using var suffix = session.ScanValuesToDisk(options, settings);
        options.Comparison = MemoryValueComparison.Unchanged;
        using var suffixResult = session.RefineDiskValuesAgainst(suffix, suffix, options, settings);
        Check(suffixResult.Count == suffix.Count, "reference membership retains absolute suffix and alignment rules");
    }

    private static void VerifyFixed(DebuggerSession session, ulong address, DiskScanSettings settings)
    {
        const int count = 4097;
        byte[] payload = new byte[count * 4];
        for (int i = 0; i < count; i++) BitConverter.TryWriteBytes(payload.AsSpan(i * 4), 100);
        session.WriteBytes(address, payload);
        var options = Numeric(address, payload.Length); options.Comparison = MemoryValueComparison.Exact; options.Value = "100";
        using var first = session.ScanValuesToDisk(options, settings);
        int[] indices = [0, 255, 256, 257, 511, 512, count - 1];
        foreach (int i in indices) session.WriteBytes(address + (uint)i * 4, BitConverter.GetBytes(150));
        options.Comparison = MemoryValueComparison.Changed;
        using var selected = session.RefineDiskValues(first, options, settings);
        foreach (int i in indices) session.WriteBytes(address + (uint)i * 4, BitConverter.GetBytes(200));
        options.Comparison = MemoryValueComparison.IncreasedBy; options.Value = "100";
        using var byFirst = session.RefineDiskValuesAgainst(selected, first, options, settings);
        Check(byFirst.Count == indices.Length && byFirst.ReadPage(0, 100).All(row => row.PreviousValueText == "100" && row.DisplayValue == "200"),
            "fixed reference lookup distinguishes both sides of sparse index anchors and preserves the comparison value");
        options.Value = "50";
        using var bySaved = session.RefineDiskValuesAgainst(byFirst, selected, options, settings);
        Check(bySaved.Count == indices.Length && bySaved.ReadPage(0, 100).All(row => row.PreviousValueText == "150"),
            "saved reference reads its current value, not its own previous-value column");
        options.Percentage = true; options.Value = "90"; options.SecondValue = "110";
        using var percent = session.RefineDiskValuesAgainst(selected, first, options, settings);
        Check(percent.Count == indices.Length, "percentage comparison uses the selected historical denominator");
        options.Percentage = false; options.Comparison = MemoryValueComparison.DecreasedBy; options.Value = "50";
        foreach (int i in indices) session.WriteBytes(address + (uint)i * 4, BitConverter.GetBytes(100));
        using var decreased = session.RefineDiskValuesAgainst(byFirst, selected, options, settings);
        Check(decreased.Count == indices.Length, "decreased-by comparison uses the saved historical value");
        options.Kind = MemoryValueKind.UInt32; options.Comparison = MemoryValueComparison.UnknownInitialValue;
        using var wrongType = session.ScanValuesToDisk(options, settings);
        options.Kind = MemoryValueKind.Int32; options.Comparison = MemoryValueComparison.Unchanged;
        Reject<InvalidOperationException>(() => { using var _ = session.RefineDiskValuesAgainst(selected, wrongType, options, settings); },
            "same-width references with a different interpretation are rejected");
        MemoryValueScanner scanner = new(new MemoryRegionCatalog(new ModuleCatalog()));
        var foreignOptions = Numeric(address, 16);
        using var wrongSession = scanner.InitialDiskScan(session.Target, foreignOptions, Guid.NewGuid(), settings);
        Reject<InvalidOperationException>(() => { using var _ = session.RefineDiskValuesAgainst(selected, wrongSession, options, settings); },
            "saved references from a different target identity are rejected");
    }

    private static void VerifyAllTypes(DebuggerSession session, ulong address, DiskScanSettings settings)
    {
        session.WriteBytes(address, new byte[1024]);
        var options = Numeric(address, 1024); options.Kind = MemoryValueKind.AllTypes; options.Alignment = 1;
        options.Comparison = MemoryValueComparison.Exact; options.Value = "0";
        using var fixedReference = session.ScanValuesToDisk(options, settings);
        options.Comparison = MemoryValueComparison.UnknownInitialValue;
        using var rawReference = session.ScanValuesToDisk(options, settings);
        session.WriteBytes(address + 255, BitConverter.GetBytes(123));
        session.WriteBytes(address + 512, BitConverter.GetBytes(456));
        options.Comparison = MemoryValueComparison.Changed;
        using var current = session.RefineDiskValues(fixedReference, options, settings);
        using var fixedCompared = session.RefineDiskValuesAgainst(current, fixedReference, options, settings);
        using var rawCompared = session.RefineDiskValuesAgainst(current, rawReference, options, settings);
        var expected = current.ReadPage(0, 1000).Select(row => (row.Address, row.Kind, row.DisplayValue)).ToArray();
        Check(expected.Length > 10 && fixedCompared.ReadPage(0, 1000).Select(row => (row.Address, row.Kind, row.DisplayValue)).SequenceEqual(expected),
            "AllTypes fixed saved lookup keys each candidate by address and type");
        Check(rawCompared.ReadPage(0, 1000).Select(row => (row.Address, row.Kind, row.DisplayValue)).SequenceEqual(expected),
            "AllTypes raw references agree with materialized references at the same address");
    }

    private static void VerifyVariable(DebuggerSession session, ulong address, DiskScanSettings settings)
    {
        const int count = 1025;
        byte[] bytes = new byte[count * 4];
        for (int i = 0; i < count; i++) "ABC"u8.CopyTo(bytes.AsSpan(i * 4));
        session.WriteBytes(address, bytes);
        var options = Numeric(address, bytes.Length); options.Kind = MemoryValueKind.ByteArray;
        options.Comparison = MemoryValueComparison.Exact; options.Value = "4? 42 43";
        using var first = session.ScanValuesToDisk(options, settings);
        int[] indices = [0, 255, 256, 257, 512, count - 1];
        foreach (int i in indices) session.WriteBytes(address + (uint)i * 4, "QRST"u8);
        options.Value = "51 52 53 54";
        using var current = session.RefineDiskValues(first, options, settings);
        options.Comparison = MemoryValueComparison.Changed;
        using var compared = session.RefineDiskValuesAgainst(current, first, options, settings);
        Check(compared.Count == indices.Length && compared.ReadPage(0, 100).All(row => row.PreviousBytes.SequenceEqual("ABC"u8.ToArray()) && row.CurrentBytes.SequenceEqual("QRST"u8.ToArray())),
            "variable references locate sparse anchors and keep independent historical and current widths");
        options.Comparison = MemoryValueComparison.Unchanged;
        using var savedCurrent = session.RefineDiskValuesAgainst(compared, current, options, settings);
        Check(savedCurrent.Count == indices.Length && savedCurrent.ReadPage(0, 100).All(row => row.PreviousBytes.Length == 4),
            "variable saved reference reads captured current payload after a width change");
        using var notEqual = session.RefineDiskValuesAgainst(current, first, options, settings);
        Check(notEqual.Count == 0, "unchanged byte comparison does not treat a shorter saved prefix as a full match");
        using var emptyReference = notEqual.Retain();
        Reject<InvalidOperationException>(() => { using var _ = session.RefineDiskValuesAgainst(current, emptyReference, options, settings); },
            "empty variable reference reports missing candidates explicitly");
    }

    private static void VerifyStrings(DebuggerSession session, ulong address, DiskScanSettings settings)
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        foreach (Encoding encoding in new[] { Encoding.UTF8, Encoding.Unicode, Encoding.BigEndianUnicode, Encoding.UTF32, Encoding.GetEncoding(936) })
        {
            byte[] text = encoding.GetBytes("AbC\0"); session.WriteBytes(address, text);
            var options = Numeric(address, text.Length); options.Kind = MemoryValueKind.Utf8String;
            options.TextEncoding = encoding; options.ZeroTerminate = true; options.Comparison = MemoryValueComparison.Exact; options.Value = "AbC";
            using var first = session.ScanValuesToDisk(options, settings);
            session.WriteBytes(address, encoding.GetBytes("DEF\0")); options.Value = "DEF";
            using var current = session.RefineDiskValues(first, options, settings);
            session.WriteBytes(address, encoding.GetBytes("abc\0")); options.Comparison = MemoryValueComparison.Unchanged; options.IgnoreCase = true;
            using var match = session.RefineDiskValuesAgainst(current, first, options, settings);
            Check(match.Count == 1 && match.ReadPage(0, 1)[0].PreviousValueText == "AbC" && match.ReadPage(0, 1)[0].DisplayValue == "abc",
                $"saved string reference preserves {encoding.WebName}, terminators and case-folded comparison");
            options.IgnoreCase = false;
            using var caseSensitive = session.RefineDiskValuesAgainst(current, first, options, settings);
            Check(caseSensitive.Count == 0, $"saved {encoding.WebName} reference respects case-sensitive comparison");
            options.ZeroTerminate = false;
            Reject<InvalidOperationException>(() => { using var _ = session.RefineDiskValuesAgainst(current, first, options, settings); },
                "saved string comparison rejects a changed terminator interpretation");
        }
    }

    private static void VerifyCatalog(DebuggerSession session, ulong address, DiskScanSettings settings)
    {
        using SavedScanCatalog catalog = new();
        var options = Numeric(address, 4096);
        var source = session.ScanValuesToDisk(options, settings);
        string file = source.StoragePath; int files = Directory.GetFiles(settings.Directory!).Length;
        catalog.SetFirst(source); catalog.Save("阶段 / 1", source); catalog.Save("Full", source);
        Check(Directory.GetFiles(settings.Directory!).Length == files, "multiple snapshot names retain immutable storage without duplicating the data file");
        source.Dispose();
        using (var retained = catalog.Acquire("fULL")) Check(retained.ReadPage(100, 1).Count == 1, "catalog retains readable independent owners after the original is disposed");
        foreach (string name in new[] { "", "  ", "FIRST", "tmp", "Undo", "FuLl", "line\nbreak", new string('x', 129) })
            Reject<ArgumentException>(() => { using var first = catalog.Acquire("First"); catalog.Save(name, first); }, "invalid, reserved and duplicate names leave the catalog unchanged");
        catalog.Rename("FULL", "full");
        Check(catalog.Items.Any(item => item.Name == "full"), "case-only snapshot rename changes its displayed spelling");
        Reject<ArgumentException>(() => catalog.Rename("full", "阶段 / 1"), "snapshot rename never overwrites another named reference");
        Reject<ArgumentException>(() => catalog.Remove("First"), "automatic first snapshot cannot be removed as a user bookmark");
        using var active = catalog.Acquire("阶段 / 1");
        Check(catalog.Remove("阶段 / 1"), "remove selected named snapshot");
        catalog.Clear();
        Check(catalog.Items.Count == 0 && File.Exists(file) && active.ReadPage(0, 1).Count == 1,
            "catalog reset retires names while already acquired readers remain valid");
        active.Dispose();
        Check(!File.Exists(file), "last retained snapshot owner deletes the shared temporary file");
        Reject<ObjectDisposedException>(() => source.Retain(), "disposed snapshot cannot create new retained owners");
        Reject<KeyNotFoundException>(() => catalog.Acquire("missing"), "unknown snapshot names are explicit errors");
    }

    private static async Task VerifyLifetimeAsync(DebuggerSession session, ulong address, DiskScanSettings settings)
    {
        foreach (bool variable in new[] { false, true })
        {
            session.WriteBytes(address, "ABC\0"u8);
            var options = Numeric(address, variable ? 4 : 4096);
            if (variable) { options.Kind = MemoryValueKind.ByteArray; options.Comparison = MemoryValueComparison.Exact; options.Value = "41 42 43"; }
            var first = session.ScanValuesToDisk(options, settings);
            using var reference = first.Retain();
            using DiskScanVerification.BlockingReadProcess target = new(session.Target);
            MemoryValueScanner scanner = new(new MemoryRegionCatalog(new ModuleCatalog()));
            options.Comparison = MemoryValueComparison.Unchanged;
            var running = Task.Run(() => scanner.NextDiskScanAgainst(target, first, reference, options, session.Target.SessionIdentity, settings));
            try
            {
                Check(target.Entered.Wait(TimeSpan.FromSeconds(5)), "comparison acquires both readers before target memory access");
                first.Dispose(); reference.Dispose();
                Check(File.Exists(first.StoragePath), "in-flight saved comparison keeps storage alive after both owners retire");
            }
            finally { target.Continue.Set(); }
            using var result = await running.WaitAsync(TimeSpan.FromSeconds(5));
            Check(result.Count == (variable ? 1 : 1024) && !File.Exists(first.StoragePath), "in-flight reference comparison finishes before releasing the retired shared file");
        }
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
