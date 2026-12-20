using System.Diagnostics;
using System.Drawing;

namespace PlaywrightWindows.Mcp.Core;

/// <summary>Where a window's client area is on screen now and how big it is.</summary>
public readonly record struct ClientGeometry(Point Origin, Size Size)
{
    /// <summary>The client area of <paramref name="hwnd"/> now; null when the window is gone.</summary>
    public static ClientGeometry? Of(IntPtr hwnd)
    {
        if (!Native.GetClientRect(hwnd, out var rect)) return null;
        var origin = new Native.POINT { X = 0, Y = 0 };
        if (!Native.ClientToScreen(hwnd, ref origin)) return null;
        return new ClientGeometry(new Point(origin.X, origin.Y), new Size(rect.Width, rect.Height));
    }
}

/// <summary>
/// How an absolute game action is checked against the frame it is bound to: <paramref name="MaxFrameAgeMs"/> refuses a
/// frame older than that, <paramref name="VerifyPatch"/> also compares the picture around the target with the current one.
/// </summary>
public sealed record BindOptions(int? MaxFrameAgeMs, bool VerifyPatch);

/// <summary>An absolute game action's target: the screen point the cursor goes to, the client point it is, and its frame with that frame's age.</summary>
public sealed record BoundPoint(Point Screen, PointF Client, string ImageId, double AgeMs);

/// <summary>
/// A refused absolute game action: the frame it named is out of date for one of <see cref="GameFrameBinder"/>'s reasons.
/// Nothing was sent.
/// </summary>
public sealed class StaleImageException : ToolException
{
    public StaleImageException(string imageId, string reason, string why, string next)
        : base("stale_image", $"Image {imageId} is out of date: {why}. No input was sent.", next)
    {
        ImageId = imageId;
        Reason = reason;
        Payload = new { image_id = imageId, reason };
    }

    public string ImageId { get; }

    /// <summary><c>unknown_frame</c>, <c>window_resized</c>, <c>frame_too_old</c> or <c>pixels_changed_at_target</c>.</summary>
    public string Reason { get; }
}

/// <summary>
/// Binds an absolute game action (<c>mouse_to</c>) to a frame and checks that frame right before the cursor moves.
/// The image pixel becomes a point of the client area through the frame's own geometry (where its pixels lay relative to
/// the client area when it was taken), and that point goes to the screen through the window's client origin now, so a
/// window that moved since the frame still gets the action at the same place in its client area. Refused, with
/// <see cref="StaleImageException"/>: a frame that is missing or of another window (<c>unknown_frame</c>), a window whose
/// client area has another size now (<c>window_resized</c>), a frame older than <see cref="BindOptions.MaxFrameAgeMs"/>
/// (<c>frame_too_old</c>), and with <see cref="BindOptions.VerifyPatch"/> a picture that changed around the target since
/// the frame (<c>pixels_changed_at_target</c>, the freshness gate's patch comparison on the game image). The clock, the
/// window's geometry and the current picture are supplied, so every refusal is unit-tested with fakes.
/// </summary>
public sealed class GameFrameBinder
{
    private readonly Func<IntPtr, ClientGeometry?> _client;
    private readonly Func<long> _now;
    private readonly Func<ImageFrame, Rectangle, byte[]?> _currentPatch;
    private readonly Func<int, double> _dpiScale;

    /// <summary>
    /// <paramref name="client"/> reads a window's client geometry now, <paramref name="now"/> is a
    /// <see cref="Stopwatch"/> timestamp, <paramref name="currentPatch"/> returns the cells of the current picture's
    /// quarter-scale copy at the bound frame's image size (null when the window no longer shows an image of that size),
    /// <paramref name="dpiScale"/> maps a monitor id to its scale.
    /// </summary>
    public GameFrameBinder(Func<IntPtr, ClientGeometry?> client, Func<long> now, Func<ImageFrame, Rectangle, byte[]?> currentPatch, Func<int, double> dpiScale)
    {
        _client = client;
        _now = now;
        _currentPatch = currentPatch;
        _dpiScale = dpiScale;
    }

    /// <summary>The binder for a real game window: its live geometry, the real clock, its capture for the patch.</summary>
    public static GameFrameBinder For(GameProfile profile, IGameFrameSource? frames, WindowInfo window, CancellationToken cancel)
        => new(ClientGeometry.Of, Stopwatch.GetTimestamp, (frame, cells) => CurrentPatch(profile, frames, window, frame, cells, cancel),
            id => Monitors.ById(id)?.Scale ?? 1.0);

    /// <summary>The client-area point an image pixel of a game frame shows: through the frame's own geometry, not the screen.</summary>
    public static PointF ToClient(ImageFrame frame, double x, double y)
    {
        var origin = frame.ClientOrigin ?? throw new ArgumentException($"Image {frame.Id} has no client geometry.", nameof(frame));
        return new PointF((float)(frame.SourcePhysical.X - origin.X + x / frame.Scale), (float)(frame.SourcePhysical.Y - origin.Y + y / frame.Scale));
    }

    /// <summary>The screen point of a client-area point, with the client area's top-left corner at <paramref name="origin"/>.</summary>
    public static Point ToScreen(PointF client, Point origin)
        => new((int)Math.Round(origin.X + client.X), (int)Math.Round(origin.Y + client.Y));

    /// <summary>
    /// The checked target of an absolute action at image pixel (<paramref name="x"/>, <paramref name="y"/>) of
    /// <paramref name="frame"/> (null when <paramref name="imageId"/> named none, or no image exists) in
    /// <paramref name="window"/>. Throws <see cref="StaleImageException"/> as the class describes, bad_coordinates for a
    /// point outside the image.
    /// </summary>
    public BoundPoint Bind(ImageFrame? frame, string? imageId, WindowInfo window, double x, double y, BindOptions options)
    {
        if (frame is not { Game: true, ClientOrigin: not null, ClientSize: { } size, PictureTimestamp: { } taken }
            || !string.Equals(frame.WindowHandle, window.Handle, StringComparison.OrdinalIgnoreCase))
        {
            var name = frame?.Id ?? imageId ?? "(latest)";
            var why = frame == null
                ? imageId == null ? "no screenshot has been taken" : "it is not a recent screenshot or zoom"
                : $"it is not a frame of the game window {window.Handle}";
            throw new StaleImageException(name, "unknown_frame", why,
                $"Take a windows_screenshot of {window.Handle} and pass its image_id with the x,y you read from it.");
        }
        if (!frame.ContainsImagePoint(x, y))
        {
            throw new ToolException("bad_coordinates", $"({x:0},{y:0}) is outside image {frame.Id} ({frame.Width}x{frame.Height}).",
                "Take a new windows_screenshot of the game window and use x,y from that image.");
        }
        var now = _client(window.Hwnd);
        if (now is not { } client || client.Size != size)
        {
            var current = now is { } c ? $"{c.Size.Width}x{c.Size.Height}" : "gone";
            throw new StaleImageException(frame.Id, "window_resized",
                $"the game's client area was {size.Width}x{size.Height} when it was taken and is {current} now",
                "Take a new windows_screenshot of the game window and use x,y from it.");
        }
        var ageMs = Math.Max(0, (_now() - taken) * 1000.0 / Stopwatch.Frequency);
        if (options.MaxFrameAgeMs is { } max && ageMs > max)
        {
            throw new StaleImageException(frame.Id, "frame_too_old", $"it is {ageMs:0} ms old, more than max_frame_age_ms {max}",
                "Take a new windows_screenshot of the game window (or allow an older frame) and use x,y from it.");
        }
        if (options.VerifyPatch) VerifyPatch(frame, x, y);
        var point = ToClient(frame, x, y);
        return new BoundPoint(ToScreen(point, client.Origin), point, frame.Id, Math.Round(ageMs, 1));
    }

    /// <summary>
    /// The freshness gate's patch comparison (<see cref="Freshness"/>) on the game image: a square of 64 logical pixels around
    /// the target, in quarter-scale cells of the image, against the same cells of the current picture at the same size.
    /// </summary>
    private void VerifyPatch(ImageFrame frame, double x, double y)
    {
        if (frame.ImageLuma is not { } luma)
        {
            throw new StaleImageException(frame.Id, "frame_too_old",
                $"it no longer keeps the pixels verify \"patch\" compares (only the newest {FrameStore.GamePatchFrames} game screenshots do)",
                "Take a new windows_screenshot of the game window and use x,y from it.");
        }
        var target = new Point(Math.Clamp((int)Math.Round(x), 0, frame.Width - 1), Math.Clamp((int)Math.Round(y), 0, frame.Height - 1));
        var scale = _dpiScale(frame.MonitorId) * frame.Scale;
        var cells = Freshness.PatchCells(new Rectangle(0, 0, frame.Width, frame.Height), target, scale, luma.Columns, luma.Rows);
        var after = _currentPatch(frame, cells);
        var change = after == null
            ? "the game window no longer shows a picture of the same size"
            : Freshness.PatchChange(luma, cells, after, target, scale, "image");
        if (change != null)
        {
            throw new StaleImageException(frame.Id, "pixels_changed_at_target", $"the picture changed at the target ({change})",
                "The screen moved on (a menu opened, closed or scrolled): take a new windows_screenshot and aim again.");
        }
    }

    /// <summary>The patch cells of a new capture of the game at the bound frame's image size; null when the size differs.</summary>
    private static byte[]? CurrentPatch(GameProfile profile, IGameFrameSource? frames, WindowInfo window, ImageFrame frame, Rectangle cells, CancellationToken cancel)
    {
        var maxEdge = Math.Max(frame.Width, frame.Height);
        var shot = GameCapture.Capture(profile, frames, window, new GameCapture.Request(maxEdge, null, null), cancel);
        var (image, _) = ImageOps.FitLongEdge(shot.Captured.Bitmap, maxEdge);
        try
        {
            return image.Width == frame.Width && image.Height == frame.Height ? ImageOps.QuarterLuma(image, cells) : null;
        }
        finally
        {
            if (!ReferenceEquals(image, shot.Captured.Bitmap)) image.Dispose();
            shot.Captured.Bitmap.Dispose();
            shot.Captured.Owner?.Dispose();
        }
    }
}
