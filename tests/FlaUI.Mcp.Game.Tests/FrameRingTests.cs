using System.Drawing;
using System.Drawing.Imaging;
using PlaywrightWindows.Mcp.Game;

namespace FlaUI.Mcp.Game.Tests;

/// <summary>
/// The frame ring (what it keeps, copies and drops), the change detector (what counts as a change, against which frame) and
/// the capture timer that feeds the ring.
/// </summary>
public class FrameRingTests
{
    private static readonly FrameGeometry Geometry = FrameGeometry.For(new Size(1280, 720), 448, 32);

    /// <summary>A grabber's frame: one buffer for the bytes and one for the thumbnail, both reused for every frame.</summary>
    private sealed class Source
    {
        public readonly byte[] Bytes = new byte[64];
        public readonly byte[] Thumbnail = new byte[ChangeDetector.Cells];
        private readonly GrabbedFrame _frame = new() { Method = "test" };

        public GrabbedFrame Frame(byte fill, byte level, bool thumbnail = true, int width = 448, int height = 256)
        {
            Array.Fill(Bytes, fill);
            Array.Fill(Thumbnail, level);
            _frame.Encoded = Bytes;
            _frame.Thumbnail = thumbnail ? Thumbnail : default;
            _frame.Width = width;
            _frame.Height = height;
            return _frame;
        }
    }

    private static FrameEntry Add(FrameRing ring, GrabbedFrame frame) => ring.Add(frame, Geometry, Environment.TickCount64, DateTime.UtcNow);

    // ---- the ring ----

    [Fact]
    public void Ring_KeepsItsOwnCopyOfEveryFrame_AndDropsTheOldestWhenFull()
    {
        var ring = new FrameRing(4, 2.0);
        var source = new Source();
        Assert.Null(ring.Latest);
        Assert.Empty(ring.Snapshot());

        var first = Add(ring, source.Frame(1, 10));
        Assert.Equal(1, first.Seq);
        Assert.False(ReferenceEquals(source.Bytes, System.Runtime.InteropServices.MemoryMarshal.TryGetArray(first.Encoded, out var segment) ? segment.Array : null),
            "The ring kept the grabber's buffer instead of a copy.");

        // The grabber writes the next frames into the same buffer: what the ring holds must not move.
        for (byte n = 2; n <= 6; n++) Add(ring, source.Frame(n, 10));

        Assert.Equal(4, ring.Count);
        Assert.Equal(4, ring.Capacity);
        Assert.Equal(6, ring.LastSeq);
        var kept = ring.Snapshot();
        Assert.Equal(new long[] { 3, 4, 5, 6 }, kept.Select(e => e.Seq));
        foreach (var entry in kept)
        {
            Assert.Equal(64, entry.Encoded.Length);
            Assert.All(entry.Encoded.ToArray(), b => Assert.Equal((byte)entry.Seq, b));
        }
        Assert.Equal(6, ring.Latest!.Seq);
        Assert.Null(ring.Find(1));
        Assert.Null(ring.Find(2));
        Assert.Null(ring.Find(7));
        Assert.Equal(3, ring.Find(3)!.Seq);
        Assert.Equal(6, ring.Find(6)!.Seq);
        // A reader may keep a frame the ring has dropped: its bytes are still the frame's.
        Assert.All(first.Encoded.ToArray(), b => Assert.Equal((byte)1, b));
        Assert.Equal((448, 256, "image/jpeg", "test"), (first.Width, first.Height, first.MimeType, first.Method));
        Assert.Equal(Geometry, first.Geometry);
    }

    [Fact]
    public async Task Ring_NextAsync_ReturnsTheNewestFrameOnceThereIsANewerOne_OrNullWhenTheTimeRunsOut()
    {
        var ring = new FrameRing(8, 2.0);
        var source = new Source();
        Assert.Null(await ring.NextAsync(0, TimeSpan.FromMilliseconds(30), TimeProvider.System, default));

        Add(ring, source.Frame(1, 10));
        Add(ring, source.Frame(2, 10));
        // Two frames came since the reader looked: it gets the newest.
        Assert.Equal(2, (await ring.NextAsync(0, Timeout.InfiniteTimeSpan, TimeProvider.System, default))!.Seq);
        Assert.Null(await ring.NextAsync(2, TimeSpan.FromMilliseconds(30), TimeProvider.System, default));

        var waiting = ring.NextAsync(2, Timeout.InfiniteTimeSpan, TimeProvider.System, default);
        await Task.Delay(30);
        Assert.False(waiting.IsCompleted);
        Add(ring, source.Frame(3, 10));
        Assert.Equal(3, (await waiting.WaitAsync(TimeSpan.FromSeconds(2)))!.Seq);

        using var cancel = new CancellationTokenSource(30);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ring.NextAsync(3, Timeout.InfiniteTimeSpan, TimeProvider.System, cancel.Token));
    }

    // ---- the change detector ----

    [Theory]
    [InlineData(100, 100, 0.0)]
    [InlineData(100, 101, 1.0)]
    [InlineData(100, 98, 2.0)]
    [InlineData(0, 255, 255.0)]
    public void Detector_TheDifferenceIsTheMeanAbsoluteDifferenceOfTheThumbnails(byte a, byte b, double expected)
    {
        var one = new byte[ChangeDetector.Cells];
        var two = new byte[ChangeDetector.Cells];
        Array.Fill(one, a);
        Array.Fill(two, b);
        Assert.Equal(expected, ChangeDetector.MeanAbsDiff(one, two), 6);
        Assert.Equal(expected, ChangeDetector.MeanAbsDiff(two, one), 6);
    }

    [Fact]
    public void Detector_ThresholdIsInclusive_AndHalfTheCellsChangingByFourIsTwo()
    {
        Assert.Equal((64, 36, 2304), (ChangeDetector.Columns, ChangeDetector.Rows, ChangeDetector.Cells));
        Assert.True(ChangeDetector.IsChange(2.0, 2.0));
        Assert.False(ChangeDetector.IsChange(1.999, 2.0));
        var one = new byte[ChangeDetector.Cells];
        var two = new byte[ChangeDetector.Cells];
        for (var i = 0; i < two.Length; i += 2) two[i] = 4;
        Assert.Equal(2.0, ChangeDetector.MeanAbsDiff(one, two), 6);
        Assert.Throws<ArgumentException>(() => ChangeDetector.MeanAbsDiff(one, new byte[10]));
    }

    /// <summary>A 448x256 picture: a mid-gray scene with per-pixel noise, and optionally a bright block.</summary>
    private static Bitmap Scene(int seed, int noise, Rectangle? block = null, int shift = 0)
    {
        var bitmap = new Bitmap(448, 256, PixelFormat.Format32bppArgb);
        var random = new Random(seed);
        var data = bitmap.LockBits(new Rectangle(0, 0, 448, 256), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
        try
        {
            var row = new byte[448 * 4];
            for (var y = 0; y < 256; y++)
            {
                for (var x = 0; x < 448; x++)
                {
                    var bright = block is { } b && b.Contains(x, y);
                    var value = (byte)Math.Clamp((bright ? 230 : 90 + (x / 8 + y / 8) % 40) + shift + random.Next(-noise, noise + 1), 0, 255);
                    row[x * 4] = row[x * 4 + 1] = row[x * 4 + 2] = value;
                    row[x * 4 + 3] = 255;
                }
                System.Runtime.InteropServices.Marshal.Copy(row, 0, data.Scan0 + y * data.Stride, row.Length);
            }
        }
        finally
        {
            bitmap.UnlockBits(data);
        }
        return bitmap;
    }

    private static byte[] Thumbnail(Bitmap bitmap)
    {
        var thumbnail = new byte[ChangeDetector.Cells];
        ChangeDetector.Thumbnail(bitmap, thumbnail);
        return thumbnail;
    }

    [Fact]
    public void Detector_AnIdlePictureStaysUnderTheThreshold_AndAMovingOneIsWellOverIt()
    {
        const double threshold = 2.0;
        using var still = Scene(1, noise: 4);
        using var stillAgain = Scene(2, noise: 4); // the same scene with other noise in every pixel
        using var moved = Scene(3, noise: 4, block: new Rectangle(40, 40, 120, 120));
        using var movedOn = Scene(4, noise: 4, block: new Rectangle(240, 100, 120, 120));
        using var brighter = Scene(5, noise: 0, shift: 3);
        using var plain = Scene(5, noise: 0);

        var idle = ChangeDetector.MeanAbsDiff(Thumbnail(still), Thumbnail(stillAgain));
        Assert.InRange(idle, 0, 0.99);
        Assert.False(ChangeDetector.IsChange(idle, threshold));

        // A block of 120x120 pixels (12.6 % of the picture) appearing, and then moving somewhere else.
        var appeared = ChangeDetector.MeanAbsDiff(Thumbnail(still), Thumbnail(moved));
        var moving = ChangeDetector.MeanAbsDiff(Thumbnail(moved), Thumbnail(movedOn));
        Assert.True(appeared > 5, $"appeared: {appeared:0.00}");
        Assert.True(moving > 5, $"moving: {moving:0.00}");
        Assert.True(ChangeDetector.IsChange(moving, threshold));

        // The whole picture three levels brighter is a change of three.
        Assert.InRange(ChangeDetector.MeanAbsDiff(Thumbnail(plain), Thumbnail(brighter)), 2.9, 3.1);
    }

    [Fact]
    public void Ring_ComparesWithTheLastKeyframe_SoASlowDriftIsCaught_AndEveryEntryCarriesChangedAndDiff()
    {
        var ring = new FrameRing(16, 2.0);
        var source = new Source();

        var first = Add(ring, source.Frame(1, 100));
        Assert.True(first.Changed);
        Assert.Null(first.Diff);
        Assert.Equal(1, first.Keyframe);

        // One level per frame: against the frame before it nothing ever changes; against the keyframe the second step does.
        var second = Add(ring, source.Frame(2, 101));
        Assert.False(second.Changed);
        Assert.Equal(1.0, second.Diff!.Value, 6);
        Assert.Equal(1, second.Keyframe);

        var third = Add(ring, source.Frame(3, 102));
        Assert.True(third.Changed);
        Assert.Equal(2.0, third.Diff!.Value, 6);
        Assert.Equal(3, third.Keyframe);

        var fourth = Add(ring, source.Frame(4, 103));
        Assert.False(fourth.Changed);
        Assert.Equal(1.0, fourth.Diff!.Value, 6);
        Assert.Equal(3, fourth.Keyframe);

        // Back to the first picture: two levels from the keyframe (the third frame), so a change again.
        var fifth = Add(ring, source.Frame(5, 100));
        Assert.True(fifth.Changed);
        Assert.Equal(2.0, fifth.Diff!.Value, 6);
        Assert.Equal(5, fifth.Keyframe);

        // The threshold is the ring's: with 3.0 the same step of two is no change.
        var coarse = new FrameRing(4, 3.0);
        Add(coarse, source.Frame(1, 100));
        Assert.False(Add(coarse, source.Frame(2, 102)).Changed);
        Assert.True(Add(coarse, source.Frame(3, 103)).Changed);
    }

    [Fact]
    public void Ring_AFrameWithNothingToCompareCountsAsChanged()
    {
        var ring = new FrameRing(8, 2.0);
        var source = new Source();
        Add(ring, source.Frame(1, 100));

        // No thumbnail (a synthetic source): nothing says the picture is the same.
        var blind = Add(ring, source.Frame(2, 100, thumbnail: false));
        Assert.True(blind.Changed);
        Assert.Null(blind.Diff);
        Assert.Equal(2, blind.Keyframe);
        var afterBlind = Add(ring, source.Frame(3, 100));
        Assert.True(afterBlind.Changed);
        Assert.Null(afterBlind.Diff);

        // Another frame size: thumbnails of two sizes of picture are not compared.
        var same = Add(ring, source.Frame(4, 100));
        Assert.False(same.Changed);
        var resized = Add(ring, source.Frame(5, 100, width: 448, height: 320));
        Assert.True(resized.Changed);
        Assert.Null(resized.Diff);
        Assert.Equal(5, resized.Keyframe);
    }

    // ---- the capture timer ----

    private sealed class TimedFrames : IFrameGrabber
    {
        private readonly Source _source = new();
        public int Grabs, FailFirst;
        public Task<GrabbedFrame> GrabAsync(FrameGeometry geometry, CancellationToken cancel)
        {
            var n = Interlocked.Increment(ref Grabs);
            if (n <= FailFirst) throw new InvalidOperationException($"no frame {n}");
            return Task.FromResult(_source.Frame((byte)n, 100));
        }
        public void Dispose() { }
    }

    [Fact]
    public async Task Producer_TakesAFrameAtOnceAndThenOneEveryInterval_AndNoneWhileThereIsNoGeometry()
    {
        var ring = new FrameRing(64, 2.0);
        var frames = new TimedFrames();
        var capture = true;
        var seen = new List<long>();
        await using (var producer = new FrameProducer(ring, frames, TimeProvider.System, 50, () => Volatile.Read(ref capture) ? Geometry : null,
                         entry => { lock (seen) seen.Add(entry.Seq); }))
        {
            producer.Start();
            await Task.Delay(40);
            Assert.True(ring.LastSeq >= 1, "The first frame waits for a tick.");
            await Task.Delay(600);
            Volatile.Write(ref capture, false);
            await Task.Delay(100);
            var stoppedAt = ring.LastSeq;
            await Task.Delay(200);
            Assert.Equal(stoppedAt, ring.LastSeq);
        }
        var entries = ring.Snapshot();
        Assert.InRange(entries.Length, 8, 16);
        lock (seen) Assert.Equal(entries.Select(e => e.Seq), seen);
        var gaps = entries.Zip(entries.Skip(1), (a, b) => (b.Timestamp - a.Timestamp) * 1000.0 / TimeProvider.System.TimestampFrequency).OrderBy(g => g).ToArray();
        var median = gaps[gaps.Length / 2];
        Assert.InRange(median, 35, 80);
        // Stopped: no frame comes after the producer is disposed.
        var after = ring.LastSeq;
        await Task.Delay(150);
        Assert.Equal(after, ring.LastSeq);
    }

    [Fact]
    public async Task Producer_ACaptureThatFailsIsCountedAndTriedAgainSoon_AndASuccessStartsTheCountAgain()
    {
        var ring = new FrameRing(8, 2.0);
        var frames = new TimedFrames { FailFirst = 3 };
        var failures = new List<(int InRow, string Message)>();
        // An interval far longer than the test: every frame here comes from a retry or the first tick.
        await using var producer = new FrameProducer(ring, frames, TimeProvider.System, 10_000, () => Geometry, null,
            (inRow, message) => { lock (failures) failures.Add((inRow, message)); });
        var started = Environment.TickCount64;
        producer.Start();
        var end = started + 3000;
        while (ring.LastSeq == 0 && Environment.TickCount64 < end) await Task.Delay(5);
        Assert.Equal(1, ring.LastSeq);
        Assert.InRange(Environment.TickCount64 - started, 3 * FrameProducer.RetryMs - 20, 1500);
        lock (failures)
        {
            Assert.Equal(new[] { 1, 2, 3 }, failures.Select(f => f.InRow));
            Assert.Equal("no frame 3", failures[^1].Message);
        }
    }
}
