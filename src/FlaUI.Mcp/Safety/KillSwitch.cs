using PlaywrightWindows.Mcp.Core;

namespace PlaywrightWindows.Mcp.Safety;

/// <summary>
/// Global kill switch with two trigger paths that both end in <paramref name="onFire"/> on the thread pool:
///
/// 1. The keyboard hook (<see cref="InputMonitor"/>) feeds the user's key events to a <see cref="KillChordDetector"/>
///    and calls <see cref="FireFromHook"/>. A hook is not exclusive, so every running server instance reacts.
/// 2. RegisterHotKey on the pump window. Only one process system-wide can own a hotkey, so a second server
///    instance cannot register it; it stays as a secondary path because a registered hotkey also fires while
///    an elevated window has the keyboard, where a non-elevated low-level hook sees nothing.
///
/// One press reaches both paths within the same pump cycle; the debounce turns that into a single fire. The
/// gate's kill-switch path never runs on the UI message pump.
/// </summary>
public sealed class KillSwitch : IDisposable
{
    private const int HotkeyId = 0x5E1F; // arbitrary but unique within the pump window
    private const int BreakHotkeyId = 0x5E20;
    private const long DebounceMs = 300;

    private readonly UiThread? _ui;
    private readonly Action _onFire;
    private readonly uint _mods;
    private readonly uint _vk;
    private readonly bool _parsed;
    private long _lastFireTicks = long.MinValue;
    private int _fireCount;
    private bool _registered;
    private bool _breakRegistered;
    private bool _disposed;

    public KillSwitch(UiThread ui, string hotkey, Action onFire)
    {
        _ui = ui;
        _onFire = onFire;

        uint mods, vk;
        try
        {
            (mods, vk) = HotkeyParser.Parse(hotkey);
        }
        catch (ArgumentException ex)
        {
            Console.Error.WriteLine($"kill switch disabled: {ex.Message}");
            return;
        }
        _mods = mods;
        _vk = vk;
        _parsed = true;

        ui.MessageReceived += OnMessage;
        (_registered, _breakRegistered) = ui.Invoke(() =>
        {
            var ok = Native.RegisterHotKey(ui.Handle, HotkeyId, _mods, _vk);
            if (!ok)
            {
                var err = new System.ComponentModel.Win32Exception(System.Runtime.InteropServices.Marshal.GetLastWin32Error()).Message;
                Console.Error.WriteLine(
                    $"kill switch: RegisterHotKey failed for \"{hotkey}\" ({err}). Another process, usually another " +
                    "instance of this server, owns the hotkey; the keyboard-hook path still handles the chord.");
            }
            // With Ctrl held, the Pause and ScrollLock keys report as Break (VK_CANCEL), so a hotkey on the
            // plain key never sees the physical chord. Register the Break form as well.
            var alias = KillChordDetector.HasBreakAlias(_mods, _vk)
                && Native.RegisterHotKey(ui.Handle, BreakHotkeyId, _mods, KillChordDetector.VK_CANCEL);
            return (ok, alias);
        });
        if (!_registered && !_breakRegistered)
        {
            ui.MessageReceived -= OnMessage;
        }
    }

    /// <summary>Hook-only kill switch without a hotkey registration (unit tests).</summary>
    internal KillSwitch(Action onFire)
    {
        _onFire = onFire;
    }

    /// <summary>True when the hotkey is registered with the system.</summary>
    public bool Registered => _registered;

    /// <summary>How many times the kill switch has fired (after de-duplication).</summary>
    public int FireCount => Volatile.Read(ref _fireCount);

    /// <summary>Matcher for the keyboard-hook path; null when the configured hotkey could not be parsed.</summary>
    public KillChordDetector? CreateDetector() => _parsed ? new KillChordDetector(_mods, _vk) : null;

    /// <summary>Programmatic fire path; runs the same logic as the hotkey message.</summary>
    public void Trigger() => Fire();

    /// <summary>Called from the low-level keyboard hook when the user pressed the chord.</summary>
    public void FireFromHook() => Fire();

    private void OnMessage(Message m)
    {
        if (m.Msg != (int)Native.WM_HOTKEY) return;
        var id = m.WParam.ToInt64();
        if (id != HotkeyId && id != BreakHotkeyId) return;
        Fire();
    }

    private void Fire()
    {
        var now = Environment.TickCount64;
        var last = Interlocked.Read(ref _lastFireTicks);
        if (last != long.MinValue && now - last < DebounceMs) return;
        if (Interlocked.CompareExchange(ref _lastFireTicks, now, last) != last) return;
        Interlocked.Increment(ref _fireCount);
        // Never run safety logic on the message pump: it must stay responsive.
        ThreadPool.QueueUserWorkItem(_ =>
        {
            try
            {
                _onFire();
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"kill switch handler failed: {ex.Message}");
            }
        });
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_ui == null || (!_registered && !_breakRegistered)) return;
        try
        {
            _ui.Invoke(() =>
            {
                if (_registered) Native.UnregisterHotKey(_ui.Handle, HotkeyId);
                if (_breakRegistered) Native.UnregisterHotKey(_ui.Handle, BreakHotkeyId);
            });
        }
        catch (ObjectDisposedException)
        {
            // UI thread already gone; the hotkey dies with the process.
        }
        _ui.MessageReceived -= OnMessage;
    }
}

/// <summary>
/// Recognises the kill chord from key events, with no OS calls of its own. The keyboard hook feeds it only
/// the user's events (physical keys and unsigned injected ones, never this server's own input), so the
/// modifier state it tracks is the user's.
///
/// The chord fires when its key goes down while every required modifier is held. Extra modifiers do not
/// prevent it: a modifier whose key-up was missed (the lock screen and the secure desktop swallow them) must
/// never be able to disable the kill switch.
/// </summary>
public sealed class KillChordDetector
{
    public const uint VK_CANCEL = 0x03, VK_PAUSE = 0x13, VK_SCROLL = 0x91;

    public const uint ModifierMask = Native.MOD_ALT | Native.MOD_CONTROL | Native.MOD_SHIFT | Native.MOD_WIN;

    /// <summary>Every virtual key that is a modifier, generic and left/right forms, with its MOD_ class.</summary>
    private static readonly (uint Vk, uint Mod)[] ModifierKeys =
    {
        (0x10, Native.MOD_SHIFT), (0xA0, Native.MOD_SHIFT), (0xA1, Native.MOD_SHIFT),
        (0x11, Native.MOD_CONTROL), (0xA2, Native.MOD_CONTROL), (0xA3, Native.MOD_CONTROL),
        (0x12, Native.MOD_ALT), (0xA4, Native.MOD_ALT), (0xA5, Native.MOD_ALT),
        (0x5B, Native.MOD_WIN), (0x5C, Native.MOD_WIN)
    };

    private readonly uint _mods;
    private readonly uint _vk;
    private readonly bool _breakAlias;
    private uint _downKeys; // bit i: ModifierKeys[i] is down
    private bool _keyDown;

    public KillChordDetector(uint modifiers, uint virtualKey)
    {
        _mods = modifiers & ModifierMask;
        _vk = virtualKey;
        _breakAlias = HasBreakAlias(_mods, virtualKey);
    }

    /// <summary>
    /// While Ctrl is down the keyboard sends the Break code for both Pause and ScrollLock, which Windows
    /// reports as VK_CANCEL: a chord like ctrl+alt+pause arrives as Ctrl+Alt+VK_CANCEL.
    /// </summary>
    public static bool HasBreakAlias(uint modifiers, uint virtualKey)
        => (modifiers & Native.MOD_CONTROL) != 0 && virtualKey is VK_PAUSE or VK_SCROLL;

    /// <summary>MOD_ flag of a modifier virtual key (generic, left or right form); 0 for every other key.</summary>
    public static uint ModifierOf(uint vk)
    {
        foreach (var (key, mod) in ModifierKeys)
        {
            if (key == vk) return mod;
        }
        return 0;
    }

    /// <summary>True for the chord's own key (or its Break form).</summary>
    public bool IsChordKey(uint vk) => vk == _vk || (_breakAlias && vk == VK_CANCEL);

    /// <summary>MOD_ flags of the modifiers the user currently holds, as tracked from the events fed in.</summary>
    public uint HeldModifiers
    {
        get
        {
            uint mods = 0;
            for (var i = 0; i < ModifierKeys.Length; i++)
            {
                if ((_downKeys & (1u << i)) != 0) mods |= ModifierKeys[i].Mod;
            }
            return mods;
        }
    }

    /// <summary>
    /// Feeds one key event. Returns true once per press of the chord key while the required modifiers are
    /// held; auto-repeat of a held key does not fire again. <paramref name="osModifiers"/> are MOD_ flags the
    /// caller read from the OS at this moment: they count as held too, which covers a modifier whose
    /// key-down happened before the hook existed.
    /// </summary>
    public bool OnKey(uint vk, bool down, uint osModifiers = 0)
    {
        for (var i = 0; i < ModifierKeys.Length; i++)
        {
            if (ModifierKeys[i].Vk != vk) continue;
            if (down) _downKeys |= 1u << i;
            else _downKeys &= ~(1u << i);
            return false;
        }
        if (!IsChordKey(vk)) return false;
        if (!down)
        {
            _keyDown = false;
            return false;
        }
        if (_keyDown) return false;
        _keyDown = true;
        return ((HeldModifiers | osModifiers) & _mods) == _mods;
    }
}
