using System.Drawing;

namespace PlaywrightWindows.Mcp.Core;

/// <summary>
/// Frames of game windows taken from a running capture of the window itself (Windows.Graphics.Capture in
/// <see cref="WgcFrameSource"/>), not from the screen: they show the window when it is covered and when it is
/// a borderless full-screen window that DWM no longer composes. An interface so a host can substitute another
/// source (the integration tests force failures through it).
/// </summary>
public interface IGameFrameSource : IDisposable
{
    /// <summary>False when this Windows has no usable capture; callers then do not ask.</summary>
    bool IsSupported { get; }

    /// <summary>Capture sessions currently running (one per window that was captured in the last few seconds).</summary>
    int ActiveSessions { get; }

    /// <summary>
    /// A frame of <paramref name="hwnd"/> cropped to <see cref="FrameRequest.Target"/> and scaled to its long
    /// edge. Throws <see cref="FrameSourceException"/> when no frame can be had (unsupported, the session cannot
    /// be created, no frame arrives in time, the window or the GPU device went away).
    /// </summary>
    WindowFrame Capture(IntPtr hwnd, FrameRequest request, CancellationToken cancel);

    /// <summary>
    /// One sample of a <see cref="FrameWatcher"/>: the cells <see cref="GridRequest.Cells"/> of the <see cref="GameGrid"/> of
    /// <paramref name="hwnd"/>'s newest frame, written to <paramref name="into"/> (row-major, <c>Cells.Width</c> per row).
    /// The grid is the thumbnail of the frame cropped to <see cref="GridRequest.Target"/> and scaled to
    /// <see cref="GridRequest.MaxEdge"/>, so its cells equal those of a game screenshot of that size; only the pixels of
    /// the requested cells are copied and reduced. When the newest frame is the one numbered
    /// <see cref="GridRequest.Seen"/>, nothing is read. Either way <see cref="GridRequest.Evaluate"/> then runs (told
    /// whether new cells were written) while the frame is still held, and when it returns true and
    /// <see cref="GridRequest.KeepMaxEdge"/> is set, that same frame is captured whole as a screenshot. Throws
    /// <see cref="FrameSourceException"/> as <see cref="Capture"/> does.
    /// </summary>
    GridSample SampleGrid(IntPtr hwnd, in GridRequest request, byte[] into, CancellationToken cancel);

    /// <summary>Stops every session and releases its GPU resources (kill switch).</summary>
    void StopAll();
}

/// <summary>
/// What one grid sample asks for (see <see cref="IGameFrameSource.SampleGrid"/>): the client area on screen, the long edge
/// of the image the grid is reduced at, the grid cells wanted, the frame already sampled (-1 for none), the check to run on
/// the sample and, above 0, the long edge of the screenshot to keep when that check is satisfied.
/// </summary>
public readonly record struct GridRequest(Rectangle Target, int MaxEdge, Rectangle Cells, long Seen, Func<bool, bool>? Evaluate, int KeepMaxEdge);

/// <summary>
/// A grid sample: the frame it describes, whether its cells were read (false when it was the frame already seen), what the
/// check returned and, when kept, that frame as a screenshot.
/// </summary>
public readonly record struct GridSample(long Sequence, bool Sampled, bool Satisfied, WindowFrame? Kept);

/// <summary>
/// What a game frame capture asks for. <paramref name="Target"/> is the physical rectangle the image must cover:
/// the client area clipped to the desktop, or a zoom region inside it. <paramref name="MaxEdge"/> is the long
/// edge of the image (0 keeps physical size). With <paramref name="After"/> (a <see cref="System.Diagnostics.Stopwatch"/>
/// timestamp) the frame must have been captured after that moment: the first such frame is returned, or the newest
/// one when none arrives within <see cref="WaitMs"/>.
/// </summary>
public sealed record FrameRequest(Rectangle Target, int MaxEdge, long? After)
{
    /// <summary>How long to wait for a frame after <see cref="After"/>, and for the first frame of a new session.</summary>
    public const int WaitMs = 250;
}

/// <summary>Which frame a capture returned: see <see cref="FrameCases"/>.</summary>
public sealed record FrameInfo(long Sequence, double AgeMs, string Case)
{
    /// <summary>
    /// The <see cref="System.Diagnostics.Stopwatch"/> timestamp of the refresh the frame was composed for (no later than
    /// when it was taken): the time a frame's age is counted from, also after the frame was handed on.
    /// </summary>
    public long Shown { get; init; }
}

/// <summary>The cases a returned game frame can be in, as reported in tool results.</summary>
public static class FrameCases
{
    /// <summary>The newest frame (windows_screenshot), after waiting for the first one when the session just started.</summary>
    public const string Newest = "newest";

    /// <summary>The first frame captured after the input sequence ended.</summary>
    public const string AfterInput = "after_input";

    /// <summary>No frame arrived within <see cref="FrameRequest.WaitMs"/> after the sequence (a static screen produces none): the newest one.</summary>
    public const string NewestAfterWait = "newest_after_wait";

    /// <summary>The frame whose sample satisfied a change-driven wait (windows_wait with screenshot=true).</summary>
    public const string WaitSatisfied = "wait_satisfied";
}

/// <summary>
/// One captured game frame: the image (its <see cref="ScreenCapture.Captured.Owner"/> returns the reused pixel
/// buffer once the bitmap is disposed), which frame it was, and where the time went.
/// </summary>
public sealed record WindowFrame(ScreenCapture.Captured Captured, FrameInfo Frame, double WaitMs, double CopyMs, double ScaleMs);

/// <summary>Why a frame source could not deliver; the caller falls back to another capture method.</summary>
public sealed class FrameSourceException : Exception
{
    public FrameSourceException(string message, Exception? inner = null) : base(message, inner) { }
}
