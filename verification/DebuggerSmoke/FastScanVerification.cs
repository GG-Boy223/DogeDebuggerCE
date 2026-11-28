using System.Text;
using System.ComponentModel;
using DogeDebugger.Core.Process;
using DogeDebugger.Core.Memory;
using DogeDebugger.Core.Modules;
using DogeDebugger.Core.Search;
using DogeDebugger.Debugger.Session;

internal static class FastScanVerification
{
    private sealed class ChangingProtectionProcess(ITargetProcess target, Action beforeFirstRead) : ITargetProcess
    {
        private bool _changed;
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
        public void Dispose() { }
        public bool TryReadBytes(ulong address, Span<byte> buffer) => ReadBytesPartial(address, buffer) == buffer.Length;
        public byte[] ReadBytes(ulong address, int size) { byte[] bytes = new byte[size]; int read = ReadBytesPartial(address, bytes); return bytes[..read]; }
        public int ReadBytesPartial(ulong address, Span<byte> buffer)
        {
            if (!_changed) { _changed = true; beforeFirstRead(); }
            return target.ReadBytesPartial(address, buffer);
        }
        public bool TryWriteBytes(ulong address, ReadOnlySpan<byte> bytes) => target.TryWriteBytes(address, bytes);
    }
    internal static void Run(DebuggerSession session)
    {
        var thirds = MemoryScanAddressFilter.Aligned(3);
        Check(thirds.TryNext(4, 10, out ulong address) && address == 6 && thirds.Matches(9) && !thirds.Matches(10), "arbitrary alignment uses absolute modulo rather than power-of-two masking");
        var zero = MemoryScanAddressFilter.EndingWith("0"); var zeroByte = MemoryScanAddressFilter.EndingWith("00");
        Check(zero.Matches(0x10) && !zeroByte.Matches(0x10) && zeroByte.Matches(0x100), "leading zeros in last-digits filters change the required bit width");
        Check(MemoryScanAddressFilter.EndingWith("aB").TryNext(0x1AC, 0x300, out address) && address == 0x2AB, "last-digits parser accepts mixed case and rounds to the next matching absolute address");
        var full = MemoryScanAddressFilter.EndingWith("0000000000000010");
        Check(full.TryNext(0, 0x20, out address) && address == 0x10 && !full.TryNext(0x11, 0x100, out _), "16 hexadecimal digits describe a single 64-bit address without shift overflow");
        Check(!MemoryScanAddressFilter.EndingWith("0000").TryNext(ulong.MaxValue - 15, ulong.MaxValue, out _) &&
            !MemoryScanAddressFilter.Aligned(8).TryNext(ulong.MaxValue - 3, ulong.MaxValue, out _), "rounding candidates near UInt64 maximum cannot wrap to zero");
        Check(!zero.TryNext(0x10, 0x10, out _) && zero.TryNext(0x10, 0x11, out address) && address == 0x10, "address-filter interval keeps its end exclusive");
        foreach (string text in new[] { "", "0x10", "-1", "?0", "10000000000000000" })
            Reject(() => MemoryScanAddressFilter.EndingWith(text), "invalid last-digits input rejects: " + text);
        Reject(() => MemoryScanAddressFilter.Aligned(0), "zero alignment rejects before scanning");
        foreach (ulong step in new ulong[] { 1, 3, 17, 256, int.MaxValue, ulong.MaxValue })
        {
            var filter = MemoryScanAddressFilter.Aligned(step);
            for (ulong start = ulong.MaxValue - 64; start < ulong.MaxValue - 1; start++)
            {
                ulong? expected = null;
                for (ulong item = start; item < ulong.MaxValue; item++) if (item % step == 0) { expected = item; break; }
                bool actual = filter.TryNext(start, ulong.MaxValue, out ulong match);
                if (actual != expected.HasValue || actual && match != expected) throw new InvalidOperationException("Overflow-edge filter mismatch.");
            }
            Check(true, "independent overflow-edge enumeration matches alignment " + step);
        }

        ulong allocation = session.Target.AllocateMemory(0, 2 * 1024 * 1024 + 0x4000, 0x04);
        Check(allocation != 0, "allocate fast-scan region fixture");
        byte[] repeated = Enumerable.Repeat((byte)0x5A, 512).ToArray(); session.WriteBytes(allocation, repeated);
        var options = new MemoryValueScanOptions { Kind = MemoryValueKind.Byte, Value = "90", Alignment = 3,
            StartAddress = allocation + 1, EndAddress = allocation + 128, MaximumResults = 1000 };
        var found = session.ScanValues(options);
        Check(found.Matches.Select(m => m.Address).SequenceEqual(Enumerable.Range(1, 127).Select(i => allocation + (uint)i).Where(a => a % 3 == 0)),
            "real byte scan accepts alignment 3 and aligns an unaligned start address");
        options.Alignment = 17;
        Check(session.ScanValues(options).Matches.Select(m => m.Address).SequenceEqual(Enumerable.Range(1, 127).Select(i => allocation + (uint)i).Where(a => a % 17 == 0)),
            "real byte scan accepts larger non-power-of-two alignment");
        options.Alignment = int.MaxValue;
        Check(session.ScanValues(options).Matches.Count <= 1, "maximum positive Int32 alignment does not overflow the candidate loop");
        options.Alignment = 1; options.AddressSuffix = "0";
        Check(session.ScanValues(options).Matches.Count == 7, "one hexadecimal suffix digit filters a real scan");
        options.EndAddress = allocation + 512; options.AddressSuffix = "00";
        Check(session.ScanValues(options).Matches.Select(m => m.Address).SequenceEqual(new[] { allocation + 256 }), "two suffix digits retain their leading zero through the scanner");
        options.AddressSuffix = (allocation + 0x20).ToString("X16");
        Check(session.ScanValues(options).Matches.Single().Address == allocation + 0x20, "full-width suffix selects exactly one real target address");

        ulong[] locations = [allocation + 0x1010, allocation + 0x1100, allocation + 0x1110, allocation + 1024 * 1024 + 0x1100];
        foreach (var kind in new[] { MemoryValueKind.Int32, MemoryValueKind.Single, MemoryValueKind.Double, MemoryValueKind.ByteArray, MemoryValueKind.Utf8String, MemoryValueKind.Utf16String })
        {
            byte[] payload = kind switch
            {
                MemoryValueKind.Int32 => BitConverter.GetBytes(0x12345678), MemoryValueKind.Single => BitConverter.GetBytes(123.25f),
                MemoryValueKind.Double => BitConverter.GetBytes(123.25), MemoryValueKind.ByteArray => [0xA1, 0xB2, 0xC3, 0xD4],
                MemoryValueKind.Utf16String => Encoding.Unicode.GetBytes("Doge筛选"), _ => Encoding.UTF8.GetBytes("Doge筛选")
            };
            foreach (ulong location in locations) { session.WriteBytes(location, new byte[32]); session.WriteBytes(location, payload); }
            options = new() { Kind = kind, Value = kind switch { MemoryValueKind.Int32 => "305419896", MemoryValueKind.ByteArray => "A? B2 C3 D4", MemoryValueKind.Single or MemoryValueKind.Double => "123.25", _ => "Doge筛选" },
                StartAddress = locations[0], EndAddress = locations[^1] + (ulong)payload.Length, AddressSuffix = "00", MaximumResults = 100 };
            found = session.ScanValues(options);
            Check(found.Matches.Select(m => m.Address).SequenceEqual(new[] { locations[1], locations[3] }), kind + ": suffix filtering spans 1 MiB blocks without dropping or duplicating matches");
            options.AddressSuffix = "10"; options.Comparison = MemoryValueComparison.Unchanged; options.Value = "";
            var refined = session.RefineValues(found.Matches, options);
            Check(refined.Matches.Count == 2, kind + ": rescan keeps initial candidates instead of reapplying a different first-scan suffix");
            options.EndAddress = locations[3] + (ulong)payload.Length - 1;
            Check(session.RefineValues(found.Matches, options).Matches.Select(m => m.Address).SequenceEqual(new[] { locations[1] }), kind + ": rescan still enforces complete-value range bounds");
            options.Comparison = MemoryValueComparison.Exact;
            options.Value = kind switch { MemoryValueKind.Int32 => "305419896", MemoryValueKind.ByteArray => "A? B2 C3 D4", MemoryValueKind.Single or MemoryValueKind.Double => "123.25", _ => "Doge筛选" };
            options.AddressSuffix = null; options.Alignment = 3; options.EndAddress = locations[^1] + (ulong)payload.Length;
            Check(session.ScanValues(options).Matches.Select(m => m.Address).SequenceEqual(locations.Where(location => location % 3 == 0)),
                kind + ": non-power-of-two alignment shares the same absolute semantics");
        }

        ulong boundary = allocation + 2 * 1024 * 1024;
        byte[] marker = [0xEF, 0xBE, 0xAD, 0xDE, 0xA1, 0xC2, 0xA3, 0xC4];
        session.WriteBytes(boundary - 4, marker);
        Check(session.Target.TryChangeMemoryProtection(boundary, 4096, 0x02, out uint oldProtection), "split a contiguous allocation into readable regions with different protection");
        try
        {
            options = new() { Kind = MemoryValueKind.ByteArray, Value = "EF BE AD DE A1 C2 A3 C4", StartAddress = boundary - 16, EndAddress = boundary + 16 };
            Check(session.ScanValues(options).Matches.Single().Address == boundary - 4, "AOB spans adjacent selected readable protection regions");
            options.RequireWritable = true;
            Check(session.ScanValues(options).Matches.Count == 0, "region merge never crosses a region excluded by the writable filter");
            options.RequireWritable = null; options.Kind = MemoryValueKind.UInt64; options.Value = "0xC4A3C2A1DEADBEEF";
            Check(session.ScanValues(options).Matches.Single().Address == boundary - 4, "numeric values also span adjacent readable regions");
            options.SearchPrivateMemory = false;
            Check(session.ScanValues(options).Matches.Count == 0, "memory-type exclusion applies before contiguous-range merging");
            options.SearchPrivateMemory = true; options.ModuleName = "missing-module.dll";
            Check(session.ScanValues(options).Matches.Count == 0, "module exclusion remains authoritative for merged ranges");
            options.ModuleName = null;
            Check(session.Target.TryChangeMemoryProtection(boundary, 4096, 0x01, out _), "make the adjacent region inaccessible");
            Check(session.ScanValues(options).Matches.Count == 0, "candidate never spans an inaccessible region");
        }
        finally { session.Target.TryChangeMemoryProtection(boundary, 4096, oldProtection, out _); }
        session.WriteBytes(boundary - 4, Encoding.UTF8.GetBytes("ABCDEFGH"));
        session.Target.TryChangeMemoryProtection(boundary, 4096, 0x02, out oldProtection);
        try
        {
            options = new() { Kind = MemoryValueKind.Utf8String, Value = "abcdefgh", IgnoreCase = true, StartAddress = boundary - 16, EndAddress = boundary + 16 };
            Check(session.ScanValues(options).Matches.Single().Address == boundary - 4, "case-insensitive string scan spans selected readable regions");
        }
        finally { session.Target.TryChangeMemoryProtection(boundary, 4096, oldProtection, out _); }

        ulong aob = allocation + 0x3000;
        session.WriteBytes(aob, [0xAB, 0xCD, 0xAB, 0xCD, 0xAB, 0xCD]);
        options = new() { Kind = MemoryValueKind.ByteArray, Value = "AB CD", StartAddress = aob, EndAddress = aob + 6, Alignment = 2 };
        found = session.ScanValues(options); session.WriteBytes(aob + 2, [0xEF, 0x01]);
        options.Comparison = MemoryValueComparison.Changed; options.Value = "";
        Check(session.RefineValues(found.Matches, options).Matches.Single().Address == aob + 2, "AOB changed rescan compares captured bytes without requiring another pattern");
        options.Comparison = MemoryValueComparison.Unchanged; options.MaximumResults = 1;
        var limited = session.RefineValues(found.Matches, options);
        Check(limited.Truncated && limited.Matches.Count == 1, "AOB rescan enforces result capacity");
        options.MaximumResults = 100; options.Comparison = MemoryValueComparison.NotEqual; options.Value = "AB CD";
        Check(session.RefineValues(found.Matches, options).Matches.Single().Address == aob + 2, "AOB not-equal rescan honors pattern semantics");
        options.Comparison = MemoryValueComparison.Increased;
        Reject(() => session.RefineValues(found.Matches, options), "unsupported AOB numeric comparisons report an error instead of silently doing exact matching");
        options.Comparison = MemoryValueComparison.Exact; options.AddressSuffix = "ZZ";
        Reject(() => session.ScanValues(options), "invalid suffix is validated before initial scanning");
        options.AddressSuffix = null; options.Alignment = 0;
        Reject(() => session.ScanValues(options), "invalid numeric alignment is reported before memory reads");

        ulong changing = session.Target.AllocateMemory(0, 3 * 4096, 0x04);
        Check(changing != 0, "allocate dynamic-protection scan fixture");
        var thirdFilter = MemoryScanAddressFilter.Aligned(3);
        thirdFilter.TryNext(changing + 1, changing + 16, out ulong firstMarker);
        thirdFilter.TryNext(changing + 8192, changing + 8192 + 16, out ulong lastMarker);
        session.WriteBytes(firstMarker, [0xA7]); session.WriteBytes(lastMarker, [0xA7]);
        using ChangingProtectionProcess changingTarget = new(session.Target, () =>
        {
            if (!session.Target.TryChangeMemoryProtection(changing + 4096, 4096, 0x01, out _)) throw new InvalidOperationException("Unable to change fixture protection.");
        });
        try
        {
            MemoryValueScanner scanner = new(new MemoryRegionCatalog(new ModuleCatalog()));
            options = new() { Kind = MemoryValueKind.Byte, Value = "167", Alignment = 3, StartAddress = changing + 1, EndAddress = changing + 12288 };
            Check(scanner.InitialScan(changingTarget, options).Matches.Select(m => m.Address).SequenceEqual(new[] { firstMarker, lastMarker }),
                "page access changing after enumeration retains readable prefix and the first aligned candidate after the gap");
        }
        finally { session.Target.TryChangeMemoryProtection(changing + 4096, 4096, 0x04, out _); }
    }
    private static void Reject(Action action, string description)
    {
        try { action(); }
        catch (Exception exception) when (exception is FormatException or ArgumentException or InvalidOperationException or NotSupportedException)
        { Check(true, description); return; }
        throw new InvalidOperationException("FAIL " + description);
    }
    private static void Check(bool condition, string description)
    { if (!condition) throw new InvalidOperationException("FAIL " + description); Console.WriteLine("PASS " + description); }
}
