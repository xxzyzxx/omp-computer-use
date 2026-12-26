using System.Diagnostics;
using System.Drawing;
using PlaywrightWindows.Mcp.Core;
using PlaywrightWindows.Mcp.Safety;

namespace PlaywrightWindows.Mcp.Game;

/// <summary>The run's window as the core sees it: Win32 state and the profile match by the core's check (S1, S2).</summary>
public sealed class WindowTarget : IGameWindow
{
    private readonly WindowInfo _window;
    private readonly ServerConfig _config;

    public WindowTarget(WindowInfo window, ServerConfig config)
    {
        _window = window;
        _config = config;
    }

    public string Handle => _window.Handle;

    public WindowProbe Probe()
    {
        var hwnd = _window.Hwnd;
        if (!Native.IsWindow(hwnd)) return default;
        // The process stays; title and class are read now, as the core's match reads them.
        var isGame = _config.MatchGame(_window.ProcessName, Native.GetWindowText(hwnd), Native.GetClassName(hwnd)) != null;
        var size = Native.GetClientRect(hwnd, out var rect) ? new Size(rect.Width, rect.Height) : Size.Empty;
        return new WindowProbe(true, isGame, WindowActivation.IsForeground(_window), Native.IsIconic(hwnd), size.Width, size.Height);
    }
}

/// <summary>
/// Frames of the game window from the core's game capture (Windows.Graphics.Capture first, the profile's order as the server's
/// screenshots), scaled in one pass to the run's frame size (and cropped to the frame's part of the client area when its
/// aspect needs it), encoded into one reused buffer. A wait for a change uses the core's change-driven wait
/// (<see cref="GameWatch"/>): against the grid of the frame last sent when that frame shows the whole client area, else from
/// the picture when the wait starts.
/// </summary>
public sealed class WindowFrameGrabber : IFrameGrabber
{
    private readonly GameProfile _profile;
    private readonly IGameFrameSource? _frames;
    private readonly WindowInfo _window;
    private readonly string _format;
    private readonly int _quality;
    private readonly MemoryStream _encoded = new(128 * 1024);
    private readonly GrabbedFrame _frame = new();
    private int _counter;

    public WindowFrameGrabber(GameProfile profile, IGameFrameSource? frames, WindowInfo window, string format, int quality)
    {
        _profile = profile;
        _frames = frames;
        _window = window;
        _format = format;
        _quality = quality;
        _frame.MimeType = ImageOps.MimeType(format);
    }

    public async Task<GrabbedFrame> GrabAsync(FrameAsk ask, FrameGeometry geometry, CancellationToken cancel)
    {
        var maxEdge = Math.Max(geometry.Width, geometry.Height);
        double waitMs = 0;
        var changed = false;
        if (ask.WaitForChange && ask.TimeoutMs > 0)
        {
            var waitStart = Stopwatch.GetTimestamp();
            var baseline = ask.Baseline;
            var spec = baseline is { Grid: not null }
                ? new GameWatch.Spec { TimeoutMs = ask.TimeoutMs, Change = true, Since = baseline, MaxEdge = maxEdge }
                : new GameWatch.Spec
                {
                    TimeoutMs = ask.TimeoutMs,
                    Change = true,
                    ChangeRegion = baseline is { Client: not null } ? new GameRegion(baseline, new RectangleF(0, 0, baseline.Width, baseline.Height)) : null,
                    MaxEdge = maxEdge
                };
            try
            {
                var outcome = await GameWatch.RunAsync(_profile, _frames, _window, spec, FrameWatcher.System, null, cancel);
                changed = outcome.Satisfied;
            }
            catch (ToolException)
            {
                // Nothing can watch the window right now (minimized, or not in front without Windows.Graphics.Capture): take the
                // newest frame; the run's own checks pause it.
            }
            waitMs = Stopwatch.GetElapsedTime(waitStart).TotalMilliseconds;
        }

        var captureStart = Stopwatch.GetTimestamp();
        var hwnd = _window.Hwnd;
        var geometryNow = ClientGeometry.Of(hwnd);
        Rectangle? region = geometry.Crop is { } crop && geometryNow is { } client
            ? new Rectangle(client.Origin.X + crop.X, client.Origin.Y + crop.Y, crop.Width, crop.Height)
            : null;
        var shot = GameCapture.Capture(_profile, _frames, _window, new GameCapture.Request(maxEdge, region, null), cancel);
        var captured = shot.Captured;
        var (image, _) = ImageOps.FitLongEdge(captured.Bitmap, maxEdge);
        try
        {
            var captureMs = Stopwatch.GetElapsedTime(captureStart).TotalMilliseconds;
            var whole = region == null && captured.Method is GameCapture.WgcMethod or GameCapture.ScreenClientMethod;
            var frame = GameImages.Frame($"g{++_counter}", image, captured, (double)image.Width / captured.Physical.Width,
                Monitors.ForWindow(hwnd)?.Id ?? 0, _window.Handle, GameCapture.ClientRectOnScreen(hwnd), geometryNow,
                shot.Frame?.Shown ?? captureStart, Environment.TickCount64, null, wholeClient: whole, keepLuma: false);
            var encodeStart = Stopwatch.GetTimestamp();
            _encoded.SetLength(0);
            ImageOps.EncodeTo(image, _format, _quality, _encoded);
            _frame.Encoded = new ReadOnlyMemory<byte>(_encoded.GetBuffer(), 0, (int)_encoded.Length);
            _frame.EncodeMs = Stopwatch.GetElapsedTime(encodeStart).TotalMilliseconds;
            _frame.CaptureMs = captureMs;
            _frame.WaitMs = waitMs;
            _frame.Changed = changed;
            _frame.Width = image.Width;
            _frame.Height = image.Height;
            _frame.Frame = frame;
            _frame.Method = captured.Method;
            return _frame;
        }
        finally
        {
            if (!ReferenceEquals(image, captured.Bitmap)) image.Dispose();
            captured.Bitmap.Dispose();
            captured.Owner?.Dispose();
        }
    }

    public void Dispose() => _encoded.Dispose();
}

/// <summary>
/// The run's input, through the core's game input only: states through <see cref="GameInput.ApplyState"/> (A1; its dead-man
/// limit, the foreground watchdog and the held-input watchdog come with it), pointer actions bound to their frame by
/// <see cref="GameFrameBinder"/> (A2), text as Unicode packets, and releases through <see cref="GameInput.ReleaseAll"/>.
/// </summary>
public sealed class CoreInput : IDriverInput
{
    /// <summary>A frame for the game to see the cursor at its new place before a press (as mouse_to then click in the server).</summary>
    public const int CursorSettleMs = 30;

    private readonly WindowInfo _window;
    private readonly GameFrameBinder _binder;

    public CoreInput(WindowInfo window, GameFrameBinder binder)
    {
        _window = window;
        _binder = binder;
    }

    public void Apply(DesiredState state) => GameInput.ApplyState(_window, state);

    public async Task PointerAsync(PointerKind kind, ImageFrame? frame, double x, double y, CancellationToken cancel)
    {
        var bound = _binder.Bind(frame, frame?.Id, _window, x, y, new BindOptions(null, false));
        if (!WindowActivation.PointBelongsTo(_window.Hwnd, bound.Screen, out var hit))
        {
            var over = hit == IntPtr.Zero ? "no window" : $"\"{Native.GetWindowText(hit)}\"";
            throw new ToolException("occluded", $"The point ({bound.Screen.X},{bound.Screen.Y}) is covered by {over}; nothing was sent.",
                "Bring the game window back to the front.");
        }
        // The line holds nothing: whatever the last state held comes up first.
        GameInput.ApplyState(_window, new DesiredState());
        Native.SetCursorPos(bound.Screen.X, bound.Screen.Y);
        if (kind == PointerKind.Move) return;
        await Task.Delay(CursorSettleMs, cancel);
        var button = new DesiredState { TapButtons = new[] { kind == PointerKind.RightClick ? GameButton.Right : GameButton.Left } };
        GameInput.ApplyState(_window, button);
        if (kind != PointerKind.DoubleClick) return;
        await Task.Delay(DesiredState.TapMs + CursorSettleMs, cancel);
        GameInput.ApplyState(_window, button);
    }

    public async Task TypeAsync(string text, CancellationToken cancel)
    {
        GameInput.ApplyState(_window, new DesiredState());
        foreach (var c in text)
        {
            cancel.ThrowIfCancellationRequested();
            if (!WindowActivation.IsForeground(_window))
            {
                throw new ToolException("focus_lost", "The game lost the foreground while typing; the rest was not typed.", "Bring the game back to the front.");
            }
            GameInput.TypeChar(c);
            await Task.Delay(GameSequence.TextCharMs, cancel);
        }
    }

    public void ReleaseAll() => GameInput.ReleaseAll();

    public void QuietMouseMoves(int ms) => GameInput.SuppressMouseMoveYield(ms);
}

/// <summary>The person's input as the process's input monitor records it (<see cref="SafetyState.NoteUserInput"/>).</summary>
public sealed class MonitorActivity : IUserActivity
{
    private readonly SafetyState _state;

    public MonitorActivity(SafetyState state) => _state = state;

    public long LastInputTick => _state.LastUserInputTick;

    public long NowTick => Environment.TickCount64;
}
