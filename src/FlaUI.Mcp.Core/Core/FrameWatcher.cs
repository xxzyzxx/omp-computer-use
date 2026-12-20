using System.Diagnostics;
using System.Drawing;

namespace PlaywrightWindows.Mcp.Core;

/// <summary>
/// The grid a game window's picture is reduced to for change-driven waits: the settle grid (<see cref="ScreenSettle"/>)
/// laid over the client area, <see cref="Columns"/> x <see cref="Rows"/> cells of mean luminance with the cell boundaries
/// <see cref="ImageOps.Thumbnail(Bitmap, int, int)"/> draws. A game screenshot keeps the grid of its image
/// (<see cref="ImageFrame.Grid"/>) so a later wait can name it as its baseline, and a frame watcher reduces only the
/// cells of its region. A region given in image pixels is widened to the whole cells it touches.
/// </summary>
public static class GameGrid
{
    public const int Columns = ScreenSettle.GridColumns, Rows = ScreenSettle.GridRows;

    /// <summary>Every cell: the whole client area.</summary>
    public static Rectangle All => new(0, 0, Columns, Rows);

    /// <summary>The grid of a game image (the image a game screenshot returns).</summary>
    public static byte[] Of(Bitmap image) => ImageOps.Thumbnail(image, Columns, Rows);

    /// <summary>
    /// The cells that <paramref name="region"/>, in pixels of the game frame <paramref name="image"/>, covers: the region is
    /// clipped to the image, taken to the screen through the image's mapping and expressed in fractions of the client area
    /// the frame showed (<see cref="ImageFrame.Client"/>). bad_request when the frame has no client area or the region
    /// misses it.
    /// </summary>
    public static Rectangle CellsOf(ImageFrame image, RectangleF region)
    {
        if (image.Client is not { Width: > 0, Height: > 0 } client)
        {
            throw new ToolException("bad_request", $"Image {image.Id} is not a frame of a game window, so it cannot place a region.",
                "Give region in pixels of a windows_screenshot of the game window (pass its image_id).");
        }
        var inside = RectangleF.Intersect(region, new RectangleF(0, 0, image.Width, image.Height));
        if (inside.Width <= 0 || inside.Height <= 0)
        {
            throw new ToolException("bad_request", $"region {region.X:0},{region.Y:0} {region.Width:0}x{region.Height:0} lies outside image {image.Id} ({image.Width}x{image.Height}).",
                $"Give region in pixels of {image.Id} (x 0..{image.Width - 1}, y 0..{image.Height - 1}).");
        }
        var left = image.SourcePhysical.X + inside.Left / image.Scale - client.X;
        var top = image.SourcePhysical.Y + inside.Top / image.Scale - client.Y;
        var right = image.SourcePhysical.X + inside.Right / image.Scale - client.X;
        var bottom = image.SourcePhysical.Y + inside.Bottom / image.Scale - client.Y;
        var cells = Rectangle.FromLTRB(
            Math.Clamp((int)Math.Floor(left * Columns / client.Width), 0, Columns),
            Math.Clamp((int)Math.Floor(top * Rows / client.Height), 0, Rows),
            Math.Clamp((int)Math.Ceiling(right * Columns / client.Width), 0, Columns),
            Math.Clamp((int)Math.Ceiling(bottom * Rows / client.Height), 0, Rows));
        if (cells.Width <= 0 || cells.Height <= 0)
        {
            throw new ToolException("bad_request", $"region {region.X:0},{region.Y:0} {region.Width:0}x{region.Height:0} of image {image.Id} lies outside the game's client area.",
                "Give a region inside the game's picture.");
        }
        return cells;
    }

    /// <summary>Copies <paramref name="cells"/> of a grid that holds <paramref name="gridCells"/> (row-major) into <paramref name="into"/>.</summary>
    public static void Extract(byte[] grid, Rectangle gridCells, Rectangle cells, byte[] into)
    {
        for (var y = 0; y < cells.Height; y++)
        {
            Buffer.BlockCopy(grid, (cells.Y - gridCells.Y + y) * gridCells.Width + cells.X - gridCells.X, into, y * cells.Width, cells.Width);
        }
    }
}

/// <summary>
/// Grid samples of one game window for a <see cref="FrameWatcher"/>, from its Windows.Graphics.Capture frames or from
/// screen copies of its client area. One caller at a time.
/// </summary>
public interface IGridSampler : IDisposable
{
    /// <summary>The capture method the samples come from (<see cref="GameCapture.WgcMethod"/> or <see cref="GameCapture.ScreenClientMethod"/>).</summary>
    string Method { get; }

    /// <summary>The shortest gap between sample starts.</summary>
    int IntervalMs { get; }

    /// <summary>
    /// Writes <paramref name="cells"/> of the newest picture's <see cref="GameGrid"/> into <paramref name="into"/> unless that
    /// picture is the one numbered <paramref name="seen"/>, then calls <paramref name="evaluate"/> (true when new cells
    /// were written). When it returns true and the sampler keeps screenshots, the same picture is captured whole.
    /// </summary>
    WatchSample Sample(Rectangle cells, byte[] into, long seen, Func<bool, bool> evaluate, CancellationToken cancel);
}

/// <summary>One sample: the number of the picture it describes, what the check returned, and the picture kept for it.</summary>
public readonly record struct WatchSample(long Sequence, bool Satisfied, GameCapture.Shot? Kept);

/// <summary>Satisfied when the cells differ from the baseline in at least <paramref name="MinChange"/> of them; the baseline is a whole <see cref="GameGrid"/>, or the first sample when null.</summary>
public sealed record ChangeCondition(Rectangle Cells, double MinChange, byte[]? Baseline = null);

/// <summary>Satisfied when no two consecutive samples of the cells differ in more than <paramref name="Tolerance"/> of them for <paramref name="QuietMs"/>.</summary>
public sealed record StillCondition(Rectangle Cells, int QuietMs, double Tolerance);

/// <summary>A wait for one or both conditions, satisfied when every given one holds on the same sample.</summary>
public sealed record WatchRequest(int TimeoutMs, ChangeCondition? Change, StillCondition? Still);

/// <summary>
/// How a wait ended: satisfied or timed out after <paramref name="WaitedMs"/>, the last change ratio (share of the region's
/// cells that differ from the baseline) and motion ratio (share that differed between the last two samples), the samples
/// reduced, and the picture that satisfied it when the sampler keeps one.
/// </summary>
public sealed record WatchResult(bool Satisfied, int WaitedMs, double? ChangeRatio, double? MotionRatio, int Samples, GameCapture.Shot? Kept);

/// <summary>
/// Waits on a game window's picture instead of the clock. A game redraws every frame whether or not anything changed, so
/// the arrival of a frame says nothing: the watcher compares pixels. It reduces the cells of its region (and nothing
/// else) of the newest frame to the settle grid, at most every <see cref="IGridSampler.IntervalMs"/>, and decides on
/// them with the settle arithmetic: <see cref="ScreenSettle.ChangedCells"/> against a baseline for a change, a
/// <see cref="SettleTracker"/> with the wait's tolerance for stillness. When no new frame arrived since the last sample
/// (a static screen produces none), the picture did not move.
///
/// A wait allocates its grids once; a sample allocates nothing (the samplers reuse their buffers, the comparisons work
/// in place). The loop runs on a thread of its own and sleeps on a high-resolution waitable timer together with the
/// cancellation token's wait handle (<see cref="Native.PreciseSleep"/>), so it can be cancelled at any time and samples
/// every 33 ms rather than at the next 15.6 ms system tick after that.
/// </summary>
public sealed class FrameWatcher
{
    /// <summary>Shortest gap between samples of captured frames.</summary>
    public const int FrameSampleMs = 33;

    /// <summary>Shortest gap between samples of screen copies (the settle probe's rate).</summary>
    public const int ScreenSampleMs = ScreenSettle.SampleMs;

    /// <summary>Default share of a region's cells that must differ from the baseline for a change.</summary>
    public const double DefaultMinChange = 0.02;

    private readonly Func<long> _nowMs;
    private readonly Action<int, CancellationToken> _sleep;

    /// <summary>The watcher on the real clock.</summary>
    public static FrameWatcher System { get; } = new(() => Stopwatch.GetTimestamp() * 1000 / Stopwatch.Frequency, Sleep);

    /// <summary>A watcher on the given clock: <paramref name="nowMs"/> reads it, <paramref name="sleep"/> waits on it (tests).</summary>
    internal FrameWatcher(Func<long> nowMs, Action<int, CancellationToken> sleep)
    {
        _nowMs = nowMs;
        _sleep = sleep;
    }

    /// <summary><see cref="Wait"/> on a thread of its own.</summary>
    public Task<WatchResult> WaitAsync(IGridSampler sampler, WatchRequest request, Action? check, CancellationToken cancel)
        => Task.Factory.StartNew(() => Wait(sampler, request, check, cancel), cancel, TaskCreationOptions.LongRunning, TaskScheduler.Default);

    /// <summary>
    /// Samples until the request is satisfied or its time is up. <paramref name="check"/> runs before every sample and may
    /// throw to end the wait (the server stops a wait when the user takes over); cancellation throws.
    /// </summary>
    public WatchResult Wait(IGridSampler sampler, WatchRequest request, Action? check, CancellationToken cancel)
    {
        var start = _nowMs();
        var run = new Run(request, start, _nowMs);
        Func<bool, bool> evaluate = run.Evaluate;
        var seen = -1L;
        while (true)
        {
            cancel.ThrowIfCancellationRequested();
            check?.Invoke();
            var sampleStart = _nowMs();
            var sample = sampler.Sample(run.Cells, run.Sample, seen, evaluate, cancel);
            seen = sample.Sequence;
            var now = _nowMs();
            if (sample.Satisfied) return run.Result(true, now - start, sample.Kept);
            if (now - start >= request.TimeoutMs) return run.Result(false, now - start, null);
            var wait = Math.Min(sampler.IntervalMs - (now - sampleStart), request.TimeoutMs - (now - start));
            if (wait > 0) _sleep((int)wait, cancel);
        }
    }

    private static void Sleep(int ms, CancellationToken cancel)
    {
        Native.PreciseSleep(ms, cancel.WaitHandle);
        cancel.ThrowIfCancellationRequested();
    }

    /// <summary>The state of one wait: its grids, allocated here and reused by every sample, and the last ratios.</summary>
    private sealed class Run
    {
        private readonly Func<long> _nowMs;
        private readonly long _startMs;
        private readonly ChangeCondition? _change;
        private readonly byte[] _changeBase, _changeNow;
        private bool _hasBase;
        private readonly StillCondition? _still;
        private readonly byte[][] _stillGrids;
        private int _stillNext;
        private SettleTracker? _tracker;
        private double? _changeRatio, _motionRatio;
        private int _samples;

        public Run(WatchRequest request, long startMs, Func<long> nowMs)
        {
            _nowMs = nowMs;
            _startMs = startMs;
            _change = request.Change;
            _still = request.Still;
            Cells = _change != null && _still != null ? Rectangle.Union(_change.Cells, _still.Cells) : (_change?.Cells ?? _still!.Cells);
            Sample = new byte[Cells.Width * Cells.Height];
            var changeCells = _change == null ? 0 : _change.Cells.Width * _change.Cells.Height;
            _changeBase = new byte[changeCells];
            _changeNow = new byte[changeCells];
            if (_change?.Baseline is { } baseline)
            {
                GameGrid.Extract(baseline, GameGrid.All, _change.Cells, _changeBase);
                _hasBase = true;
            }
            var stillCells = _still == null ? 0 : _still.Cells.Width * _still.Cells.Height;
            _stillGrids = new[] { new byte[stillCells], new byte[stillCells] };
        }

        /// <summary>Every cell either condition needs; what a sample reduces.</summary>
        public Rectangle Cells { get; }

        /// <summary>Where a sample writes <see cref="Cells"/>.</summary>
        public byte[] Sample { get; }

        /// <summary>Judges the sample just written (or, with <paramref name="sampled"/> false, an unchanged picture) at the current time.</summary>
        public bool Evaluate(bool sampled)
        {
            var now = _nowMs();
            if (sampled) _samples++;
            var satisfied = true;
            if (_change != null)
            {
                if (sampled)
                {
                    GameGrid.Extract(Sample, Cells, _change.Cells, _changeNow);
                    if (!_hasBase)
                    {
                        Buffer.BlockCopy(_changeNow, 0, _changeBase, 0, _changeBase.Length);
                        _hasBase = true;
                    }
                    _changeRatio = (double)ScreenSettle.ChangedCells(_changeBase, _changeNow) / _changeBase.Length;
                }
                satisfied &= _changeRatio >= _change.MinChange;
            }
            if (_still != null)
            {
                if (sampled || _tracker == null)
                {
                    var grid = _stillGrids[_stillNext];
                    _stillNext ^= 1;
                    GameGrid.Extract(Sample, Cells, _still.Cells, grid);
                    _tracker ??= new SettleTracker(grid, _startMs, _still.QuietMs, _still.Tolerance);
                    satisfied &= _tracker.Observe(grid, now);
                    _motionRatio = _tracker.LastMotionRatio;
                }
                else
                {
                    // No new picture: nothing moved since the last sample. The reported ratio stays that of the last two
                    // pictures, so a gap in frame delivery at the end of a wait on a moving scene does not report it as still.
                    satisfied &= _tracker.Observe(_tracker.Last!, now);
                }
            }
            return satisfied;
        }

        public WatchResult Result(bool satisfied, long waitedMs, GameCapture.Shot? kept)
            => new(satisfied, (int)waitedMs, _changeRatio, _motionRatio, _samples, kept);
    }
}
