using System.Runtime.InteropServices;

namespace DogeDebugger.Core.Shortcuts;

public interface IHotkeyAudioOutput : IDisposable
{
    void PlayWave(WaveAudio wave);
    void Speak(string text, bool english);
    void Stop();
}

/// <summary>Owned by one MTA worker; creation and teardown balance native COM on that thread.</summary>
public sealed partial class WindowsHotkeyAudioOutput : IHotkeyAudioOutput
{
    private nint _handle;
    private readonly int _thread = Environment.CurrentManagedThreadId;
    public WindowsHotkeyAudioOutput() => Marshal.ThrowExceptionForHR(Create(out _handle));
    private void CheckThread()
    {
        ObjectDisposedException.ThrowIf(_handle == 0, this);
        if (_thread != Environment.CurrentManagedThreadId) throw new InvalidOperationException("Audio output must be accessed on its owning worker thread.");
    }
    public void PlayWave(WaveAudio wave)
    {
        CheckThread();
        Marshal.ThrowExceptionForHR(Play(_handle, wave.Format, wave.Format.Length, wave.Samples, wave.Samples.Length));
    }
    public void Speak(string text, bool english)
    {
        CheckThread();
        if (text.Length > 32768 || text.Contains('\0')) throw new ArgumentException("Speech text exceeds the size limit or contains NUL.", nameof(text));
        Marshal.ThrowExceptionForHR(Say(_handle, text, english ? 1 : 0));
    }
    public bool IsPlaying { get { CheckThread(); return Playing(_handle) != 0; } }
    public byte[] SynthesizeSpeech(string text, bool english)
    {
        CheckThread();
        if (text.Length > 32768 || text.Contains('\0')) throw new ArgumentException("Speech text exceeds the size limit or contains NUL.", nameof(text));
        Marshal.ThrowExceptionForHR(Render(_handle, text, english ? 1 : 0, out nint memory, out int length));
        try { byte[] result = new byte[length]; Marshal.Copy(memory, result, 0, length); return result; }
        finally { Marshal.FreeCoTaskMem(memory); }
    }
    public void Stop() { CheckThread(); StopNative(_handle); }
    public void Dispose()
    {
        if (_handle == 0) return;
        CheckThread();
        Destroy(_handle);
        _handle = 0;
    }
    [LibraryImport("DogeLua", EntryPoint = "dd_feedback_create")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int Create(out nint handle);
    [LibraryImport("DogeLua", EntryPoint = "dd_feedback_destroy")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial void Destroy(nint handle);
    [LibraryImport("DogeLua", EntryPoint = "dd_feedback_wave")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int Play(nint handle, byte[] format, int formatSize, byte[] samples, int sampleSize);
    [LibraryImport("DogeLua", EntryPoint = "dd_feedback_speak", StringMarshalling = StringMarshalling.Utf16)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int Say(nint handle, string text, int english);
    [LibraryImport("DogeLua", EntryPoint = "dd_feedback_stop")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial void StopNative(nint handle);
    [LibraryImport("DogeLua", EntryPoint = "dd_feedback_playing")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int Playing(nint handle);
    [LibraryImport("DogeLua", EntryPoint = "dd_feedback_render", StringMarshalling = StringMarshalling.Utf16)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int Render(nint handle, string text, int english, out nint bytes, out int length);
}
