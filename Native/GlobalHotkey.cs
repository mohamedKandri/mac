namespace MacShell.Native;

// System-wide keyboard shortcuts through RegisterHotKey: Windows sends a WM_HOTKEY message to our hidden window when
// the keys are pressed, whichever app is in front. No keyboard hook and no polling, so it costs nothing while idle.
internal sealed class GlobalHotkey : IDisposable
{
    public const uint MOD_ALT = 0x0001, MOD_CONTROL = 0x0002, MOD_NOREPEAT = 0x4000;

    private readonly MessageWindow _window = new("MacShell.Hotkeys");
    private readonly HashSet<int> _registered = [];

    // Raised on the UI thread with the id given to Register.
    public event Action<int>? Pressed;

    public GlobalHotkey()
    {
        _window.Message += (msg, wParam, _) =>
        {
            if (msg == Win32.WM_HOTKEY) Pressed?.Invoke((int)wParam);
        };
    }

    // False if another program already holds this shortcut.
    public bool Register(int id, uint modifiers, uint key)
    {
        if (_registered.Contains(id)) return true;
        if (!Win32.RegisterHotKey(_window.Handle, id, modifiers | MOD_NOREPEAT, key)) return false;
        _registered.Add(id);
        return true;
    }

    public void Unregister(int id)
    {
        if (_registered.Remove(id)) Win32.UnregisterHotKey(_window.Handle, id);
    }

    public void Dispose()
    {
        foreach (int id in _registered) Win32.UnregisterHotKey(_window.Handle, id);
        _registered.Clear();
        _window.Dispose();
    }
}
