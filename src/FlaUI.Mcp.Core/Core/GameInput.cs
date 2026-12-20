using System.Runtime.InteropServices;

namespace PlaywrightWindows.Mcp.Core;

/// <summary>
/// Hardware-level input for game windows: scan-code keyboard events, relative mouse motion (what Raw Input
/// and mouse-look cameras read), mouse buttons and the wheel, all through <see cref="Injector.Send"/> (so
/// every event carries the server's signature). It is separate from the virtual-key path used for ordinary
/// applications and is only reached through windows_game_input.
///
/// Everything pressed here is tracked so the kill switch, a tool timeout and the watchdog can release it, and
/// reported to the <see cref="InputWatchdog"/> process, which releases it when the server dies holding it.
/// The watchdog releases held input (and stops a state's movement) when the guarded game window stops being the
/// foreground window or when input has been held longer than <see cref="MaxHeldMs"/>, so a crashed or closed game can
/// never leave a key stuck down in whatever window comes next.
///
/// <see cref="State"/> applies windows_game_input <c>state</c> calls on the same held set and lock: whatever releases
/// all game input here also ends the state and its dead-man limit.
/// </summary>
public static class GameInput
{
    public const int MaxHeldMs = 60000;

    private const uint INPUT_MOUSE = Native.INPUT_MOUSE, INPUT_KEYBOARD = Native.INPUT_KEYBOARD;
    private const uint KEYEVENTF_EXTENDEDKEY = Native.KEYEVENTF_EXTENDEDKEY, KEYEVENTF_KEYUP = Native.KEYEVENTF_KEYUP,
        KEYEVENTF_UNICODE = Native.KEYEVENTF_UNICODE, KEYEVENTF_SCANCODE = Native.KEYEVENTF_SCANCODE;
    private const uint MOUSEEVENTF_MOVE = Native.MOUSEEVENTF_MOVE, MOUSEEVENTF_LEFTDOWN = Native.MOUSEEVENTF_LEFTDOWN,
        MOUSEEVENTF_LEFTUP = Native.MOUSEEVENTF_LEFTUP, MOUSEEVENTF_RIGHTDOWN = Native.MOUSEEVENTF_RIGHTDOWN,
        MOUSEEVENTF_RIGHTUP = Native.MOUSEEVENTF_RIGHTUP, MOUSEEVENTF_MIDDLEDOWN = Native.MOUSEEVENTF_MIDDLEDOWN,
        MOUSEEVENTF_MIDDLEUP = Native.MOUSEEVENTF_MIDDLEUP, MOUSEEVENTF_WHEEL = Native.MOUSEEVENTF_WHEEL;
    private const int WHEEL_DELTA = Native.WHEEL_DELTA;

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern IntPtr GetAncestor(IntPtr hwnd, uint gaFlags);

    private static readonly object Lock = new();
    private static readonly Dictionary<ScanKey, string> HeldKeys = new();
    private static readonly HashSet<GameButton> HeldButtons = new();
    private static IntPtr _guardedWindow;
    private static long _heldSince;
    private static long _mouseMoveYieldSuppressedUntil;
    private static System.Threading.Timer? _watchdog;

    /// <summary>The desired-state applier of windows_game_input <c>state</c>, on the system clock.</summary>
    public static GameInputState State { get; } = new(new Sink(), TimeProvider.System);

    /// <summary>The state applier's view of this class: the same lock, held set and injection.</summary>
    private sealed class Sink : IGameInputSink
    {
        public object SyncRoot => Lock;
        public IReadOnlyCollection<ScanKey> HeldKeys => GameInput.HeldKeys.Keys;
        public IReadOnlyCollection<GameButton> HeldButtons => GameInput.HeldButtons;
        public void KeyDown(ScanKey key) => GameInput.KeyDown(key);
        public void KeyUp(ScanKey key) => GameInput.KeyUp(key);
        public void ButtonDown(GameButton button) => GameInput.ButtonDown(button);
        public void ButtonUp(GameButton button) => GameInput.ButtonUp(button);
        public void MoveRelative(int dx, int dy) => GameInput.MoveRelative(dx, dy);
        public void ReleaseAll() => ReleaseAllLocked();
        public void Renew() => _heldSince = Environment.TickCount64;
    }

    /// <summary>
    /// Until this tick (Environment.TickCount64) the user-activity detector ignores mouse movement. Read from
    /// the low-level mouse hook, so it is a plain volatile read.
    /// </summary>
    public static long MouseMoveYieldSuppressedUntil => Volatile.Read(ref _mouseMoveYieldSuppressedUntil);

    public static void SuppressMouseMoveYield(int ms)
    {
        var until = Environment.TickCount64 + ms;
        if (until > Volatile.Read(ref _mouseMoveYieldSuppressedUntil))
        {
            Volatile.Write(ref _mouseMoveYieldSuppressedUntil, until);
        }
    }

    /// <summary>Names the game window whose foreground state keeps held input alive.</summary>
    public static void Guard(IntPtr gameWindow)
    {
        lock (Lock)
        {
            _guardedWindow = gameWindow;
            _watchdog ??= new System.Threading.Timer(_ => Watchdog(), null, 250, 250);
        }
    }

    public static void KeyDown(ScanKey key, CancellationToken cancel = default)
    {
        lock (Lock)
        {
            cancel.ThrowIfCancellationRequested();
            State.CancelTapLocked(key);
            NoteHeld();
            if (HeldKeys.TryAdd(key, key.Name)) ReportLocked();
            Send(KeyInput(key, up: false));
        }
    }

    public static void KeyUp(ScanKey key)
    {
        lock (Lock)
        {
            // Always send the up event: releasing a key that is not down is harmless, and it lets the model
            // clear a key that the game still believes is held.
            State.CancelTapLocked(key);
            Send(KeyInput(key, up: true));
            if (HeldKeys.Remove(key)) ReportLocked();
        }
    }

    public static void ButtonDown(GameButton button, CancellationToken cancel = default)
    {
        lock (Lock)
        {
            cancel.ThrowIfCancellationRequested();
            State.CancelTapLocked(button);
            NoteHeld();
            if (HeldButtons.Add(button)) ReportLocked();
            Send(MouseInput(ButtonFlag(button, down: true)));
        }
    }

    public static void ButtonUp(GameButton button)
    {
        lock (Lock)
        {
            State.CancelTapLocked(button);
            Send(MouseInput(ButtonFlag(button, down: false)));
            if (HeldButtons.Remove(button)) ReportLocked();
        }
    }

    /// <summary>Relative mouse motion in mouse counts. This is what Raw Input and mouse-look cameras consume.</summary>
    public static void MoveRelative(int dx, int dy)
    {
        if (dx == 0 && dy == 0) return;
        Send(MouseInput(MOUSEEVENTF_MOVE, dx, dy));
    }

    /// <summary>
    /// One wheel notch; up scrolls away from the user. Always a single WHEEL_DELTA: games such as Minecraft
    /// treat each wheel event as one step whatever its size, so several notches are several events.
    /// </summary>
    public static void ScrollNotch(bool up)
    {
        Send(MouseInput(MOUSEEVENTF_WHEEL, 0, 0, unchecked((uint)(up ? WHEEL_DELTA : -WHEEL_DELTA))));
    }

    /// <summary>Types one UTF-16 code unit as a Unicode packet (chat boxes, text fields inside the game).</summary>
    public static void TypeChar(char c)
    {
        Send(
            new Native.INPUT { type = INPUT_KEYBOARD, U = new Native.InputUnion { ki = new Native.KEYBDINPUT { wScan = c, dwFlags = KEYEVENTF_UNICODE } } },
            new Native.INPUT { type = INPUT_KEYBOARD, U = new Native.InputUnion { ki = new Native.KEYBDINPUT { wScan = c, dwFlags = KEYEVENTF_UNICODE | KEYEVENTF_KEYUP } } });
    }

    public static (IReadOnlyList<string> Keys, IReadOnlyList<string> Buttons) Held()
    {
        lock (Lock)
        {
            return (HeldKeys.Values.OrderBy(k => k).ToList(), HeldButtons.Select(b => b.ToString().ToLowerInvariant()).OrderBy(b => b).ToList());
        }
    }

    /// <summary>
    /// Applies a windows_game_input <c>state</c> to <paramref name="window"/> and returns at once (see
    /// <see cref="GameInputState"/>): the foreground watchdog guards it like held events, and a button press or tap is
    /// refused whole (cursor_outside_game) while the cursor is not over the game.
    /// </summary>
    public static StateChange ApplyState(WindowInfo window, DesiredState desired)
    {
        Guard(window.Hwnd);
        return State.Apply(desired, () => EnsureCursorOnGame(window));
    }

    /// <summary>
    /// A button press or wheel notch goes to the window under the cursor, not to the window in front: with the cursor
    /// elsewhere (another monitor, the taskbar, an app beside a windowed game) it would click or scroll that app.
    /// Refused before anything is sent; button releases are never refused.
    /// </summary>
    public static void EnsureCursorOnGame(WindowInfo window)
    {
        if (!Native.GetCursorPos(out var cursor)) return;
        var point = new System.Drawing.Point(cursor.X, cursor.Y);
        if (WindowActivation.PointBelongsTo(window.Hwnd, point, out var hit)) return;
        var over = hit == IntPtr.Zero
            ? "no window"
            : $"\"{Native.GetWindowText(hit)}\" ({Native.GetProcessExeName(Native.GetWindowProcessId(hit)) ?? "unknown process"})";
        throw new ToolException("cursor_outside_game",
            $"The cursor is at physical ({point.X},{point.Y}) over {over}, not over the game window {window.Handle}; a button or wheel event there would go to that window. It was not sent.",
            $"Put the cursor on the game first: mouse_to x,y from a windows_screenshot of {window.Handle}, in the same events list, then the click or scroll.");
    }

    /// <summary>The keys the game path holds right now.</summary>
    public static IReadOnlyList<ScanKey> HeldScanKeys()
    {
        lock (Lock) return HeldKeys.Keys.ToList();
    }

    /// <summary>The virtual key Windows derives from a hardware key under the active layout (left/right forms for modifiers).</summary>
    public static uint VirtualKeyOf(ScanKey key)
        => Native.MapVirtualKeyW(key.Extended ? 0xE000u | key.Code : key.Code, 3 /* MAPVK_VSC_TO_VK_EX */);

    public static (int keys, int buttons) Snapshot()
    {
        lock (Lock) return (HeldKeys.Count, HeldButtons.Count);
    }

    /// <summary>Releases exactly the tracked keys and buttons, swallowing injection errors.</summary>
    public static void ReleaseAll()
    {
        lock (Lock)
        {
            ReleaseAllLocked();
        }
    }

    private static void ReleaseAllLocked()
    {
        State.ClearLocked();
        foreach (var button in HeldButtons)
        {
            try { Send(MouseInput(ButtonFlag(button, down: false))); } catch { /* best effort */ }
        }
        foreach (var key in HeldKeys.Keys)
        {
            try { Send(KeyInput(key, up: true)); } catch { /* best effort */ }
        }
        if (HeldButtons.Count == 0 && HeldKeys.Count == 0) return;
        HeldButtons.Clear();
        HeldKeys.Clear();
        ReportLocked();
    }

    /// <summary>Sends the current set to the watchdog; the caller holds <see cref="Lock"/>.</summary>
    private static void ReportLocked()
    {
        if (InputWatchdog.Current is not { } watchdog) return;
        var items = new List<HeldItem>(HeldKeys.Count + HeldButtons.Count);
        foreach (var key in HeldKeys.Keys) items.Add(new HeldItem(HeldKind.ScanKey, key.Code, key.Extended));
        foreach (var button in HeldButtons)
        {
            items.Add(new HeldItem(HeldKind.Button, button switch
            {
                GameButton.Right => Native.VK_RBUTTON,
                GameButton.Middle => Native.VK_MBUTTON,
                _ => Native.VK_LBUTTON
            }));
        }
        watchdog.Update(HeldSource.Game, items);
    }

    private static void NoteHeld()
    {
        if (HeldKeys.Count == 0 && HeldButtons.Count == 0)
        {
            _heldSince = Environment.TickCount64;
        }
    }

    private static void Watchdog()
    {
        try
        {
            lock (Lock)
            {
                var holding = HeldKeys.Count > 0 || HeldButtons.Count > 0;
                if (!holding && !State.LookRunningLocked) return;
                var expired = holding && Environment.TickCount64 - _heldSince > MaxHeldMs;
                var foreground = GetForegroundWindow();
                var root = foreground != IntPtr.Zero ? GetAncestor(foreground, 2 /* GA_ROOT */) : IntPtr.Zero;
                if (root == IntPtr.Zero) root = foreground;
                var lostFocus = _guardedWindow != IntPtr.Zero && root != _guardedWindow;
                if (expired || lostFocus)
                {
                    ReleaseAllLocked();
                    Console.Error.WriteLine($"game input watchdog: released held input ({(expired ? "held too long" : "game window lost focus")})");
                }
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"game input watchdog failed: {ex.Message}");
        }
    }

    private static Native.INPUT KeyInput(ScanKey key, bool up)
    {
        var flags = KEYEVENTF_SCANCODE;
        if (key.Extended) flags |= KEYEVENTF_EXTENDEDKEY;
        if (up) flags |= KEYEVENTF_KEYUP;
        return new Native.INPUT { type = INPUT_KEYBOARD, U = new Native.InputUnion { ki = new Native.KEYBDINPUT { wScan = key.Code, dwFlags = flags } } };
    }

    private static Native.INPUT MouseInput(uint flags, int dx = 0, int dy = 0, uint data = 0)
        => new() { type = INPUT_MOUSE, U = new Native.InputUnion { mi = new Native.MOUSEINPUT { dx = dx, dy = dy, mouseData = data, dwFlags = flags } } };

    private static uint ButtonFlag(GameButton button, bool down) => button switch
    {
        GameButton.Right => down ? MOUSEEVENTF_RIGHTDOWN : MOUSEEVENTF_RIGHTUP,
        GameButton.Middle => down ? MOUSEEVENTF_MIDDLEDOWN : MOUSEEVENTF_MIDDLEUP,
        _ => down ? MOUSEEVENTF_LEFTDOWN : MOUSEEVENTF_LEFTUP
    };

    private static void Send(params Native.INPUT[] inputs) => Injector.Send(inputs);
}
