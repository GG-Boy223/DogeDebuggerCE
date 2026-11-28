using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Numerics;
using DogeDebugger.Core.Memory;
using DogeDebugger.Core.Modules;
using DogeDebugger.Core.Search;
using DogeDebugger.Debugger.Session;

internal static class BitScanVerification
{
    private sealed class ProgressSink(Action<MemoryScanProgress> callback) : IProgress<MemoryScanProgress>
    { public void Report(MemoryScanProgress value) => callback(value); }
    internal static async Task RunAsync(DebuggerSession session)
    {
        VerifyPattern();
        const int allocationSize = 2 * 1024 * 1024 + 4096;
        ulong address = session.Target.AllocateMemory(0, allocationSize, 0x04);
        Check(address != 0, "allocate binary scan fixture");
        DiskScanSettings settings = new(Path.Combine(AppContext.BaseDirectory, "bit-scan-tests", Guid.NewGuid().ToString("N")));
        try
        {
            VerifyScanOracle(session, address, settings);
            VerifyBoundaries(session, address, settings);
            VerifyDisk(session, address, settings);
            await VerifyTableAsync(session, address, settings);
            await VerifyLeaseAsync(session, address, settings);
            VerifyLongPayload(session, address, settings);
            Check(Directory.GetFiles(settings.Directory!).Length == 0, "all binary cache owners and failed scans release their files");
        }
        finally { session.Target.FreeMemory(address); }
    }
    // This oracle reads individual physical bits; it does not share production
    // masks, UInt128, SIMD, byte-count helpers or storage enumeration.
    private static bool Oracle(byte[] bytes, int byteOffset, int start, string text)
    {
        for (int bit = 0; bit < text.Length; bit++)
        {
            int physical = byteOffset * 8 + start + bit;
            if (physical >= bytes.Length * 8) return false;
            char expected = text[text.Length - bit - 1];
            if (expected is '?' or '*') continue;
            if (((bytes[physical / 8] >> (physical % 8)) & 1) != expected - '0') return false;
        }
        return true;
    }
    private static void VerifyPattern()
    {
        Random random = new(49317);
        foreach (int length in new[] { 1, 2, 7, 8, 9, 31, 32, 56, 57, 63, 64, 65, 71, 127, 129, 260, 1025 })
        {
            bool good = true;
            for (int sample = 0; sample < 30; sample++)
            {
                byte[] bytes = new byte[(length + 14) / 8]; random.NextBytes(bytes);
                int seedStart = sample % 8;
                char[] text = new char[length];
                for (int i = 0; i < length; i++)
                {
                    int physical = seedStart + i;
                    text[length - i - 1] = sample % 3 == 0 && i % 3 == 0 ? '?' : (char)('0' + ((bytes[physical / 8] >> (physical % 8)) & 1));
                }
                string expression = new(text); var pattern = MemoryBitPattern.Parse(expression);
                byte matching = pattern.MatchingStartBits(bytes);
                for (int start = 0; start < 8; start++)
                {
                    bool expected = Oracle(bytes, 0, start, expression);
                    good &= expected == ((matching & (1 << start)) != 0) && expected == pattern.Matches(bytes, start);
                    byte[] shortRead = bytes[..^1];
                    good &= Oracle(shortRead, 0, start, expression) == pattern.Matches(shortRead, start);
                }
            }
            Check(good, $"binary masks match independent per-bit oracle at all eight starts, width {length}");
        }
        Check(MemoryBitPattern.Parse(" 00 1?\t*\n0\b ").PatternText == "001?*0", "binary input normalizes whitespace while preserving leading zeros and wildcard positions");
        Check(MemoryBitPattern.Parse("0", true).Format.Length == 1 && MemoryBitPattern.Parse("0", true).PatternText == "0", "decimal zero represents one bit");
        foreach (string value in new[] { "1", "255", "256", "2147483648", "18446744073709551615", "340282366920938463463374607431768211455" })
        {
            var pattern = MemoryBitPattern.Parse(value, true);
            Check(pattern.ToDecimalString() == value && MemoryBitPattern.Parse(pattern.PatternText).ToDecimalString() == value,
                "binary/decimal conversion retains unsigned precision: " + value);
        }
        foreach (string invalid in new[] { "", " ", "102", "0x10", "0b10", "-1", "10_01" })
            Reject<FormatException>(() => MemoryBitPattern.Parse(invalid), "invalid binary pattern is rejected: " + invalid);
        foreach (string invalid in new[] { "", "-1", "1.5", "?", "0xFF", "++1" })
            Reject<FormatException>(() => MemoryBitPattern.Parse(invalid, true), "invalid decimal bit input is rejected: " + invalid);
        Reject<InvalidOperationException>(() => MemoryBitPattern.Parse("1?0").ToDecimalString(), "wildcards cannot be silently converted into a different decimal scan");
        Check(MemoryBitPattern.Parse("???????").MatchingStartBits([0]) == 3, "wildcard-only tail patterns require every selected physical bit to exist");
        VerifyRecordEncoding();
        using CancellationTokenSource cancellation = new(); cancellation.Cancel();
        Reject<OperationCanceledException>(() => MemoryBitPattern.Parse("1").Matches([1], 0, cancellation.Token), "bit matching checks cancellation");
    }
    private static void VerifyRecordEncoding()
    {
        Random random = new(3151);
        foreach (int length in new[] { 1, 2, 7, 8, 9, 31, 64, 65, 260, 1025 })
        {
            bool valid = true;
            for (int start = 0; start < 8; start++)
            {
                CheatTableEntry entry = new() { VariableType = "Binary", BitStart = start, BitLength = length, ShowAsBinary = true };
                byte[] old = new byte[(start + length + 7) / 8]; random.NextBytes(old);
                string input = new(Enumerable.Range(0, length + 11).Select(_ => random.Next(2) == 0 ? '0' : '1').ToArray());
                byte[] encoded = MemoryRecordValueCodec.Encode(entry, input, old);
                byte[] expected = old.ToArray();
                for (int bit = 0; bit < length; bit++)
                {
                    int physical = start + bit;
                    byte mask = (byte)(1 << (physical % 8));
                    expected[physical / 8] = (byte)((expected[physical / 8] & ~mask) | (input[input.Length - bit - 1] == '1' ? mask : 0));
                }
                valid &= encoded.SequenceEqual(expected) && MemoryRecordValueCodec.Decode(entry, encoded) == input[^length..].TrimStart('0');
            }
            Check(valid, $"binary record byte-wise encoding preserves high-input truncation and neighbor bits across all starts, length {length}");
        }
        CheatTableEntry invalid = new() { VariableType = "Binary", BitStart = 7, BitLength = 1, ShowAsBinary = true };
        Reject<FormatException>(() => MemoryRecordValueCodec.Encode(invalid, "x000001", [0]), "invalid high digits are rejected even when outside the selected bit width");
    }
    private static MemoryValueScanOptions Options(ulong address, int bytes, string pattern) => new()
    { Kind = MemoryValueKind.Binary, Value = pattern, StartAddress = address, EndAddress = address + (uint)bytes, MaximumResults = 10000 };
    private static void VerifyScanOracle(DebuggerSession session, ulong address, DiskScanSettings settings)
    {
        byte[] bytes = new byte[129]; new Random(7811).NextBytes(bytes); session.WriteBytes(address, bytes);
        foreach (string pattern in new[] { "0", "1", "?", "*", "000", "10?1*0", "10101010", new string('?', 64), new string('?', 65), new string('?', 260) })
        {
            foreach ((int alignment, string? suffix) in new[] { (1, (string?)null), (3, (string?)null), (1, "00"), (1, "2") })
            {
                var options = Options(address, bytes.Length, pattern); options.Alignment = alignment; options.AddressSuffix = suffix;
                List<(ulong Address, int Bit)> expected = [];
                for (int i = 0; i < bytes.Length; i++)
                {
                    ulong candidate = address + (uint)i;
                    if (suffix is null ? candidate % (uint)alignment != 0 : !candidate.ToString("X16").EndsWith(suffix, StringComparison.Ordinal)) continue;
                    for (int bit = 0; bit < 8; bit++) if (Oracle(bytes, i, bit, pattern)) expected.Add((candidate, bit));
                }
                var memory = session.ScanValues(options); using var disk = session.ScanValuesToDisk(options, settings);
                var page = disk.ReadPage(0, 10000);
                Check(memory.Matches.Select(row => (row.Address, row.BitStart)).SequenceEqual(expected) && disk.Count == expected.Count &&
                    page.Select(row => (row.Address, row.BitStart)).SequenceEqual(expected) && page.All(row => row.BitFormat!.Length == pattern.Length),
                    $"bit candidate identity agrees across oracle/memory/disk: {pattern.Length} bits, alignment={alignment}, suffix={suffix ?? "none"}");
            }
        }
    }
    private static void VerifyBoundaries(DebuggerSession session, ulong address, DiskScanSettings settings)
    {
        const int length = 1024 * 1024 + 128;
        byte[] bytes = new byte[length]; Array.Fill(bytes, (byte)0xA5);
        ulong number = 0xD6B94583F17A2CEB;
        string pattern = MemoryBitPattern.Parse(number.ToString(CultureInfo.InvariantCulture), true).PatternText;
        int[] starts = [4091, 1024 * 1024 - 4, length - 9];
        foreach (int start in starts)
        {
            UInt128 value = ((UInt128)number << 7) | 0x35;
            for (int i = 0; i < 9; i++) bytes[start + i] = (byte)(value >> (i * 8));
        }
        session.WriteBytes(address, bytes);
        session.Target.TryChangeMemoryProtection(address + 4096, 4096, 0x02, out uint old);
        try
        {
            var options = Options(address, length, pattern);
            using var disk = session.ScanValuesToDisk(options, settings);
            Check(disk.Count == 3 && disk.ReadPage(0, 10).Select(row => (row.Address, row.BitStart)).SequenceEqual(starts.Select(start => (address + (uint)start, 7))),
                "64-bit fields at bit seven include byte nine across readable regions, 1 MiB chunks and the last valid range position");
            options.EndAddress--;
            Check(session.ScanValues(options).Matches.Count == 2, "bit scan rejects a last field missing its ninth byte");
            options.RequireWritable = true;
            Check(session.ScanValues(options).Matches.Count == 1, "binary candidates cannot cross an excluded memory region");
        }
        finally { session.Target.TryChangeMemoryProtection(address + 4096, 4096, old, out _); }
    }
    private static void VerifyDisk(DebuggerSession session, ulong address, DiskScanSettings settings)
    {
        const int bytes = 8193;
        session.WriteBytes(address, new byte[bytes]);
        var options = Options(address, bytes, "0"); options.MaximumResults = 3;
        Check(session.ScanValues(options) is { Truncated: true, Matches.Count: 3 }, "legacy binary result cap counts bit positions rather than bytes");
        using var first = session.ScanValuesToDisk(options, settings);
        Check(first.Count == bytes * 8 && first.StorageBytes == 32 + first.Count * 25, "disk bit results retain every address/bit pair beyond the memory-list cap");
        foreach (long start in new long[] { 0, 1, 7, 8, 255, 256, 257, bytes * 8 - 9, bytes * 8 - 1, bytes * 8 })
        {
            var page = first.ReadPage(start, 19);
            Check(page.Count == Math.Min(19, first.Count - start) && page.Select((row, i) => row.Address == address + (ulong)((start + i) / 8) &&
                row.BitStart == (start + i) % 8 && row.DisplayValue == "0").All(value => value), $"binary pagination retains duplicate byte addresses and start bits at rank {start}");
        }
        ulong last = address + bytes - 1;
        session.WriteBytes(last, [0x80]); options.Value = "1";
        using var narrowed = session.RefineDiskValues(first, options, settings);
        Check(narrowed.Count == 1 && narrowed.ReadPage(0, 1)[0] is { BitStart: 7, PreviousValueText: "0", DisplayValue: "1" }, "binary refine keeps a candidate outside the initial displayed page");
        session.WriteBytes(last, [0x81]);
        using var sameBit = session.RefineDiskValues(narrowed, options, settings);
        Check(sameBit.Count == 1 && sameBit.ReadPage(0, 1)[0].BitStart == 7, "binary refine cannot introduce a newly matching bit from the same byte");
        session.WriteBytes(address, [0xB0, 0x01]);
        options = Options(address, 2, "0011011");
        using var small = session.ScanValuesToDisk(options, settings);
        Check(small.Count == 1 && small.ReadPage(0, 1)[0].BitStart == 4, "cross-byte field captures leading zero width at its exact bit start");
        options.Value = "1";
        using var shorter = session.RefineDiskValues(small, options, settings);
        var changed = shorter.ReadPage(0, 1).Single();
        Check(changed.CurrentBytes.Length == 1 && changed.PreviousBytes.Length == 2 && changed.PreviousBitFormat!.Length == 7 && changed.PreviousValueText == "0011011",
            "binary rescan can shrink width while retaining the earlier width and display");
        options.Value = "27"; options.BinaryStringAsDecimal = true;
        using var decimalScan = session.RefineDiskValues(shorter, options, settings);
        Check(decimalScan.Count == 1 && decimalScan.ReadPage(0, 1)[0] is { DisplayValue: "27", PreviousValueText: "1", BitStart: 4 },
            "binary rescan changes numeric notation without changing candidate identity");
        using var retained = decimalScan.Retain(); decimalScan.Dispose();
        Check(retained.ReadPage(0, 1)[0].BitFormat is { AsDecimal: true, Length: 5 }, "retained binary owners keep their field metadata");
        options.Comparison = MemoryValueComparison.Changed;
        Reject<NotSupportedException>(() => { using var _ = session.RefineDiskValues(retained, options, settings); }, "unsupported binary history comparisons fail explicitly");
        options.Comparison = MemoryValueComparison.Exact;
        Reject<NotSupportedException>(() => { using var _ = session.RefineDiskValuesAgainst(retained, retained, options, settings); }, "saved bit-value references are not silently searched by byte address alone");
        Reject<IOException>(() => { using var _ = session.ScanValuesToDisk(options, new(settings.Directory, 32)); }, "binary disk budget failure leaves prior generations readable");
        using CancellationTokenSource cancellation = new();
        Reject<OperationCanceledException>(() => { using var _ = session.ScanValuesToDisk(options, settings, new ProgressSink(_ => cancellation.Cancel()), cancellation.Token); }, "binary cancellation removes unpublished cache files");
    }
    private static async Task VerifyTableAsync(DebuggerSession session, ulong address, DiskScanSettings settings)
    {
        session.WriteBytes(address, [0xB0, 0x01]);
        using var scan = session.ScanValuesToDisk(Options(address, 2, "0011011"), settings);
        var entry = SavedAddressTableCodec.FromMatch(scan.ReadPage(0, 1)[0]);
        Check(entry.VariableType == "Binary" && entry.BitStart == 4 && entry.BitLength == 7 && entry.ShowAsBinary && !entry.IsHexadecimal,
            "bit result transfers its captured start, width and display into an actual Binary record");
        CheatTableDocument document = new(); document.Entries.Add(entry);
        var restored = CheatTableDocument.Parse(document.Serialize()).Entries.Single();
        Check(restored.BitStart == 4 && restored.BitLength == 7 && restored.ShowAsBinary, "CT roundtrip retains bitfield metadata");
        await using AddressTableRuntime table = new(session.Target, TimeSpan.FromSeconds(60));
        await table.AddAsync(entry);
        await table.WriteAsync(entry, "0000101");
        Check(session.ReadBytes(address, 2).SequenceEqual(new byte[] { 0x50, 0 }), "writing a scanned bitfield reaches the selected cross-byte bits");
        await table.SetActiveAsync(entry, true);
        session.WriteBytes(address, [0xAF, 0xF8]);
        await table.RefreshAsync();
        Check(session.ReadBytes(address, 2).SequenceEqual(new byte[] { 0x5F, 0xF8 }), "freezing a scanned bitfield preserves concurrently changed neighbor bits");
        await table.SetActiveAsync(entry, false);
    }
    private static async Task VerifyLeaseAsync(DebuggerSession session, ulong address, DiskScanSettings settings)
    {
        session.WriteBytes(address, [0]); var options = Options(address, 1, "0");
        var first = session.ScanValuesToDisk(options, settings);
        using DiskScanVerification.BlockingReadProcess target = new(session.Target);
        MemoryValueScanner scanner = new(new MemoryRegionCatalog(new ModuleCatalog()));
        var task = Task.Run(() => scanner.NextDiskScan(target, first, options, session.Target.SessionIdentity, settings));
        try
        {
            Check(target.Entered.Wait(TimeSpan.FromSeconds(5)), "binary refine acquires source storage before target reads");
            first.Dispose(); options.Value = "111111111";
            Check(File.Exists(first.StoragePath), "binary reader survives disposal of its previous generation owner");
        }
        finally { target.Continue.Set(); }
        using var result = await task.WaitAsync(TimeSpan.FromSeconds(5));
        Check(result.Count == 8 && result.BitFormat!.Length == 1 && !File.Exists(first.StoragePath), "in-flight bit scan owns its request and releases the retired file after enumeration");
    }
    private static void VerifyLongPayload(DebuggerSession session, ulong address, DiskScanSettings settings)
    {
        const int bytes = 1024 * 1024;
        session.WriteBytes(address, new byte[bytes]);
        var options = Options(address, bytes, new string('?', MemoryBitScanFormat.MaximumBitLength));
        using var result = session.ScanValuesToDisk(options, settings);
        Check(result.Count == 8 && result.BitFormat!.Length == MemoryBitScanFormat.MaximumBitLength,
            "maximum-width binary masks retain all fitting starts without a 64-bit mask truncation");
        var page = result.ReadPage(7, 1);
        Check(page.Single().BitStart == 7 && page[0].CurrentBytes.Length == bytes && page[0].DisplayValue.Length == MemoryBitScanFormat.MaximumBitLength &&
            page[0].DisplayValue.All(c => c == '0'), "maximum-width binary result reads full backing bytes and formats every declared bit");
        var field = SavedAddressTableCodec.FromMatch(page[0]);
        byte[] backing = Enumerable.Repeat((byte)0x35, bytes).ToArray();
        string input = "1" + new string('0', field.BitLength - 1);
        Stopwatch watch = Stopwatch.StartNew();
        byte[] encoded = MemoryRecordValueCodec.Encode(field, input, backing);
        string decoded = MemoryRecordValueCodec.Decode(field, encoded);
        Check(encoded[0] == 0x35 && encoded[^1] == 0x80 && encoded.AsSpan(1, encoded.Length - 2).IndexOfAnyExcept((byte)0) < 0 && decoded == input,
            "maximum-width scanned record encodes and decodes linearly while preserving its first seven neighbor bits");
        Console.WriteLine($"MEASURE binary table {field.BitLength:N0} bits encode/decode {watch.Elapsed.TotalMilliseconds:F2} ms");
        Check(result.ReadPage(0, 1000).Count == 1, "binary page budget includes expanded UTF-16 bit strings, not only backing bytes");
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
