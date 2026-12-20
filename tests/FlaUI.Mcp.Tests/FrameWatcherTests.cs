using System.Drawing;
using System.Drawing.Imaging;
using System.Text.Json;
using PlaywrightWindows.Mcp;
using PlaywrightWindows.Mcp.Core;
using Xunit;

namespace FlaUI.Mcp.Tests;

/// <summary>
/// The frame watcher on synthetic frame series and a manual clock: change against the start and against a given baseline,
/// a region inside and outside the changing area, stillness with motion below and above the tolerance, a frozen picture,
/// timeout, cancellation and no allocation per sample; plus the pieces under it (the region's grid cells, the partial
/// thumbnail and the partial scale, the wait events of a sequence).
/// </summary>
public class FrameWatcherTests
{
    private const int Cells = GameGrid.Columns * GameGrid.Rows;

    /// <summary>A clock that moves only when the watcher sleeps.</summary>
    private sealed class ManualClock
    {
        public long Now;
        public int Sleeps;
        public Action<int>? OnSleep;

        public void Sleep(int ms, CancellationToken cancel)
        {
            cancel.ThrowIfCancellationRequested();
            Sleeps++;
            Now += ms;
            OnSleep?.Invoke(Sleeps);
            cancel.ThrowIfCancellationRequested();
        }
    }

    /// <summary>
    /// A game whose picture is a list of whole grids, each shown from its start time on (a new frame every
    /// <paramref name="frameMs"/> when a series repeats). Sampling copies the wanted cells and allocates nothing.
    /// </summary>
    private sealed class SyntheticGame : IGridSampler
    {
        private readonly ManualClock _clock;
        private readonly Func<long, int> _frameAt;
        private readonly IReadOnlyList<byte[]> _frames;

        public SyntheticGame(ManualClock clock, IReadOnlyList<byte[]> frames, Func<long, int> frameAt)
        {
            _clock = clock;
            _frames = frames;
            _frameAt = frameAt;
        }

        public string Method => "synthetic";
        public int IntervalMs => FrameWatcher.FrameSampleMs;
        public int Samples { get; private set; }

        public WatchSample Sample(Rectangle cells, byte[] into, long seen, Func<bool, bool> evaluate, CancellationToken cancel)
        {
            var index = _frameAt(_clock.Now);
            if (index == seen) return new WatchSample(index, evaluate(false), null);
            Samples++;
            GameGrid.Extract(_frames[index], GameGrid.All, cells, into);
            return new WatchSample(index, evaluate(true), null);
        }

        public void Dispose()
        {
        }
    }

    private static byte[] Flat(byte value) => Enumerable.Repeat(value, Cells).ToArray();

    private static byte[] With(byte[] grid, Rectangle cells, byte value)
    {
        var copy = (byte[])grid.Clone();
        for (var y = cells.Top; y < cells.Bottom; y++)
        for (var x = cells.Left; x < cells.Right; x++)
            copy[y * GameGrid.Columns + x] = value;
        return copy;
    }

    /// <summary>A grid where <paramref name="count"/> cells (spread over the grid) differ from the flat 50 by 100, chosen by <paramref name="seed"/>.</summary>
    private static byte[] Sparkle(int count, int seed)
    {
        var grid = Flat(50);
        for (var i = 0; i < count; i++) grid[(seed * 7919 + i * 337) % Cells] = 150;
        return grid;
    }

    private static readonly Rectangle Hud = new(10, 10, 20, 10); // 200 cells
    private static readonly Rectangle Elsewhere = new(100, 60, 30, 20);

    private static (FrameWatcher Watcher, ManualClock Clock) Manual()
    {
        var clock = new ManualClock();
        return (new FrameWatcher(() => clock.Now, clock.Sleep), clock);
    }

    [Fact]
    public void Change_AgainstTheStart_IsSatisfiedSoonAfterTheRegionChanges()
    {
        var (watcher, clock) = Manual();
        var before = Flat(50);
        var game = new SyntheticGame(clock, new[] { before, With(before, Hud, 200) }, t => t < 300 ? 0 : 1);
        var result = watcher.Wait(game, new WatchRequest(2000, new ChangeCondition(Hud, 0.02), null), null, CancellationToken.None);
        Assert.True(result.Satisfied);
        Assert.InRange(result.WaitedMs, 300, 300 + FrameWatcher.FrameSampleMs);
        Assert.Equal(1.0, result.ChangeRatio);
        Assert.Null(result.MotionRatio);
    }

    [Fact]
    public void Change_OutsideTheRegion_TimesOut_InsideIsSatisfied()
    {
        var (watcher, clock) = Manual();
        var before = Flat(50);
        var frames = new[] { before, With(before, Hud, 200) };
        var outside = watcher.Wait(new SyntheticGame(clock, frames, t => t < 100 ? 0 : 1),
            new WatchRequest(1000, new ChangeCondition(Elsewhere, 0.02), null), null, CancellationToken.None);
        Assert.False(outside.Satisfied);
        Assert.True(outside.WaitedMs >= 1000, $"Timed out after {outside.WaitedMs} ms, before its 1000 ms.");
        Assert.Equal(0.0, outside.ChangeRatio);

        // A region that overlaps the change by a quarter: 50 of 200 cells, above the default 2 %.
        clock.Now = 0;
        var overlapping = new Rectangle(Hud.Right - 5, Hud.Top, 20, 10);
        var inside = watcher.Wait(new SyntheticGame(clock, frames, t => t < 100 ? 0 : 1),
            new WatchRequest(1000, new ChangeCondition(overlapping, 0.02), null), null, CancellationToken.None);
        Assert.True(inside.Satisfied);
        Assert.Equal(0.25, inside.ChangeRatio);
    }

    [Fact]
    public void Change_BelowMinChange_IsNotAChange()
    {
        var (watcher, clock) = Manual();
        var before = Flat(50);
        var small = With(before, new Rectangle(Hud.X, Hud.Y, 3, 1), 200); // 3 of 200 cells: 1.5 %
        var frames = new[] { before, small };
        var result = watcher.Wait(new SyntheticGame(clock, frames, t => t < 100 ? 0 : 1),
            new WatchRequest(500, new ChangeCondition(Hud, 0.02), null), null, CancellationToken.None);
        Assert.False(result.Satisfied);
        Assert.Equal(0.015, result.ChangeRatio!.Value, 6);

        clock.Now = 0;
        result = watcher.Wait(new SyntheticGame(clock, frames, t => t < 100 ? 0 : 1),
            new WatchRequest(500, new ChangeCondition(Hud, 0.01), null), null, CancellationToken.None);
        Assert.True(result.Satisfied);
    }

    [Fact]
    public void Change_AgainstAGivenBaseline_ComparesWithThatPicture()
    {
        var (watcher, clock) = Manual();
        var now = With(Flat(50), Hud, 200);
        var still = new SyntheticGame(clock, new[] { now }, _ => 0);

        // The picture already differs from the baseline in the region: satisfied on the first sample.
        var result = watcher.Wait(still, new WatchRequest(1000, new ChangeCondition(Hud, 0.02, Flat(50)), null), null, CancellationToken.None);
        Assert.True(result.Satisfied);
        Assert.Equal(0, result.WaitedMs);
        Assert.Equal(1.0, result.ChangeRatio);

        // The same picture as the baseline: no change, whatever happens elsewhere.
        clock.Now = 0;
        var elsewhere = new SyntheticGame(clock, new[] { now, With(now, Elsewhere, 0) }, t => t < 100 ? 0 : 1);
        result = watcher.Wait(elsewhere, new WatchRequest(400, new ChangeCondition(Hud, 0.02, now), null), null, CancellationToken.None);
        Assert.False(result.Satisfied);
        Assert.Equal(0.0, result.ChangeRatio);
    }

    [Fact]
    public void Still_MotionBelowTheTolerance_IsSatisfiedAfterTheQuietTime()
    {
        var (watcher, clock) = Manual();
        // A new frame every 16 ms, each with 40 other cells lit: at most 80 cells (0.35 %) differ between two samples,
        // under the 0.5 % default.
        var frames = Enumerable.Range(0, 400).Select(i => Sparkle(40, i)).ToArray();
        var game = new SyntheticGame(clock, frames, t => (int)(t / 16));
        var result = watcher.Wait(game, new WatchRequest(2000, null, new StillCondition(GameGrid.All, 200, ScreenSettle.MotionRatio)), null, CancellationToken.None);
        Assert.True(result.Satisfied);
        Assert.InRange(result.WaitedMs, 200, 200 + FrameWatcher.FrameSampleMs);
        Assert.InRange(result.MotionRatio!.Value, 0.001, ScreenSettle.MotionRatio);
    }

    [Fact]
    public void Still_MotionAboveTheTolerance_TimesOut_AndAHigherToleranceAcceptsIt()
    {
        var (watcher, clock) = Manual();
        // 1 % of the cells lit, a different 1 % in every frame: about 2 % differ between samples.
        var frames = Enumerable.Range(0, 400).Select(i => Sparkle(Cells / 100, i)).ToArray();
        var game = new SyntheticGame(clock, frames, t => (int)(t / 16));
        var result = watcher.Wait(game, new WatchRequest(1000, null, new StillCondition(GameGrid.All, 200, ScreenSettle.MotionRatio)), null, CancellationToken.None);
        Assert.False(result.Satisfied);
        Assert.True(result.MotionRatio > ScreenSettle.MotionRatio, $"Motion ratio {result.MotionRatio}.");

        clock.Now = 0;
        result = watcher.Wait(new SyntheticGame(clock, frames, t => (int)(t / 16)),
            new WatchRequest(1000, null, new StillCondition(GameGrid.All, 200, 0.05)), null, CancellationToken.None);
        Assert.True(result.Satisfied);
    }

    [Fact]
    public void Still_AGapInFrameDeliveryAtTheEnd_StillReportsTheMotionOfTheLastPictures()
    {
        var (watcher, clock) = Manual();
        // A moving scene whose frames stop arriving for the last 100 ms of the wait (shorter than the quiet time).
        var frames = Enumerable.Range(0, 400).Select(i => Sparkle(Cells / 100, i)).ToArray();
        var game = new SyntheticGame(clock, frames, t => (int)(Math.Min(t, 900) / 16));
        var result = watcher.Wait(game, new WatchRequest(1000, null, new StillCondition(GameGrid.All, 200, ScreenSettle.MotionRatio)), null, CancellationToken.None);
        Assert.False(result.Satisfied);
        Assert.True(result.MotionRatio > ScreenSettle.MotionRatio, $"Motion ratio {result.MotionRatio}.");
    }

    [Fact]
    public void Still_OnAFrozenPicture_IsSatisfiedWithoutNewFrames_AndARegionIgnoresMotionElsewhere()
    {
        var (watcher, clock) = Manual();
        var frozen = new SyntheticGame(clock, new[] { Flat(80) }, _ => 0);
        var result = watcher.Wait(frozen, new WatchRequest(1000, null, new StillCondition(GameGrid.All, 200, ScreenSettle.MotionRatio)), null, CancellationToken.None);
        Assert.True(result.Satisfied);
        Assert.Equal(1, frozen.Samples);
        Assert.Equal(0.0, result.MotionRatio);

        // Everything outside the HUD changes in every frame; the HUD itself never does.
        clock.Now = 0;
        var frames = Enumerable.Range(0, 200).Select(i => With(Flat((byte)(i * 37 % 256)), Hud, 128)).ToArray();
        var animated = new SyntheticGame(clock, frames, t => (int)(t / 16));
        result = watcher.Wait(animated, new WatchRequest(1000, null, new StillCondition(Hud, 200, ScreenSettle.MotionRatio)), null, CancellationToken.None);
        Assert.True(result.Satisfied);
        clock.Now = 0;
        result = watcher.Wait(new SyntheticGame(clock, frames, t => (int)(t / 16)),
            new WatchRequest(600, null, new StillCondition(GameGrid.All, 200, ScreenSettle.MotionRatio)), null, CancellationToken.None);
        Assert.False(result.Satisfied);
    }

    [Fact]
    public void ChangeAndStill_MustHoldOnTheSameSample()
    {
        var (watcher, clock) = Manual();
        var before = Flat(50);
        // The HUD changes at 100 ms and flickers from sample to sample (samples are 33 ms apart on this clock) until
        // 400 ms; its last flicker is the sample at 396 ms, so it is still from then on and quiet 200 ms later.
        var frames = new[] { before, With(before, Hud, 200), With(before, Hud, 120), With(before, Hud, 200) };
        var game = new SyntheticGame(clock, frames, t => t < 100 ? 0 : t < 400 ? 1 + (int)(t / 33 % 2) : 3);
        var result = watcher.Wait(game, new WatchRequest(2000, new ChangeCondition(Hud, 0.02), new StillCondition(Hud, 200, ScreenSettle.MotionRatio)),
            null, CancellationToken.None);
        Assert.True(result.Satisfied);
        Assert.InRange(result.WaitedMs, 596, 596 + FrameWatcher.FrameSampleMs);
        Assert.Equal(1.0, result.ChangeRatio);
    }

    [Fact]
    public void Cancellation_EndsTheWait_AndTheCheckCanEndItToo()
    {
        var (watcher, clock) = Manual();
        using var cancel = new CancellationTokenSource();
        clock.OnSleep = sleeps => { if (sleeps == 3) cancel.Cancel(); };
        var game = new SyntheticGame(clock, new[] { Flat(50) }, _ => 0);
        Assert.ThrowsAny<OperationCanceledException>(() =>
            watcher.Wait(game, new WatchRequest(5000, new ChangeCondition(GameGrid.All, 0.02), null), null, cancel.Token));
        Assert.Equal(3, clock.Sleeps);

        clock.OnSleep = null;
        var checks = 0;
        var ex = Assert.Throws<ToolException>(() => watcher.Wait(game, new WatchRequest(5000, new ChangeCondition(GameGrid.All, 0.02), null),
            () => { if (++checks == 4) throw new ToolException("user_active", "the user moved"); }, CancellationToken.None));
        Assert.Equal("user_active", ex.Code);
    }

    [Fact]
    public async Task WaitAsync_OnTheRealClock_TimesOutAndCancels()
    {
        var game = new SyntheticGame(new ManualClock(), new[] { Flat(50) }, _ => 0);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var result = await FrameWatcher.System.WaitAsync(game, new WatchRequest(150, new ChangeCondition(GameGrid.All, 0.02), null), null, CancellationToken.None);
        Assert.False(result.Satisfied);
        Assert.InRange(sw.ElapsedMilliseconds, 140, 2000);

        using var cancel = new CancellationTokenSource(100);
        sw.Restart();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            FrameWatcher.System.WaitAsync(game, new WatchRequest(10000, new ChangeCondition(GameGrid.All, 0.02), null), null, cancel.Token));
        Assert.True(sw.ElapsedMilliseconds < 2000, $"Cancellation took {sw.ElapsedMilliseconds} ms.");
    }

    /// <summary>
    /// A sample allocates nothing: the watcher allocates its grids, its tracker and one delegate per wait, and each sample
    /// writes into those (the synthetic sampler allocates nothing either). So a wait of a thousand samples allocates what a
    /// wait of ten does; the bound below is under one byte per extra sample, and the smallest .NET object is 24 bytes.
    /// </summary>
    [Fact]
    public void Samples_AllocateNothing()
    {
        var frames = Enumerable.Range(0, 64).Select(i => Sparkle(Cells / 50, i)).ToArray();
        long Allocated(int timeoutMs)
        {
            var (watcher, clock) = Manual();
            var game = new SyntheticGame(clock, frames, t => (int)(t / 16) % frames.Length);
            // Neither condition can hold (0.9 of the HUD never changes, the quiet time is longer than the wait), so every
            // sample is reduced and judged until the time is up.
            var request = new WatchRequest(timeoutMs, new ChangeCondition(Hud, 0.9), new StillCondition(Elsewhere, 100_000_000, ScreenSettle.MotionRatio));
            var before = GC.GetAllocatedBytesForCurrentThread();
            var result = watcher.Wait(game, request, null, CancellationToken.None);
            var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.False(result.Satisfied);
            return allocated;
        }

        Allocated(330); // JIT and first-use work
        var small = Allocated(330);
        var large = Allocated(33_000);
        Assert.True(large - small < 990, $"A wait of about 1000 samples allocated {large} bytes, one of about 10 allocated {small}.");
    }

    // ----- the region's cells -----

    private static ImageFrame GameFrame(Rectangle client, int maxEdge)
    {
        var size = GameCapture.FitSize(client.Size, maxEdge);
        return new ImageFrame("s1", "screenshot", client, size.Width, size.Height, (double)size.Width / client.Width, 1, "w1", DateTime.UtcNow)
        {
            Game = true, Client = client
        };
    }

    [Fact]
    public void CellsOf_WidensARegionToTheCellsItTouches_AtAnyScale()
    {
        // 1280x720 at 1:1: a cell is 6.67 x 6 pixels.
        var window = GameFrame(new Rectangle(101, 81, 1280, 720), 1568);
        Assert.Equal(Rectangle.FromLTRB(153, 20, 183, 60), GameGrid.CellsOf(window, new RectangleF(1024, 120, 192, 240)));
        Assert.Equal(GameGrid.All, GameGrid.CellsOf(window, new RectangleF(0, 0, 1280, 720)));

        // 3840x2160 scaled to 1568x882: the same fractions (inset by an image pixel, clear of the cell edges) give the
        // same cells.
        var full = GameFrame(new Rectangle(0, 0, 3840, 2160), 1568);
        Assert.Equal(Rectangle.FromLTRB(153, 20, 183, 60), GameGrid.CellsOf(full, new RectangleF(1255.4f, 148, 233.2f, 292)));

        // A zoom shows part of the client area: its pixels are placed through its own mapping.
        var zoom = new ImageFrame("z2", "zoom", new Rectangle(101 + 640, 81 + 360, 320, 180), 1280, 720, 4, 1, "w1", DateTime.UtcNow)
        {
            Game = true, Client = new Rectangle(101, 81, 1280, 720)
        };
        Assert.Equal(new Rectangle(96, 60, 48, 30), GameGrid.CellsOf(zoom, new RectangleF(0, 0, 1280, 720)));

        // Clipped to the image; outside it, or on a frame without a client area, it is refused.
        Assert.Equal(Rectangle.FromLTRB(183, 110, 192, 120), GameGrid.CellsOf(window, new RectangleF(1220, 660, 500, 500)));
        Assert.Equal("bad_request", Assert.Throws<ToolException>(() => GameGrid.CellsOf(window, new RectangleF(2000, 10, 50, 50))).Code);
        var desktop = new ImageFrame("s3", "screenshot", new Rectangle(0, 0, 800, 600), 800, 600, 1, 1, null, DateTime.UtcNow);
        Assert.Equal("bad_request", Assert.Throws<ToolException>(() => GameGrid.CellsOf(desktop, new RectangleF(0, 0, 10, 10))).Code);
    }

    // ----- partial thumbnail and partial scale -----

    private static Bitmap Noise(int width, int height, int seed)
    {
        var bitmap = new Bitmap(width, height, PixelFormat.Format32bppArgb);
        var random = new Random(seed);
        var data = bitmap.LockBits(new Rectangle(0, 0, width, height), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
        var bytes = new byte[data.Stride * height];
        random.NextBytes(bytes);
        System.Runtime.InteropServices.Marshal.Copy(bytes, 0, data.Scan0, bytes.Length);
        bitmap.UnlockBits(data);
        return bitmap;
    }

    [Theory]
    [InlineData(1280, 720)]
    [InlineData(1568, 882)]
    [InlineData(150, 100)]
    public unsafe void ThumbnailCells_FromJustTheirPixels_EqualThoseCellsOfTheWholeThumbnail(int width, int height)
    {
        using var bitmap = Noise(width, height, width);
        var whole = GameGrid.Of(bitmap);
        var cells = Rectangle.FromLTRB(37, 11, 121, 95);
        var pixels = ImageOps.ThumbnailPixels(width, height, GameGrid.Columns, GameGrid.Rows, cells);

        // Only the cells' pixels are copied, as a sampler copies them out of a frame.
        var stride = pixels.Width * 4;
        var part = new byte[stride * pixels.Height];
        var data = bitmap.LockBits(pixels, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        for (var y = 0; y < pixels.Height; y++)
        {
            System.Runtime.InteropServices.Marshal.Copy(data.Scan0 + y * data.Stride, part, y * stride, stride);
        }
        bitmap.UnlockBits(data);
        var into = new byte[cells.Width * cells.Height];
        fixed (byte* p = part)
        {
            ImageOps.ThumbnailCells(p - (long)pixels.Y * stride - pixels.X * 4, stride, width, height, GameGrid.Columns, GameGrid.Rows, cells, into);
        }
        var expected = new byte[into.Length];
        GameGrid.Extract(whole, GameGrid.All, cells, expected);
        Assert.Equal(expected, into);
    }

    [Theory]
    [InlineData(3840, 2160, 1568, 882)]
    [InlineData(1282, 752, 640, 375)]
    [InlineData(300, 200, 450, 300)]
    public unsafe void ScaleRegion_FromItsSourceRect_EqualsThosePixelsOfTheWholeScale(int sourceWidth, int sourceHeight, int width, int height)
    {
        var random = new Random(sourceWidth);
        var source = new byte[sourceWidth * sourceHeight * 4];
        random.NextBytes(source);
        var whole = new byte[width * height * 4];
        fixed (byte* s = source)
        fixed (byte* d = whole)
        {
            new FrameScaler().Scale(s, sourceWidth * 4, sourceWidth, sourceHeight, d, width * 4, width, height);
        }

        var output = Rectangle.FromLTRB(width / 5, height / 3, width / 2 + 7, height - 3);
        var scaler = new FrameScaler();
        var span = scaler.SourceRect(sourceWidth, sourceHeight, width, height, output);
        var part = new byte[span.Width * span.Height * 4];
        for (var y = 0; y < span.Height; y++)
        {
            Array.Copy(source, ((span.Y + y) * sourceWidth + span.X) * 4, part, y * span.Width * 4, span.Width * 4);
        }
        var region = new byte[output.Width * output.Height * 4];
        fixed (byte* p = part)
        fixed (byte* r = region)
        {
            var partStride = span.Width * 4;
            scaler.ScaleRegion(p - (long)span.Y * partStride - span.X * 4, partStride, sourceWidth, sourceHeight, r, output.Width * 4, width, height, output);
        }
        for (var y = 0; y < output.Height; y++)
        {
            Assert.Equal(whole.AsSpan(((output.Y + y) * width + output.X) * 4, output.Width * 4).ToArray(),
                region.AsSpan(y * output.Width * 4, output.Width * 4).ToArray());
        }
    }

    // ----- the wait events of a sequence -----

    private static IReadOnlyList<GameEvent> Parse(string eventsJson)
    {
        using var doc = JsonDocument.Parse("{\"events\":" + eventsJson + "}");
        return GameSequence.Parse(doc.RootElement.Clone());
    }

    [Fact]
    public void Sequence_ParsesWaitChangeAndWaitStill()
    {
        var events = Parse("""
            [
              {"do":"wait_change","timeout_ms":2000},
              {"do":"wait_change","timeout_ms":500,"region":{"x":10,"y":20,"width":30,"height":40},"image_id":"s4","min_change":0.1,"since":"s3"},
              {"do":"wait_still","timeout_ms":3000},
              {"do":"wait_still","timeout_ms":900,"quiet_ms":150,"tolerance":0.05,"region":{"x":1,"y":2,"width":3,"height":4}}
            ]
            """);
        Assert.Equal((GameEventKind.WaitChange, 2000, FrameWatcher.DefaultMinChange), (events[0].Kind, events[0].Ms, events[0].MinChange));
        Assert.Null(events[0].Region);
        Assert.Null(events[0].Since);
        Assert.Equal(new RectangleF(10, 20, 30, 40), events[1].Region);
        Assert.Equal(("s4", 0.1, "s3"), (events[1].ImageId, events[1].MinChange, events[1].Since));
        Assert.Equal((GameEventKind.WaitStill, 3000, ScreenSettle.QuietMs, ScreenSettle.MotionRatio), (events[2].Kind, events[2].Ms, events[2].QuietMs, events[2].Tolerance));
        Assert.Equal((150, 0.05), (events[3].QuietMs, events[3].Tolerance));
        Assert.Equal(2000 + 500 + 3000 + 900, events.Sum(e => e.PlannedMs));
    }

    [Theory]
    [InlineData("[{\"do\":\"wait_change\"}]")]
    [InlineData("[{\"do\":\"wait_still\",\"timeout_ms\":0}]")]
    [InlineData("[{\"do\":\"wait_change\",\"timeout_ms\":20000}]")]
    [InlineData("[{\"do\":\"wait_change\",\"timeout_ms\":100,\"min_change\":0}]")]
    [InlineData("[{\"do\":\"wait_change\",\"timeout_ms\":100,\"min_change\":1.5}]")]
    [InlineData("[{\"do\":\"wait_still\",\"timeout_ms\":100,\"tolerance\":-0.1}]")]
    [InlineData("[{\"do\":\"wait_still\",\"timeout_ms\":100,\"tolerance\":\"low\"}]")]
    [InlineData("[{\"do\":\"wait_still\",\"timeout_ms\":100,\"region\":{\"x\":0,\"y\":0,\"width\":0,\"height\":5}}]")]
    [InlineData("[{\"do\":\"wait_still\",\"timeout_ms\":100,\"region\":{\"x\":0,\"y\":0,\"width\":5}}]")]
    public void Sequence_RejectsBadWaits(string eventsJson)
    {
        Assert.Equal("bad_request", Assert.Throws<ToolException>(() => Parse(eventsJson)).Code);
    }

    [Fact]
    public void Sequence_CountsWaitTimeoutsAgainstTheCallBudget()
    {
        var waits = "[" + string.Join(",", Enumerable.Repeat("{\"do\":\"wait_change\",\"timeout_ms\":10000}", 4)) + "]";
        Assert.Throws<ToolException>(() => Parse(waits));
    }
}
