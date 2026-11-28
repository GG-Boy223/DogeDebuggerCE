using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using System.Xml.Linq;

namespace DogeDebugger.Core.Search;

public static class CheatTableFileCodec
{
    public const int MaximumFileBytes = 64 * 1024 * 1024;
    private const string Alphabet = "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz!#$%()*+,-./:;=?@[]^_{}";

    public static byte[] Decode(XElement file)
    {
        bool ascii85 = (string?)file.Attribute("Encoding") == "Ascii85";
        byte[] compressed = ascii85 ? DecodeBase85(file.Value) : Convert.FromHexString(file.Value);
        if (compressed.Length < 6 || (compressed[0] & 15) != 8 || (compressed[0] >> 4) > 7 ||
            ((compressed[0] << 8) | compressed[1]) % 31 != 0 || (compressed[1] & 0x20) != 0)
            throw new InvalidDataException("Invalid or unsupported zlib header in table file.");
        using MemoryStream input = new(compressed, false);
        using ZLibStream inflate = new(input, CompressionMode.Decompress);
        if (ascii85)
        {
            Span<byte> header = stackalloc byte[4];
            inflate.ReadExactly(header);
            uint size = BinaryPrimitives.ReadUInt32LittleEndian(header);
            if (size > MaximumFileBytes) throw new InvalidDataException("Table file exceeds the 64 MiB limit.");
            byte[] result = new byte[checked((int)size)];
            inflate.ReadExactly(result);
            if (inflate.ReadByte() != -1) throw new InvalidDataException("Table file contains more data than its declared length.");
            ValidateChecksum(compressed, header, result);
            return result;
        }
        using MemoryStream output = new();
        byte[] buffer = new byte[65536];
        int read;
        while ((read = inflate.Read(buffer)) != 0)
        {
            if (output.Length + read > MaximumFileBytes) throw new InvalidDataException("Table file exceeds the 64 MiB limit.");
            output.Write(buffer, 0, read);
        }
        byte[] legacy = output.ToArray();
        ValidateChecksum(compressed, [], legacy);
        return legacy;
    }

    private static void ValidateChecksum(ReadOnlySpan<byte> compressed, ReadOnlySpan<byte> prefix, ReadOnlySpan<byte> data)
    {
        uint a = 1, b = 0;
        void Add(ReadOnlySpan<byte> bytes)
        {
            while (!bytes.IsEmpty)
            {
                int count = Math.Min(5552, bytes.Length);
                foreach (byte value in bytes[..count]) { a += value; b += a; }
                a %= 65521; b %= 65521; bytes = bytes[count..];
            }
        }
        Add(prefix); Add(data);
        if ((b << 16 | a) != BinaryPrimitives.ReadUInt32BigEndian(compressed[^4..]))
            throw new InvalidDataException("Table file checksum mismatch or truncated zlib trailer.");
    }

    public static XElement Encode(string name, ReadOnlySpan<byte> data, string elementName = "File")
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (data.Length > MaximumFileBytes) throw new ArgumentOutOfRangeException(nameof(data), "Table file exceeds 64 MiB.");
        using MemoryStream compressed = new();
        using (ZLibStream deflate = new(compressed, CompressionLevel.SmallestSize, leaveOpen: true))
        {
            Span<byte> header = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(header, (uint)data.Length);
            deflate.Write(header);
            deflate.Write(data);
        }
        return new(elementName, new XAttribute("Name", name), new XAttribute("Encoding", "Ascii85"), EncodeBase85(compressed.ToArray()));
    }

    public static string EncodeBase85(ReadOnlySpan<byte> bytes)
    {
        char[] result = new char[checked((bytes.Length / 4) * 5 + (bytes.Length % 4 == 0 ? 0 : bytes.Length % 4 + 1))];
        int output = 0;
        Span<char> tuple = stackalloc char[5];
        for (int offset = 0; offset < bytes.Length; offset += 4)
        {
            int count = Math.Min(4, bytes.Length - offset);
            uint value = 0;
            for (int i = 0; i < 4; i++) value = (value << 8) | (i < count ? bytes[offset + i] : 0u);
            for (int i = 4; i >= 0; i--) { tuple[i] = Alphabet[(int)(value % 85)]; value /= 85; }
            tuple[..(count + 1)].CopyTo(result.AsSpan(output));
            output += count + 1;
        }
        return new(result);
    }

    public static byte[] DecodeBase85(string text)
    {
        if (text.Length % 5 == 1) throw new InvalidDataException("Invalid CE Base85 tail length.");
        int size = checked(text.Length / 5 * 4 + (text.Length % 5 == 0 ? 0 : text.Length % 5 - 1));
        if (size > MaximumFileBytes + 1024 * 1024) throw new InvalidDataException("Compressed table file exceeds the size limit.");
        byte[] result = new byte[size];
        int output = 0;
        for (int offset = 0; offset < text.Length; offset += 5)
        {
            int count = Math.Min(5, text.Length - offset);
            ulong value = 0;
            for (int i = 0; i < 5; i++)
            {
                int digit = i < count ? Alphabet.IndexOf(text[offset + i]) : 84;
                if (digit < 0) throw new InvalidDataException("Invalid CE Base85 character.");
                value = value * 85 + (uint)digit;
            }
            if (value > uint.MaxValue) throw new InvalidDataException("CE Base85 tuple exceeds UInt32.");
            for (int i = 0; i < count - 1; i++) result[output++] = (byte)(value >> (24 - 8 * i));
        }
        return result;
    }
}

public sealed class CheatTableFile
{
    private readonly XElement _xml;
    internal CheatTableFile(XElement xml, bool doNotSave = false) { _xml = new(xml); DoNotSave = doNotSave; }
    public bool DoNotSave { get; }
    public string Name => (string?)_xml.Attribute("Name") ?? _xml.Name.LocalName;
    public string Encoding => (string?)_xml.Attribute("Encoding") ?? "Hex";
    public byte[] ReadBytes() => CheatTableFileCodec.Decode(_xml);
    internal XElement ToXml() => new(_xml);
}
