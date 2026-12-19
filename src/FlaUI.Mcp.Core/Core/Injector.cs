using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.Runtime.InteropServices;
using FlaUI.Core.Input;
using FlaUI.Core.WindowsAPI;

namespace PlaywrightWindows.Mcp.Core;

/// <summary>
/// The one SendInput wrapper of this server. Every INPUT it sends carries <see cref="Signature"/> in
/// dwExtraInfo, which is how the low-level hooks tell this server's input from everyone else's: an event is
/// ours only when it is injected AND signed. Injected-but-unsigned input (remote-control tools, key
/// remappers, other automation) counts as the user.
///
/// Nothing here knows about tools or grants. Callers pass a <c>guard</c> that throws to abort (cancellation,
/// kill switch, user activity); the pointer move calls it before every step.
/// </summary>
public static class Injector
{
    /// <summary>dwExtraInfo of every event this server injects ("OMPC").</summary>
    public const long Signature = 0x4F4D5043;

    /// <summary>Mouse-down to mouse-up gap of a click, and the pause between the clicks of a multi-click.</summary>
    public const int ClickHoldMs = 20, MultiClickGapMs = 40;

    /// <summary>
    /// Minimum gap between two Unicode packets. Applications built on the newer text stack (Windows 11
    /// Notepad among them) resolve a packet's character after they have already taken later packets off the
    /// queue, so a burst collapses into repeats of its last character ("hello from mcp" arrives as
    /// "hello pppppppp"). One packet per SendInput call with this gap passes the Notepad acceptance test
    /// (M2, Notepad 11.2609); public reports for that Notepad version found 6 ms still unsafe.
    /// </summary>
    public const int UnicodePaceMs = 15;

    private const int SM_SWAPBUTTON = 23, SM_XVIRTUALSCREEN = 76, SM_YVIRTUALSCREEN = 77, SM_CXVIRTUALSCREEN = 78, SM_CYVIRTUALSCREEN = 79;

    private static readonly IntPtr SignaturePtr = new(Signature);
    private static readonly object ClickLock = new();
    private static long _lastClickTick = long.MinValue;
    private static Point _lastClickPoint;
    private static MouseButton _lastClickButton;
    private static long _lastPacketTimestamp;

    /// <summary>Unit-test seam: when set, stamped inputs go here instead of to SendInput.</summary>
    internal static Action<Native.INPUT[]>? Sink;

    /// <summary>True for an event this server injected: flagged injected by Windows and carrying our signature.</summary>
    public static bool IsOurs(bool injected, IntPtr extraInfo) => injected && extraInfo == SignaturePtr;

    /// <summary>Stamps the signature on every input and sends them as one uninterleaved batch.</summary>
    internal static void Send(params Native.INPUT[] inputs)
    {
        if (inputs.Length == 0) return;
        for (var i = 0; i < inputs.Length; i++)
        {
            if (inputs[i].type == Native.INPUT_MOUSE) inputs[i].U.mi.dwExtraInfo = SignaturePtr;
            else inputs[i].U.ki.dwExtraInfo = SignaturePtr;
        }
        var sink = Sink;
        if (sink != null)
        {
            sink(inputs);
            return;
        }
        var sent = Native.SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<Native.INPUT>());
        if (sent != inputs.Length)
        {
            throw new ToolException("input_blocked",
                $"Windows accepted {sent} of {inputs.Length} input events (error {Marshal.GetLastWin32Error()}).",
                "Another process is blocking input or the target runs elevated; run the harness at the same integrity level as the target.");
        }
    }

    // ----- pointer -----

    public static Point CursorPosition()
    {
        Native.GetCursorPos(out var p);
        return new Point(p.X, p.Y);
    }

    private static Rectangle VirtualDesktop() => new(
        Native.GetSystemMetrics(SM_XVIRTUALSCREEN), Native.GetSystemMetrics(SM_YVIRTUALSCREEN),
        Native.GetSystemMetrics(SM_CXVIRTUALSCREEN), Native.GetSystemMetrics(SM_CYVIRTUALSCREEN));

    /// <summary>
    /// Physical pixel to the 0..65535 range SendInput takes for MOUSEEVENTF_ABSOLUTE|VIRTUALDESK. Windows maps
    /// back with (n * size) >> 16, so rounding the quotient up lands on the exact pixel.
    /// </summary>
    internal static (int X, int Y) Normalize(Point physical, Rectangle desktop)
    {
        static int Axis(int value, int origin, int size)
        {
            if (size <= 1) return 0;
            var offset = Math.Clamp(value - origin, 0, size - 1);
            return (int)((offset * 65536L + size - 1) / size);
        }
        return (Axis(physical.X, desktop.X, desktop.Width), Axis(physical.Y, desktop.Y, desktop.Height));
    }

    private static Native.INPUT MoveInput(Point physical, Rectangle desktop)
    {
        var (x, y) = Normalize(physical, desktop);
        return MouseEvent(Native.MOUSEEVENTF_MOVE | Native.MOUSEEVENTF_ABSOLUTE | Native.MOUSEEVENTF_VIRTUALDESK, x, y);
    }

    private static Native.INPUT MouseEvent(uint flags, int dx = 0, int dy = 0, uint data = 0)
        => new() { type = Native.INPUT_MOUSE, U = new Native.InputUnion { mi = new Native.MOUSEINPUT { dx = dx, dy = dy, mouseData = data, dwFlags = flags } } };

    /// <summary>
    /// Moves the pointer to a physical point along an eased path: 50-150 ms depending on the distance (in
    /// DPI-independent pixels of the destination monitor), one absolute move about every 8 ms.
    /// <paramref name="steps"/> forces the number of moves (drags). <paramref name="guard"/> runs before every
    /// step; when it throws, the buttons this server holds are released and the exception propagates.
    /// </summary>
    public static void MoveTo(Point target, Action? guard = null, int? steps = null)
    {
        var from = CursorPosition();
        var count = steps ?? PointerPath.StepsFor(
            PointerPath.DurationMs(PointerPath.Distance(from, target), Monitors.For(target)?.Scale ?? 1.0));
        var points = PointerPath.Points(from, target, count);
        var desktop = VirtualDesktop();
        try
        {
            guard?.Invoke();
            if (points.Length == 1)
            {
                Send(MoveInput(target, desktop));
                return;
            }
            // Thread.Sleep rounds up to the 15.6 ms system tick unless the process asks for a finer one.
            Native.timeBeginPeriod(1);
            try
            {
                var clock = Stopwatch.StartNew();
                for (var i = 0; i < points.Length; i++)
                {
                    if (i > 0)
                    {
                        var wait = (long)i * PointerPath.StepMs - clock.ElapsedMilliseconds;
                        if (wait > 0) Thread.Sleep((int)wait);
                        guard?.Invoke();
                    }
                    Send(MoveInput(points[i], desktop));
                }
            }
            finally
            {
                Native.timeEndPeriod(1);
            }
        }
        catch
        {
            HeldInput.ReleaseButtons();
            throw;
        }
    }

    /// <summary>
    /// Button-down, optionally preceded in the same batch by a move to <paramref name="at"/> so the press
    /// lands there even while the user is moving the mouse. Untracked: go through <see cref="HeldInput"/>.
    /// </summary>
    internal static void ButtonDown(MouseButton button, Point? at = null) => SendButton(button, down: true, at);

    internal static void ButtonUp(MouseButton button, Point? at = null) => SendButton(button, down: false, at);

    private static void SendButton(MouseButton button, bool down, Point? at)
    {
        var (flag, data) = ButtonFlag(button, down);
        if (at is { } point) Send(MoveInput(point, VirtualDesktop()), MouseEvent(flag, data: data));
        else Send(MouseEvent(flag, data: data));
    }

    private static (uint Flag, uint Data) ButtonFlag(MouseButton button, bool down) => Physical(button) switch
    {
        MouseButton.Right => (down ? Native.MOUSEEVENTF_RIGHTDOWN : Native.MOUSEEVENTF_RIGHTUP, 0u),
        MouseButton.Middle => (down ? Native.MOUSEEVENTF_MIDDLEDOWN : Native.MOUSEEVENTF_MIDDLEUP, 0u),
        MouseButton.XButton1 => (down ? Native.MOUSEEVENTF_XDOWN : Native.MOUSEEVENTF_XUP, Native.XBUTTON1),
        MouseButton.XButton2 => (down ? Native.MOUSEEVENTF_XDOWN : Native.MOUSEEVENTF_XUP, Native.XBUTTON2),
        _ => (down ? Native.MOUSEEVENTF_LEFTDOWN : Native.MOUSEEVENTF_LEFTUP, 0u)
    };

    /// <summary>The physical button whose events a logical button sends: Left and Right trade places when the user swapped them.</summary>
    private static MouseButton Physical(MouseButton button)
        => button is MouseButton.Left or MouseButton.Right && Native.GetSystemMetrics(SM_SWAPBUTTON) != 0
            ? (button == MouseButton.Left ? MouseButton.Right : MouseButton.Left)
            : button;

    /// <summary>A held virtual-key press as the input watchdog must release it: same key, same extended flag.</summary>
    internal static HeldItem HeldKey(VirtualKeyShort key) => new(HeldKind.Key, (ushort)key, IsExtendedKey((ushort)key));

    /// <summary>A held button as the input watchdog must release it: the physical button its down event pressed.</summary>
    internal static HeldItem HeldButton(MouseButton button) => new(HeldKind.Button, Physical(button) switch
    {
        MouseButton.Right => Native.VK_RBUTTON,
        MouseButton.Middle => Native.VK_MBUTTON,
        MouseButton.XButton1 => Native.VK_XBUTTON1,
        MouseButton.XButton2 => Native.VK_XBUTTON2,
        _ => Native.VK_LBUTTON
    });

    /// <summary>
    /// Clicks <paramref name="count"/> times at a physical point. Each press and release is tracked by
    /// <see cref="HeldInput"/>, so the kill switch can never leave the button down. A click that would follow
    /// the previous one on the same spot within the double-click time waits it out first, so two separate
    /// single clicks are never read as a double click.
    /// </summary>
    public static void Click(Point at, MouseButton button, int count, CancellationToken cancel = default)
    {
        var wait = DoubleClickWaitMs(at, button, Environment.TickCount64);
        if (wait > 0 && cancel.WaitHandle.WaitOne(wait)) cancel.ThrowIfCancellationRequested();
        for (var i = 0; i < count; i++)
        {
            if (i > 0) Thread.Sleep(MultiClickGapMs);
            HeldInput.MouseDown(button, cancel, at);
            try
            {
                Thread.Sleep(ClickHoldMs);
            }
            finally
            {
                HeldInput.MouseUp(button, at);
            }
        }
        lock (ClickLock)
        {
            _lastClickTick = Environment.TickCount64;
            _lastClickPoint = at;
            _lastClickButton = button;
        }
    }

    private static int DoubleClickWaitMs(Point at, MouseButton button, long now)
    {
        lock (ClickLock)
        {
            if (_lastClickTick == long.MinValue || button != _lastClickButton) return 0;
            if (Math.Abs(at.X - _lastClickPoint.X) > Native.GetSystemMetrics(Native.SM_CXDOUBLECLK) ||
                Math.Abs(at.Y - _lastClickPoint.Y) > Native.GetSystemMetrics(Native.SM_CYDOUBLECLK))
            {
                return 0;
            }
            var remaining = _lastClickTick + Native.GetDoubleClickTime() + 15 - now;
            return remaining > 0 ? (int)remaining : 0;
        }
    }

    /// <summary>Wheel notches at a physical point (positive = up / right), preceded by a move there in the same batch.</summary>
    public static void Wheel(Point at, int notches, bool horizontal)
    {
        if (notches == 0) return;
        Send(MoveInput(at, VirtualDesktop()),
            MouseEvent(horizontal ? Native.MOUSEEVENTF_HWHEEL : Native.MOUSEEVENTF_WHEEL, data: unchecked((uint)(notches * Native.WHEEL_DELTA))));
    }

    // ----- keyboard -----

    /// <summary>Virtual-key press. Untracked: go through <see cref="HeldInput"/> for anything that stays down.</summary>
    internal static void KeyDown(VirtualKeyShort key) => Send(KeyInput((ushort)key, up: false));

    internal static void KeyUp(VirtualKeyShort key) => Send(KeyInput((ushort)key, up: true));

    /// <summary>Press and release in one batch.</summary>
    public static void Tap(VirtualKeyShort key) => Send(KeyInput((ushort)key, up: false), KeyInput((ushort)key, up: true));

    private static Native.INPUT KeyInput(ushort vk, bool up)
    {
        var flags = up ? Native.KEYEVENTF_KEYUP : 0u;
        // Without the extended flag Windows reads arrows/Home/End/... as numeric-keypad keys, which drops a
        // held Shift while NumLock is on.
        if (IsExtendedKey(vk)) flags |= Native.KEYEVENTF_EXTENDEDKEY;
        return new Native.INPUT
        {
            type = Native.INPUT_KEYBOARD,
            U = new Native.InputUnion { ki = new Native.KEYBDINPUT { wVk = vk, wScan = (ushort)Native.MapVirtualKeyW(vk, 0), dwFlags = flags } }
        };
    }

    private static bool IsExtendedKey(ushort vk) => vk is
        >= 0x21 and <= 0x28   // PageUp, PageDown, End, Home, arrows
        or 0x2C or 0x2D or 0x2E   // PrintScreen, Insert, Delete
        or 0x5B or 0x5C or 0x5D   // Win keys, Apps
        or 0x6F or 0x90           // numpad Divide, NumLock
        or 0xA3 or 0xA5;          // right Ctrl, right Alt

    private static Native.INPUT UnicodeInput(char unit, bool up) => new()
    {
        type = Native.INPUT_KEYBOARD,
        U = new Native.InputUnion { ki = new Native.KEYBDINPUT { wScan = unit, dwFlags = Native.KEYEVENTF_UNICODE | (up ? Native.KEYEVENTF_KEYUP : 0u) } }
    };

    /// <summary>
    /// Types text as Unicode packets (KEYEVENTF_UNICODE), independent of the keyboard layout and of input
    /// method editors: one UTF-16 unit per SendInput call, at least <see cref="UnicodePaceMs"/> after the
    /// previous packet. There is no check between the units of one call, so callers pass whole text elements
    /// (see <see cref="TypingPlan"/>) and an emoji or an accented letter is never left half typed.
    /// </summary>
    public static void TypeUnicode(string text)
    {
        foreach (var unit in text)
        {
            var wait = UnicodePaceMs - (long)Stopwatch.GetElapsedTime(Volatile.Read(ref _lastPacketTimestamp)).TotalMilliseconds;
            if (_lastPacketTimestamp != 0 && wait > 0)
            {
                // Thread.Sleep rounds up to the 15.6 ms system tick unless the process asks for a finer one.
                Native.timeBeginPeriod(1);
                try { Thread.Sleep((int)wait); }
                finally { Native.timeEndPeriod(1); }
            }
            Send(UnicodeInput(unit, up: false), UnicodeInput(unit, up: true));
            Volatile.Write(ref _lastPacketTimestamp, Stopwatch.GetTimestamp());
        }
    }

    /// <summary>
    /// Types one UTF-16 unit the way a keyboard would: the virtual key the current layout maps it to, wrapped
    /// in the Shift/Ctrl/Alt that mapping needs, all in one batch. Units the layout cannot produce go out as
    /// a Unicode packet, and so does one whose key combination <paramref name="reserved"/> (MOD_ flags,
    /// virtual key) claims: the kill-switch chord, which would stop the run instead of typing the character.
    /// For applications that ignore Unicode packets (windows_type mode "keys").
    /// </summary>
    public static void TypeWithKeys(char unit, Func<uint, uint, bool>? reserved = null)
    {
        var scan = Native.VkKeyScanW(unit);
        var vk = (ushort)(scan & 0xFF);
        var state = (scan >> 8) & 0xFF;
        var flags = ((state & 1) != 0 ? Native.MOD_SHIFT : 0) | ((state & 2) != 0 ? Native.MOD_CONTROL : 0) | ((state & 4) != 0 ? Native.MOD_ALT : 0);
        if (unit > 0xFE || scan == -1 || reserved?.Invoke(flags, vk) == true)
        {
            Send(UnicodeInput(unit, up: false), UnicodeInput(unit, up: true));
            return;
        }
        var inputs = new List<Native.INPUT>(8);
        Span<ushort> modifiers = stackalloc ushort[3];
        var held = 0;
        if ((state & 1) != 0) modifiers[held++] = (ushort)VirtualKeyShort.SHIFT;
        if ((state & 2) != 0) modifiers[held++] = (ushort)VirtualKeyShort.CONTROL;
        if ((state & 4) != 0) modifiers[held++] = (ushort)VirtualKeyShort.ALT;
        for (var i = 0; i < held; i++) inputs.Add(KeyInput(modifiers[i], up: false));
        inputs.Add(KeyInput(vk, up: false));
        inputs.Add(KeyInput(vk, up: true));
        for (var i = held - 1; i >= 0; i--) inputs.Add(KeyInput(modifiers[i], up: true));
        Send(inputs.ToArray());
    }
}

/// <summary>Pure pointer-path maths: how long a move takes and which points it visits.</summary>
public static class PointerPath
{
    public const int StepMs = 8;
    public const int MinMs = 50, MaxMs = 150;

    /// <summary>Moves at least this long, in DPI-independent pixels, take <see cref="MaxMs"/>.</summary>
    public const double LongMove = 400;

    public static double Distance(Point from, Point to) => Math.Sqrt(Math.Pow(to.X - from.X, 2) + Math.Pow(to.Y - from.Y, 2));

    /// <summary>50 ms for the shortest move up to 150 ms; <paramref name="dpiScale"/> is 3.0 on a 300% display.</summary>
    public static int DurationMs(double physicalDistance, double dpiScale)
    {
        if (physicalDistance < 1) return 0;
        var logical = physicalDistance / Math.Max(dpiScale, 0.25);
        return (int)Math.Round(MinMs + (MaxMs - MinMs) * Math.Min(logical, LongMove) / LongMove);
    }

    public static int StepsFor(int durationMs) => Math.Max(1, (int)Math.Ceiling(durationMs / (double)StepMs));

    /// <summary>Cubic ease-in-out on 0..1.</summary>
    public static double Ease(double t)
    {
        t = Math.Clamp(t, 0, 1);
        return t < 0.5 ? 4 * t * t * t : 1 - Math.Pow(-2 * t + 2, 3) / 2;
    }

    /// <summary>The points to visit, <paramref name="from"/> excluded, ending exactly on <paramref name="to"/>.</summary>
    public static Point[] Points(Point from, Point to, int steps)
    {
        steps = Math.Max(1, steps);
        var points = new Point[steps];
        for (var i = 1; i < steps; i++)
        {
            var t = Ease((double)i / steps);
            points[i - 1] = new Point(
                from.X + (int)Math.Round((to.X - from.X) * t),
                from.Y + (int)Math.Round((to.Y - from.Y) * t));
        }
        points[steps - 1] = to;
        return points;
    }
}

/// <summary>
/// One step of typing: a run of text for <see cref="Injector.TypeUnicode"/>, or a key (Enter, Tab).
/// <paramref name="SourceLength"/> is how many UTF-16 units of the original text the step consumes.
/// </summary>
public readonly record struct TypingChunk(string? Text, VirtualKeyShort Key, int SourceLength)
{
    public bool IsKey => Text == null;
}

/// <summary>
/// Splits text into chunks of whole text elements (grapheme clusters), so an emoji, a surrogate pair or a
/// letter with its combining marks is never cut between two SendInput batches. Line breaks become Enter and
/// tabs become Tab, as real key presses.
/// </summary>
public static class TypingPlan
{
    public const int MaxUnits = 16;

    public static List<TypingChunk> Chunks(string text, int maxUnits = MaxUnits)
    {
        var chunks = new List<TypingChunk>();
        var run = new System.Text.StringBuilder();

        void Flush()
        {
            if (run.Length == 0) return;
            chunks.Add(new TypingChunk(run.ToString(), 0, run.Length));
            run.Clear();
        }

        var elements = StringInfo.GetTextElementEnumerator(text);
        while (elements.MoveNext())
        {
            var element = elements.GetTextElement();
            if (element is "\r\n" or "\n" or "\r")
            {
                Flush();
                chunks.Add(new TypingChunk(null, VirtualKeyShort.RETURN, element.Length));
            }
            else if (element == "\t")
            {
                Flush();
                chunks.Add(new TypingChunk(null, VirtualKeyShort.TAB, 1));
            }
            else if (element.Length > maxUnits)
            {
                // A single cluster longer than one batch (a long run of combining marks or a long emoji
                // sequence): split between code points, never inside a surrogate pair.
                Flush();
                foreach (var rune in element.EnumerateRunes())
                {
                    if (run.Length + rune.Utf16SequenceLength > maxUnits) Flush();
                    run.Append(rune.ToString());
                }
                Flush();
            }
            else
            {
                if (run.Length + element.Length > maxUnits) Flush();
                run.Append(element);
            }
        }
        Flush();
        return chunks;
    }
}
