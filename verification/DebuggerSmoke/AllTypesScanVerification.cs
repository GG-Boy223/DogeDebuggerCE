using System.Diagnostics;
using System.IO;
using DogeDebugger.Core.Memory;
using DogeDebugger.Core.Modules;
using DogeDebugger.Core.Search;
using DogeDebugger.Debugger.Session;

internal static class AllTypesScanVerification
{
    private static readonly (MemoryScanNumericTypes Flag, MemoryValueKind Kind, int Width, int Alignment)[] Types =
    [
        (MemoryScanNumericTypes.Byte, MemoryValueKind.Byte, 1, 1),
        (MemoryScanNumericTypes.Int16, MemoryValueKind.Int16, 2, 2),
        (MemoryScanNumericTypes.Int32, MemoryValueKind.Int32, 4, 4),
        (MemoryScanNumericTypes.Int64, MemoryValueKind.Int64, 8, 4),
        (MemoryScanNumericTypes.Single, MemoryValueKind.Single, 4, 4),
        (MemoryScanNumericTypes.Double, MemoryValueKind.Double, 8, 4)
    ];

    internal static async Task RunAsync(DebuggerSession session)
    {
        const int bytes = 2 * 1024 * 1024 + 4096;
        ulong address = session.Target.AllocateMemory(0, bytes, 0x04);
        Check(address != 0 && session.WriteBytes(address, new byte[bytes]), "allocate zero-filled AllTypes fixture");
        string folder = Path.Combine(AppContext.BaseDirectory, "all-types-tests", Guid.NewGuid().ToString("N"));
        DiskScanSettings settings = new(folder);
        try
        {
            for (int mask = 1; mask <= 63; mask++)
                VerifySmall(session, address + 1, (MemoryScanNumericTypes)mask, 1, null, true, settings);
            foreach (int stride in new[] { 1, 2, 3, 4, 5, 7, 16, int.MaxValue })
                foreach (bool natural in new[] { false, true })
                    VerifySmall(session, address + 1, MemoryScanNumericTypes.All, stride, null, natural, settings);
            foreach (string suffix in new[] { "0", "1", "2", "4", "00", "02", "FF", (address + 1).ToString("X16"), (address + 4).ToString("X16") })
                foreach (bool natural in new[] { false, true })
                {
                    VerifySmall(session, address + 1, MemoryScanNumericTypes.All, 1, suffix, natural, settings);
                    VerifySmall(session, address + 1, MemoryScanNumericTypes.Int64 | MemoryScanNumericTypes.Double, 1, suffix, natural, settings);
                }
            VerifyLarge(session, address, settings);
            await VerifySnapshotAsync(session, address, settings);
            var invalid = Options(address, 64);
            invalid.IncludedNumericTypes = MemoryScanNumericTypes.None;
            Check(session.ScanValues(invalid).Matches.Count == 0, "CE empty AllTypes selection yields no materialized interpretations");
            using (var empty = session.ScanValuesToDisk(invalid, settings)) Check(empty.Count == 0, "empty AllTypes disk scan commits an empty result");
            foreach (var selection in new[] { (MemoryScanNumericTypes)64, (MemoryScanNumericTypes)(-1) })
            {
                invalid.IncludedNumericTypes = selection;
                Reject<ArgumentException>(() => session.ScanValues(invalid), "invalid AllTypes selection fails before the in-memory scan");
                Reject<ArgumentException>(() => { using var _ = session.ScanValuesToDisk(invalid, settings); }, "invalid AllTypes selection fails before creating a disk baseline");
            }
            invalid.Kind = MemoryValueKind.Int32;
            Check(session.ScanValues(invalid).Matches.Count == 61, "inactive AllTypes settings do not reinterpret a single-type scan");
            Check(Directory.GetFiles(folder).Length == 0, "AllTypes snapshots, retained references and failed scans release every cache file");
        }
        finally { session.Target.FreeMemory(address); }
    }

    private static MemoryValueScanOptions Options(ulong address, int bytes) => new()
    {
        Kind = MemoryValueKind.AllTypes, Value = "0", StartAddress = address, EndAddress = address + (uint)bytes,
        MaximumResults = 10000, FloatMode = MemoryFloatScanMode.Exact
    };

    private static (ulong Address, MemoryValueKind Kind)[] Expected(MemoryValueScanOptions options)
    {
        List<(ulong, MemoryValueKind)> expected = [];
        // Deliberately enumerate absolute addresses instead of sharing the
        // production progression/count/seek implementation.
        for (ulong address = options.StartAddress; address < options.EndAddress; address++)
        {
            bool included = options.AddressSuffix is { } suffix
                ? address.ToString("X16").EndsWith(suffix, StringComparison.OrdinalIgnoreCase)
                : address % (uint)options.Alignment == 0;
            if (!included) continue;
            foreach (var type in Types)
                if ((options.IncludedNumericTypes & type.Flag) != 0 && (uint)type.Width <= options.EndAddress - address &&
                    (!options.AlignAllTypesNaturally || address % (uint)type.Alignment == 0))
                    expected.Add((address, type.Kind));
        }
        return expected.ToArray();
    }

    private static void VerifySmall(DebuggerSession session, ulong address, MemoryScanNumericTypes selected,
        int stride, string? suffix, bool natural, DiskScanSettings settings)
    {
        var options = Options(address, 97); options.IncludedNumericTypes = selected;
        options.Alignment = stride; options.AddressSuffix = suffix; options.AlignAllTypesNaturally = natural;
        var expected = Expected(options);
        var memory = session.ScanValues(options);
        using var materialized = session.ScanValuesToDisk(options, settings);
        options.Comparison = MemoryValueComparison.UnknownInitialValue;
        using var raw = session.ScanValuesToDisk(options, settings);
        string scenario = $"types={selected}, stride={stride}, suffix={suffix ?? "none"}, natural={natural}";
        Check(memory.Matches.Select(row => (row.Address, row.Kind)).SequenceEqual(expected) &&
            materialized.Count == expected.Length && raw.Count == expected.Length &&
            raw.ReadPage(0, 1000).Select(row => (row.Address, row.Kind)).SequenceEqual(expected) &&
            materialized.ReadPage(0, 1000).Select(row => (row.Address, row.Kind)).SequenceEqual(expected),
            "AllTypes memory/materialized/raw candidate agreement: " + scenario);
        foreach (int start in new[] { 0, 1, 5, expected.Length / 2, Math.Max(0, expected.Length - 1), expected.Length }.Distinct())
            Check(raw.ReadPage(start, 17).Select(row => (row.Address, row.Kind)).SequenceEqual(expected.Skip(start).Take(17)),
                "raw rank seek keeps mixed type order and short final candidates: " + scenario + $", rank={start}");
        options.Comparison = MemoryValueComparison.Unchanged;
        using var refined = session.RefineDiskValuesAgainst(materialized, raw, options, settings);
        Check(refined.Count == expected.Length && refined.ReadPage(0, 1000).Select(row => (row.Address, row.Kind)).SequenceEqual(expected),
            "AllTypes raw saved-reference comparison preserves the candidate set: " + scenario);
    }

    private static void VerifyLarge(DebuggerSession session, ulong address, DiskScanSettings settings)
    {
        var options = Options(address + 1, 2 * 1024 * 1024 + 37);
        options.Alignment = 3; options.AlignAllTypesNaturally = true;
        options.IncludedNumericTypes = MemoryScanNumericTypes.Int64 | MemoryScanNumericTypes.Double;
        options.Comparison = MemoryValueComparison.UnknownInitialValue;
        using var raw = session.ScanValuesToDisk(options, settings);
        ulong first = (options.StartAddress + 11) / 12 * 12;
        long expected = checked((long)((options.EndAddress - 8 - first) / 12 + 1) * 2);
        Check(raw.Count == expected && raw.StorageBytes < 2 * 1024 * 1024 + 8192,
            "large mixed snapshot intersects stride three with four-byte alignment and retains compact raw bytes");
        long boundary = checked((long)((address + 1024 * 1024 - first) / 12) * 2);
        Stopwatch watch = Stopwatch.StartNew();
        foreach (long start in new[] { 0, 1, boundary - 1, boundary, boundary + 1, expected / 2, expected - 31, expected - 1 })
        {
            var page = raw.ReadPage(start, 31);
            Check(page.Count == Math.Min(31, expected - start) && page.Select((row, index) =>
                row.Address == first + (ulong)((start + index) / 2) * 12 &&
                row.Kind == ((start + index) % 2 == 0 ? MemoryValueKind.Int64 : MemoryValueKind.Double) && row.DisplayValue == "0").All(value => value),
                $"large raw page seeks across read-window boundaries at rank {start}");
        }
        Console.WriteLine($"MEASURE AllTypes raw {raw.Count:N0} candidates, eight deep pages {watch.Elapsed.TotalMilliseconds:F2} ms, storage {raw.StorageBytes:N0} bytes");
        using SavedScanCatalog catalog = new(); catalog.SetFirst(raw); catalog.Save("typed snapshot", raw);
        using var retained = catalog.Acquire("typed snapshot");
        ulong changed = first + (ulong)(expected / 4) * 12;
        Check(session.WriteBytes(changed, BitConverter.GetBytes(42L)), "mutate an aligned candidate after taking the raw baseline");
        options.Comparison = MemoryValueComparison.Changed;
        using var refined = session.RefineDiskValues(raw, options, settings);
        using var compared = session.RefineDiskValuesAgainst(refined, retained, options, settings);
        Check(refined.Count == 2 && compared.Count == 2 && compared.ReadPage(0, 10).All(row => row.Address == changed && row.PreviousBytes.All(value => value == 0)),
            "AllTypes changed scan and retained named reference agree on a shared qword/double address");
        options.IncludedNumericTypes = MemoryScanNumericTypes.Byte;
        using (var reinterpreted = session.RefineDiskValues(raw, options, settings))
            Check(reinterpreted.Count == 1 && reinterpreted.ReadPage(0,1)[0].Kind == MemoryValueKind.Byte,
                "CE raw AllTypes rescan applies the newly selected numeric interpretation");
        Check(raw.ReadPage(expected - 1, 1)[0].Kind == MemoryValueKind.Double, "caller option edits cannot change a committed raw snapshot's type mapping");
        options.IncludedNumericTypes = MemoryScanNumericTypes.Int64 | MemoryScanNumericTypes.Double; options.AlignAllTypesNaturally = false;
        Reject<InvalidOperationException>(() => { using var _ = session.RefineDiskValues(raw, options, settings); },
            "changing the disk generation natural alignment requires a new scan");
        session.WriteBytes(changed, new byte[8]);
    }

    private static async Task VerifySnapshotAsync(DebuggerSession session, ulong address, DiskScanSettings settings)
    {
        var options = Options(address, 128); options.AlignAllTypesNaturally = true;
        options.IncludedNumericTypes = MemoryScanNumericTypes.Int64; options.Comparison = MemoryValueComparison.UnknownInitialValue;
        using DiskScanVerification.BlockingReadProcess target = new(session.Target);
        MemoryValueScanner scanner = new(new MemoryRegionCatalog(new ModuleCatalog()));
        var running = Task.Run(() => scanner.InitialDiskScan(target, options, session.Target.SessionIdentity, settings));
        try
        {
            Check(target.Entered.Wait(TimeSpan.FromSeconds(5)), "AllTypes options are captured before target memory access");
            options.IncludedNumericTypes = MemoryScanNumericTypes.None; options.AlignAllTypesNaturally = false;
        }
        finally { target.Continue.Set(); }
        using var result = await running.WaitAsync(TimeSpan.FromSeconds(5));
        Check(result.Count == 31 && result.ReadPage(0, 100).All(row => row.Kind == MemoryValueKind.Int64 && row.Address % 4 == 0),
            "an in-flight scan owns an immutable type selection and alignment snapshot");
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
