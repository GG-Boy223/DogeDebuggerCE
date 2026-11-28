using System.Diagnostics;
using System.Text;
using DogeDebugger.Core.Search;
using DogeDebugger.Debugger.Session;

internal static class StringEncodingVerification
{
    internal static async Task RunAsync(DebuggerSession session, ulong buffer)
    {
        await using AddressTableRuntime table = new(session.Target, TimeSpan.FromSeconds(60));
        (int Page, string Text)[] cases = [
            (65001, "中A😀"), (1200, "中A😀"), (1201, "中A😀"), (12000, "中A😀"), (12001, "中A😀"),
            (936, "中文"), (54936, "中😀"), (950, "中文"), (932, "日本"), (51949, "한국"),
            (1252, "café"), (28591, "café"), (20127, "Doge"), (1251, "Привет")];
        int index = 0;
        foreach (var (page, text) in cases)
        {
            MemoryStringFormat format = new(page, true);
            byte[] initial = format.EncodeSearch(text);
            ulong address = buffer + 0x50000 + (ulong)(index++ * 256);
            session.WriteBytes(address, new byte[128]);
            session.WriteBytes(address, initial);
            MemoryValueScanOptions options = new()
            {
                Kind = MemoryValueKind.Utf8String, Value = text, TextEncoding = format.GetEncoding(), ZeroTerminate = true,
                StartAddress = address, EndAddress = address + (ulong)initial.Length, Alignment = 1
            };
            var scan = session.ScanValues(options);
            Check(scan.Matches.Count == 1 && scan.Matches[0].Address == address && scan.Matches[0].DisplayValue == text &&
                scan.Matches[0].CurrentBytes.SequenceEqual(initial) && scan.Matches[0].StringFormat == format,
                $"CP{page} string scan captures concrete encoding, terminator and bytes");
            options.TextEncoding = Encoding.ASCII;
            CheatTableEntry entry = SavedAddressTableCodec.FromMatch(scan.Matches[0]);
            Check(MemoryStringFormat.FromEntry(entry) == format && entry.Length == (initial.Length - format.CodeUnitSize) / format.CodeUnitSize,
                $"CP{page} transfer preserves original encoding after scan controls change");
            if (page != 20127)
                Reject<InvalidOperationException>(() => session.RefineValues(scan.Matches, options), $"CP{page} rescan rejects a different interpretation");
            var state = await table.AddAsync(entry);
            Check(state.Records[entry].Value == text, $"CP{page} address table reads the scanned string");
            string changed = text + "Z";
            byte[] written = format.EncodeSearch(changed);
            state = await table.WriteAsync(entry, changed);
            Check(state.Records[entry].Value == changed && session.ReadBytes(address, written.Length).SequenceEqual(written),
                $"CP{page} table write uses matching byte order and terminator width");
            await table.SetActiveAsync(entry, true);
            session.WriteBytes(address, Enumerable.Repeat((byte)0xCD, written.Length).ToArray());
            session.WriteBytes(address + (ulong)written.Length, [0xAE, 0xBF]);
            state = await table.RefreshAsync();
            Check(state.Records[entry].Value == changed && session.ReadBytes(address, written.Length).SequenceEqual(written) &&
                session.ReadBytes(address + (ulong)written.Length, 2).SequenceEqual(new byte[] { 0xAE, 0xBF }),
                $"CP{page} freezing restores encoded content without overwriting trailing bytes");
            await table.SetActiveAsync(entry, false);
            CheatTableEntry exported = CheatTableDocument.Parse(await table.ExportAsync()).EnumerateEntries().Single(e => e.Id == entry.Id);
            Check(MemoryStringFormat.FromEntry(exported) == format, $"CP{page} CT round trip retains native or extension metadata");
            options.TextEncoding = format.GetEncoding();
            options.EndAddress = address + 128;
            options.Comparison = MemoryValueComparison.Changed;
            var next = session.RefineValues(scan.Matches, options);
            Check(next.Matches.Count == 1 && next.Matches[0].StringFormat == format && next.Matches[0].PreviousValueText == text && next.Matches[0].DisplayValue == changed,
                $"CP{page} changed rescan retains variable byte width and prior display");
        }

        foreach (int page in new[] { 1201, 12001, 936 })
        {
            MemoryStringFormat format = new(page, false);
            ulong address = buffer + 0x52000 + (ulong)page;
            byte[] original = format.Encode("AB");
            session.WriteBytes(address, original);
            var scan = session.ScanValues(new() { Kind = MemoryValueKind.Utf8String, TextEncoding = format.GetEncoding(), ZeroTerminate = false,
                Value = "AB", StartAddress = address, EndAddress = address + (ulong)original.Length });
            Check(scan.Matches.Count == 1, $"CP{page} nonterminated string matches at exact range end");
            CheatTableEntry entry = SavedAddressTableCodec.FromMatch(scan.Matches[0]);
            await table.AddAsync(entry);
            var state = await table.WriteAsync(entry, "C");
            Check(state.Records[entry].Value == "CB" && session.ReadBytes(address, original.Length).SequenceEqual(format.Encode("CB")),
                $"CP{page} nonterminating short write preserves the following code unit");
        }

        MemoryStringFormat be = new(1201, true);
        ulong boundary = buffer + 1024 * 1024 - 1;
        byte[] crossing = be.EncodeSearch("跨界");
        session.WriteBytes(boundary, crossing);
        var boundaryOptions = new MemoryValueScanOptions { Kind = MemoryValueKind.Utf8String, TextEncoding = be.GetEncoding(), ZeroTerminate = true,
            Value = "跨界", StartAddress = buffer, EndAddress = boundary + (ulong)crossing.Length, Alignment = 1 };
        long allocated = GC.GetAllocatedBytesForCurrentThread();
        Stopwatch watch = Stopwatch.StartNew();
        var across = session.ScanValues(boundaryOptions);
        long allocation = GC.GetAllocatedBytesForCurrentThread() - allocated;
        Check(across.Matches.Count(m => m.Address == boundary) == 1, "UTF-16 BE matching across the 1 MiB chunk boundary is neither missed nor duplicated");
        Check(allocation < 16 * 1024 * 1024, "exact string scan does not allocate a value object at every candidate offset");
        Console.WriteLine($"INFO exact string scan: range={boundaryOptions.EndAddress - buffer} bytes, allocation={allocation} bytes, elapsed={watch.Elapsed.TotalMilliseconds:F2} ms");
        boundaryOptions.Alignment = 4;
        Check(session.ScanValues(boundaryOptions).Matches.All(m => m.Address != boundary), "exact string substring search still enforces absolute alignment");
        boundaryOptions.Alignment = 1;
        boundaryOptions.EndAddress--;
        Check(session.ScanValues(boundaryOptions).Matches.All(m => m.Address != boundary), "string scan never reads an incomplete terminator beyond EndAddress");

        ulong last = buffer + 0x58000;
        session.WriteBytes(last, [0xFF, 0xFF, 0xFF, 0x00]);
        var invalid = new MemoryValueScanOptions { Kind = MemoryValueKind.Utf8String, Value = char.ConvertFromUtf32(0xFFFD), IgnoreCase = true,
            TextEncoding = Encoding.UTF8, StartAddress = last, EndAddress = last + 3 };
        Check(session.ScanValues(invalid).Matches.Count == 0, "invalid UTF-8 bytes do not become replacement-character matches");
        invalid.TextEncoding = Encoding.ASCII;
        invalid.Value = "中文";
        Reject<EncoderFallbackException>(() => session.ScanValues(invalid), "unrepresentable scan text fails instead of searching question-mark bytes");
        MemoryStringFormat utf32 = new(12001, true);
        Check(utf32.DecodeValue([0, 0, 0, 65, 0, 0, 0, 0, 255, 255, 255, 255]) == "A",
            "UTF-32 terminators are detected on four-byte boundaries before invalid trailing data");
        Reject<DecoderFallbackException>(() => utf32.DecodeValue([0, 0, 65]), "incomplete multibyte code units are explicit errors");
        var ascii = new MemoryStringFormat(20127, false);
        Encoding external = ascii.GetEncoding(); external.EncoderFallback = EncoderFallback.ReplacementFallback;
        Reject<EncoderFallbackException>(() => ascii.Encode("中文"), "mutating a returned Encoding cannot change stored string interpretation");
        invalid.TextEncoding = Encoding.UTF8;
        invalid.Value = "DOGE";
        session.WriteBytes(last, "doge"u8.ToArray());
        invalid.EndAddress = last + 4;
        Check(session.ScanValues(invalid).Matches.Count == 1, "ignore-case string matching uses decoded text without losing raw bytes");
        invalid.IgnoreCase = false;
        invalid.Value = "doge";
        invalid.ZeroTerminate = true;
        invalid.EndAddress = last + 5;
        session.WriteBytes(last + 4, [0x58]);
        Check(session.ScanValues(invalid).Matches.Count == 0, "zero-terminated string search requires a terminator in target memory");
        session.WriteBytes(last + 4, [0]);
        var terminated = session.ScanValues(invalid);
        Check(terminated.Matches.Count == 1, "zero-terminated string search includes the actual NUL unit");
        invalid.Comparison = MemoryValueComparison.Unchanged;
        invalid.Value = "";
        Check(session.RefineValues(terminated.Matches, invalid).Matches.Count == 1, "unchanged string rescan uses saved width without requiring a query value");
        invalid.ZeroTerminate = false;
        Reject<InvalidOperationException>(() => session.RefineValues(terminated.Matches, invalid), "rescan cannot silently change terminator policy");
        invalid.ZeroTerminate = true;
        using CancellationTokenSource cancelled = new(); cancelled.Cancel();
        Reject<OperationCanceledException>(() => session.RefineValues(terminated.Matches, invalid, cancelled.Token), "string rescan observes cancellation before reading target memory");

        var unknown = CheatTableDocument.Parse("<CheatTable><CheatEntries><CheatEntry><VariableType>String</VariableType><DogeStringEncoding CodePage='1201' Vendor='keep'/></CheatEntry></CheatEntries></CheatTable>").Entries.Single();
        new MemoryStringFormat(65001, true).ApplyTo(unknown);
        Check(unknown.StringCodePage is null && (string?)unknown.ToXml().Element("DogeStringEncoding")?.Attribute("Vendor") == "keep",
            "switching to native encoding removes only the encoding override and preserves extensions");
    }
    private static void Check(bool success, string description)
    {
        if (!success) throw new InvalidOperationException("FAIL " + description);
        Console.WriteLine("PASS " + description);
    }
    private static void Reject<T>(Action action, string description) where T : Exception
    {
        try { action(); } catch (T) { Check(true, description); return; }
        throw new InvalidOperationException("FAIL " + description);
    }
}
