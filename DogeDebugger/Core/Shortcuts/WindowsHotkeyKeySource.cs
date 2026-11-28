using System.Runtime.InteropServices;

namespace DogeDebugger.Core.Shortcuts;

public interface IHotkeyKeySource
{
    IReadOnlySet<int> ReadDownKeys(IEnumerable<int> registeredKeys);
}

public sealed class WindowsHotkeyKeySource : IHotkeyKeySource
{
    public IReadOnlySet<int> ReadDownKeys(IEnumerable<int> registeredKeys)
    {
        HashSet<int> down = [];
        foreach (int key in registeredKeys.Distinct())
            if ((GetAsyncKeyState(key) & 0x8000) != 0) down.Add(key);
        return down;
    }

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int virtualKey);
}
