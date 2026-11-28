using System.Buffers.Binary;
using System.IO;

namespace DogeDebugger.Core.Shortcuts;

public sealed record WaveAudio(byte[] Format, byte[] Samples)
{
    public static WaveAudio Parse(ReadOnlySpan<byte> wave)
    {
        if (wave.Length < 12 || !wave[..4].SequenceEqual("RIFF"u8) || !wave.Slice(8, 4).SequenceEqual("WAVE"u8))
            throw new InvalidDataException("Table sound is not a RIFF WAVE file.");
        long end = (long)BinaryPrimitives.ReadUInt32LittleEndian(wave[4..]) + 8;
        if (end > wave.Length || end < 12) throw new InvalidDataException("Truncated WAVE container.");
        byte[]? format = null, samples = null;
        for (long position = 12; position < end;)
        {
            if (end - position < 8) throw new InvalidDataException("Truncated WAVE chunk header.");
            int offset = checked((int)position);
            uint size = BinaryPrimitives.ReadUInt32LittleEndian(wave[(offset + 4)..]);
            long next = position + 8 + size + (size & 1);
            if (next > end) throw new InvalidDataException("Truncated WAVE chunk payload.");
            ReadOnlySpan<byte> payload = wave.Slice(offset + 8, checked((int)size));
            if (wave.Slice(offset, 4).SequenceEqual("fmt "u8))
            {
                if (format is not null || size < 16) throw new InvalidDataException("Invalid or duplicate WAVE format.");
                format = new byte[Math.Max(18, payload.Length)];
                payload.CopyTo(format);
                if (size is > 16 and < 18 || BinaryPrimitives.ReadUInt16LittleEndian(format.AsSpan(16)) + 18 > format.Length)
                    throw new InvalidDataException("Invalid WAVE format extension.");
            }
            if (wave.Slice(offset, 4).SequenceEqual("data"u8))
            {
                if (samples is not null) throw new InvalidDataException("Duplicate WAVE data chunk.");
                samples = payload.ToArray();
            }
            position = next;
        }
        if (format is null || samples is null || samples.Length == 0) throw new InvalidDataException("WAVE file requires format and audio data.");
        int channels = BinaryPrimitives.ReadUInt16LittleEndian(format.AsSpan(2));
        uint rate = BinaryPrimitives.ReadUInt32LittleEndian(format.AsSpan(4));
        int align = BinaryPrimitives.ReadUInt16LittleEndian(format.AsSpan(12));
        if (channels == 0 || rate == 0 || align == 0 || samples.Length % align != 0)
            throw new InvalidDataException("Invalid WAVE channels, sample rate or block alignment.");
        return new(format, samples);
    }

    public static byte[] CreateTone(bool activate, bool silent = false)
    {
        const int rate = 22050, samples = rate / 8;
        byte[] wave = new byte[44 + samples * 2];
        "RIFF"u8.CopyTo(wave); BinaryPrimitives.WriteUInt32LittleEndian(wave.AsSpan(4), (uint)wave.Length - 8);
        "WAVEfmt "u8.CopyTo(wave.AsSpan(8)); BinaryPrimitives.WriteUInt32LittleEndian(wave.AsSpan(16), 16);
        BinaryPrimitives.WriteUInt16LittleEndian(wave.AsSpan(20), 1); BinaryPrimitives.WriteUInt16LittleEndian(wave.AsSpan(22), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(wave.AsSpan(24), rate); BinaryPrimitives.WriteUInt32LittleEndian(wave.AsSpan(28), rate * 2);
        BinaryPrimitives.WriteUInt16LittleEndian(wave.AsSpan(32), 2); BinaryPrimitives.WriteUInt16LittleEndian(wave.AsSpan(34), 16);
        "data"u8.CopyTo(wave.AsSpan(36)); BinaryPrimitives.WriteUInt32LittleEndian(wave.AsSpan(40), samples * 2);
        for (int i = 0; i < samples; i++)
        {
            double envelope = Math.Sin(Math.PI * i / samples);
            short value = silent ? (short)0 : (short)(2500 * envelope * Math.Sin(2 * Math.PI * (activate ? 880 : 660) * i / rate));
            BinaryPrimitives.WriteInt16LittleEndian(wave.AsSpan(44 + i * 2), value);
        }
        return wave;
    }
}
