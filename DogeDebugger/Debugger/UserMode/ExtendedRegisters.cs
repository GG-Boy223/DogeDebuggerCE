using System.Collections.Immutable;
using System.Globalization;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;

namespace DogeDebugger.Debugger.UserMode;

public enum RegisterElementFormat
{
    Hexadecimal, Float32, Float64, Signed32, Unsigned32, Signed64, Unsigned64, Float80,
    HexBytes, HexWords, HexDwords, HexQwords
}
public sealed record ExtendedRegister(string Name, ImmutableArray<byte> Bytes, uint Group)
{
    public int BitWidth => Bytes.Length * 8;
    public string HexValue => Convert.ToHexString(Bytes.Reverse().ToArray());
    public string Kind => Group switch { 0 => "控制", 1 => "x87", 2 => "SSE", 3 => "AVX", 4 => "AVX-512", _ => "掩码" };
    public string Float32Text => Bytes.Length % 4 == 0 ? Format(RegisterElementFormat.Float32) : string.Empty;
    public string Format(RegisterElementFormat format) => ExtendedRegisterCodec.Format(Bytes.AsSpan(), format);
}
public sealed record ExtendedRegisterSnapshot(IReadOnlyList<ExtendedRegister> Registers, ulong EnabledFeatures, ulong PresentFeatures, string? Error, string? Warning)
{
    public uint ThreadId { get; init; }
    public long PauseId { get; init; }
    public static ExtendedRegisterSnapshot Unavailable(string error) => new([], 0, 0, error, null);
}

public static class ExtendedRegisterCodec
{
    private static int ElementWidth(RegisterElementFormat format) => format switch
    {
        RegisterElementFormat.HexBytes => 1,
        RegisterElementFormat.HexWords => 2,
        RegisterElementFormat.Float32 or RegisterElementFormat.Signed32 or RegisterElementFormat.Unsigned32 or RegisterElementFormat.HexDwords => 4,
        RegisterElementFormat.Float64 or RegisterElementFormat.Signed64 or RegisterElementFormat.Unsigned64 or RegisterElementFormat.HexQwords => 8,
        _ => throw new ArgumentOutOfRangeException(nameof(format))
    };
    private static bool IsHexElement(RegisterElementFormat format) => format is
        RegisterElementFormat.HexBytes or RegisterElementFormat.HexWords or RegisterElementFormat.HexDwords or RegisterElementFormat.HexQwords;

    public static string Format(ReadOnlySpan<byte> bytes, RegisterElementFormat format)
    {
        if (format == RegisterElementFormat.Hexadecimal) return Convert.ToHexString(bytes.ToArray().Reverse().ToArray());
        if (format == RegisterElementFormat.Float80) return X87Float80.Format(bytes);
        int width = ElementWidth(format);
        if (bytes.Length % width != 0) throw new FormatException("Register size is not divisible by the selected element width.");
        List<string> result = [];
        for (int i = 0; i < bytes.Length; i += width)
        {
            ReadOnlySpan<byte> part = bytes.Slice(i, width);
            result.Add(format switch
            {
                RegisterElementFormat.Float32 => BitConverter.ToSingle(part).ToString("R", CultureInfo.InvariantCulture),
                RegisterElementFormat.Float64 => BitConverter.ToDouble(part).ToString("R", CultureInfo.InvariantCulture),
                RegisterElementFormat.Signed32 => BitConverter.ToInt32(part).ToString(CultureInfo.InvariantCulture),
                RegisterElementFormat.Unsigned32 => BitConverter.ToUInt32(part).ToString(CultureInfo.InvariantCulture),
                RegisterElementFormat.Signed64 => BitConverter.ToInt64(part).ToString(CultureInfo.InvariantCulture),
                RegisterElementFormat.Unsigned64 => BitConverter.ToUInt64(part).ToString(CultureInfo.InvariantCulture),
                _ when IsHexElement(format) => Convert.ToHexString(part.ToArray().Reverse().ToArray()),
                _ => throw new ArgumentOutOfRangeException(nameof(format))
            });
        }
        return string.Join("  ", result);
    }
    public static byte[] Parse(string text, int size, RegisterElementFormat format)
    {
        if (size is < 1 or > 64) throw new ArgumentOutOfRangeException(nameof(size));
        if (format == RegisterElementFormat.Float80)
        {
            if (size != 10) throw new FormatException("Float80 editing requires a ten-byte x87 register.");
            return X87Float80.Parse(text);
        }
        if (format == RegisterElementFormat.Hexadecimal)
        {
            string hex = string.Concat(text.Where(c => !char.IsWhiteSpace(c)));
            if (hex.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) hex = hex[2..];
            if (hex.Length == 0 || hex.Length > size * 2 || hex.Any(c => !Uri.IsHexDigit(c))) throw new FormatException($"Enter up to {size * 2} hexadecimal digits.");
            return Convert.FromHexString(hex.PadLeft(size * 2, '0')).Reverse().ToArray();
        }
        int width = ElementWidth(format);
        string[] parts = text.Split([' ', '\t', '\r', '\n', ';', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (size % width != 0 || parts.Length != size / width) throw new FormatException($"Expected {size / width} elements of {width * 8} bits, lowest lane first.");
        byte[] bytes = new byte[size];
        for (int i = 0; i < parts.Length; i++)
        {
            byte[] value = format switch
            {
                RegisterElementFormat.Float32 => BitConverter.GetBytes(float.Parse(parts[i], CultureInfo.InvariantCulture)),
                RegisterElementFormat.Float64 => BitConverter.GetBytes(double.Parse(parts[i], CultureInfo.InvariantCulture)),
                RegisterElementFormat.Signed32 => BitConverter.GetBytes(int.Parse(parts[i], CultureInfo.InvariantCulture)),
                RegisterElementFormat.Unsigned32 => BitConverter.GetBytes(uint.Parse(parts[i], CultureInfo.InvariantCulture)),
                RegisterElementFormat.Signed64 => BitConverter.GetBytes(long.Parse(parts[i], CultureInfo.InvariantCulture)),
                RegisterElementFormat.Unsigned64 => BitConverter.GetBytes(ulong.Parse(parts[i], CultureInfo.InvariantCulture)),
                _ when IsHexElement(format) => Parse(parts[i], width, RegisterElementFormat.Hexadecimal),
                _ => throw new ArgumentOutOfRangeException(nameof(format))
            };
            value.CopyTo(bytes, i * width);
        }
        return bytes;
    }

    public static byte[] ParseEdit(string text, ReadOnlySpan<byte> original, RegisterElementFormat format)
    {
        if (format is RegisterElementFormat.Hexadecimal or RegisterElementFormat.Float80)
            return Parse(text, original.Length, format);

        int width = ElementWidth(format);
        string[] edited = text.Split([' ', '\t', '\r', '\n', ';', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        string[] displayed = Format(original, format).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (edited.Length != displayed.Length) throw new FormatException($"Expected {displayed.Length} elements of {width * 8} bits, lowest lane first.");
        byte[] result = original.ToArray();
        // Formatting NaNs hides payload/signaling bits. Parsing only changed
        // elements preserves every other lane exactly, even during a typed edit.
        for (int i = 0; i < edited.Length; i++)
            if (!string.Equals(edited[i], displayed[i], StringComparison.Ordinal))
                Parse(edited[i], width, format).CopyTo(result, i * width);
        return result;
    }
}

internal static unsafe partial class ExtendedRegisterNative
{
    [StructLayout(LayoutKind.Sequential)]
    private struct Register
    {
        public fixed byte Name[16];
        public uint Size;
        public uint Group;
        public fixed byte Value[64];
    }
    internal static ExtendedRegisterSnapshot Read(nint thread, bool wow)
    {
        Register* data = stackalloc Register[128];
        int hr = ReadNative(thread, wow ? 1 : 0, data, 128, out int count, out ulong enabled, out ulong present, out uint warning);
        if (hr < 0) return ExtendedRegisterSnapshot.Unavailable(Marshal.GetExceptionForHR(hr)?.Message ?? $"HRESULT 0x{hr:X8}");
        List<ExtendedRegister> registers = [];
        for (int i = 0; i < count; i++)
        {
            var name = new ReadOnlySpan<byte>(data[i].Name, 16);
            int end = name.IndexOf((byte)0);
            registers.Add(new(Encoding.ASCII.GetString(name[..end]), ImmutableArray.Create(new ReadOnlySpan<byte>(data[i].Value, checked((int)data[i].Size)).ToArray()), data[i].Group));
        }
        return new(registers, enabled, present, null, warning == 0 ? null : $"XSTATE capture unavailable: Win32 {warning}; legacy floating/SSE state is shown.");
    }
    internal static string? Write(nint thread, bool wow, string name, byte[] bytes)
    {
        int hr = WriteNative(thread, wow ? 1 : 0, name, bytes, bytes.Length);
        if (name == "FTW" && hr == unchecked((int)0x8007000D))
            return "FTW valid/zero/special tags must match the corresponding x87 value; edit ST registers before assigning non-empty tags.";
        return hr >= 0 ? null : Marshal.GetExceptionForHR(hr)?.Message ?? $"HRESULT 0x{hr:X8}";
    }
    [LibraryImport("DogeLua", EntryPoint = "dd_registers_read")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int ReadNative(nint thread, int wow, Register* values, int capacity, out int count, out ulong enabled, out ulong present, out uint warning);
    [LibraryImport("DogeLua", EntryPoint = "dd_registers_write", StringMarshalling = StringMarshalling.Utf8)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int WriteNative(nint thread, int wow, string name, byte[] bytes, int size);
}
