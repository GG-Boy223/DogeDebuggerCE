using System.Globalization;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using DogeDebugger.Core.Search;
using DogeDebugger.Debugger.Session;

internal static class MemoryRecordValueVerification
{
    internal static async Task RunAsync(DebuggerSession session, ulong buffer)
    {
        await using AddressTableRuntime table = new(session.Target, TimeSpan.FromSeconds(60));
        byte[] Read(int offset, int count) => session.ReadBytes(buffer + (ulong)offset, count);
        void Put(int offset, params byte[] bytes)
        {
            if (!session.WriteBytes(buffer + (ulong)offset, bytes)) throw new InvalidOperationException("Value fixture write failed.");
        }
        CheatTableEntry Record(string type, int offset) => new() { VariableType = type, AddressExpression = $"{buffer + (ulong)offset:X}" };

        CheatTableEntry array = Record("Array of byte", 0);
        array.ByteLength = 4;
        array.IsHexadecimal = true;
        await table.AddAsync(array);
        Put(0, 0x12, 0x34, 0x56, 0x78, 0x9A, 0xBC, 0xDE, 0xF0, 0x11, 0x22, 0x33);
        var state = await table.WriteAsync(array, "A??B ?? FF");
        Check(Read(0, 5).SequenceEqual(new byte[] { 0xA2, 0x3B, 0x56, 0xFF, 0x9A }) && state.Records[array].Value == "A2 3B 56 FF",
            "CE compact byte pairs merge high/low/full wildcards without touching trailing bytes");
        await table.SetActiveAsync(array, true);
        await table.WriteAsync(array, "A? ?B");
        Put(0, 0x46, 0x78, 0x89, 0xAB, 0xCD);
        state = await table.RefreshAsync();
        Check(Read(0, 5).SequenceEqual(new byte[] { 0xA6, 0x7B, 0x89, 0xAB, 0xCD }) && state.Records[array].Value == "A6 7B 89 AB",
            "short masked freeze replays only selected bits and preserves unmentioned bytes");
        await table.WriteAsync(array, "12 34 56 78 ?D");
        Check(array.ByteLength == 4 && Read(0, 5).SequenceEqual(new byte[] { 0x12, 0x34, 0x56, 0x78, 0xCD }),
            "CE four-byte write padding permits extensions without prematurely changing ByteLength");
        Put(0, 1, 2, 3, 4, 0xE8, 0x66);
        await table.RefreshAsync();
        Check(Read(0, 6).SequenceEqual(new byte[] { 0x12, 0x34, 0x56, 0x78, 0xED, 0x66 }),
            "masked freeze can extend beyond display length while preserving the next byte");
        state = await table.WriteAsync(array, "01 02 03 04 05 06 07 08 09");
        Check(array.ByteLength == 9 && state.Records[array].Value == "01 02 03 04 05 06 07 08 09" && Read(9, 1)[0] == 0x22,
            "byte-array input beyond CE padded length grows metadata after writing");
        await table.SetActiveAsync(array, false);
        byte[] before = Read(0, 12);
        await table.WriteAsync(array, "");
        Check(before.SequenceEqual(Read(0, 12)) && array.ByteLength == 9, "empty byte-array write is a no-op and preserves length");
        array.IsHexadecimal = false;
        state = await table.WriteAsync(array, "255,256-257 ?");
        Check(state.Records[array].Value.StartsWith("255 0 1 4", StringComparison.Ordinal), "decimal array writes narrow values and honor CE delimiters/wildcards");
        array.IsHexadecimal = true;
        await table.WriteAsync(array, "F GG 7z");
        Check(Read(0, 4).SequenceEqual(new byte[] { 0x0F, 0, 0x71, 4 }), "odd hexadecimal token and unknown nibble follow CE parser semantics");

        CheatTableEntry vector = Record("Array of byte", 128);
        vector.ByteLength = 80;
        vector.IsHexadecimal = true;
        await table.AddAsync(vector);
        byte[] original = Enumerable.Range(0, 80).Select(i => (byte)(i * 3)).ToArray();
        Put(128, original);
        await table.WriteAsync(vector, string.Join(' ', Enumerable.Repeat("A? ?B ?? FF", 20)));
        byte[] expected = original.Select((value, i) => (i % 4) switch
        {
            0 => (byte)(0xA0 | (value & 15)), 1 => (byte)((value & 0xF0) | 11), 2 => value, _ => (byte)255
        }).ToArray();
        Check(Read(128, 80).SequenceEqual(expected), "SIMD-sized mask write agrees with byte-level expected values");

        foreach (var (type, width) in new[] { ("Byte", 1), ("2 Bytes", 2), ("4 Bytes", 4), ("8 Bytes", 8) })
        {
            CheatTableEntry integer = Record(type, 256);
            await table.AddAsync(integer);
            Put(256, new byte[16]);
            state = await table.WriteAsync(integer, "-1");
            Check(Read(256, width).All(b => b == 255) && Read(256 + width, 1)[0] == 0, $"{type} accepts negative input independently of unsigned display");
            state = await table.WriteAsync(integer, "18446744073709551615");
            Check(state.Records[integer].Error is null && Read(256, width).All(b => b == 255), $"{type} retains low bits of UInt64 maximum");
            await table.WriteAsync(integer, "1.99");
            Check(Read(256, width)[0] == 1 && Read(256, width).Skip(1).All(b => b == 0), $"{type} truncates fractional integer input toward zero");
            integer.IsHexadecimal = true;
            await table.WriteAsync(integer, "-0x2");
            Check(Read(256, width)[0] == 254 && Read(256, width).Skip(1).All(b => b == 255), $"{type} supports negative hexadecimal low-bit writes");
            before = Read(256, width);
            state = await table.WriteAsync(integer, "not-a-number");
            Check(state.Records[integer].Error is not null && before.SequenceEqual(Read(256, width)), $"{type} invalid input leaves target memory unchanged");
            await table.RemoveAsync(integer);
        }

        CheatTableEntry floating = Record("Float", 288);
        floating.IsHexadecimal = true;
        await table.AddAsync(floating);
        await table.WriteAsync(floating, "7FC12345");
        Check(BitConverter.ToUInt32(Read(288, 4)) == 0x7FC12345, "hexadecimal floating write preserves NaN payload bits");
        await table.WriteAsync(floating, "-1.25");
        Check(BitConverter.ToSingle(Read(288, 4)) == -1.25f, "hexadecimal floating input falls back to decimal floating syntax");
        floating.IsHexadecimal = false;
        state = await table.WriteAsync(floating, "1,5");
        Check(state.Records[floating].Value == "1.5", "floating input accepts CE alternate decimal separator without treating it as thousands");

        CheatTableEntry binary = Record("Binary", 320);
        binary.BitStart = 5;
        binary.BitLength = 7;
        await table.AddAsync(binary);
        Put(320, 0x15, 0xA0, 0xCC);
        await table.WriteAsync(binary, "-1");
        Check(Read(320, 3).SequenceEqual(new byte[] { 0xF5, 0xAF, 0xCC }), "negative binary-field input masks low bits while preserving neighbors");
        binary.ShowAsBinary = true;
        state = await table.WriteAsync(binary, "0000101");
        Check(state.Records[binary].Value == "101", "CE binary display omits leading zeros");
        state = await table.WriteAsync(binary, "0");
        Check(state.Records[binary].Value == "", "CE zero binary display follows IntToBin's empty representation");
        CheatTableEntry longBits = Record("Binary", 352);
        longBits.BitStart = 3;
        longBits.BitLength = 260;
        longBits.ShowAsBinary = true;
        await table.AddAsync(longBits);
        byte[] bitBacking = Enumerable.Repeat((byte)0xA5, 34).ToArray();
        Put(352, bitBacking);
        await table.WriteAsync(longBits, new string('1', 260));
        BigInteger fieldMask = ((BigInteger.One << 260) - 1) << 3;
        BigInteger merged = (new BigInteger(bitBacking, true, false) & ~fieldMask) | fieldMask;
        byte[] expectedBits = merged.ToByteArray(true, false);
        Check(Read(352, 34).SequenceEqual(expectedBits), "long bitfield SIMD path preserves every bit outside the field");

        CheatTableEntry text = Record("String", 512);
        text.Length = 2;
        await table.AddAsync(text);
        Put(512, Enumerable.Repeat((byte)0xFF, 48).ToArray());
        state = await table.WriteAsync(text, "中文");
        Check(text.Length == 6 && state.Records[text].Value == "中文" && Read(512, 8).SequenceEqual(new byte[] { 0xE4, 0xB8, 0xAD, 0xE6, 0x96, 0x87, 0, 255 }),
            "UTF-8 string grows its byte length and writes only payload plus terminator");
        await table.SetActiveAsync(text, true);
        await table.WriteAsync(text, "A");
        Put(512, 0x42, 0x43, 0xFA, 0xFB, 0xFC, 0xFD, 0xFE);
        state = await table.RefreshAsync();
        Check(Read(512, 7).SequenceEqual(new byte[] { 0x41, 0, 0xFA, 0xFB, 0xFC, 0xFD, 0xFE }) && state.Records[text].Value == "A",
            "string freeze restores its terminator without restoring arbitrary trailing memory");
        await table.SetActiveAsync(text, false);
        text.ZeroTerminate = false;
        Put(512, 0x58, 0x59, 0x5A, 0, 0xFF, 0xFF);
        state = await table.WriteAsync(text, "A");
        Check(state.Records[text].Value == "AYZ" && Read(512, 4).SequenceEqual(new byte[] { 0x41, 0x59, 0x5A, 0 }),
            "unterminated short string write leaves suffix intact and decodes only before the existing zero");
        before = Read(512, 8);
        await table.WriteAsync(text, "");
        Check(before.SequenceEqual(Read(512, 8)), "empty unterminated string is a zero-byte write");

        CheatTableEntry unicode = Record("String", 576);
        unicode.Length = 1;
        unicode.IsUnicode = true;
        await table.AddAsync(unicode);
        Put(576, Enumerable.Repeat((byte)0xDD, 32).ToArray());
        state = await table.WriteAsync(unicode, "中文");
        Check(unicode.Length == 6 && state.Records[unicode].Value == "中文" && Read(576, 8).SequenceEqual(new byte[] { 0x2D, 0x4E, 0x87, 0x65, 0, 0, 0xDD, 0xDD }),
            "UTF-16 growth keeps CE UTF-8 Length metadata while writing UTF-16 payload");
        unicode.ZeroTerminate = false;
        await table.WriteAsync(unicode, "A");
        state = await table.ReadValuesAsync();
        Check(state.Records[unicode].Value == "A文", "UTF-16 nonterminating short write preserves following code units");

        CheatTableEntry ansi = Record("String", 640);
        ansi.UsesCodePage = true;
        ansi.Length = 20;
        await table.AddAsync(ansi);
        var previousCulture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("en-US");
            state = await table.WriteAsync(ansi, "café");
            byte[] encoded = Encoding.GetEncoding(checked((int)GetACP())).GetBytes("café");
            Check(Read(640, encoded.Length).SequenceEqual(encoded) && state.Records[ansi].Value == "café",
                "system-code-page string uses Windows ACP independently of UI culture");
        }
        finally { CultureInfo.CurrentCulture = previousCulture; }

        CheatTableEntry invalid = new() { VariableType = "String", AddressExpression = "1", Length = 1 };
        await table.AddAsync(invalid);
        state = await table.WriteAsync(invalid, "longer");
        Check(state.Records[invalid].Error is not null && invalid.Length == 1, "failed target write does not commit a new string length");
        invalid.VariableType = "Array of byte";
        invalid.ByteLength = 1;
        invalid.IsHexadecimal = true;
        state = await table.WriteAsync(invalid, "?? ?? ?? ?? ?? ?? ??");
        Check(state.Records[invalid].Error is not null && invalid.ByteLength == 1, "failed masked read does not commit byte-array growth");
        var exported = CheatTableDocument.Parse(await table.ExportAsync());
        Check(exported.EnumerateEntries().Single(e => e.Id == unicode.Id).Length == 6 &&
            exported.EnumerateEntries().Single(e => e.Id == array.Id).ByteLength == 9,
            "successful runtime length changes persist in CT export");

        CheatTableEntry undo = Record("4 Bytes", 704);
        Put(704, BitConverter.GetBytes(10));
        await table.AddAsync(undo);
        state = await table.WriteAsync(undo, "20");
        Check(state.Records[undo].CanUndoValue, "successful changed value captures CE undo value");
        await table.SetActiveAsync(undo, true);
        Put(704, BitConverter.GetBytes(99));
        await table.RefreshAsync();
        state = await table.UndoValueAsync(undo);
        Check(state.Records[undo].Value == "10" && state.Records[undo].Active, "undo restores captured user value without losing active freeze");
        Put(704, BitConverter.GetBytes(99));
        await table.RefreshAsync();
        Check(BitConverter.ToInt32(Read(704, 4)) == 10, "undo also replaces the frozen write plan");
        state = await table.UndoValueAsync(undo);
        Check(state.Records[undo].Value == "20", "CE undo swaps values so repeating undo restores the edited value");
        await table.WriteAsync(undo, "invalid");
        state = await table.UndoValueAsync(undo);
        Check(state.Records[undo].Value == "10", "failed write leaves previous undo value available");
        await table.SetActiveAsync(undo, false);

        Put(768, 0xA1, 0xB2, 0xC3, 0xD4);
        MemoryValueScanOptions options = new()
        {
            Kind = MemoryValueKind.ByteArray, Value = "A? ?? C3 D4", StartAddress = buffer + 768, EndAddress = buffer + 772,
            Alignment = 1, SearchImageMemory = true, SearchPrivateMemory = true
        };
        var scanned = session.ScanValues(options);
        Check(scanned.Matches.Count == 1 && scanned.Matches[0].DisplayValue == "A1 B2 C3 D4",
            "AOB scan displays concrete matched bytes instead of its wildcard query");
        Put(768, 0xA5, 0xB6, 0xC3, 0xD4);
        var refined = session.RefineValues(scanned.Matches, options);
        Check(refined.Matches.Count == 1 && refined.Matches[0].PreviousValueText == "A1 B2 C3 D4" && refined.Matches[0].DisplayValue == "A5 B6 C3 D4",
            "AOB refine retains previous bytes separately from current matches");

        CheatTableEntry empty = Record("String", 800);
        empty.Length = 0;
        await table.AddAsync(empty);
        Put(800, 0xCC, 0xDD);
        state = await table.WriteAsync(empty, "");
        Check(state.Records[empty].Error is null && Read(800, 2).SequenceEqual(new byte[] { 0, 0xDD }),
            "zero-length terminated string writes exactly one terminator");
        state = await table.WriteAsync(empty, new string('A', 1024 * 1024 + 1));
        Check(state.Records[empty].Error is not null && empty.Length == 0 && Read(800, 2).SequenceEqual(new byte[] { 0, 0xDD }),
            "oversized string rejects before target write or metadata growth");
        empty.VariableType = "Array of byte";
        empty.ByteLength = 0;
        state = await table.WriteAsync(empty, "");
        Check(state.Records[empty].Value == "" && state.Records[empty].Error is null, "zero-length array can be read and written without fabricated bytes");

        CheatTableEntry pointer = Record("Array of byte", 832);
        pointer.ByteLength = 2;
        pointer.IsHexadecimal = true;
        pointer.SetOffsets(["0"]);
        void SetPointer(ulong address) => Put(832, session.Target.Is64Bit ? BitConverter.GetBytes(address) : BitConverter.GetBytes(checked((uint)address)));
        SetPointer(buffer + 864);
        Put(864, 0x12, 0x34, 0x56);
        Put(880, 0x78, 0x9A, 0xBC);
        await table.AddAsync(pointer);
        await table.SetActiveAsync(pointer, true);
        await table.WriteAsync(pointer, "A? ?B");
        SetPointer(0);
        state = await table.RefreshAsync();
        Check(state.Records[pointer].Active && state.Records[pointer].Error is not null, "unresolved pointer reports freeze failure while retaining the active plan");
        SetPointer(buffer + 880);
        state = await table.RefreshAsync();
        Check(state.Records[pointer].Error is null && Read(880, 3).SequenceEqual(new byte[] { 0xA8, 0x9B, 0xBC }) &&
            Read(864, 3).SequenceEqual(new byte[] { 0xA2, 0x3B, 0x56 }),
            "masked freeze recovers on a new pointee using its current unselected bits");
        await table.SetActiveAsync(pointer, false);
    }

    private static void Check(bool success, string description)
    {
        if (!success) throw new InvalidOperationException("FAIL " + description);
        Console.WriteLine("PASS " + description);
    }

    [DllImport("kernel32.dll")]
    private static extern uint GetACP();
}
