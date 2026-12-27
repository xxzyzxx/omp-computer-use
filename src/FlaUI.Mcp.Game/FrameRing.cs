using System.Drawing;
using PlaywrightWindows.Mcp.Core;

namespace PlaywrightWindows.Mcp.Game;

/// <summary>
/// The change detector of the frame ring: a frame is reduced to a <see cref="Columns"/> x <see cref="Rows"/> grayscale
/// thumbnail (each cell the mean luminance of the pixels it covers, <see cref="ImageOps.Thumbnail(Bitmap, byte[], int, int)"/>),
/// and two frames differ by the mean absolute difference of their thumbnails, 0 to 255. Pure arithmetic over bytes.
/// </summary>
public static class ChangeDetector
{
    public const int Columns = 64, Rows = 36, Cells = Columns * Rows;

    /// <summary>The thumbnail of <paramref name="image"/> written into <paramref name="into"/> (<see cref="Cells"/> bytes, reused by the caller).</summary>
    public static void Thumbnail(Bitmap image, byte[] into) => ImageOps.Thumbnail(image, into, Columns, Rows);

    /// <summary>The mean absolute difference of two thumbnails of the same length, 0 (identical) to 255.</summary>
    public static double MeanAbsDiff(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b)
    {
        if (a.Length != b.Length) throw new ArgumentException("The thumbnails have different sizes.");
        if (a.Length == 0) return 0;
        long sum = 0;
        for (var i = 0; i < a.Length; i++) sum += Math.Abs(a[i] - b[i]);
        return (double)sum / a.Length;
    }

    /// <summary>A difference of at least the threshold is a change.</summary>
    public static bool IsChange(double diff, double threshold) => diff >= threshold;
}

/// <summary>
/// One frame as the ring keeps it. Immutable, with its own copy of the encoded bytes (the grabber reuses its buffer), so a
/// reader may keep it for as long as it likes, also after the ring has dropped it.
/// </summary>
public sealed class FrameEntry
{
    /// <summary>1, 2, 3, ... in capture order over the whole run; the <c>n</c> of the episode's <c>f-&lt;n&gt;.jpg</c>.</summary>
    public required long Seq { get; init; }

    /// <summary>The <see cref="TimeProvider"/> timestamp of the capture tick that took the frame.</summary>
    public required long Timestamp { get; init; }

    /// <summary>The wall-clock time of the capture tick (UTC).</summary>
    public required DateTime Utc { get; init; }

    public required ReadOnlyMemory<byte> Encoded { get; init; }
    public required string MimeType { get; init; }
    public required int Width { get; init; }
    public required int Height { get; init; }

    /// <summary>The geometry the frame was taken with: a step only answers a frame of its own geometry.</summary>
    public FrameGeometry Geometry { get; init; }

    /// <summary>The frame's geometry for binding a pointer action (null for frames of a synthetic source).</summary>
    public ImageFrame? Frame { get; init; }

    /// <summary>
    /// The frame differs from the ring's keyframe before it by at least the threshold, and is the keyframe from here on. True
    /// also where nothing could be compared: the first frame, a frame of another size, a frame without a thumbnail.
    /// </summary>
    public bool Changed { get; init; }

    /// <summary>The mean absolute difference from the keyframe before it (0..255); null where nothing could be compared.</summary>
    public double? Diff { get; init; }

    /// <summary>
    /// The <see cref="Seq"/> of the keyframe this frame belongs to (its own when <see cref="Changed"/>): two frames with the
    /// same keyframe show the same picture as far as the detector can tell.
    /// </summary>
    public long Keyframe { get; init; }

    public double CaptureMs { get; init; }
    public double EncodeMs { get; init; }
    public string Method { get; init; } = "";

    /// <summary>
    /// The episode's file of a picture that is not a frame of the ring (an orientation pass's montage, <c>m-&lt;n&gt;.jpg</c>);
    /// null for a ring frame, whose file follows from its <see cref="Seq"/>.
    /// </summary>
    public string? File { get; init; }
}

/// <summary>
/// The run's frame memory: the newest <see cref="Capacity"/> frames in capture order, each a copy (<see cref="FrameEntry"/>),
/// with the change detector's verdict against the last keyframe. A keyframe is a frame that differed from the keyframe before
/// it by at least the threshold; comparing with the keyframe rather than with the previous frame also catches a picture that
/// drifts slowly. One writer (the <see cref="FrameProducer"/>), any number of readers; every member is safe to call from any
/// thread. The ring is a store, not a model session: the engine caches a picture's encoding by its content, so sending a kept
/// frame again is cheap.
/// </summary>
public sealed class FrameRing
{
    private readonly object _lock = new();
    private readonly FrameEntry?[] _entries;
    private readonly double _threshold;
    private readonly byte[] _keyThumbnail = new byte[ChangeDetector.Cells];
    private bool _haveKey;
    private int _keyWidth, _keyHeight;
    private long _keySeq, _seq;
    private int _count, _next;
    private TaskCompletionSource _arrival = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public FrameRing(int capacity, double threshold)
    {
        if (capacity < 1) throw new ArgumentOutOfRangeException(nameof(capacity));
        _entries = new FrameEntry?[capacity];
        _threshold = threshold;
    }

    public int Capacity => _entries.Length;

    public int Count
    {
        get
        {
            lock (_lock) return _count;
        }
    }

    /// <summary>The <see cref="FrameEntry.Seq"/> of the newest frame; 0 before the first.</summary>
    public long LastSeq
    {
        get
        {
            lock (_lock) return _seq;
        }
    }

    public FrameEntry? Latest
    {
        get
        {
            lock (_lock) return _count == 0 ? null : _entries[(_next - 1 + _entries.Length) % _entries.Length];
        }
    }

    /// <summary>
    /// Adds a frame: its encoded bytes are copied (the grabber's buffer is reused by the next grab), it is compared with the
    /// last keyframe, and the oldest frame is dropped when the ring is full.
    /// </summary>
    public FrameEntry Add(GrabbedFrame frame, FrameGeometry geometry, long timestamp, DateTime utc)
    {
        var bytes = frame.Encoded.ToArray();
        var thumbnail = frame.Thumbnail.Span;
        lock (_lock)
        {
            var seq = ++_seq;
            double? diff = null;
            var changed = true;
            if (thumbnail.Length == ChangeDetector.Cells)
            {
                if (_haveKey && _keyWidth == frame.Width && _keyHeight == frame.Height)
                {
                    diff = ChangeDetector.MeanAbsDiff(thumbnail, _keyThumbnail);
                    changed = ChangeDetector.IsChange(diff.Value, _threshold);
                }
                if (changed)
                {
                    thumbnail.CopyTo(_keyThumbnail);
                    (_haveKey, _keyWidth, _keyHeight) = (true, frame.Width, frame.Height);
                }
            }
            else
            {
                // No thumbnail: nothing says the picture is the same, so it counts as changed.
                _haveKey = false;
            }
            if (changed) _keySeq = seq;
            var entry = new FrameEntry
            {
                Seq = seq,
                Timestamp = timestamp,
                Utc = utc,
                Encoded = bytes,
                MimeType = frame.MimeType,
                Width = frame.Width,
                Height = frame.Height,
                Geometry = geometry,
                Frame = frame.Frame,
                Changed = changed,
                Diff = diff,
                Keyframe = _keySeq,
                CaptureMs = frame.CaptureMs,
                EncodeMs = frame.EncodeMs,
                Method = frame.Method
            };
            _entries[_next] = entry;
            _next = (_next + 1) % _entries.Length;
            if (_count < _entries.Length) _count++;
            var arrived = _arrival;
            _arrival = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            arrived.TrySetResult();
            return entry;
        }
    }

    /// <summary>The frame with that <see cref="FrameEntry.Seq"/>, or null when the ring never had it or has dropped it.</summary>
    public FrameEntry? Find(long seq)
    {
        lock (_lock)
        {
            if (seq > _seq || seq <= _seq - _count) return null;
            return _entries[(int)((_next - 1 - (_seq - seq) + 2L * _entries.Length) % _entries.Length)];
        }
    }

    /// <summary>The frames the ring holds, oldest first.</summary>
    public FrameEntry[] Snapshot()
    {
        lock (_lock)
        {
            var result = new FrameEntry[_count];
            for (var i = 0; i < _count; i++) result[i] = _entries[(_next - _count + i + _entries.Length) % _entries.Length]!;
            return result;
        }
    }

    /// <summary>
    /// The newest frame once one newer than <paramref name="afterSeq"/> is there; null when <paramref name="timeout"/>
    /// (<see cref="Timeout.InfiniteTimeSpan"/> for none) runs out first.
    /// </summary>
    public async Task<FrameEntry?> NextAsync(long afterSeq, TimeSpan timeout, TimeProvider time, CancellationToken cancel)
    {
        var start = time.GetTimestamp();
        while (true)
        {
            Task arrival;
            lock (_lock)
            {
                if (_seq > afterSeq) return _entries[(_next - 1 + _entries.Length) % _entries.Length];
                arrival = _arrival.Task;
            }
            var left = Timeout.InfiniteTimeSpan;
            if (timeout != Timeout.InfiniteTimeSpan)
            {
                left = timeout - time.GetElapsedTime(start);
                if (left <= TimeSpan.Zero) return null;
            }
            try
            {
                await arrival.WaitAsync(left, time, cancel);
            }
            catch (TimeoutException)
            {
                return null;
            }
        }
    }
}

/// <summary>
/// The ring's producer: a timer that takes one frame of the game every <c>frameIntervalMs</c> and adds it to the ring, the
/// first one at once. A tick takes no frame while its geometry function returns null (the run is not running, the window is
/// minimized). A capture that fails is reported with the count of failures in a row and tried again after
/// <see cref="RetryMs"/> instead of at the next tick. The grabber is used by this loop only. The period can be changed while
/// the timer runs (<see cref="IntervalMs"/>: the load governor doubles it while others use the engine); the change is
/// taken up after the frame in hand, and the next tick comes one new period later.
/// </summary>
public sealed class FrameProducer : IAsyncDisposable
{
    public const int RetryMs = 50, StopWaitMs = 2000;

    private readonly FrameRing _ring;
    private readonly IFrameGrabber _grabber;
    private readonly TimeProvider _time;
    private readonly TimeSpan _interval;
    private volatile int _intervalMs;
    private readonly Func<FrameGeometry?> _geometry;
    private readonly Action<FrameEntry>? _onFrame;
    private readonly Action<int, string>? _onFailure;
    private readonly CancellationTokenSource _stop = new();
    private Task _loop = Task.CompletedTask;

    public FrameProducer(FrameRing ring, IFrameGrabber grabber, TimeProvider time, int intervalMs, Func<FrameGeometry?> geometry,
        Action<FrameEntry>? onFrame = null, Action<int, string>? onFailure = null)
    {
        _ring = ring;
        _grabber = grabber;
        _time = time;
        _interval = TimeSpan.FromMilliseconds(Math.Max(1, intervalMs));
        _intervalMs = Math.Max(1, intervalMs);
        _geometry = geometry;
        _onFrame = onFrame;
        _onFailure = onFailure;
    }

    /// <summary>The timer's period in milliseconds, as it is now.</summary>
    public int IntervalMs
    {
        get => _intervalMs;
        set => _intervalMs = Math.Max(1, value);
    }

    public void Start() => _loop = Task.Run(RunAsync);

    private async Task RunAsync()
    {
        using var timer = new PeriodicTimer(_interval, _time);
        var failures = 0;
        var retry = TimeSpan.FromMilliseconds(Math.Min(RetryMs, _interval.TotalMilliseconds));
        try
        {
            while (true)
            {
                var failed = false;
                try
                {
                    if (_geometry() is { } geometry)
                    {
                        var tick = _time.GetTimestamp();
                        var utc = _time.GetUtcNow().UtcDateTime;
                        var frame = await _grabber.GrabAsync(geometry, _stop.Token);
                        var entry = _ring.Add(frame, geometry, tick, utc);
                        failures = 0;
                        _onFrame?.Invoke(entry);
                    }
                }
                catch (Exception ex) when (ex is ToolException or FrameSourceException or System.ComponentModel.Win32Exception or InvalidOperationException
                                               or ArgumentException)
                {
                    failed = true;
                    _onFailure?.Invoke(++failures, ex.Message);
                }
                var period = TimeSpan.FromMilliseconds(_intervalMs);
                if (timer.Period != period) timer.Period = period;
                if (failed) await Task.Delay(retry, _time, _stop.Token);
                else if (!await timer.WaitForNextTickAsync(_stop.Token)) return;
            }
        }
        catch (OperationCanceledException)
        {
            // stopped
        }
        catch (Exception ex)
        {
            // Nothing takes frames any more: the run must not wait for one.
            _onFailure?.Invoke(int.MaxValue, $"{ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>
    /// Stops the timer and waits for a capture in flight (at most <see cref="StopWaitMs"/>: a capture that hangs must not keep
    /// the run from ending), so the grabber can be disposed afterwards.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        try
        {
            await _loop.WaitAsync(TimeSpan.FromMilliseconds(StopWaitMs));
        }
        catch (TimeoutException)
        {
            Console.Error.WriteLine($"frame producer: a capture did not end within {StopWaitMs} ms of the stop");
        }
    }
}
