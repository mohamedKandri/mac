using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Windows.Media;
using System.Windows.Threading;

namespace MacShell.Native;

// Glass on the real Windows taskbar (`taskbar.glass`), for when the dock is off and the taskbar shows.
//
// Two halves, because the Windows 11 taskbar paints its own opaque XAML background over its window:
//   1. Inside Explorer: TaskbarGlass.dll (source in tools/taskbar-glass, embedded in the exe) makes that background
//      transparent. It's loaded into Explorer with InitializeXamlDiagnosticsEx, the documented XAML diagnostics API
//      behind Visual Studio's Live Visual Tree (TranslucentTB and Windhawk load their code the same way).
//   2. Here: the same acrylic blur the bar uses (Backdrop.SetAccent), set on Explorer's taskbar window(s).
// Off = the DLL puts the original background back and the blur is removed. Explorer keeps the DLL loaded until it
// restarts (unloading it safely isn't possible), but it does nothing while glass is off.
// Both halves log to %LOCALAPPDATA%\MacShell\taskbar-glass.log: what happens inside Explorer can't be seen otherwise.
internal sealed class TaskbarGlass : IDisposable
{
    private static readonly Guid TapClsid = new("6D2C1E8A-4B7F-4C1D-9E3A-5F0B8C7D2A41");   // same GUID as TaskbarGlass.cpp
    private static readonly string Folder =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MacShell");
    private static readonly string LogFile = Path.Combine(Folder, "taskbar-glass.log");

    // Named events shared with the DLL (see TaskbarGlass.cpp): Wanted = glass on, Changed = "look at Wanted again".
    private readonly EventWaitHandle _wanted = new(false, EventResetMode.ManualReset, @"Local\MacShell.TaskbarGlass.Wanted");
    private readonly EventWaitHandle _changed = new(false, EventResetMode.AutoReset, @"Local\MacShell.TaskbarGlass.Changed");

    private readonly MessageWindow _window = new("MacShellTaskbarGlass");
    private readonly int _taskbarCreatedMessage = Win32.RegisterWindowMessageW("TaskbarCreated");
    private readonly ForegroundWatcher _foreground = new();
    private readonly Dispatcher _dispatcher = Dispatcher.CurrentDispatcher;
    private readonly Action<string, string> _warn;

    private bool _on, _everOn, _injecting;
    private Color _tint;
    private int _accent = Win32.ACCENT_ENABLE_ACRYLICBLURBEHIND;
    private uint _failedPid;   // don't retry (or warn again) for an Explorer that refused once
    private uint _loadedPid;   // the DLL creates its "Loaded" event a moment after the load call returns

    public TaskbarGlass(Action<string, string> warn)
    {
        _warn = warn;
        try
        {
            Directory.CreateDirectory(Folder);
            if (File.Exists(LogFile) && new FileInfo(LogFile).Length > 256 * 1024) File.Delete(LogFile);
        }
        catch { }

        // Explorer restarted: a new process with a new taskbar, so load into it again.
        _window.Message += (msg, _, _) =>
        {
            if (msg == _taskbarCreatedMessage && _on) Enable();
        };
        // Explorer may reset its window's blur now and then; put it back after each app switch (one cheap call).
        _foreground.Changed += _ =>
        {
            if (_on) SetBlur(true);
        };
    }

    // From the config and the theme: `on` already accounts for a hidden taskbar and Transparency effects.
    // `blur` is taskbar.blur: "frosted", "light" or "none".
    public void Apply(bool on, Color tint, string blur)
    {
        int accent = blur switch
        {
            "light" => Win32.ACCENT_ENABLE_BLURBEHIND,
            "none" => Win32.ACCENT_ENABLE_TRANSPARENTGRADIENT,
            _ => Win32.ACCENT_ENABLE_ACRYLICBLURBEHIND,
        };
        if (on == _on && tint == _tint && accent == _accent) return;
        _tint = tint;
        _accent = accent;
        if (on) Enable();
        else if (_everOn) Disable();
        _on = on;
    }

    private void Enable()
    {
        _on = _everOn = true;
        var windows = Taskbar.TaskbarWindows();
        if (windows.Count == 0) return;   // no taskbar yet (sign-in): TaskbarCreated calls Enable again
        Win32.GetWindowThreadProcessId(windows[0], out uint pid);

        _wanted.Set();
        if (pid == _loadedPid || IsLoaded(pid))
        {
            Log($"glass on, already loaded in explorer {pid}");
            _changed.Set();
        }
        else Load(pid);
        SetBlur(true);
    }

    // Also called from the crash handler, on any thread: only events and window calls, nothing tied to the UI thread.
    public void Disable()
    {
        if (!_everOn) return;
        _on = false;
        _wanted.Reset();
        _changed.Set();
        SetBlur(false);
    }

    private void SetBlur(bool on)
    {
        foreach (var hwnd in Taskbar.TaskbarWindows()) Backdrop.SetAccent(hwnd, _tint, on ? _accent : Win32.ACCENT_DISABLED);
    }

    private static bool IsLoaded(uint pid)
    {
        if (!EventWaitHandle.TryOpenExisting($@"Local\MacShell.TaskbarGlass.Loaded.{pid}", out var loaded)) return false;
        loaded.Dispose();
        return true;
    }

    private void Load(uint pid)
    {
        if (_injecting || pid == _failedPid) return;
        string? dll = ExtractDll();
        if (dll is null)
        {
            _warn("Taskbar glass didn't load", "Couldn't write TaskbarGlass.dll to %LOCALAPPDATA%\\MacShell\\taskbar.");
            _failedPid = pid;
            return;
        }

        // Explorer answers synchronously; off the UI thread so the bar never waits on it.
        _injecting = true;
        Log($"loading {Path.GetFileName(dll)} into explorer {pid}");
        Task.Run(() =>
        {
            int hr;
            try { hr = Initialize(pid, dll); }
            catch (Exception ex) { hr = ex.HResult; }
            Log($"load into explorer {pid}: 0x{hr:X8}");
            _dispatcher.InvokeAsync(() =>
            {
                _injecting = false;
                if (hr >= 0)
                {
                    _loadedPid = pid;
                    _changed.Set();   // in case glass was switched off while loading
                    return;
                }
                _failedPid = pid;
                _warn("Taskbar glass didn't load", $"Explorer refused it (0x{hr:X8}). Details in %LOCALAPPDATA%\\MacShell\\taskbar-glass.log.");
            });
        });
    }

    private const int ERROR_ALREADY_EXISTS = unchecked((int)0x800700B7), ERROR_NOT_SUPPORTED = unchecked((int)0x80070032);

    // InitializeXamlDiagnosticsEx(endpoint name, target pid, diagnostics DLL ("" = Windows' own), our DLL, the CLSID of
    // the object Windows creates from it, init data). Exported by Windows.UI.Xaml.dll; not in any import library, so
    // it's looked up by name. The endpoint must be named "VisualDiagConnection<N>" (any other name gives
    // 0x80070490 "not found"; tested); each connection to a process needs its own N, hence the retries.
    private static unsafe int Initialize(uint pid, string dll)
    {
        IntPtr xaml = NativeLibrary.Load("Windows.UI.Xaml.dll");
        var initialize = (delegate* unmanaged[Stdcall]<char*, uint, char*, char*, Guid, char*, int>)
            NativeLibrary.GetExport(xaml, "InitializeXamlDiagnosticsEx");
        int hr = 0;
        fixed (char* none = "", path = dll)
        {
            for (int i = 1; i <= 20; i++)
            {
                fixed (char* endpoint = $"VisualDiagConnection{i}")
                    hr = initialize(endpoint, pid, none, path, TapClsid, null);
                if (hr != ERROR_ALREADY_EXISTS && hr != ERROR_NOT_SUPPORTED) break;
            }
        }
        return hr;
    }

    // Writes the embedded DLL to %LOCALAPPDATA%\MacShell\taskbar\TaskbarGlass-<hash>.dll. Named by content: a DLL
    // Explorer has loaded stays locked until Explorer restarts, so a new build must go to a new file.
    private static string? ExtractDll()
    {
        try
        {
            using var resource = typeof(TaskbarGlass).Assembly.GetManifestResourceStream("TaskbarGlass.dll");
            if (resource is null) return null;
            using var copy = new MemoryStream();
            resource.CopyTo(copy);
            byte[] bytes = copy.ToArray();
            string hash = Convert.ToHexString(SHA256.HashData(bytes))[..12];
            string folder = Path.Combine(Folder, "taskbar");
            string path = Path.Combine(folder, $"TaskbarGlass-{hash}.dll");
            if (!File.Exists(path))
            {
                Directory.CreateDirectory(folder);
                File.WriteAllBytes(path, bytes);
            }
            return path;
        }
        catch
        {
            return null;
        }
    }

    private static void Log(string text)
    {
        try { File.AppendAllText(LogFile, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} MacShell: {text}\r\n"); } catch { }
    }

    public void Dispose()
    {
        Disable();
        _foreground.Dispose();
        _window.Dispose();
        _wanted.Dispose();
        _changed.Dispose();
    }
}
