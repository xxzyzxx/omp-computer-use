using System.Runtime.InteropServices;
using PlaywrightWindows.Mcp.Core;

namespace PlaywrightWindows.Mcp.Safety;

/// <summary>
/// Low-level keyboard and mouse hooks that detect the user's input and the kill chord. An event is this
/// server's own only when Windows flags it injected AND it carries <see cref="Injector.Signature"/>;
/// everything else, including injected input from other software, is the user: the gate pauses actions
/// while the user is active, and the user's key events drive the kill-chord detector.
///
/// Hooks are installed on the UI thread; callbacks stay allocation-free, lock-free and fast (Windows removes
/// slow low-level hooks, and SendInput on a tool thread waits for them), then always call the next hook.
/// Because Windows removes a slow hook without telling anyone, a timer compares the session's last-input
/// time with the last event the hooks saw and reinstalls them when the hooks have gone blind.
/// </summary>
public sealed class InputMonitor : IDisposable
{
    private const int WatchdogMs = 5000, BlindMs = 2000, ReinstallEveryMs = 30000;
    private const int VK_SHIFT = 0x10, VK_CONTROL = 0x11, VK_MENU = 0x12, VK_LWIN = 0x5B, VK_RWIN = 0x5C;

    private readonly UiThread _ui;
    private readonly SafetyState _state;
    private readonly int _deadZonePx;
    private readonly Native.HookProc _keyboardProc;
    private readonly Native.HookProc _mouseProc;
    private readonly KillChordDetector? _chord;
    private readonly Action? _onKillChord;
    private readonly System.Threading.Timer _watchdog;
    private IntPtr _keyboardHook;
    private IntPtr _mouseHook;
    private int _lastX;
    private int _lastY;
    private bool _hasLastMove;
    private int _lastEventTick;
    private long _lastReinstallTick = long.MinValue;
    private int _reinstalls;
    private volatile bool _disposed;

    public InputMonitor(UiThread ui, SafetyState state, ServerConfig config, KillSwitch? killSwitch = null)
    {
        _ui = ui;
        _state = state;
        _deadZonePx = config.UserInputMouseDeadZonePx;
        _chord = killSwitch?.CreateDetector();
        _onKillChord = killSwitch != null ? new Action(killSwitch.FireFromHook) : null;
        // Keep the delegates in fields: the hooks hold raw function pointers to them.
        _keyboardProc = KeyboardHookProc;
        _mouseProc = MouseHookProc;
        ui.Invoke(Install);
        _watchdog = new System.Threading.Timer(_ =>
        {
            if (_disposed) return;
            try { _ui.Post(CheckHooks); }
            catch { /* UI thread is shutting down */ }
        }, null, WatchdogMs, WatchdogMs);
    }

    /// <summary>True when both low-level hooks are installed.</summary>
    public bool Active => _keyboardHook != IntPtr.Zero && _mouseHook != IntPtr.Zero;

    /// <summary>True when the keyboard hook is installed and watching for the kill chord.</summary>
    public bool KillChordActive => _chord != null && _keyboardHook != IntPtr.Zero;

    /// <summary>Hook-path status for windows_status and the audit log.</summary>
    public string KillChordStatus =>
        _chord == null ? "disabled: killSwitchHotkey is not a valid chord"
        : _keyboardHook == IntPtr.Zero ? "unavailable: the keyboard hook is not installed"
        : "active";

    /// <summary>How often the watchdog had to reinstall hooks that Windows had dropped.</summary>
    public int Reinstalls => Volatile.Read(ref _reinstalls);

    /// <summary>UI thread only.</summary>
    private void Install()
    {
        var module = Native.GetModuleHandleW(null);
        _keyboardHook = Native.SetWindowsHookExW(Native.WH_KEYBOARD_LL, _keyboardProc, module, 0);
        if (_keyboardHook == IntPtr.Zero)
        {
            Console.Error.WriteLine($"input monitor: WH_KEYBOARD_LL failed (error {Marshal.GetLastWin32Error()}); user-activity detection and the kill chord are degraded.");
        }
        _mouseHook = Native.SetWindowsHookExW(Native.WH_MOUSE_LL, _mouseProc, module, 0);
        if (_mouseHook == IntPtr.Zero)
        {
            Console.Error.WriteLine($"input monitor: WH_MOUSE_LL failed (error {Marshal.GetLastWin32Error()}); user-activity detection is degraded.");
        }
        Volatile.Write(ref _lastEventTick, Environment.TickCount);
    }

    /// <summary>UI thread only.</summary>
    private void Uninstall()
    {
        var (kb, ms) = (_keyboardHook, _mouseHook);
        _keyboardHook = IntPtr.Zero;
        _mouseHook = IntPtr.Zero;
        if (kb != IntPtr.Zero) Native.UnhookWindowsHookEx(kb);
        if (ms != IntPtr.Zero) Native.UnhookWindowsHookEx(ms);
    }

    /// <summary>
    /// UI thread. The session saw input that the hooks did not: either Windows dropped them, or the input
    /// went somewhere hooks cannot follow (an elevated window, the lock screen). Reinstalling is harmless in
    /// the second case and the only cure in the first.
    /// </summary>
    private void CheckHooks()
    {
        if (_disposed) return;
        var info = new Native.LASTINPUTINFO { cbSize = (uint)Marshal.SizeOf<Native.LASTINPUTINFO>() };
        if (!Native.GetLastInputInfo(ref info)) return;
        var blindFor = unchecked((int)(info.dwTime - (uint)Volatile.Read(ref _lastEventTick)));
        if (blindFor <= BlindMs) return;
        var now = Environment.TickCount64;
        if (_lastReinstallTick != long.MinValue && now - _lastReinstallTick < ReinstallEveryMs) return;
        _lastReinstallTick = now;
        Uninstall();
        Install();
        Interlocked.Increment(ref _reinstalls);
    }

    private IntPtr KeyboardHookProc(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0)
        {
            Volatile.Write(ref _lastEventTick, Environment.TickCount);
            var msg = (uint)wParam.ToInt64();
            if (msg is Native.WM_KEYDOWN or Native.WM_KEYUP or Native.WM_SYSKEYDOWN or Native.WM_SYSKEYUP)
            {
                var info = Marshal.PtrToStructure<Native.KBDLLHOOKSTRUCT>(lParam);
                if (!Injector.IsOurs((info.flags & Native.LLKHF_INJECTED) != 0, info.dwExtraInfo))
                {
                    _state.NoteUserInput("keyboard");
                    if (_chord != null)
                    {
                        var down = msg is Native.WM_KEYDOWN or Native.WM_SYSKEYDOWN;
                        var os = down && _chord.IsChordKey(info.vkCode) ? OsModifiers() : 0u;
                        if (_chord.OnKey(info.vkCode, down, os)) _onKillChord?.Invoke();
                    }
                }
            }
        }
        return Native.CallNextHookEx(_keyboardHook, nCode, wParam, lParam);
    }

    private static uint OsModifiers()
    {
        static bool Down(int vk) => (Native.GetAsyncKeyState(vk) & 0x8000) != 0;
        uint mods = 0;
        if (Down(VK_CONTROL)) mods |= Native.MOD_CONTROL;
        if (Down(VK_MENU)) mods |= Native.MOD_ALT;
        if (Down(VK_SHIFT)) mods |= Native.MOD_SHIFT;
        if (Down(VK_LWIN) || Down(VK_RWIN)) mods |= Native.MOD_WIN;
        return mods;
    }

    private IntPtr MouseHookProc(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0)
        {
            Volatile.Write(ref _lastEventTick, Environment.TickCount);
            var info = Marshal.PtrToStructure<Native.MSLLHOOKSTRUCT>(lParam);
            var msg = (uint)wParam.ToInt64();
            if (Injector.IsOurs((info.flags & Native.LLMHF_INJECTED) != 0, info.dwExtraInfo))
            {
                // Our own move: remember where it left the pointer so the dead zone measures the user's
                // next movement from there, not from where the pointer was before we moved it.
                Track(info);
            }
            else if (msg == Native.WM_MOUSEMOVE)
            {
                if (Environment.TickCount64 < GameInput.MouseMoveYieldSuppressedUntil)
                {
                    // A game input sequence is running against a cursor-grabbing game: its own
                    // re-centring must not read as user activity. Buttons and keys still count.
                    Track(info);
                }
                else if (!_hasLastMove ||
                    Math.Abs(info.pt.X - _lastX) >= _deadZonePx ||
                    Math.Abs(info.pt.Y - _lastY) >= _deadZonePx)
                {
                    Track(info);
                    _state.NoteUserInput("mouse");
                }
            }
            else
            {
                Track(info);
                _state.NoteUserInput("mouse"); // buttons and wheel always count
            }
        }
        return Native.CallNextHookEx(_mouseHook, nCode, wParam, lParam);
    }

    private void Track(in Native.MSLLHOOKSTRUCT info)
    {
        _lastX = info.pt.X;
        _lastY = info.pt.Y;
        _hasLastMove = true;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _watchdog.Dispose();
        if (_keyboardHook == IntPtr.Zero && _mouseHook == IntPtr.Zero) return;
        try
        {
            _ui.Invoke(Uninstall);
        }
        catch (ObjectDisposedException)
        {
            // UI thread already gone; the hooks die with the process.
        }
    }
}
