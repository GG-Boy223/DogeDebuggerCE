using System.Threading.Channels;
using DogeDebugger.Core.Process;
using DogeDebugger.Debugger.UserMode;
using DogeDebugger.UI.ViewModels.Panels;

internal static class ExtendedRegisterVerification
{
    internal static async Task RunAsync(string fixture)
    {
        VerifyFloat80();
        using TargetProcess target = new();
        await using UserModeDebugger debugger = new(target);
        Channel<DebuggerPausedEventArgs> pauses = Channel.CreateUnbounded<DebuggerPausedEventArgs>();
        debugger.Paused += (_, e) => pauses.Writer.TryWrite(e);
        Check(await debugger.LaunchAsync($"\"{fixture}\"").WaitAsync(TimeSpan.FromSeconds(15)), "extended-register fixture launch");
        await pauses.Reader.ReadAsync();
        try
        {
            ExtendedRegisterSnapshot initial = debugger.GetExtendedRegisters();
            Check(initial.Error is null && initial.Registers.Count >= (target.Is64Bit ? 28 : 20), "floating/SSE register snapshot is available at a real pause: " + initial.Error);
            Console.WriteLine($"INFO XSTATE enabled=0x{initial.EnabledFeatures:X}, present=0x{initial.PresentFeatures:X}, warning={initial.Warning}");
            Check(initial.Registers.Count(r => r.Name.StartsWith("XMM")) >= (target.Is64Bit ? 16 : 8), "SSE register count matches target architecture");
            bool avx = initial.Registers.Any(r => r.Name == "YMM1");
            ulong allocation = target.AllocateMemory(0, 4096, 0x40);
            Check(allocation != 0, "allocate register instruction fixture");
            ulong data = allocation + 512;
            byte[] xmmInitial = Enumerable.Range(0, 16).Select(i => (byte)(i + 1)).ToArray();
            target.TryWriteBytes(data, xmmInitial);
            target.TryWriteBytes(data + 0x20, BitConverter.GetBytes(1.5d));
            byte[] ymmInitial = Enumerable.Range(0, 32).Select(i => (byte)(i + 0x40)).ToArray();
            target.TryWriteBytes(data + 0x40, ymmInitial);
            List<byte> code = target.Is64Bit ? [0x48, 0xB8, .. BitConverter.GetBytes(data)] : [0xB8, .. BitConverter.GetBytes((uint)data)];
            code.AddRange([0xDB, 0xE3]); // FNINIT
            code.AddRange([0x0F, 0x10, 0x00]); // MOVUPS XMM0,[R/EAX]
            code.AddRange([0xDD, 0x40, 0x20]); // FLD qword [R/EAX+20h]
            if (avx) code.AddRange([0xC5, 0xFC, 0x10, 0x48, 0x40]); // VMOVUPS YMM1,[R/EAX+40h]
            ulong first = allocation + (ulong)code.Count;
            code.Add(0x90);
            code.AddRange([0x0F, 0x11, 0x40, 0x10]); // MOVUPS [R/EAX+10h],XMM0
            code.AddRange([0xDD, 0x58, 0x28]); // FSTP qword [R/EAX+28h]
            if (avx) code.AddRange([0xC5, 0xFC, 0x11, 0x48, 0x60]); // VMOVUPS [R/EAX+60h],YMM1
            ulong second = allocation + (ulong)code.Count;
            code.AddRange([0x90, 0xDB, 0xE3]); // NOP; FNINIT
            string[] tagValues = ["0", "-0", "1", "Infinity", "NaN"];
            for (int i = 0; i < tagValues.Length; i++)
            {
                int offset = 0x100 + i * 16;
                target.TryWriteBytes(data + (ulong)offset, X87Float80.Parse(tagValues[i]));
                code.AddRange([0xDB, 0xA8, .. BitConverter.GetBytes(offset)]); // FLD tbyte [R/EAX+disp32]
            }
            ulong third = allocation + (ulong)code.Count;
            code.AddRange([0x90, 0xEB, 0xFE]);
            Check(target.TryWriteBytes(allocation, code.ToArray()) && debugger.Breakpoints.Add(first) && debugger.Breakpoints.Add(second) && debugger.Breakpoints.Add(third), "install register fixture code and pauses");
            Check(debugger.SetCurrentInstructionPointer(allocation), "redirect only the owned fixture to register test code");
            Check(await debugger.ContinueAsync(), "execute register loads");
            var pause = await pauses.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
            Check(pause.Registers.InstructionPointer == first, "register fixture stops after hardware loads");
            var loaded = debugger.GetExtendedRegisters();
            ExtendedRegistersViewModel registerModel = new(debugger);
            registerModel.Refresh();
            var staleRow = registerModel.Registers.Single(r => r.Name == "XMM0");
            ExtendedRegister Get(string name) => loaded.Registers.Single(r => r.Name == name);
            Check(Get("XMM0").Bytes.SequenceEqual(xmmInitial), "XMM snapshot reflects target MOVUPS load");
            Check(Get("ST0").HexValue == "3FFFC000000000000000", "x87 ST0 snapshot reflects target FLD 1.5");
            Check(Get("FTW").HexValue == "3FFF", "x87 full tag word reconstructs one valid physical stack slot");
            Check(Get("ST0").Format(RegisterElementFormat.Float80) == "1.5", "x87 decimal display uses exact extended precision");
            Check(!debugger.SetExtendedRegisterValue("FTW", BitConverter.GetBytes((ushort)0x7FFF), out _) &&
                debugger.GetExtendedRegisters().Registers.Single(r => r.Name == "FTW").HexValue == "3FFF",
                "unrepresentable x87 tag class fails without changing occupancy");
            Check(debugger.SetExtendedRegisterValue("FTW", BitConverter.GetBytes((ushort)0xFFFF), out _) &&
                debugger.GetExtendedRegisters().Registers.Single(r => r.Name == "FTW").HexValue == "FFFF", "x87 FTW can mark the physical stack empty");
            Check(debugger.SetExtendedRegisterValue("FTW", BitConverter.GetBytes((ushort)0x3FFF), out _) &&
                debugger.GetExtendedRegisters().Registers.Single(r => r.Name == "ST0").HexValue == "3FFFC000000000000000",
                "x87 FTW restores occupancy while retaining stack payload");
            byte[] xmmEdit = ExtendedRegisterCodec.Parse("1 2 3 4", 16, RegisterElementFormat.Float32);
            Check(debugger.SetExtendedRegisterValue("XMM0", xmmEdit, out string? error), "edit XMM0: " + error);
            byte[] stEdit = ExtendedRegisterCodec.Parse("3.5", 10, RegisterElementFormat.Float80);
            Check(debugger.SetExtendedRegisterValue("FP0", stEdit, out error), "edit x87 ST0 through CE FP0 alias: " + error);
            byte[]? ymmEdit = null;
            if (avx)
            {
                Check(Get("YMM1").Bytes.SequenceEqual(ymmInitial), "AVX upper and lower halves reflect target VMOVUPS load");
                ymmEdit = Enumerable.Range(0, 32).Select(i => (byte)(0x80 + i)).ToArray();
                Check(debugger.SetExtendedRegisterValue("YMM1", ymmEdit, out error), "edit complete YMM1: " + error);
                byte[] low = Enumerable.Repeat((byte)0x55, 16).ToArray();
                Check(debugger.SetExtendedRegisterValue("XMM1", low, out error), "edit XMM1 without overwriting YMM upper half");
                low.CopyTo(ymmEdit, 0);
            }
            loaded = debugger.GetExtendedRegisters();
            Check(Get("XMM0").Bytes.SequenceEqual(xmmEdit) && Get("ST0").Bytes.SequenceEqual(stEdit), "SSE and x87 write readback preserves exact payload");
            if (avx) Check(Get("YMM1").Bytes.SequenceEqual(ymmEdit!), "XMM edit preserves nonselected AVX upper lanes");
            foreach (var optional in new[] { "ZMM0", "ZMM16", "K1" })
            {
                var register = loaded.Registers.FirstOrDefault(r => r.Name == optional);
                if (register is null) { Console.WriteLine("INFO unavailable on this target: " + optional); continue; }
                byte[] changed = Enumerable.Repeat((byte)0x25, register.Bytes.Length).ToArray();
                Check(debugger.SetExtendedRegisterValue(optional, changed, out error), "edit available " + optional + ": " + error);
                Check(debugger.GetExtendedRegisters().Registers.Single(r => r.Name == optional).Bytes.SequenceEqual(changed), "readback available " + optional);
                if (optional == "ZMM16")
                {
                    byte[] narrow = Enumerable.Repeat((byte)0x67, 16).ToArray();
                    Check(debugger.SetExtendedRegisterValue("XMM16", narrow, out error), "edit low lanes of extended register XMM16");
                    narrow.CopyTo(changed, 0);
                    Check(debugger.GetExtendedRegisters().Registers.Single(r => r.Name == "ZMM16").Bytes.SequenceEqual(changed), "XMM16 edit preserves the other 384 bits of ZMM16");
                }
                Check(debugger.SetExtendedRegisterValue(optional, register.Bytes.AsSpan(), out error), "restore optional " + optional);
            }
            Check(!debugger.SetExtendedRegisterValue("XMM0", [1, 2], out _) && !debugger.SetExtendedRegisterValue("MXCSR", BitConverter.GetBytes(uint.MaxValue), out _),
                "invalid register width and reserved MXCSR bits are rejected");
            Check(!debugger.SetExtendedRegisterValue(debugger.CurrentThreadId + 1, "XMM0", xmmEdit, out _) &&
                !debugger.SetExtendedRegisterValue("XMM0\0other", xmmEdit, out _), "stale thread selection and embedded NUL register names are rejected");
            byte[] mxcsr = Get("MXCSR").Bytes.ToArray();
            uint changedMxcsr = BitConverter.ToUInt32(mxcsr) ^ 0x2000;
            Check(debugger.SetExtendedRegisterValue("MXCSR", BitConverter.GetBytes(changedMxcsr), out error) &&
                debugger.GetExtendedRegisters().Registers.Single(r => r.Name == "MXCSR").Bytes.SequenceEqual(BitConverter.GetBytes(changedMxcsr)),
                "MXCSR rounding control changes without replacing other context state");
            Check(debugger.SetExtendedRegisterValue("MXCSR", mxcsr, out error), "restore MXCSR rounding control");
            byte[] fcw = Get("FCW").Bytes.ToArray();
            ushort changedFcw = (ushort)(BitConverter.ToUInt16(fcw) ^ 0x400);
            Check(debugger.SetExtendedRegisterValue("FCW", BitConverter.GetBytes(changedFcw), out error) &&
                debugger.GetExtendedRegisters().Registers.Single(r => r.Name == "FCW").Bytes.SequenceEqual(BitConverter.GetBytes(changedFcw)),
                "x87 control word round trip changes rounding mode");
            Check(debugger.SetExtendedRegisterValue("FCW", fcw, out error), "restore x87 control word");
            Check(debugger.GetCurrentRegisters().GeneralPurposeRegisters[target.Is64Bit ? "RAX" : "EAX"] == data,
                "extended register edits preserve general-purpose state");
            debugger.Breakpoints.Remove(first);
            registerModel.Invalidate();
            Check(registerModel.Registers.Count == 0, "running state hides editable register rows");
            Check(await debugger.ContinueAsync(), "execute register stores after edits");
            pause = await pauses.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
            Check(pause.Registers.InstructionPointer == second, "register fixture stops after hardware stores");
            registerModel.Refresh();
            Check(registerModel.Registers.Single(r => r.Name == "XMM0").IsChanged, "register change highlighting survives continue and the next pause");
            Check(!registerModel.Write(staleRow, xmmInitial) && debugger.GetExtendedRegisters().Registers.Single(r => r.Name == "XMM0").Bytes.SequenceEqual(xmmEdit),
                "editor from an earlier pause cannot write even when the thread ID is unchanged");
            Check(target.ReadBytes(data + 0x10, 16).SequenceEqual(xmmEdit), "target MOVUPS stores the edited XMM bytes");
            Check(BitConverter.ToDouble(target.ReadBytes(data + 0x28, 8)) == 3.5d, "target FSTP stores edited x87 value as 3.5");
            if (avx) Check(target.ReadBytes(data + 0x60, 32).SequenceEqual(ymmEdit!), "target VMOVUPS stores edited AVX upper and lower halves");
            byte[] numeric = ExtendedRegisterCodec.Parse("-1 2", 16, RegisterElementFormat.Signed64);
            Check(ExtendedRegisterCodec.Format(numeric, RegisterElementFormat.Signed64) == "-1  2", "typed register lane edit formats lowest lane first");
            Check(ExtendedRegisterCodec.Parse("0xFF", 16, RegisterElementFormat.Hexadecimal)[0] == 255, "register hexadecimal parser preserves little-endian raw layout");
            foreach (var format in new[] { RegisterElementFormat.HexBytes, RegisterElementFormat.HexWords, RegisterElementFormat.HexDwords, RegisterElementFormat.HexQwords })
            {
                string formatted = ExtendedRegisterCodec.Format(xmmInitial, format);
                Check(ExtendedRegisterCodec.Parse(formatted, 16, format).SequenceEqual(xmmInitial), "CE hexadecimal element display/edit round trip: " + format);
            }
            Check(ExtendedRegisterCodec.Format([0x34, 0x12, 0xCD, 0xAB], RegisterElementFormat.HexWords) == "1234  ABCD", "word display uses low lane first and high digit first within each lane");
            try { ExtendedRegisterCodec.Parse("100 00", 2, RegisterElementFormat.HexBytes); throw new InvalidOperationException("Hex byte overflow accepted"); }
            catch (FormatException) { Check(true, "hexadecimal element overflow is rejected"); }
            debugger.Breakpoints.Remove(second);
            Check(await debugger.ContinueAsync(), "execute mixed x87 tag fixture");
            pause = await pauses.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
            Check(pause.Registers.InstructionPointer == third, "mixed x87 fixture stops after five FLD operations");
            loaded = debugger.GetExtendedRegisters();
            Check(Get("FTW").HexValue == "52BF", "full x87 tags distinguish empty, zero, valid and special at nonzero TOP");
            Check(Get("ST0").Format(RegisterElementFormat.Float80) == "NaN" && Get("ST1").Format(RegisterElementFormat.Float80) == "Infinity" &&
                Get("ST2").Format(RegisterElementFormat.Float80) == "1" && Get("ST3").Format(RegisterElementFormat.Float80) == "-0",
                "logical ST order follows TOP while FTW uses physical slots");
        }
        finally { await debugger.TerminateAsync().WaitAsync(TimeSpan.FromSeconds(10)); }
        Check(debugger.GetExtendedRegisters().Error is not null && !debugger.SetExtendedRegisterValue("XMM0", new byte[16], out _),
            "extended context access after target termination fails explicitly");
    }
    private static void VerifyFloat80()
    {
        Check(Convert.ToHexString(X87Float80.Parse("1.5").Reverse().ToArray()) == "3FFFC000000000000000", "Float80 decimal parses known x87 representation");
        foreach (string value in new[] { "0", "-0", "1", "-3.5", "9007199254740993", "18446744073709551615", "1E4000", "1E-4900", "1E-4950" })
        {
            byte[] bits = X87Float80.Parse(value);
            Check(X87Float80.Parse(X87Float80.Format(bits)).SequenceEqual(bits), "Float80 21-digit decimal round trip: " + value);
        }
        byte[] least = [1, 0, 0, 0, 0, 0, 0, 0, 0, 0];
        Check(X87Float80.Parse(X87Float80.Format(least)).SequenceEqual(least), "Float80 smallest subnormal round trips without Double underflow");
        byte[] largest = [255, 255, 255, 255, 255, 255, 255, 255, 254, 127];
        Check(X87Float80.Parse(X87Float80.Format(largest)).SequenceEqual(largest), "Float80 maximum finite value round trips without Double overflow");
        Check(X87Float80.Format(X87Float80.Parse("-Infinity")) == "-Infinity" && X87Float80.Format(X87Float80.Parse("NaN")) == "NaN", "Float80 special values are identified");
        try { X87Float80.Parse("1E5000"); throw new InvalidOperationException("Float80 overflow accepted"); }
        catch (OverflowException) { Check(true, "Float80 finite overflow fails explicitly"); }
    }
    private static void Check(bool success, string description)
    {
        if (!success) throw new InvalidOperationException("FAIL " + description);
        Console.WriteLine("PASS " + description);
    }
}
