using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.ExceptionServices;

namespace ClassIsland.AISmartClass.Services.Assistant;

/// <summary>Message-only Win32 window. Polls release of the talk chord only while it is held.</summary>
internal sealed class WindowsAssistantHotkeys(Action<AssistantShortcut> pressed, Action talkReleased,
    IReadOnlyList<AssistantHotkeyBinding>? bindings = null) : IDisposable
{
    private const uint WmHotkey = 0x0312, WmTimer = 0x0113, WmClose = 0x0010, WmDestroy = 0x0002;
    private const uint WmApplyBindings = 0x8001;
    private const uint NoRepeat = 0x4000;
    private readonly object _changeGate = new();
    private readonly TaskCompletionSource<string[]> _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Thread? _thread;
    private nint _window;
    private int _disposed;
    private AssistantHotkeyBinding? _heldTalk;
    private Dictionary<int, AssistantHotkeyBinding> _registered = [];
    private BindingChange? _change;
    private int _nextId;

    private sealed class BindingChange(IReadOnlyList<AssistantHotkeyBinding> bindings, Action save)
    {
        internal IReadOnlyList<AssistantHotkeyBinding> Bindings { get; } = bindings;
        internal Action Save { get; } = save;
        internal string[]? Conflicts { get; set; }
        internal ExceptionDispatchInfo? Error { get; set; }
    }

    public Task<string[]> StartAsync()
    {
        if (_thread != null) return _ready.Task;
        _thread = new Thread(Run) { IsBackground = true, Name = "AIIsland assistant shortcuts" };
        _thread.Start();
        return _ready.Task;
    }

    internal Task<string[]> ApplyAsync(IReadOnlyList<AssistantHotkeyBinding> updated, Action save) => Task.Run(() =>
    {
        lock (_changeGate)
        {
            var window = Volatile.Read(ref _window);
            ObjectDisposedException.ThrowIf(window == 0 || Volatile.Read(ref _disposed) != 0, this);
            var request = new BindingChange(updated, save);
            Volatile.Write(ref _change, request);
            try
            {
                SendMessage(window, WmApplyBindings, 0, 0);
                request.Error?.Throw();
                return request.Conflicts ?? throw new InvalidOperationException("全局快捷键服务不可用。");
            }
            finally { Volatile.Write(ref _change, null); }
        }
    });

    private void Run()
    {
        var className = "AIIsland.Assistant." + Guid.NewGuid().ToString("N");
        nint instance = 0;
        // Keep the delegate alive until after the native window has been destroyed.
        WndProc procedure = WindowProcedure;
        ushort atom = 0;
        try
        {
            instance = GetModuleHandle(null);
            var windowClass = new WindowClass { Procedure = procedure, Instance = instance, ClassName = className };
            atom = RegisterClass(ref windowClass);
            if (atom == 0) throw new Win32Exception(Marshal.GetLastWin32Error());
            _window = CreateWindowEx(0, className, "", 0, 0, 0, 0, 0, new nint(-3), 0, instance, 0);
            if (_window == 0) throw new Win32Exception(Marshal.GetLastWin32Error());
            if (Volatile.Read(ref _disposed) != 0) { _ready.TrySetCanceled(); return; }
            var errors = new List<string>();
            foreach (var binding in bindings ?? AssistantHotkeySettings.Defaults)
            {
                var id = NextId(_registered);
                if (Register(id, binding)) _registered.Add(id, binding);
                else errors.Add(binding.Label);
            }
            _ready.TrySetResult(errors.ToArray());
            int result;
            while ((result = GetMessage(out var message, 0, 0, 0)) > 0)
            {
                TranslateMessage(ref message);
                DispatchMessage(ref message);
            }
            if (result < 0) throw new Win32Exception(Marshal.GetLastWin32Error());
        }
        catch (Exception ex)
        {
            _ready.TrySetException(ex);
            Logger.Info($"助手快捷键初始化/消息循环失败: {ex.GetType().Name}");
        }
        finally
        {
            foreach (var id in _registered.Keys) UnregisterHotKey(_window, id);
            _registered.Clear();
            if (_window != 0) { DestroyWindow(_window); _window = 0; }
            if (atom != 0) UnregisterClass(className, instance);
            GC.KeepAlive(procedure);
        }
    }

    private bool Register(int id, AssistantHotkeyBinding binding) => RegisterHotKey(_window, id, NoRepeat | (uint)binding.Modifiers, (uint)binding.Key);

    private int NextId(Dictionary<int, AssistantHotkeyBinding> pending)
    {
        do { _nextId = _nextId == 0xBFFF ? 1 : _nextId + 1; }
        while (_registered.ContainsKey(_nextId) || pending.ContainsKey(_nextId));
        return _nextId;
    }

    private void ApplyBindings(BindingChange request)
    {
        var current = _registered.ToDictionary(pair => (pair.Value.Key, pair.Value.Modifiers), pair => pair.Key);
        var next = new Dictionary<int, AssistantHotkeyBinding>();
        var added = new List<int>();
        var conflicts = new List<string>();
        try
        {
            // Existing physical chords can be reassigned without unregistering them. Reserve new chords first.
            foreach (var binding in request.Bindings)
            {
                if (current.TryGetValue((binding.Key, binding.Modifiers), out var id)) next.Add(id, binding);
                else
                {
                    id = NextId(next);
                    if (Register(id, binding)) { added.Add(id); next.Add(id, binding); }
                    else conflicts.Add(binding.Label);
                }
            }
            request.Conflicts = conflicts.ToArray();
            if (conflicts.Count != 0) return;

            request.Save();
            foreach (var id in _registered.Keys.Where(id => !next.ContainsKey(id))) UnregisterHotKey(_window, id);
            _registered = next;
            added.Clear();
        }
        catch (Exception ex) { request.Error = ExceptionDispatchInfo.Capture(ex); }
        finally { foreach (var id in added) UnregisterHotKey(_window, id); }
    }

    private nint WindowProcedure(nint hwnd, uint message, nuint wParam, nint lParam)
    {
        // No exceptions may cross the unmanaged window-procedure boundary.
        try
        {
            if (message == WmApplyBindings && Volatile.Read(ref _change) is { } request)
            { ApplyBindings(request); return 0; }
            if (message == WmHotkey && _registered.TryGetValue((int)wParam, out var binding))
            {
                var chord = unchecked((uint)lParam);
                if ((chord >> 16) != binding.Key || (chord & 15) != (uint)binding.Modifiers) return 0;
                var shortcut = binding.Shortcut;
                if (shortcut != AssistantShortcut.Talk) pressed(shortcut);
                else if (_heldTalk == null)
                {
                    if (SetTimer(hwnd, 1, 25, 0) == 0) return 0;
                    _heldTalk = binding;
                    pressed(shortcut);
                    CheckTalkReleased(hwnd);
                }
                return 0;
            }
            if (message == WmTimer) { CheckTalkReleased(hwnd); return 0; }
            if (message == WmClose) { PostQuitMessage(0); return 0; }
            if (message == WmDestroy)
            {
                KillTimer(hwnd, 1);
                if (_heldTalk != null) { _heldTalk = null; talkReleased(); }
                PostQuitMessage(0);
                return 0;
            }
        }
        catch (Exception ex) { Logger.Info($"助手快捷键回调失败: {ex.GetType().Name}"); }
        return DefWindowProc(hwnd, message, wParam, lParam);
    }

    private void CheckTalkReleased(nint hwnd)
    {
        if (_heldTalk is not { } binding) return;
        var modifiers = binding.Modifiers;
        if (IsDown(binding.Key) &&
            (!modifiers.HasFlag(HotkeyModifiers.Ctrl) || IsDown(0x11)) &&
            (!modifiers.HasFlag(HotkeyModifiers.Alt) || IsDown(0x12)) &&
            (!modifiers.HasFlag(HotkeyModifiers.Shift) || IsDown(0x10)) &&
            (!modifiers.HasFlag(HotkeyModifiers.Win) || IsDown(0x5B) || IsDown(0x5C))) return;
        _heldTalk = null;
        KillTimer(hwnd, 1);
        talkReleased();
    }

    private static bool IsDown(int key) => (GetAsyncKeyState(key) & 0x8000) != 0;

    public void Dispose()
    {
        Interlocked.Exchange(ref _disposed, 1);
        var window = Volatile.Read(ref _window);
        if (window != 0) PostMessage(window, WmClose, 0, 0);
        if (_thread != null && _thread != Thread.CurrentThread) _thread.Join(TimeSpan.FromSeconds(2));
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate nint WndProc(nint hwnd, uint message, nuint wParam, nint lParam);
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WindowClass
    {
        public uint Style;
        public WndProc Procedure;
        public int ClassExtra, WindowExtra;
        public nint Instance, Icon, Cursor, Background;
        public string? MenuName;
        public string ClassName;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct Message
    {
        public nint Window;
        public uint Id;
        public nuint WParam;
        public nint LParam;
        public uint Time;
        public int X, Y;
        public uint Private;
    }
    [DllImport("user32.dll", EntryPoint = "RegisterClassW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ushort RegisterClass(ref WindowClass value);
    [DllImport("user32.dll", EntryPoint = "UnregisterClassW", CharSet = CharSet.Unicode)]
    private static extern bool UnregisterClass(string name, nint instance);
    [DllImport("kernel32.dll", EntryPoint = "GetModuleHandleW", CharSet = CharSet.Unicode)]
    private static extern nint GetModuleHandle(string? name);
    [DllImport("user32.dll", EntryPoint = "CreateWindowExW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CreateWindowEx(uint exStyle, string className, string title, uint style,
        int x, int y, int width, int height, nint parent, nint menu, nint instance, nint parameter);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(nint window, int id, uint modifiers, uint key);
    [DllImport("user32.dll")]
    private static extern bool UnregisterHotKey(nint window, int id);
    [DllImport("user32.dll", EntryPoint = "GetMessageW", SetLastError = true)]
    private static extern int GetMessage(out Message message, nint window, uint min, uint max);
    [DllImport("user32.dll")]
    private static extern bool TranslateMessage(ref Message message);
    [DllImport("user32.dll", EntryPoint = "DispatchMessageW")]
    private static extern nint DispatchMessage(ref Message message);
    [DllImport("user32.dll", EntryPoint = "DefWindowProcW")]
    private static extern nint DefWindowProc(nint window, uint message, nuint wParam, nint lParam);
    [DllImport("user32.dll", EntryPoint = "PostMessageW")]
    private static extern bool PostMessage(nint window, uint message, nuint wParam, nint lParam);
    [DllImport("user32.dll", EntryPoint = "SendMessageW")]
    private static extern nint SendMessage(nint window, uint message, nuint wParam, nint lParam);
    [DllImport("user32.dll")]
    private static extern bool DestroyWindow(nint window);
    [DllImport("user32.dll")]
    private static extern void PostQuitMessage(int exitCode);
    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int key);
    [DllImport("user32.dll")]
    private static extern nuint SetTimer(nint window, nuint id, uint milliseconds, nint procedure);
    [DllImport("user32.dll")]
    private static extern bool KillTimer(nint window, nuint id);
}
