using System.Diagnostics;
using System.Drawing;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace PlaywrightWindows.Mcp.Core;

/// <summary>A rectangle in image pixels of a game frame: where a change-driven wait looks.</summary>
public sealed record GameRegion(ImageFrame Image, RectangleF Rect);

/// <summary>
/// A change-driven wait on a game window, from validated arguments to its outcome: the region and baseline turned into grid
/// cells, the sampler the profile's capture allows (Windows.Graphics.Capture frames, else screen copies of the client area
/// while the game is in front, as <see cref="GameCapture.Order"/> decides), the <see cref="FrameWatcher"/>, and the
/// screenshot asked for. The server parses arguments and shapes the result; everything else is here.
/// </summary>
public static class GameWatch
{
    /// <summary>
    /// What to wait for. <see cref="Change"/>: the picture differs from a baseline (the frame at the start, or the grid of
    /// <see cref="Since"/>) in at least <see cref="MinChange"/> of the cells of <see cref="ChangeRegion"/> (default the whole
    /// client area). <see cref="Still"/>: no motion above <see cref="Tolerance"/> in <see cref="StillRegion"/> for
    /// <see cref="QuietMs"/>. Both together must hold on the same sample. Samples are reduced at the image size
    /// <see cref="Since"/> has, else at <see cref="MaxEdge"/>; <see cref="KeepMaxEdge"/> above 0 returns the frame that
    /// satisfied the wait (the newest one on timeout) as a screenshot of that edge.
    /// </summary>
    public sealed record Spec
    {
        public int TimeoutMs { get; init; }
        public bool Change { get; init; }
        public GameRegion? ChangeRegion { get; init; }
        public double MinChange { get; init; } = FrameWatcher.DefaultMinChange;
        public ImageFrame? Since { get; init; }
        public bool Still { get; init; }
        public GameRegion? StillRegion { get; init; }
        public int QuietMs { get; init; } = ScreenSettle.QuietMs;
        public double Tolerance { get; init; } = ScreenSettle.MotionRatio;
        public int MaxEdge { get; init; }
        public int KeepMaxEdge { get; init; }
    }

    /// <summary>
    /// How the wait ended, with the last ratios (see <see cref="WatchResult"/>), the capture method the samples came from,
    /// why the profile's first choice was not used (null when it was), and the screenshot when one was asked for.
    /// </summary>
    public sealed record Outcome(bool Satisfied, int WaitedMs, double? ChangeRatio, double? MotionRatio, string Method, string? Fallback, GameCapture.Shot? Kept);

    /// <summary>
    /// Runs the wait. bad_request for a region or baseline that is not a frame of this game window; window_minimized or
    /// focus_lost when no capture can watch the window (minimized; or not in front without Windows.Graphics.Capture).
    /// A <c>since</c> frame taken at another client size counts as changed at once (ratio 1): its cells mean other pixels.
    /// </summary>
    public static async Task<Outcome> RunAsync(GameProfile profile, IGameFrameSource? frames, WindowInfo window, Spec spec,
        FrameWatcher watcher, Action? check, CancellationToken cancel)
    {
        var started = Stopwatch.GetTimestamp();
        var maxEdge = spec.MaxEdge;
        ChangeCondition? change = null;
        double? decided = null;
        if (spec.Change)
        {
            var cells = CellsOf(spec.ChangeRegion, window);
            byte[]? baseline = null;
            if (spec.Since is { } since)
            {
                RequireGrid(since, window);
                if (GameCapture.ClientRectOnScreen(window.Hwnd)?.Size != since.SourcePhysical.Size)
                {
                    decided = 1;
                }
                else
                {
                    baseline = since.Grid;
                    maxEdge = Math.Max(since.Width, since.Height);
                }
            }
            if (decided == null) change = new ChangeCondition(cells, spec.MinChange, baseline);
        }
        var still = spec.Still ? new StillCondition(CellsOf(spec.StillRegion, window), spec.QuietMs, spec.Tolerance) : null;

        if (change == null && still == null)
        {
            var shot = spec.KeepMaxEdge > 0 ? Newest(profile, frames, window, spec.KeepMaxEdge, cancel) : null;
            return new Outcome(true, 0, decided, null, shot?.Captured.Method ?? GameCapture.WgcMethod, shot?.Fallback, shot);
        }

        var notes = new List<string>();
        foreach (var method in GameCapture.Order(profile.Capture, frames?.IsSupported == true, WindowActivation.IsForeground(window), window.Minimized, notes))
        {
            if (method == ScreenCapture.WindowMethod) break;
            var remaining = spec.TimeoutMs - (int)Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            using IGridSampler sampler = method == GameCapture.WgcMethod
                ? new WgcGridSampler(frames!, window.Hwnd, maxEdge, spec.KeepMaxEdge)
                : new ScreenGridSampler(window.Hwnd, maxEdge, spec.KeepMaxEdge);
            WatchResult result;
            try
            {
                result = await watcher.WaitAsync(sampler, new WatchRequest(Math.Max(0, remaining), change, still), check, cancel);
            }
            catch (FrameSourceException ex)
            {
                notes.Add($"{method}: {ex.Message}");
                continue;
            }
            var kept = result.Kept ?? (spec.KeepMaxEdge > 0 ? Newest(profile, frames, window, spec.KeepMaxEdge, cancel) : null);
            return new Outcome(result.Satisfied, (int)Stopwatch.GetElapsedTime(started).TotalMilliseconds, decided ?? result.ChangeRatio,
                result.MotionRatio, sampler.Method, GameCapture.Fallback(profile.Capture, method, notes), kept);
        }

        var why = string.Join("; ", notes);
        if (window.Minimized || Native.IsIconic(window.Hwnd))
        {
            throw new ToolException("window_minimized", $"The game window {window.Handle} is minimized: it has no picture to watch ({why}).",
                $"Call windows_focus window={window.Handle} (it restores the window), then wait again.");
        }
        throw new ToolException("focus_lost", $"The game window {window.Handle}'s picture cannot be watched right now ({why}).",
            $"Call windows_focus window={window.Handle} (a screen copy shows the game only while it is in front), then wait again.");
    }

    /// <summary>
    /// Throws what <see cref="RunAsync"/> would throw for the spec's region and baseline arguments, without watching: a
    /// sequence checks every wait before its first event goes out.
    /// </summary>
    public static void Validate(Spec spec, WindowInfo window)
    {
        if (spec.Change)
        {
            CellsOf(spec.ChangeRegion, window);
            if (spec.Since is { } since) RequireGrid(since, window);
        }
        if (spec.Still) CellsOf(spec.StillRegion, window);
    }

    private static void RequireGrid(ImageFrame since, WindowInfo window)
    {
        if (Belongs(since, window) && since.Grid != null) return;
        throw new ToolException("bad_request", $"since={since.Id} is not a screenshot of the game window {window.Handle}, so it has no grid to compare with.",
            $"Name the image_id of a windows_screenshot of {window.Handle}, or omit since to compare with the picture when the wait starts.");
    }

    private static Rectangle CellsOf(GameRegion? region, WindowInfo window)
    {
        if (region == null) return GameGrid.All;
        if (!Belongs(region.Image, window))
        {
            throw new ToolException("bad_request", $"region refers to image {region.Image.Id}, which is not a frame of the game window {window.Handle}.",
                $"Give region in pixels of a windows_screenshot of {window.Handle} (its image_id, or take one first).");
        }
        return GameGrid.CellsOf(region.Image, region.Rect);
    }

    private static bool Belongs(ImageFrame frame, WindowInfo window)
        => frame.Game && frame.Client != null && string.Equals(frame.WindowHandle, window.Handle, StringComparison.OrdinalIgnoreCase);

    private static GameCapture.Shot Newest(GameProfile profile, IGameFrameSource? frames, WindowInfo window, int maxEdge, CancellationToken cancel)
        => GameCapture.Capture(profile, frames, window, new GameCapture.Request(maxEdge, null, null), cancel);
}

/// <summary>Grid samples of a game window's Windows.Graphics.Capture frames (<see cref="IGameFrameSource.SampleGrid"/>).</summary>
internal sealed class WgcGridSampler : IGridSampler
{
    private readonly IGameFrameSource _frames;
    private readonly IntPtr _hwnd;
    private readonly int _maxEdge, _keepMaxEdge;
    private readonly Rectangle _desktop = Monitors.VirtualScreen();

    public WgcGridSampler(IGameFrameSource frames, IntPtr hwnd, int maxEdge, int keepMaxEdge)
    {
        _frames = frames;
        _hwnd = hwnd;
        _maxEdge = maxEdge;
        _keepMaxEdge = keepMaxEdge;
    }

    public string Method => GameCapture.WgcMethod;

    public int IntervalMs => FrameWatcher.FrameSampleMs;

    public WatchSample Sample(Rectangle cells, byte[] into, long seen, Func<bool, bool> evaluate, CancellationToken cancel)
    {
        var target = GameCapture.ClientRect(_hwnd, _desktop) ?? throw new FrameSourceException("the client area is empty or off screen");
        var sample = _frames.SampleGrid(_hwnd, new GridRequest(target, _maxEdge, cells, seen, evaluate, _keepMaxEdge), into, cancel);
        var kept = sample.Kept is { } frame ? new GameCapture.Shot(frame.Captured, frame.Frame, null, frame.WaitMs, frame.ScaleMs) : null;
        return new WatchSample(sample.Sequence, sample.Satisfied, kept);
    }

    public void Dispose()
    {
    }
}

/// <summary>
/// Grid samples of a game window from screen copies of its client area (BitBlt into one reused buffer), for profiles
/// without Windows.Graphics.Capture. A screen copy shows the game only while it is in front, so a sample of a game that
/// lost the foreground fails; every copy counts as a new picture (screen copies carry no frame number). The screenshot
/// kept for a satisfied sample is a screen copy taken right after it.
/// </summary>
internal sealed unsafe class ScreenGridSampler : IGridSampler
{
    private readonly IntPtr _hwnd;
    private readonly int _maxEdge, _keepMaxEdge;
    private readonly Rectangle _desktop = Monitors.VirtualScreen();
    private readonly WindowSampler _screen = new();
    private readonly FrameScaler _scaler = new();
    private byte[] _scaled = Array.Empty<byte>();
    private long _sequence;

    public ScreenGridSampler(IntPtr hwnd, int maxEdge, int keepMaxEdge)
    {
        _hwnd = hwnd;
        _maxEdge = maxEdge;
        _keepMaxEdge = keepMaxEdge;
    }

    public string Method => GameCapture.ScreenClientMethod;

    public int IntervalMs => FrameWatcher.ScreenSampleMs;

    public WatchSample Sample(Rectangle cells, byte[] into, long seen, Func<bool, bool> evaluate, CancellationToken cancel)
    {
        var foreground = Native.GetForegroundWindow();
        var root = foreground != IntPtr.Zero ? Native.GetAncestor(foreground, Native.GA_ROOT) : IntPtr.Zero;
        if (foreground != _hwnd && root != _hwnd) throw new FrameSourceException("the game is not in front, so a screen copy would show another window");
        var client = GameCapture.ClientRect(_hwnd, _desktop) ?? throw new FrameSourceException("the client area is empty or off screen");
        var image = GameCapture.FitSize(client.Size, _maxEdge);
        var pixels = ImageOps.ThumbnailPixels(image.Width, image.Height, GameGrid.Columns, GameGrid.Rows, cells);
        var direct = client.Size == image;
        var source = direct ? pixels : _scaler.SourceRect(client.Width, client.Height, image.Width, image.Height, pixels);
        byte* bits;
        int stride;
        try
        {
            bits = _screen.CopyScreen(new Rectangle(client.X + source.X, client.Y + source.Y, source.Width, source.Height), out stride);
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            throw new FrameSourceException($"the screen copy failed ({ex.Message})", ex);
        }
        var origin = bits - (long)source.Y * stride - source.X * 4;
        if (direct)
        {
            ImageOps.ThumbnailCells(origin, stride, image.Width, image.Height, GameGrid.Columns, GameGrid.Rows, cells, into);
        }
        else
        {
            var scaledStride = pixels.Width * 4;
            if (_scaled.Length < scaledStride * pixels.Height) _scaled = GC.AllocateUninitializedArray<byte>(scaledStride * pixels.Height, pinned: true);
            var scaled = (byte*)Unsafe.AsPointer(ref MemoryMarshal.GetArrayDataReference(_scaled));
            _scaler.ScaleRegion(origin, stride, client.Width, client.Height, scaled, scaledStride, image.Width, image.Height, pixels);
            ImageOps.ThumbnailCells(scaled - (long)pixels.Y * scaledStride - pixels.X * 4, scaledStride, image.Width, image.Height,
                GameGrid.Columns, GameGrid.Rows, cells, into);
        }
        var satisfied = evaluate(true);
        GameCapture.Shot? kept = null;
        if (satisfied && _keepMaxEdge > 0)
        {
            kept = new GameCapture.Shot(ScreenCapture.Region(client) with { Method = GameCapture.ScreenClientMethod }, null, null, 0, 0);
        }
        return new WatchSample(++_sequence, satisfied, kept);
    }

    public void Dispose() => _screen.Dispose();
}
