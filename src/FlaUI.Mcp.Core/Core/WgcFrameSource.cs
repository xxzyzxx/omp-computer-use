using System.Diagnostics;
using System.Drawing;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Windows.Graphics;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;
using WinRT;

namespace PlaywrightWindows.Mcp.Core;

/// <summary>
/// Game frames from Windows.Graphics.Capture: one capture session per window, started on the first request and
/// kept while requests keep coming. A session nobody asked for a frame for <see cref="IdleMs"/> is stopped and its
/// GPU resources released, as are all sessions on the kill switch (<see cref="StopAll"/>) and at shutdown
/// (<see cref="Dispose"/>); a session also stops within <see cref="CheckMs"/> of its window closing. Created only on
/// Windows 10 2004 or later (the first build with cursor-free capture) and used only where
/// <c>GraphicsCaptureSession.IsSupported()</c>.
///
/// The capture item of a window outlives its sessions and is kept until the window is gone: every
/// <c>IGraphicsCaptureItemInterop.CreateForWindow</c> call costs the process one handle that releasing the item does
/// not give back (measured on Windows 11 build 26300: +1 handle per call, also with the raw interface and no
/// projection, and still there after the window closed), so a window that is captured again after an idle stop
/// reuses its item instead of creating another.
/// </summary>
[SupportedOSPlatform("windows10.0.19041.0")]
public sealed class WgcFrameSource : IGameFrameSource
{
    /// <summary>A session that has served no request for this long is stopped.</summary>
    public const int IdleMs = 5000;

    /// <summary>How often each session checks for idleness and for its window having closed.</summary>
    public const int CheckMs = 500;

    private static readonly Guid IidCaptureItemInterop = new("3628e81b-3cac-4c60-b7f4-23ce0e0c3356");
    private static readonly Guid IidCaptureItem = new("79c3f95b-31f7-4ec2-a464-632ef5d30760");

    private readonly object _lock = new();
    private readonly Dictionary<IntPtr, WgcSession> _sessions = new();
    private readonly Dictionary<IntPtr, GraphicsCaptureItem> _items = new();
    private IObjectReference? _itemFactory;
    private bool _disposed;

    public bool IsSupported => Supported.Value;

    private static readonly Lazy<bool> Supported = new(GraphicsCaptureSession.IsSupported);

    public int ActiveSessions
    {
        get
        {
            lock (_lock) return _sessions.Count;
        }
    }

    public WindowFrame Capture(IntPtr hwnd, FrameRequest request, CancellationToken cancel)
    {
        if (!IsSupported) throw new FrameSourceException("Windows.Graphics.Capture is not supported on this system");
        var session = Acquire(hwnd);
        try
        {
            return session.Capture(request, cancel);
        }
        catch (FrameSourceException)
        {
            // A session that could not deliver is not kept: the next request starts a fresh one.
            Stop(session);
            throw;
        }
    }

    public GridSample SampleGrid(IntPtr hwnd, in GridRequest request, byte[] into, CancellationToken cancel)
    {
        if (!IsSupported) throw new FrameSourceException("Windows.Graphics.Capture is not supported on this system");
        var session = Acquire(hwnd);
        try
        {
            return session.SampleGrid(request, into, cancel);
        }
        catch (FrameSourceException)
        {
            Stop(session);
            throw;
        }
    }

    public void StopAll()
    {
        List<WgcSession> sessions;
        lock (_lock)
        {
            sessions = _sessions.Values.ToList();
            _sessions.Clear();
        }
        foreach (var session in sessions) session.Stop("all capture sessions were stopped");
    }

    public void Dispose()
    {
        lock (_lock) _disposed = true;
        StopAll();
        lock (_lock)
        {
            foreach (var item in _items.Values) ((IWinRTObject)item).NativeObject.Dispose();
            _items.Clear();
            _itemFactory?.Dispose();
            _itemFactory = null;
        }
    }

    /// <summary>The window's running session, or a new one; marks it used under the same lock the idle stop takes.</summary>
    private WgcSession Acquire(IntPtr hwnd)
    {
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_sessions.TryGetValue(hwnd, out var session))
            {
                ForgetClosedWindows();
                try
                {
                    session = WgcSession.Start(hwnd, ItemFor(hwnd), OnCheck);
                }
                catch (Exception ex) when (ex is COMException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
                {
                    Forget(hwnd);
                    throw new FrameSourceException($"could not start a capture session for the window ({ex.Message.Trim()})", ex);
                }
                _sessions[hwnd] = session;
            }
            session.MarkUsed();
            return session;
        }
    }

    /// <summary>The window's capture item, created on first use; the caller holds <see cref="_lock"/>.</summary>
    private unsafe GraphicsCaptureItem ItemFor(IntPtr hwnd)
    {
        if (_items.TryGetValue(hwnd, out var item)) return item;
        _itemFactory ??= ActivationFactory.Get("Windows.Graphics.Capture.GraphicsCaptureItem", IidCaptureItemInterop);
        var interop = _itemFactory.ThisPtr;
        var iid = IidCaptureItem;
        IntPtr created;
        // IGraphicsCaptureItemInterop::CreateForWindow, the first method after IUnknown.
        var hr = ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, Guid*, IntPtr*, int>)(*(void***)interop)[3])(interop, hwnd, &iid, &created);
        Marshal.ThrowExceptionForHR(hr);
        try
        {
            item = GraphicsCaptureItem.FromAbi(created);
        }
        finally
        {
            Marshal.Release(created);
        }
        _items[hwnd] = item;
        return item;
    }

    /// <summary>Drops the items of windows that no longer exist (a handle can be reused); the caller holds <see cref="_lock"/>.</summary>
    private void ForgetClosedWindows()
    {
        foreach (var hwnd in _items.Keys.Where(h => !Native.IsWindow(h)).ToList()) Forget(hwnd);
    }

    /// <summary>Drops a window's item; the caller holds <see cref="_lock"/>.</summary>
    private void Forget(IntPtr hwnd)
    {
        if (!_items.Remove(hwnd, out var item)) return;
        ((IWinRTObject)item).NativeObject.Dispose();
    }

    /// <summary>A session's periodic check: stop it when its window is gone or it has been idle for <see cref="IdleMs"/>.</summary>
    private void OnCheck(WgcSession session)
    {
        string reason;
        lock (_lock)
        {
            if (!_sessions.TryGetValue(session.Hwnd, out var current) || current != session) return;
            if (!Native.IsWindow(session.Hwnd)) reason = "the window closed";
            else if (session.IdleMs() >= IdleMs) reason = "no request for the window's frames for a while";
            else return;
            _sessions.Remove(session.Hwnd);
        }
        session.Stop(reason);
        if (reason == "the window closed")
        {
            lock (_lock) Forget(session.Hwnd);
        }
    }

    private void Stop(WgcSession session)
    {
        lock (_lock)
        {
            if (_sessions.TryGetValue(session.Hwnd, out var current) && current == session) _sessions.Remove(session.Hwnd);
        }
        session.Stop("the capture session stopped");
        // The session could not deliver; its item may belong to a window that is gone, so the next one starts afresh.
        lock (_lock) Forget(session.Hwnd);
    }
}

/// <summary>
/// One window's capture: a Direct3D 11 device, a free-threaded frame pool of BGRA frames (cursor off, capture
/// border off where the OS lets this process turn it off) and the newest frame, held until the next one arrives
/// and then handed back to the pool. A request copies the wanted region of the newest frame into one staging
/// texture, maps it and scales from the mapped memory straight into the output buffer; the staging texture, the
/// scaler's buffers and the output buffer are kept for the next request. A grid sample (a frame watcher's) copies
/// only the pixels of the cells it wants into the same staging texture and reduces them through a scaler and a
/// buffer of its own, which are kept too, so a sample allocates nothing.
///
/// Two rules decide which frame a request may take, both measured on the game test app. The frame a session
/// delivers first is whatever DWM last composed for the window, and for a borderless full-screen window that is
/// the frame from before it went full screen: a request takes it only when no second frame comes within the wait,
/// and from then on without waiting (the window is static, or its frames do not reach DWM at all).
/// And a frame's SystemRelativeTime is the refresh at which it is shown, not the moment the game presented it: a
/// windowed game's present is composed at the next refresh and shown one refresh later, and a flip-model swap chain
/// holds a frame in its queue before that. A frame presented just before an input sequence ended can therefore carry
/// a time up to about three refreshes after the end, so "captured after the sequence" means a time at least three
/// refresh periods after its end. With two, the frame drawn before the last event came back in 2 of 5 full-screen
/// flip-model runs; with three, in none of 80 windowed and 8 full-screen ones.
/// </summary>
[SupportedOSPlatform("windows10.0.19041.0")]
internal sealed unsafe class WgcSession
{
    private const DirectXPixelFormat FrameFormat = DirectXPixelFormat.B8G8R8A8UIntNormalized;
    private const int PoolBuffers = 2;

    private readonly System.Threading.Timer _check;
    private readonly FrameScaler _scaler = new();
    private readonly FrameScaler _gridScaler = new();
    private readonly long _afterMargin; // three refresh periods, in SystemRelativeTime ticks

    // The newest frame, swapped by FrameArrived and read by requests.
    private readonly object _frameLock = new();
    private Direct3D11CaptureFrame? _frame;
    private IntPtr _frameTexture;
    private Size _frameTextureSize, _frameContent;
    private long _frameTime; // SystemRelativeTime: QPC time in 100 ns units
    private long _sequence;
    private bool _stopped;
    private bool _firstFrameAccepted; // a request waited out the first frame once: the window is static, take it from now on
    private string _stopReason = "";

    // Device, staging texture, scaler and output buffer, used by one request at a time.
    private readonly object _captureLock = new();
    private IntPtr _device, _context, _staging;
    private int _stagingWidth, _stagingHeight;
    private byte[]? _output;
    private bool _outputLeased;
    private byte[]? _gridPixels; // the scaled pixels of a grid sample's cells, pinned

    private IDirect3DDevice? _winrtDevice;
    private readonly GraphicsCaptureItem _item;
    private Direct3D11CaptureFramePool? _pool;
    private GraphicsCaptureSession? _session;
    private SizeInt32 _poolSize;
    private long _lastUsed;

    private WgcSession(IntPtr hwnd, GraphicsCaptureItem item, Action<WgcSession> check)
    {
        Hwnd = hwnd;
        _item = item;
        _lastUsed = Environment.TickCount64;
        _afterMargin = SystemTicks(3 * Native.CompositionRefreshPeriod());
        _check = new System.Threading.Timer(_ => check(this), null, WgcFrameSource.CheckMs, WgcFrameSource.CheckMs);
    }

    public IntPtr Hwnd { get; }

    /// <summary>A running capture of <paramref name="item"/> (the source's item for <paramref name="hwnd"/>, which the session does not own).</summary>
    public static WgcSession Start(IntPtr hwnd, GraphicsCaptureItem item, Action<WgcSession> check)
    {
        var session = new WgcSession(hwnd, item, check);
        var started = false;
        try
        {
            session.Open();
            started = true;
            return session;
        }
        finally
        {
            if (!started) session.Stop("the capture session could not start");
        }
    }

    private void Open()
    {
        (_device, _context) = Direct3D11.CreateDevice();
        var inspectable = Direct3D11.CreateWinRTDevice(_device);
        try
        {
            _winrtDevice = MarshalInterface<IDirect3DDevice>.FromAbi(inspectable);
        }
        finally
        {
            Marshal.Release(inspectable);
        }
        _poolSize = _item.Size;
        _pool = Direct3D11CaptureFramePool.CreateFreeThreaded(_winrtDevice, FrameFormat, PoolBuffers, _poolSize);
        _pool.FrameArrived += OnFrameArrived;
        _session = _pool.CreateCaptureSession(_item);
        _session.IsCursorCaptureEnabled = false;
        if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 20348)) HideBorder(_session);
        _session.StartCapture();
    }

    [SupportedOSPlatform("windows10.0.20348.0")]
    private static void HideBorder(GraphicsCaptureSession session)
    {
        try
        {
            session.IsBorderRequired = false;
        }
        catch (UnauthorizedAccessException)
        {
            // This process may not turn the border off here; the capture works with it.
        }
    }

    public void MarkUsed() => Volatile.Write(ref _lastUsed, Environment.TickCount64);

    /// <summary>Milliseconds since the last request.</summary>
    public long IdleMs() => Environment.TickCount64 - Volatile.Read(ref _lastUsed);

    private void OnFrameArrived(Direct3D11CaptureFramePool sender, object args)
    {
        Direct3D11CaptureFrame? frame;
        try
        {
            frame = sender.TryGetNextFrame();
        }
        catch (ObjectDisposedException)
        {
            return; // the pool closed while the event was on its way
        }
        if (frame == null) return;

        IntPtr texture;
        try
        {
            texture = Direct3D11.TextureOfFrame(((IWinRTObject)frame).NativeObject.ThisPtr);
        }
        catch (COMException)
        {
            frame.Dispose();
            return;
        }
        var desc = Direct3D11.Describe(texture);
        var content = frame.ContentSize;
        var time = frame.SystemRelativeTime.Ticks;

        Direct3D11CaptureFrame? previous;
        IntPtr previousTexture;
        lock (_frameLock)
        {
            if (_stopped)
            {
                previous = frame;
                previousTexture = texture;
            }
            else
            {
                previous = _frame;
                previousTexture = _frameTexture;
                _frame = frame;
                _frameTexture = texture;
                _frameTextureSize = new Size((int)desc.Width, (int)desc.Height);
                _frameContent = new Size(content.Width, content.Height);
                _frameTime = time;
                _sequence++;
                if (content.Width > 0 && content.Height > 0 && (content.Width != _poolSize.Width || content.Height != _poolSize.Height))
                {
                    // The window was resized: later frames get buffers of the new size.
                    _poolSize = content;
                    _pool!.Recreate(_winrtDevice, FrameFormat, PoolBuffers, content);
                }
                Monitor.PulseAll(_frameLock);
            }
        }
        Direct3D11.Release(ref previousTexture);
        previous?.Dispose();
    }

    /// <summary>
    /// The newest frame, or with <see cref="FrameRequest.After"/> the first frame captured after that moment, as the
    /// class describes; the newest when none qualifies within <see cref="FrameRequest.WaitMs"/>. Cropped and scaled
    /// as requested.
    /// </summary>
    public WindowFrame Capture(FrameRequest request, CancellationToken cancel)
    {
        lock (_captureLock)
        {
            var start = Stopwatch.GetTimestamp();
            long? after = request.After is { } ended ? SystemTicks(ended) + _afterMargin : null;
            var deadline = (request.After ?? start) + Stopwatch.Frequency * FrameRequest.WaitMs / 1000;
            Held held;
            string frameCase;
            double waitMs;
            lock (_frameLock)
            {
                frameCase = WaitForFrameLocked(after, deadline, cancel);
                waitMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                held = CopyHeldLocked(request.Target);
            }
            return Finish(held, request.MaxEdge, frameCase, waitMs);
        }
    }

    /// <summary>
    /// A frame watcher's sample, as <see cref="IGameFrameSource.SampleGrid"/> describes: the newest frame (after waiting for a
    /// usable first frame as a capture does), its requested cells copied, scaled when the grid's image is not the frame's
    /// own size, and reduced into <paramref name="into"/>; the check runs with the frame held, and a kept screenshot is
    /// copied from that same frame before it is let go.
    /// </summary>
    public GridSample SampleGrid(in GridRequest request, byte[] into, CancellationToken cancel)
    {
        lock (_captureLock)
        {
            var start = Stopwatch.GetTimestamp();
            long sequence;
            bool satisfied;
            Held? kept = null;
            bool sampled;
            lock (_frameLock)
            {
                WaitForFrameLocked(null, start + Stopwatch.Frequency * FrameRequest.WaitMs / 1000, cancel);
                sequence = _sequence;
                sampled = sequence != request.Seen;
                if (sampled) ReduceCellsLocked(request, into);
                satisfied = request.Evaluate?.Invoke(sampled) ?? false;
                if (satisfied && request.KeepMaxEdge > 0) kept = CopyHeldLocked(request.Target);
            }
            var frame = kept is { } k ? Finish(k, request.KeepMaxEdge, FrameCases.WaitSatisfied, 0) : null;
            return new GridSample(sequence, sampled, satisfied, frame);
        }
    }

    /// <summary>
    /// Waits for the frame a request may take: the newest, after the first frame of a new session has been waited out
    /// once, and with <paramref name="after"/> one composed after that time, until <paramref name="deadline"/>; the case
    /// that applied. The caller holds both locks.
    /// </summary>
    private string WaitForFrameLocked(long? after, long deadline, CancellationToken cancel)
    {
        while (true)
        {
            if (_stopped) throw new FrameSourceException(_stopReason);
            if (_frame != null && (_sequence > 1 || _firstFrameAccepted) && (after == null || _frameTime > after))
            {
                return after == null ? FrameCases.Newest : FrameCases.AfterInput;
            }
            var remaining = deadline - Stopwatch.GetTimestamp();
            if (remaining <= 0)
            {
                if (_frame == null) throw new FrameSourceException($"no frame arrived within {FrameRequest.WaitMs} ms of starting the capture");
                _firstFrameAccepted = true;
                return after == null ? FrameCases.Newest : FrameCases.NewestAfterWait;
            }
            Monitor.Wait(_frameLock, TimeSpan.FromMilliseconds(Math.Ceiling(remaining * 1000.0 / Stopwatch.Frequency)));
            cancel.ThrowIfCancellationRequested();
        }
    }

    /// <summary>The held frame's content size and where <paramref name="target"/> lies in it; the caller holds both locks.</summary>
    private (Rectangle Crop, Rectangle Physical) CropLocked(Rectangle target)
    {
        var content = new Size(Math.Min(_frameContent.Width, _frameTextureSize.Width), Math.Min(_frameContent.Height, _frameTextureSize.Height));
        return GameCapture.FrameCrop(Native.GetVisibleWindowBounds(Hwnd), content, target)
            ?? throw new FrameSourceException("the requested area is not inside the captured window");
    }

    /// <summary>A copy of the held frame, mapped, with what <see cref="Finish"/> needs to turn it into an image.</summary>
    private readonly record struct Held(Direct3D11.Mapped Mapped, Rectangle Crop, Rectangle Physical, long Sequence, long Time, double CopyMs);

    /// <summary>
    /// Copies <paramref name="target"/> of the held frame into the staging texture and maps it; the caller holds both
    /// locks and hands the result to <see cref="Finish"/>, which unmaps it.
    /// </summary>
    private Held CopyHeldLocked(Rectangle target)
    {
        var copyStart = Stopwatch.GetTimestamp();
        var (crop, physical) = CropLocked(target);
        EnsureStaging(crop.Width, crop.Height);
        // The copy and the map happen while the frame is held: once it goes back to the pool the capture
        // system may draw the next frame into the same buffer.
        Direct3D11.CopyRegion(_context, _staging, _frameTexture, crop.X, crop.Y, crop.Width, crop.Height);
        return new Held(MapStaging(), crop, physical, _sequence, _frameTime, Stopwatch.GetElapsedTime(copyStart).TotalMilliseconds);
    }

    private Direct3D11.Mapped MapStaging()
    {
        try
        {
            return Direct3D11.Map(_context, _staging);
        }
        catch (COMException ex)
        {
            throw new FrameSourceException($"the GPU device stopped answering ({ex.Message})", ex);
        }
    }

    /// <summary>Scales a mapped copy to <paramref name="maxEdge"/> into the output buffer and unmaps it; the caller holds <see cref="_captureLock"/>.</summary>
    private WindowFrame Finish(Held held, int maxEdge, string frameCase, double waitMs)
    {
        try
        {
            var size = GameCapture.FitSize(held.Physical.Size, maxEdge);
            var lease = LeaseOutput(size.Width * size.Height * 4);
            var scaleStart = Stopwatch.GetTimestamp();
            var pixels = (byte*)Unsafe.AsPointer(ref MemoryMarshal.GetArrayDataReference(lease.Buffer));
            _scaler.Scale(held.Mapped.Data, (int)held.Mapped.RowPitch, held.Crop.Width, held.Crop.Height, pixels, size.Width * 4, size.Width, size.Height);
            var scaleMs = Stopwatch.GetElapsedTime(scaleStart).TotalMilliseconds;
            var bitmap = new Bitmap(size.Width, size.Height, size.Width * 4, System.Drawing.Imaging.PixelFormat.Format32bppArgb, (IntPtr)pixels);
            bitmap.SetResolution(96, 96);
            // A frame's time is the refresh it is shown at, which can still be ahead: age 0 then.
            var now = Stopwatch.GetTimestamp();
            var age = Math.Max(0, SystemTicks(now) - held.Time) / (double)TimeSpan.TicksPerMillisecond;
            var captured = new ScreenCapture.Captured(bitmap, held.Physical, GameCapture.WgcMethod) { Owner = lease };
            var info = new FrameInfo(held.Sequence, Math.Round(age, 1), frameCase) { Shown = now - (long)(age * Stopwatch.Frequency / 1000) };
            return new WindowFrame(captured, info, waitMs, held.CopyMs, scaleMs);
        }
        finally
        {
            Direct3D11.Unmap(_context, _staging);
        }
    }

    /// <summary>
    /// Reduces the requested cells of the held frame's grid into <paramref name="into"/>: copies only the frame pixels those
    /// cells need (through the grid scaler when the grid's image is not the frame's own size), maps them and computes the
    /// cells straight from the mapped memory. The caller holds both locks.
    /// </summary>
    private void ReduceCellsLocked(in GridRequest request, byte[] into)
    {
        var (crop, physical) = CropLocked(request.Target);
        var image = GameCapture.FitSize(physical.Size, request.MaxEdge);
        var pixels = ImageOps.ThumbnailPixels(image.Width, image.Height, GameGrid.Columns, GameGrid.Rows, request.Cells);
        var direct = crop.Size == image;
        var source = direct ? pixels : _gridScaler.SourceRect(crop.Width, crop.Height, image.Width, image.Height, pixels);
        EnsureStaging(source.Width, source.Height);
        Direct3D11.CopyRegion(_context, _staging, _frameTexture, crop.X + source.X, crop.Y + source.Y, source.Width, source.Height);
        var mapped = MapStaging();
        try
        {
            var pitch = (int)mapped.RowPitch;
            var origin = mapped.Data - (long)source.Y * pitch - source.X * 4;
            if (direct)
            {
                ImageOps.ThumbnailCells(origin, pitch, image.Width, image.Height, GameGrid.Columns, GameGrid.Rows, request.Cells, into);
                return;
            }
            var stride = pixels.Width * 4;
            if (_gridPixels == null || _gridPixels.Length < stride * pixels.Height)
            {
                _gridPixels = GC.AllocateUninitializedArray<byte>(stride * pixels.Height, pinned: true);
            }
            var scaled = (byte*)Unsafe.AsPointer(ref MemoryMarshal.GetArrayDataReference(_gridPixels));
            _gridScaler.ScaleRegion(origin, pitch, crop.Width, crop.Height, scaled, stride, image.Width, image.Height, pixels);
            ImageOps.ThumbnailCells(scaled - (long)pixels.Y * stride - pixels.X * 4, stride, image.Width, image.Height,
                GameGrid.Columns, GameGrid.Rows, request.Cells, into);
        }
        finally
        {
            Direct3D11.Unmap(_context, _staging);
        }
    }

    /// <summary>Grows the staging texture to hold a crop of this size; it never shrinks while the session runs.</summary>
    private void EnsureStaging(int width, int height)
    {
        if (_staging != IntPtr.Zero && width <= _stagingWidth && height <= _stagingHeight) return;
        Direct3D11.Release(ref _staging);
        _stagingWidth = Math.Max(width, _stagingWidth);
        _stagingHeight = Math.Max(height, _stagingHeight);
        _staging = Direct3D11.CreateStagingTexture(_device, _stagingWidth, _stagingHeight);
    }

    /// <summary>
    /// The reused output buffer, grown to <paramref name="bytes"/>; while an earlier frame's bitmap still uses it,
    /// a buffer of its own for this one.
    /// </summary>
    private OutputLease LeaseOutput(int bytes)
    {
        lock (_frameLock)
        {
            if (_outputLeased) return new OutputLease(null, GC.AllocateUninitializedArray<byte>(bytes, pinned: true));
            if (_output == null || _output.Length < bytes) _output = GC.AllocateUninitializedArray<byte>(bytes, pinned: true);
            _outputLeased = true;
            return new OutputLease(this, _output);
        }
    }

    private void ReturnOutput()
    {
        lock (_frameLock) _outputLeased = false;
    }

    /// <summary>
    /// Stops the capture and releases every GPU resource; a request waiting on it fails with <paramref name="reason"/>.
    /// Idempotent. Called by the frame source only.
    /// </summary>
    public void Stop(string reason)
    {
        Direct3D11CaptureFrame? frame;
        IntPtr texture;
        lock (_frameLock)
        {
            if (_stopped) return;
            _stopped = true;
            _stopReason = reason;
            frame = _frame;
            texture = _frameTexture;
            _frame = null;
            _frameTexture = IntPtr.Zero;
            Monitor.PulseAll(_frameLock);
        }
        _check.Dispose();
        if (_pool != null) _pool.FrameArrived -= OnFrameArrived;
        _session?.Dispose();
        _pool?.Dispose();
        Direct3D11.Release(ref texture);
        frame?.Dispose();
        // A request still scaling from the mapped staging texture finishes first.
        lock (_captureLock)
        {
            Direct3D11.Release(ref _staging);
            Direct3D11.Release(ref _context);
            _winrtDevice?.Dispose();
            Direct3D11.Release(ref _device);
            _output = null;
            _gridPixels = null;
        }
    }

    private static long SystemTicks(long timestamp)
        => Stopwatch.Frequency == TimeSpan.TicksPerSecond ? timestamp : (long)(timestamp * ((double)TimeSpan.TicksPerSecond / Stopwatch.Frequency));

    /// <summary>Hands the output buffer back when the bitmap drawn into it has been disposed.</summary>
    private sealed class OutputLease : IDisposable
    {
        private WgcSession? _owner;

        public OutputLease(WgcSession? owner, byte[] buffer)
        {
            _owner = owner;
            Buffer = buffer;
        }

        public byte[] Buffer { get; }

        public void Dispose()
        {
            Interlocked.Exchange(ref _owner, null)?.ReturnOutput();
        }
    }
}
