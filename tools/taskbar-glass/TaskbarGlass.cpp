// TaskbarGlass.dll: runs INSIDE Explorer and makes the Windows 11 taskbar's own background see-through, so the blur
// MacShell puts on the taskbar window (Native/TaskbarGlass.cs) shows. Built by build.ps1 into Native\TaskbarGlass.dll,
// which MacShell embeds and loads into Explorer with InitializeXamlDiagnosticsEx: the documented XAML diagnostics
// API that Visual Studio's Live Visual Tree uses. Windows loads this DLL into Explorer, creates our "TAP" object
// below (DllGetClassObject) and hands it Explorer's visual tree through SetSite.
//
// What it changes: the Rectangle named "BackgroundFill" inside each Taskbar.TaskbarBackground (one per taskbar)
// gets a transparent brush. The original brush is kept, and put back when MacShell asks (quit, setting off).
//
// Talking to MacShell: two named events MacShell creates.
//   Local\MacShell.TaskbarGlass.Wanted   manual-reset, set = glass on
//   Local\MacShell.TaskbarGlass.Changed  auto-reset, MacShell sets it after changing Wanted
// and one this DLL creates so MacShell can tell it is already loaded in this Explorer:
//   Local\MacShell.TaskbarGlass.Loaded.<explorer pid>
//
// Rules for code that runs in Explorer: never throw, never block its UI thread, touch XAML only on its UI thread
// (the tree callbacks come there; other threads go through the element's CoreDispatcher).

#include <windows.h>
#undef GetCurrentTime   // an old windows.h macro that clashes with a XAML method name
#include <ocidl.h>
#include <xamlOM.h>
#include <wrl.h>
#include <wrl/wrappers/corewrappers.h>
#include <windows.ui.core.h>
#include <windows.ui.xaml.h>
#include <windows.ui.xaml.media.h>
#include <windows.ui.xaml.shapes.h>
#include <cstdio>
#include <cwchar>
#include <string>
#include <unordered_set>
#include <vector>

using namespace Microsoft::WRL;
using namespace Microsoft::WRL::Wrappers;
namespace Xaml = ABI::Windows::UI::Xaml;
namespace UICore = ABI::Windows::UI::Core;

// {6D2C1E8A-4B7F-4C1D-9E3A-5F0B8C7D2A41}, the same GUID as in Native/TaskbarGlass.cs.
static const CLSID CLSID_TaskbarGlassTap = { 0x6d2c1e8a, 0x4b7f, 0x4c1d, { 0x9e, 0x3a, 0x5f, 0x0b, 0x8c, 0x7d, 0x2a, 0x41 } };

// One line per event in %LOCALAPPDATA%\MacShell\taskbar-glass.log: the only way to see what happens in Explorer.
static void Log(const wchar_t* format, ...)
{
    wchar_t dir[MAX_PATH];
    DWORD n = GetEnvironmentVariableW(L"LOCALAPPDATA", dir, MAX_PATH);
    if (n == 0 || n >= MAX_PATH) return;
    std::wstring path = std::wstring(dir) + L"\\MacShell\\taskbar-glass.log";

    wchar_t line[600];
    SYSTEMTIME t;
    GetLocalTime(&t);
    int len = swprintf_s(line, L"%04d-%02d-%02d %02d:%02d:%02d explorer %lu: ", t.wYear, t.wMonth, t.wDay,
        t.wHour, t.wMinute, t.wSecond, GetCurrentProcessId());
    if (len < 0) return;
    va_list args;
    va_start(args, format);
    int more = vswprintf_s(line + len, 600 - len - 3, format, args);
    va_end(args);
    if (more < 0) return;
    wcscat_s(line, L"\r\n");

    char utf8[1800];
    int bytes = WideCharToMultiByte(CP_UTF8, 0, line, -1, utf8, sizeof(utf8), nullptr, nullptr);
    if (bytes <= 1) return;
    HANDLE file = CreateFileW(path.c_str(), FILE_APPEND_DATA, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
        nullptr, OPEN_ALWAYS, FILE_ATTRIBUTE_NORMAL, nullptr);
    if (file == INVALID_HANDLE_VALUE) return;
    DWORD written;
    WriteFile(file, utf8, bytes - 1, &written, nullptr);
    CloseHandle(file);
}

// ---- Keeping Explorer from resetting the blur ----
// MacShell puts the blur on the taskbar window (SetWindowCompositionAttribute, from its own process), but Explorer
// sets its own accent on that window again on many events, and the taskbar turns black (transparent XAML over an
// unblurred window). So while glass is on, Explorer's own accent calls on its taskbar windows are dropped.
//
// How: user32!SetWindowCompositionAttribute is a tiny stub that jumps to win32u!NtUserSetWindowCompositionAttribute
// (checked byte for byte below; nothing is patched if it looks different). Its first 12 bytes become
// "mov rax, OurFunction; jmp rax". Every other call goes straight on to the win32u function, which is what the stub
// did. Calls from other processes (MacShell's) never pass through Explorer's user32, so they aren't affected.
// The DLL is never unloaded, so the patch stays valid for Explorer's lifetime.

struct CompositionData { DWORD attribute; void* data; ULONG size; };
using SetCompositionFn = BOOL(WINAPI*)(HWND, CompositionData*);
static SetCompositionFn g_ntSetComposition;
static HANDLE g_wantedForHook;   // the Wanted event (set in SetSite)

static bool IsTaskbarWindow(HWND hwnd)
{
    wchar_t name[32];
    if (!GetClassNameW(hwnd, name, 32)) return false;
    return wcscmp(name, L"Shell_TrayWnd") == 0 || wcscmp(name, L"Shell_SecondaryTrayWnd") == 0;
}

static BOOL WINAPI SetCompositionHook(HWND hwnd, CompositionData* data)
{
    const DWORD WCA_ACCENT_POLICY = 19;
    if (data && data->attribute == WCA_ACCENT_POLICY && g_wantedForHook &&
        WaitForSingleObject(g_wantedForHook, 0) == WAIT_OBJECT_0 && IsTaskbarWindow(hwnd))
        return TRUE;   // glass is on: keep MacShell's accent
    return g_ntSetComposition(hwnd, data);
}

static void HookSetComposition()
{
    auto stub = reinterpret_cast<BYTE*>(GetProcAddress(GetModuleHandleW(L"user32.dll"), "SetWindowCompositionAttribute"));
    HMODULE win32u = GetModuleHandleW(L"win32u.dll");
    g_ntSetComposition = win32u
        ? reinterpret_cast<SetCompositionFn>(GetProcAddress(win32u, "NtUserSetWindowCompositionAttribute")) : nullptr;
    if (!stub || !g_ntSetComposition)
    {
        Log(L"accent hook: functions not found, Explorer may reset the blur");
        return;
    }

    // Expected: mov dword ptr [rsp+18h], imm32 (8 bytes); jmp qword ptr [rip+rel32] (6 bytes) -> win32u's function.
    static const BYTE head[] = { 0xC7, 0x44, 0x24, 0x18 };
    bool expected = memcmp(stub, head, sizeof(head)) == 0 && stub[8] == 0x48 && stub[9] == 0xFF && stub[10] == 0x25;
    if (expected)
    {
        auto target = *reinterpret_cast<BYTE**>(stub + 15 + *reinterpret_cast<INT32*>(stub + 11));
        expected = target == reinterpret_cast<BYTE*>(g_ntSetComposition);
    }
    if (!expected)
    {
        Log(L"accent hook: SetWindowCompositionAttribute looks different, not patched (Explorer may reset the blur)");
        return;
    }

    BYTE patch[12] = { 0x48, 0xB8 };   // mov rax, imm64
    auto hook = reinterpret_cast<UINT64>(&SetCompositionHook);
    memcpy(patch + 2, &hook, 8);
    patch[10] = 0xFF; patch[11] = 0xE0;   // jmp rax
    DWORD old;
    if (!VirtualProtect(stub, sizeof(patch), PAGE_EXECUTE_READWRITE, &old))
    {
        Log(L"accent hook: VirtualProtect failed (%lu)", GetLastError());
        return;
    }
    memcpy(stub, patch, sizeof(patch));
    VirtualProtect(stub, sizeof(patch), old, &old);
    FlushInstructionCache(GetCurrentProcess(), stub, sizeof(patch));
    Log(L"accent hook installed");
}

static bool Is(BSTR value, const wchar_t* expected) { return value && wcscmp(value, expected) == 0; }

// The root of a taskbar background. Test builds (build.ps1 -Test) also accept an element named
// "TaskbarBackgroundTest", so the whole path can be tried on a test XAML window instead of Explorer.
static bool IsBackgroundRoot(const VisualElement& element)
{
#ifdef GLASS_TEST
    if (Is(element.Name, L"TaskbarBackgroundTest")) return true;
#endif
    return Is(element.Type, L"Taskbar.TaskbarBackground");
}

// A transparent brush (Windows.UI.Xaml.Media.SolidColorBrush, color #00000000). UI thread only.
static ComPtr<Xaml::Media::IBrush> TransparentBrush()
{
    ComPtr<IInspectable> instance;
    if (FAILED(RoActivateInstance(HStringReference(RuntimeClass_Windows_UI_Xaml_Media_SolidColorBrush).Get(), &instance)))
        return nullptr;
    ComPtr<Xaml::Media::ISolidColorBrush> solid;
    ComPtr<Xaml::Media::IBrush> brush;
    if (FAILED(instance.As(&solid)) || FAILED(instance.As(&brush))) return nullptr;
    solid->put_Color(ABI::Windows::UI::Color{ 0, 0, 0, 0 });
    return brush;
}

// One taskbar's BackgroundFill rectangle.
struct Fill
{
    InstanceHandle handle;
    ComPtr<Xaml::Shapes::IShape> shape;
    ComPtr<Xaml::Media::IBrush> original;
    ComPtr<UICore::ICoreDispatcher> dispatcher;
};

// UI thread only.
static void SetGlass(const Fill& fill, bool glass)
{
    if (glass)
    {
        if (auto brush = TransparentBrush()) fill.shape->put_Fill(brush.Get());
    }
    else
    {
        fill.shape->put_Fill(fill.original.Get());
    }
}

class Tap : public RuntimeClass<RuntimeClassFlags<ClassicCom>, IObjectWithSite, IVisualTreeServiceCallback2>
{
    ComPtr<IUnknown> _site;
    ComPtr<IXamlDiagnostics> _diagnostics;
    ComPtr<IVisualTreeService3> _tree;

    SRWLOCK _lock = SRWLOCK_INIT;                     // guards the two members below
    std::unordered_set<InstanceHandle> _background;   // elements inside a Taskbar.TaskbarBackground
    std::vector<Fill> _fills;

    volatile long _seen = 0;   // elements reported so far (logged now and then, to see the walk progress)
    HANDLE _wanted = nullptr, _changed = nullptr, _loaded = nullptr, _wait = nullptr;

    bool Wanted() const { return _wanted && WaitForSingleObject(_wanted, 0) == WAIT_OBJECT_0; }

public:
    // Windows calls this once, on Explorer's UI thread, right after loading the DLL.
    IFACEMETHODIMP SetSite(IUnknown* site) override
    {
        if (!site)
        {
            if (_wait) UnregisterWait(_wait);
            _wait = nullptr;
            _site.Reset();
            return S_OK;
        }
        Log(L"site set, thread %lu", GetCurrentThreadId());
        _site = site;
        HRESULT hr = site->QueryInterface(IID_PPV_ARGS(&_diagnostics));
        if (SUCCEEDED(hr)) hr = _diagnostics.As(&_tree);
        if (FAILED(hr))
        {
            Log(L"no visual tree service (0x%08X)", hr);
            return hr;
        }

        _wanted = CreateEventW(nullptr, TRUE, FALSE, L"Local\\MacShell.TaskbarGlass.Wanted");
        _changed = CreateEventW(nullptr, FALSE, FALSE, L"Local\\MacShell.TaskbarGlass.Changed");
        wchar_t loadedName[80];
        swprintf_s(loadedName, L"Local\\MacShell.TaskbarGlass.Loaded.%lu", GetCurrentProcessId());
        _loaded = CreateEventW(nullptr, TRUE, TRUE, loadedName);

        g_wantedForHook = _wanted;
        if (_wanted) HookSetComposition();

        // MacShell flips the setting: a thread-pool wait (no thread of our own, no polling).
        if (_changed) RegisterWaitForSingleObject(&_wait, _changed, OnChanged, this, INFINITE, WT_EXECUTEDEFAULT);

        // Subscribing to the tree from this (UI) thread deadlocks: Windows walks the tree on the UI thread and waits
        // for the call to return. So subscribe from a short-lived thread.
        AddRef();
        HANDLE thread = CreateThread(nullptr, 0, [](void* p) -> DWORD {
            auto self = static_cast<Tap*>(p);
            Log(L"subscribing to the visual tree");
            HRESULT hr = self->_tree->AdviseVisualTreeChange(self);
            Log(L"loaded, watching the visual tree (0x%08X)", hr);
            self->Release();
            return 0;
        }, this, 0, nullptr);
        if (thread) CloseHandle(thread);
        else Release();
        return S_OK;
    }

    IFACEMETHODIMP GetSite(REFIID riid, void** site) override
    {
        if (!_site) { *site = nullptr; return E_FAIL; }
        return _site.CopyTo(riid, site);
    }

    // Every element added to or removed from Explorer's XAML (first the whole existing tree, then changes).
    // Parents come before their children, so a TaskbarBackground's subtree can be followed down.
    IFACEMETHODIMP OnVisualTreeChange(ParentChildRelation relation, VisualElement element, VisualMutationType mutation) override
    {
        long seen = InterlockedIncrement(&_seen);
        if (seen == 1 || seen % 500 == 0)
            Log(L"element %ld: %s \"%s\" (thread %lu)", seen, element.Type ? element.Type : L"?",
                element.Name ? element.Name : L"", GetCurrentThreadId());
        if (mutation == Add)
        {
            bool inside;
            {
                AcquireSRWLockExclusive(&_lock);
                inside = _background.count(relation.Parent) > 0;
                if (inside || IsBackgroundRoot(element)) _background.insert(element.Handle);
                ReleaseSRWLockExclusive(&_lock);
            }
            if (Is(element.Name, L"BackgroundFill"))
            {
                if (inside) Track(element.Handle);
                else Log(L"skipped a BackgroundFill outside the taskbar background (%s)", element.Type ? element.Type : L"?");
            }
        }
        else
        {
            AcquireSRWLockExclusive(&_lock);
            _background.erase(element.Handle);
            for (size_t i = 0; i < _fills.size(); i++)
            {
                if (_fills[i].handle == element.Handle) { _fills.erase(_fills.begin() + i); break; }
            }
            ReleaseSRWLockExclusive(&_lock);
        }
        return S_OK;
    }

    IFACEMETHODIMP OnElementStateChanged(InstanceHandle, VisualElementState, LPCWSTR) override { return S_OK; }

private:
    // UI thread (called from OnVisualTreeChange).
    void Track(InstanceHandle handle)
    {
        ComPtr<IInspectable> instance;
        Fill fill{ handle };
        ComPtr<Xaml::IDependencyObject> dependency;
        HRESULT hr = _diagnostics->GetIInspectableFromHandle(handle, &instance);
        if (SUCCEEDED(hr)) hr = instance.As(&fill.shape);
        if (SUCCEEDED(hr)) hr = fill.shape->get_Fill(&fill.original);
        if (SUCCEEDED(hr)) hr = instance.As(&dependency);
        if (SUCCEEDED(hr)) hr = dependency->get_Dispatcher(&fill.dispatcher);
        if (FAILED(hr))
        {
            Log(L"found the taskbar background but couldn't use it (0x%08X)", hr);
            return;
        }

        AcquireSRWLockExclusive(&_lock);
        _fills.push_back(fill);
        size_t count = _fills.size();
        ReleaseSRWLockExclusive(&_lock);

        bool glass = Wanted();
        if (glass) SetGlass(fill, true);
        Log(L"taskbar background %zu found, glass %s", count, glass ? L"on" : L"off");
    }

    // Thread pool: MacShell set or reset Wanted. Each change goes to its taskbar's UI thread.
    static void CALLBACK OnChanged(void* context, BOOLEAN)
    {
        auto self = static_cast<Tap*>(context);
        bool glass = self->Wanted();
        Log(L"MacShell asked for glass %s", glass ? L"on" : L"off");

        AcquireSRWLockShared(&self->_lock);
        std::vector<Fill> fills = self->_fills;
        ReleaseSRWLockShared(&self->_lock);

        HRESULT init = CoInitializeEx(nullptr, COINIT_MULTITHREADED);
        for (const Fill& fill : fills)
        {
            // FtmBase makes the callback agile (callable from any thread), which RunAsync requires.
            auto handler = Callback<Implements<RuntimeClassFlags<ClassicCom>, UICore::IDispatchedHandler, FtmBase>>(
                [fill, glass]() -> HRESULT { SetGlass(fill, glass); return S_OK; });
            ComPtr<ABI::Windows::Foundation::IAsyncAction> action;
            if (handler) fill.dispatcher->RunAsync(UICore::CoreDispatcherPriority_Normal, handler.Get(), &action);
        }
        if (SUCCEEDED(init)) CoUninitialize();
        Log(L"glass %s on %zu taskbar(s)", glass ? L"on" : L"off", fills.size());
    }
};

class Factory : public RuntimeClass<RuntimeClassFlags<ClassicCom>, IClassFactory>
{
public:
    IFACEMETHODIMP CreateInstance(IUnknown* outer, REFIID riid, void** object) override
    {
        *object = nullptr;
        if (outer) return CLASS_E_NOAGGREGATION;
        auto tap = Make<Tap>();
        return tap ? tap.CopyTo(riid, object) : E_OUTOFMEMORY;
    }

    IFACEMETHODIMP LockServer(BOOL) override { return S_OK; }
};

// Exported through TaskbarGlass.def (the names are already declared by the Windows headers).
STDAPI DllGetClassObject(REFCLSID clsid, REFIID riid, void** object)
{
    *object = nullptr;
    Log(L"DLL asked for its object");
    if (clsid != CLSID_TaskbarGlassTap) return CLASS_E_CLASSNOTAVAILABLE;
    auto factory = Make<Factory>();
    return factory ? factory.CopyTo(riid, object) : E_OUTOFMEMORY;
}

// Never unloaded: its callbacks stay registered with Explorer for Explorer's lifetime.
STDAPI DllCanUnloadNow() { return S_FALSE; }

BOOL APIENTRY DllMain(HMODULE module, DWORD reason, void*)
{
    if (reason == DLL_PROCESS_ATTACH) DisableThreadLibraryCalls(module);
    return TRUE;
}
