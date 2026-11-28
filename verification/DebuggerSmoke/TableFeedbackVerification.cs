using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.IO;
using System.IO.Compression;
using System.Xml.Linq;
using DogeDebugger.Core.Search;
using DogeDebugger.Core.Shortcuts;
using DogeDebugger.Debugger.Session;

internal static class TableFeedbackVerification
{
    private sealed class Keys : IHotkeyKeySource
    {
        public bool Down;
        public IReadOnlySet<int> ReadDownKeys(IEnumerable<int> registeredKeys) => Down ? new HashSet<int> { 119 } : new HashSet<int>();
    }
    private sealed class Output : IHotkeyAudioOutput
    {
        public readonly ConcurrentQueue<string> Calls = new();
        public int Owner;
        public bool Disposed;
        public void PlayWave(WaveAudio wave) { Owner = Environment.CurrentManagedThreadId; Calls.Enqueue("wave:" + wave.Samples.Length); }
        public void Speak(string text, bool english) { Owner = Environment.CurrentManagedThreadId; Calls.Enqueue($"speak:{english}:{text}"); }
        public void Stop() { Check(Owner == 0 || Owner == Environment.CurrentManagedThreadId, "audio stop stays on the owning worker"); Calls.Enqueue("stop"); }
        public void Dispose() { Check(Owner == 0 || Owner == Environment.CurrentManagedThreadId, "audio disposal stays on the owning worker"); Disposed = true; }
    }
    private sealed class BlockingOutput : IHotkeyAudioOutput
    {
        public readonly ManualResetEventSlim Started = new();
        public readonly ManualResetEventSlim Continue = new();
        public readonly ConcurrentQueue<string> Calls = new();
        public void PlayWave(WaveAudio wave) { Started.Set(); if (!Continue.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException("Blocked output release timed out."); Calls.Enqueue("wave"); }
        public void Speak(string text, bool english) => Calls.Enqueue(text);
        public void Stop() => Calls.Enqueue("stop");
        public void Dispose() { Started.Dispose(); Continue.Dispose(); }
    }
    internal static async Task RunAsync(DebuggerSession session, ulong buffer)
    {
        Check(CheatTableFileCodec.EncodeBase85([1, 2, 3, 4]) == "0RjUA", "CE Base85 matches independent four-byte vector");
        Check(CheatTableFileCodec.DecodeBase85("_NsC0").SequenceEqual(new byte[] { 255, 255, 255, 255 }), "CE Base85 decodes UInt32 maximum");
        Check(CheatTableFileCodec.DecodeBase85("^^").SequenceEqual(new byte[] { 255 }), "CE Base85 pads a one-byte tail with digit 84");
        for (int size = 0; size < 33; size++)
        {
            byte[] data = Enumerable.Range(0, size).Select(i => (byte)(i * 17)).ToArray();
            Check(CheatTableFileCodec.Decode(CheatTableFileCodec.Encode("附件.bin", data)).SequenceEqual(data), $"CT compressed file round trip length {size}");
        }
        byte[] wave = WaveAudio.CreateTone(true, silent: true);
        var parsed = WaveAudio.Parse(wave);
        Check(parsed.Samples.Length > 0 && parsed.Samples.All(b => b == 0), "WAVE parser reads the silent PCM fixture");
        byte[] corruptWave = (byte[])wave.Clone(); BinaryPrimitives.WriteUInt32LittleEndian(corruptWave.AsSpan(40), uint.MaxValue);
        Reject<InvalidDataException>(() => WaveAudio.Parse(corruptWave), "WAVE parser rejects overflowing chunk lengths");
        Reject<InvalidDataException>(() => CheatTableFileCodec.DecodeBase85("0"), "Base85 invalid one-digit tail rejected");
        Reject<InvalidDataException>(() => CheatTableFileCodec.DecodeBase85("000 0"), "Base85 whitespace is not silently normalized");
        Reject<InvalidDataException>(() => CheatTableFileCodec.DecodeBase85("}}}}}"), "Base85 tuple overflow rejected");
        using MemoryStream compressed = new();
        using (ZLibStream zlib = new(compressed, CompressionLevel.SmallestSize, true)) zlib.Write(wave);
        XElement old = new("legacy.wav", Convert.ToHexString(compressed.ToArray()));
        Check(CheatTableFileCodec.Decode(old).SequenceEqual(wave), "legacy hexadecimal zlib table files decode without a size prefix");
        XElement current = CheatTableFileCodec.Encode("test.wav", wave);
        byte[] rawCompressed = CheatTableFileCodec.DecodeBase85(current.Value);
        XElement truncated = new(current);
        truncated.Value = CheatTableFileCodec.EncodeBase85(rawCompressed[..^2]);
        Reject<InvalidDataException>(() => CheatTableFileCodec.Decode(truncated), "truncated zlib checksum is rejected even when payload decompression succeeds");
        using (MemoryStream raw = new(rawCompressed))
        using (ZLibStream zlib = new(raw, CompressionMode.Decompress))
        {
            byte[] payload = new byte[wave.Length + 4]; zlib.ReadExactly(payload);
            Check(BinaryPrimitives.ReadUInt32LittleEndian(payload) == wave.Length && payload.AsSpan(4).SequenceEqual(wave),
                "new attachment payload has little-endian size followed by exact file bytes");
        }
        foreach (int declared in new[] { wave.Length - 1, wave.Length + 1, CheatTableFileCodec.MaximumFileBytes + 1 })
        {
            using MemoryStream packed = new();
            using (ZLibStream zlib = new(packed, CompressionLevel.SmallestSize, true))
            {
                zlib.Write(BitConverter.GetBytes(declared)); zlib.Write(wave);
            }
            XElement broken = new("File", new XAttribute("Encoding", "Ascii85"), CheatTableFileCodec.EncodeBase85(packed.ToArray()));
            if (declared == wave.Length + 1) Reject<EndOfStreamException>(() => CheatTableFileCodec.Decode(broken), "attachment rejects truncated declared payload");
            else Reject<InvalidDataException>(() => CheatTableFileCodec.Decode(broken), $"attachment rejects mismatched or excessive declared length {declared}");
        }

        CheatTableDocument document = new();
        document.PutFile("声音.wav", wave);
        document.PutFile("case", [1]); document.PutFile("Case", [2]);
        Check(document.ReadFile("case")[0] == 1 && document.ReadFile("Case")[0] == 2, "table file name lookup preserves CE case sensitivity");
        Reject<InvalidDataException>(() => document.PutFile("case", [3]), "duplicate table file rejected without overwriting bytes");
        string xml = document.Serialize();
        Check(CheatTableDocument.Parse(xml).ReadFile("声音.wav").SequenceEqual(wave), "UTF-8 attachment names and bytes persist through CT");
        XElement tree = XDocument.Parse(xml).Root!;
        tree.Element("Files")!.Element("File0")!.SetAttributeValue("Vendor", "preserve");
        document = CheatTableDocument.Parse(tree.ToString());
        document.PutFile("声音.wav", wave, replace: true);
        Check((string?)XDocument.Parse(document.Serialize()).Root!.Element("Files")!.Elements().Single(f => (string?)f.Attribute("Name") == "声音.wav").Attribute("Vendor") == "preserve", "replacing attachment retains unknown metadata");
        Check(document.RemoveFile("Case") && !document.RemoveFile("missing"), "attachment removal reports actual presence");

        MemoryRecordHotkey key = new() { KeysText = "119", Action = MemoryRecordHotkeyAction.ToggleActivation,
            Description = "toggle", ActivateSound = "{MRDescription}:{Description}:{MRValue}:{Value}", Value = "10", ActivateSoundMode = MemoryRecordSoundMode.Speech,
            DeactivateSound = "disabled", DeactivateSoundMode = MemoryRecordSoundMode.EnglishSpeech };
        Check((string?)key.ToXml().Element("ActivateSound")?.Attribute("TTS") == "" && (string?)key.ToXml().Element("DeactivateSound")?.Attribute("TTS") == "EN",
            "sound mode serializes TTS attribute presence and English marker");
        Keys keys = new();
        await using AddressTableRuntime table = new(session.Target, keys, TimeProvider.System, TimeSpan.FromSeconds(60));
        CheatTableEntry entry = new() { Description = "数值", AddressExpression = $"{buffer:X}", VariableType = "4 Bytes" };
        entry.SetHotkeys([key]); document.Entries.Add(entry);
        session.WriteBytes(buffer, BitConverter.GetBytes(42));
        await table.LoadAsync(document);
        List<MemoryRecordHotkeyFeedback> events = [];
        table.HotkeyFeedback += events.Add;
        keys.Down = true; await table.PollHotkeysAsync(); keys.Down = false; await table.PollHotkeysAsync();
        keys.Down = true; await table.PollHotkeysAsync(); keys.Down = false; await table.PollHotkeysAsync();
        Check(events.Count == 2 && events[0].ExpandedSpeech == "数值:toggle:42:10" && events[0].Speech == "" && events[1].Speech == "EN",
            "real hotkey activation/deactivation dispatches CE speech modes and substituted current values");
        Output output = new();
        await using (HotkeyFeedbackPlayer player = new(() => output))
        {
            await player.PlayAsync(events[0]); await player.PlayAsync(events[1]);
            await player.PlayAsync(new("", "", "", "", "声音.wav", null) { TableFile = document.FindFile("声音.wav") });
            Check(output.Calls.Contains("speak:False:数值:toggle:42:10") && output.Calls.Contains("speak:True:disabled") && output.Calls.Any(c => c.StartsWith("wave:")),
                "feedback worker routes expanded speech and decompressed WAVE to output");
            try { await player.PlayAsync(new("", "", "", "", "missing.wav", null)); throw new InvalidOperationException("Missing sound succeeded"); }
            catch (FileNotFoundException) { Check(true, "missing sound is returned as an actionable playback error"); }
            await player.PlayAsync(new("", "", "", "", "Activate", null));
            await player.StopAsync();
            Check(output.Calls.Last() == "stop", "audio output remains usable after a missing file and stops explicitly");
        }
        Check(output.Disposed, "feedback player releases output on shutdown");
        BlockingOutput blocking = new();
        await using (HotkeyFeedbackPlayer player = new(() => blocking))
        {
            Task started = player.PlayAsync(new("", "", "", "", "Activate", null));
            Check(blocking.Started.Wait(TimeSpan.FromSeconds(2)), "feedback worker begins queued output");
            Task stale = player.PlayAsync(new("", "", "", "", "stale speech", ""));
            Task stopped = player.StopAsync();
            blocking.Continue.Set();
            await Task.WhenAll(started, stale, stopped);
            Check(blocking.Calls.SequenceEqual(new[] { "wave", "stop" }), "stop invalidates queued speech before acknowledging completion");
        }
    }
    private static void Reject<T>(Action action, string description) where T : Exception
    {
        try { action(); } catch (T) { Check(true, description); return; }
        throw new InvalidOperationException("FAIL " + description);
    }
    private static void Check(bool condition, string description)
    {
        if (!condition) throw new InvalidOperationException("FAIL " + description);
        Console.WriteLine("PASS " + description);
    }
    internal static void VerifyNativeOutput()
    {
        using WindowsHotkeyAudioOutput output = new();
        output.PlayWave(WaveAudio.Parse(WaveAudio.CreateTone(true, silent: true)));
        Check(output.IsPlaying, "XAudio2 accepts and queues real silent PCM buffer");
        output.Stop(); Check(!output.IsPlaying, "XAudio2 stop destroys the source voice and clears queued buffers");
        byte[] speech = output.SynthesizeSpeech("Doge debugger verification", english: false);
        Check(speech.Length > 100 && speech.Any(b => b != 0), "SAPI synthesizes nonzero PCM into memory without speaker output");
        byte[] english = output.SynthesizeSpeech("Verification complete", english: true);
        Check(english.Length > 100 && english.Any(b => b != 0), "English voice selection synthesizes PCM into memory");
    }
}
