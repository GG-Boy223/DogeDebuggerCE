using System.Diagnostics;
using DogeDebugger.Core.Search;
using DogeDebugger.Debugger.Session;

internal static class NumericScanVerification
{
    internal static void Run(DebuggerSession session, ulong buffer)
    {
        foreach (var kind in new[] { MemoryValueKind.Single, MemoryValueKind.Double })
        {
            int width = kind == MemoryValueKind.Single ? 4 : 8;
            byte[] Bytes(double value) => width == 4 ? BitConverter.GetBytes((float)value) : BitConverter.GetBytes(value);
            void Load(params double[] values)
            { if (!session.WriteBytes(buffer, values.SelectMany(Bytes).ToArray())) throw new InvalidOperationException("Numeric fixture write failed."); }
            MemoryValueScanOptions Options(int count, MemoryValueComparison comparison, string value = "", MemoryFloatScanMode mode = MemoryFloatScanMode.Rounded,
                string? second = null) => new() { Kind = kind, StartAddress = buffer, EndAddress = buffer + (ulong)(count * width), Alignment = width,
                    Comparison = comparison, Value = value, SecondValue = second, FloatMode = mode, MaximumResults = 1000 };
            void Expect(MemoryValueScanResult scan, string description, params int[] positions)
                => Check(scan.Matches.Select(match => (int)((match.Address - buffer) / (uint)width)).SequenceEqual(positions), kind + ": " + description);
            Load(1, 1.5, 1.75, 2, 2.25, 2.5, 3, -2, -1.5, -1, double.NaN, double.PositiveInfinity, double.NegativeInfinity);
            Expect(session.ScanValues(Options(13, MemoryValueComparison.Exact, "2")), "rounded midpoint-to-even includes both half-way boundaries", 1, 2, 3, 4, 5);
            Expect(session.ScanValues(Options(13, MemoryValueComparison.Exact, "2", MemoryFloatScanMode.Exact)), "explicit binary equality selects only the parsed value", 3);
            var extreme = session.ScanValues(Options(13, MemoryValueComparison.Exact, "2", MemoryFloatScanMode.ExtremeRounded));
            Expect(extreme, "extreme endpoints follow the supplied CE Single/Double distinction", width == 4 ? [0, 1, 2, 3, 4, 5, 6] : [1, 2, 3, 4, 5]);
            Expect(session.ScanValues(Options(13, MemoryValueComparison.Exact, "2", MemoryFloatScanMode.Truncated)), "truncated range includes lower and excludes upper", 3, 4, 5);
            Expect(session.ScanValues(Options(13, MemoryValueComparison.Exact, "-2", MemoryFloatScanMode.Truncated)), "negative truncated range follows CE numeric interval", 7, 8);
            Expect(session.ScanValues(Options(13, MemoryValueComparison.Between, "3", second: "1")), "between normalizes reversed bounds inclusively", 0, 1, 2, 3, 4, 5, 6);
            var unknown = session.ScanValues(Options(13, MemoryValueComparison.UnknownInitialValue));
            Expect(unknown, "unknown initial snapshot retains nonfinite bit patterns for later comparison", Enumerable.Range(0, 13).ToArray());
            Check(unknown.Matches.All(match => match.CurrentBytes.SequenceEqual(match.PreviousBytes)), kind + ": first snapshot contains exact original bytes");
            Expect(session.ScanValues(Options(13, MemoryValueComparison.Exact, "2.0")), "trailing decimal zero narrows rounded precision", 3);
            Expect(session.ScanValues(Options(13, MemoryValueComparison.Exact, "2e0")), "exponent notation uses CE zero decimal accuracy", 1, 2, 3, 4, 5);
            Expect(session.ScanValues(Options(13, MemoryValueComparison.Exact, "2,0")), "alternate decimal separator follows the same precision", 3);
            Load(12.331, 12.334, 12.336, 12.34, 12.344, 12.346, -12.34);
            Expect(session.ScanValues(Options(7, MemoryValueComparison.Exact, "12.34")), "two decimal places group the expected fractional interval", 2, 3, 4);
            Expect(session.ScanValues(Options(7, MemoryValueComparison.Exact, "-12.34")), "negative decimal input retains its sign and precision", 6);
            Load(width == 4 ? float.MaxValue : double.MaxValue, width == 4 ? float.Epsilon : double.Epsilon, double.NaN);
            var finite = session.ScanValues(Options(3, MemoryValueComparison.UnknownInitialValue));
            Expect(finite, "raw snapshot retains largest finite, smallest subnormal and NaN bytes", 0, 1, 2);
            Expect(session.ScanValues(Options(3, MemoryValueComparison.Exact, width == 4 ? float.MaxValue.ToString("R", System.Globalization.CultureInfo.InvariantCulture) : double.MaxValue.ToString("R", System.Globalization.CultureInfo.InvariantCulture), MemoryFloatScanMode.Exact)), "exact maximum finite value parses without overflow", 0);
            Expect(session.ScanValues(Options(3, MemoryValueComparison.Exact, width == 4 ? float.Epsilon.ToString("R", System.Globalization.CultureInfo.InvariantCulture) : double.Epsilon.ToString("R", System.Globalization.CultureInfo.InvariantCulture), MemoryFloatScanMode.Exact)), "exact smallest subnormal remains distinguishable from zero", 1);
            session.WriteBytes(buffer + (ulong)(2 * width), Bytes(7));
            Expect(session.RefineValues(finite.Matches, Options(3, MemoryValueComparison.Changed)), "NaN-to-finite transition is found from the unfiltered initial snapshot", 2);
            Load(10, 10, 10, 10, 10, 10);
            var original = session.ScanValues(Options(6, MemoryValueComparison.UnknownInitialValue));
            Load(11, 10.5, 11.4, 10, 9, double.NaN);
            Expect(session.RefineValues(original.Matches, Options(6, MemoryValueComparison.IncreasedBy, "1")), "increased-by uses decimal rounding rather than fixed epsilon", 0, 2);
            Expect(session.RefineValues(original.Matches, Options(6, MemoryValueComparison.IncreasedBy, "1.0")), "delta trailing zeros affect comparison precision", 0);
            Expect(session.RefineValues(original.Matches, Options(6, MemoryValueComparison.DecreasedBy, "1")), "decreased-by compares old minus input", 4);
            Expect(session.RefineValues(original.Matches, Options(6, MemoryValueComparison.IncreasedBy, "0")), "zero delta becomes unchanged", 3);
            Expect(session.RefineValues(original.Matches, Options(6, MemoryValueComparison.Changed)), "changed excludes nonfinite current samples", 0, 1, 2, 4);
            var limited = Options(6, MemoryValueComparison.Changed); limited.StartAddress = buffer + (ulong)width; limited.EndAddress = buffer + (ulong)(3 * width);
            Expect(session.RefineValues(original.Matches, limited), "rescan honors the selected address interval", 1, 2);
            limited = Options(6, MemoryValueComparison.Changed); limited.MaximumResults = 1;
            var truncated = session.RefineValues(original.Matches, limited);
            Check(truncated.Truncated && truncated.Matches.Count == 1, kind + ": rescan honors the result budget");
            Load(0, -0d);
            original = session.ScanValues(Options(2, MemoryValueComparison.UnknownInitialValue));
            session.WriteBytes(buffer, width == 4 ? BitConverter.GetBytes(unchecked((int)0x80000000)) : BitConverter.GetBytes(long.MinValue));
            session.WriteBytes(buffer + (ulong)width, new byte[width]);
            Expect(session.RefineValues(original.Matches, Options(2, MemoryValueComparison.Unchanged)), "positive and negative zero are numerically unchanged", 0, 1);
            Load(100, 100, 100, 100, 100);
            original = session.ScanValues(Options(5, MemoryValueComparison.UnknownInitialValue));
            Load(110, 111, 115, 119, 120);
            var percentage = Options(5, MemoryValueComparison.IncreasedBy, "20", second: "10"); percentage.Percentage = true;
            Expect(session.RefineValues(original.Matches, percentage), "percent increase sorts percentages and excludes endpoints", 1, 2, 3);
            Load(80, 81, 85, 89, 90); percentage.Comparison = MemoryValueComparison.DecreasedBy;
            Expect(session.RefineValues(original.Matches, percentage), "percent decrease uses the matching open range", 1, 2, 3);
            Load(50, 51, 60, 74, 75); percentage.Comparison = MemoryValueComparison.Between; percentage.Value = "75"; percentage.SecondValue = "50";
            Expect(session.RefineValues(original.Matches, percentage), "percentage-between excludes lower but includes upper", 1, 2, 3, 4);
            var badType = Options(5, MemoryValueComparison.Exact, "100"); badType.Kind = width == 4 ? MemoryValueKind.Double : MemoryValueKind.Single;
            Reject(() => session.RefineValues(original.Matches, badType), kind + ": rescan cannot reinterpret a changed type");
            Reject(() => session.ScanValues(Options(5, MemoryValueComparison.Increased)), kind + ": first scan rejects history-only comparisons");
            Reject(() => session.ScanValues(Options(5, MemoryValueComparison.Exact, "NaN")), kind + ": nonfinite input is reported explicitly");
        }
        var integerOptions = new MemoryValueScanOptions { Kind = MemoryValueKind.Int32, StartAddress = buffer, EndAddress = buffer + 20, Alignment = 4,
            Comparison = MemoryValueComparison.Between, Value = "5", SecondValue = "-5" };
        session.WriteBytes(buffer, new[] { -6, -5, 0, 5, 6 }.SelectMany(BitConverter.GetBytes).ToArray());
        Check(session.ScanValues(integerOptions).Matches.Count == 3, "integer between also normalizes reversed bounds");
        var unsignedOptions = new MemoryValueScanOptions { Kind = MemoryValueKind.UInt64, StartAddress = buffer, EndAddress = buffer + 24, Alignment = 8,
            Comparison = MemoryValueComparison.Between, Value = ulong.MaxValue.ToString(), SecondValue = "9007199254740993" };
        session.WriteBytes(buffer, new[] { 9007199254740992UL, 9007199254740993UL, ulong.MaxValue }.SelectMany(BitConverter.GetBytes).ToArray());
        Check(session.ScanValues(unsignedOptions).Matches.Select(m => m.Address).SequenceEqual(new[] { buffer + 8, buffer + 16 }), "integer range comparisons retain all UInt64 bits above Double precision");
        integerOptions.Comparison = MemoryValueComparison.UnknownInitialValue;
        session.WriteBytes(buffer, Enumerable.Repeat(100, 5).SelectMany(BitConverter.GetBytes).ToArray());
        var baseline = session.ScanValues(integerOptions);
        session.WriteBytes(buffer, new[] { 110, 111, 115, 119, 120 }.SelectMany(BitConverter.GetBytes).ToArray());
        integerOptions.Comparison = MemoryValueComparison.IncreasedBy; integerOptions.Value = "10"; integerOptions.SecondValue = "20"; integerOptions.Percentage = true;
        Check(session.RefineValues(baseline.Matches, integerOptions).Matches.Select(m => m.Address).SequenceEqual(new[] { buffer + 4, buffer + 8, buffer + 12 }), "integer percent checks retain CE strict truncated bounds");
        integerOptions.Value = "-1e100"; integerOptions.SecondValue = "1e100";
        Check(session.RefineValues(baseline.Matches, integerOptions).Matches.Count == 5, "huge percentage bounds compare safely without overflowing integer conversion");
        Reject(() => session.ScanValues(integerOptions), "percentage cannot be used before a baseline exists");
        integerOptions.Comparison = MemoryValueComparison.Exact;
        Reject(() => session.RefineValues(baseline.Matches, integerOptions), "unsupported percentage comparison is rejected before reading candidates");

        ulong allocation = session.Target.AllocateMemory(0, 1024 * 1024 + 32, 0x04);
        Check(allocation != 0, "allocate numeric scan cross-block fixture");
        var boundary = new MemoryValueScanOptions { Kind = MemoryValueKind.Double, FloatMode = MemoryFloatScanMode.Exact, Value = "12345.625",
            StartAddress = allocation, EndAddress = allocation + 1024 * 1024 + 32, Alignment = 1, MaximumResults = 100 };
        session.WriteBytes(allocation + 1024 * 1024 - 3, BitConverter.GetBytes(12345.625));
        session.WriteBytes(boundary.EndAddress - 8, BitConverter.GetBytes(12345.625));
        var found = session.ScanValues(boundary);
        Check(found.Matches.Select(m => m.Address).SequenceEqual(new[] { allocation + 1024 * 1024 - 3, boundary.EndAddress - 8 }), "floating candidates span 1 MiB blocks and end exactly at exclusive range limit without duplicates");
        boundary.Value = "98765.25";
        _ = session.ScanValues(boundary); // Warm runtime and enumeration before allocation measurement.
        long allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
        Stopwatch watch = Stopwatch.StartNew();
        var empty = session.ScanValues(boundary);
        long allocatedBytes = GC.GetAllocatedBytesForCurrentThread() - allocatedBefore;
        Check(empty.Matches.Count == 0 && allocatedBytes < 8 * 1024 * 1024, "one-million-candidate no-hit scan avoids per-candidate byte-array allocation");
        Console.WriteLine($"INFO numeric scan bytes={empty.ScannedBytes} managed-allocation={allocatedBytes} elapsed-ms={watch.Elapsed.TotalMilliseconds:F1}");
        using CancellationTokenSource cancellation = new(); cancellation.Cancel();
        try { session.ScanValues(boundary, cancellation.Token); throw new Exception("Cancelled scan succeeded"); }
        catch (OperationCanceledException) { Check(true, "numeric scanner observes cancellation before candidate work"); }
        boundary.Kind = MemoryValueKind.AllTypes; boundary.Value = "12345.625"; boundary.Alignment = 1;
        found = session.ScanValues(boundary);
        Check(found.Matches.Any(m => m.Kind == MemoryValueKind.Double && m.Address == allocation + 1024 * 1024 - 3), "all-types scanning reuses floating predicates without dropping valid double patterns");
        boundary.EndAddress = boundary.StartAddress - 1;
        Reject(() => session.ScanValues(boundary), "reversed scan address interval is rejected");
    }
    private static void Reject(Action action, string description)
    {
        try { action(); }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or FormatException or NotSupportedException)
        { Check(true, description); return; }
        throw new InvalidOperationException("FAIL " + description);
    }
    private static void Check(bool condition, string description)
    { if (!condition) throw new InvalidOperationException("FAIL " + description); Console.WriteLine("PASS " + description); }
}
