using System.Diagnostics;
using System.Drawing;

namespace PlaywrightWindows.Mcp.Core;

/// <summary>
/// Capture for game windows (config <c>gameProfiles</c>), chosen by the profile's <c>capture</c> and falling back in
/// a fixed order. <c>"wgc"</c> (the default) takes frames from a Windows.Graphics.Capture session of the window
/// itself (<see cref="IGameFrameSource"/>): it shows the game when another window covers it and when the game is a
/// borderless full-screen window, which DWM stops composing so that the screen and PrintWindow keep showing an old
/// frame. <c>"screen"</c> copies the client area from the screen while the game is in front (what the user sees,
/// but only then). <c>"printwindow"</c> keeps the ordinary window capture. A failed or unavailable method falls back
/// to the next: wgc, then the screen copy (game in front), then the ordinary window capture; the result names the
/// method used and why the earlier ones were passed over. Every method but the last returns exactly the client
/// area, so image pixels map onto the game's own viewport, which is what in-game x,y coordinates refer to.
/// </summary>
public static class GameCapture
{
    /// <summary>Values of <c>gameProfiles[].capture</c>.</summary>
    public const string WgcProfile = "wgc", ScreenProfile = "screen", PrintWindowProfile = "printwindow";

    /// <summary>Capture methods reported in results (besides <see cref="ScreenCapture.WindowMethod"/> and "bitblt-fallback").</summary>
    public const string WgcMethod = "wgc", ScreenClientMethod = "screen-client";

    /// <summary>
    /// A screen copy or PrintWindow taken right after an input sequence first waits until this long after its end,
    /// so the game has drawn and DWM has shown the frame that answers the input. Captured frames do not need it:
    /// they carry their capture time, and the first one after the sequence is taken instead.
    /// </summary>
    public const int ScreenSettleMs = 120;

    /// <summary>
    /// What to capture: the long edge of the image (0 keeps physical size; only the frame source scales, the
    /// caller fits the other methods), a physical region inside the client area (a zoom; null for all of it), and
    /// the <see cref="Stopwatch"/> timestamp an input sequence ended at (null when the capture follows no input).
    /// </summary>
    public sealed record Request(int MaxEdge, Rectangle? Region, long? After);

    /// <summary>
    /// The capture, the frame it came from (captured frames only), why the profile's first choice was not used
    /// (null when it was), and the time spent waiting for a frame and scaling inside the frame source.
    /// </summary>
    public sealed record Shot(ScreenCapture.Captured Captured, FrameInfo? Frame, string? Fallback, double WaitMs, double ScaleMs);

    /// <summary>
    /// Captures a game window as its profile asks, falling back as described on the class. <paramref name="frames"/>
    /// is null where Windows.Graphics.Capture does not exist (before Windows 10 2004).
    /// </summary>
    public static Shot Capture(GameProfile profile, IGameFrameSource? frames, WindowInfo window, Request request, CancellationToken cancel)
    {
        var notes = new List<string>();
        foreach (var method in Order(profile.Capture, frames?.IsSupported == true, WindowActivation.IsForeground(window), window.Minimized, notes))
        {
            switch (method)
            {
                case WgcMethod:
                    if (Target(window.Hwnd, request.Region) is not { } target)
                    {
                        notes.Add("wgc: the client area is empty or off screen");
                        continue;
                    }
                    try
                    {
                        var frame = frames!.Capture(window.Hwnd, new FrameRequest(target, request.MaxEdge, request.After), cancel);
                        return new Shot(frame.Captured, frame.Frame, Fallback(profile.Capture, method, notes), frame.WaitMs, frame.ScaleMs);
                    }
                    catch (FrameSourceException ex)
                    {
                        notes.Add($"wgc: {ex.Message}");
                        continue;
                    }
                case ScreenClientMethod:
                    if (ClientRectOnScreen(window.Hwnd) is not { } client)
                    {
                        notes.Add("screen-client: the client area is empty or off screen");
                        continue;
                    }
                    var settled = Settle(request.After, cancel);
                    var copy = ScreenCapture.Region(client) with { Method = ScreenClientMethod };
                    return new Shot(CropTo(copy, request.Region), null, Fallback(profile.Capture, method, notes), settled, 0);
                default:
                    var waited = Settle(request.After, cancel);
                    var whole = ScreenCapture.Window(window);
                    return new Shot(CropTo(whole, request.Region), null, Fallback(profile.Capture, method, notes), waited, 0);
            }
        }
        throw new UnreachableException("The capture order always ends with the ordinary window capture.");
    }

    /// <summary>
    /// The methods to try for a profile's <paramref name="capture"/> value, in order; always ends with the ordinary
    /// window capture. A method that cannot apply is left out and the reason added to <paramref name="notes"/>.
    /// </summary>
    public static List<string> Order(string capture, bool wgcSupported, bool foreground, bool minimized, List<string> notes)
    {
        var order = new List<string>();
        if (capture == WgcProfile)
        {
            if (!wgcSupported) notes.Add("wgc: Windows.Graphics.Capture is not available on this Windows");
            else if (minimized) notes.Add("wgc: the window is minimized");
            else order.Add(WgcMethod);
        }
        if (capture is WgcProfile or ScreenProfile)
        {
            if (minimized) notes.Add("screen-client: the window is minimized");
            else if (!foreground) notes.Add("screen-client: the game is not in front");
            else order.Add(ScreenClientMethod);
        }
        order.Add(ScreenCapture.WindowMethod);
        return order;
    }

    /// <summary>Null when <paramref name="used"/> is the profile's first choice; otherwise why the methods before it were passed over.</summary>
    public static string? Fallback(string capture, string used, IReadOnlyList<string> notes)
    {
        var first = capture switch
        {
            WgcProfile => WgcMethod,
            ScreenProfile => ScreenClientMethod,
            _ => ScreenCapture.WindowMethod
        };
        return used == first ? null : string.Join("; ", notes);
    }

    /// <summary>
    /// Where a region of a captured window frame lies in the frame: <paramref name="frameBounds"/> is the screen
    /// rectangle the frame shows (the window's DWM frame bounds), <paramref name="content"/> the frame's content
    /// size in its own pixels (the same as the bounds' size unless the frame is scaled) and <paramref name="target"/>
    /// the physical rectangle wanted. Returns the crop in frame pixels and the part of <paramref name="target"/> it
    /// covers on screen; null when they do not overlap.
    /// </summary>
    public static (Rectangle Crop, Rectangle Physical)? FrameCrop(Rectangle frameBounds, Size content, Rectangle target)
    {
        var physical = Rectangle.Intersect(target, frameBounds);
        if (physical.Width <= 0 || physical.Height <= 0 || content.Width <= 0 || content.Height <= 0) return null;
        var sx = (double)content.Width / frameBounds.Width;
        var sy = (double)content.Height / frameBounds.Height;
        var x0 = Math.Clamp((int)Math.Round((physical.Left - frameBounds.Left) * sx), 0, content.Width);
        var y0 = Math.Clamp((int)Math.Round((physical.Top - frameBounds.Top) * sy), 0, content.Height);
        var x1 = Math.Clamp((int)Math.Round((physical.Right - frameBounds.Left) * sx), 0, content.Width);
        var y1 = Math.Clamp((int)Math.Round((physical.Bottom - frameBounds.Top) * sy), 0, content.Height);
        if (x1 <= x0 || y1 <= y0) return null;
        return (new Rectangle(x0, y0, x1 - x0, y1 - y0), physical);
    }

    /// <summary>The size <see cref="ImageOps.FitLongEdge"/> produces for <paramref name="size"/>; 0 or a larger edge keeps it.</summary>
    public static Size FitSize(Size size, int maxEdge)
    {
        var longEdge = Math.Max(size.Width, size.Height);
        if (maxEdge <= 0 || longEdge <= maxEdge) return size;
        var scale = (double)maxEdge / longEdge;
        return new Size(Math.Max(1, (int)Math.Round(size.Width * scale)), Math.Max(1, (int)Math.Round(size.Height * scale)));
    }

    /// <summary>The window's client rectangle in physical screen pixels, clipped to the desktop; null when empty.</summary>
    public static Rectangle? ClientRectOnScreen(IntPtr hwnd) => ClientRect(hwnd, Monitors.VirtualScreen());

    /// <summary>
    /// <see cref="ClientRectOnScreen"/> clipped to a desktop rectangle the caller already has: no allocation, for a frame
    /// watcher that asks before every sample (the window may move during a wait).
    /// </summary>
    internal static Rectangle? ClientRect(IntPtr hwnd, Rectangle desktop)
    {
        if (!Native.GetClientRect(hwnd, out var rect) || rect.Width <= 0 || rect.Height <= 0) return null;
        var origin = new Native.POINT { X = 0, Y = 0 };
        if (!Native.ClientToScreen(hwnd, ref origin)) return null;
        var client = new Rectangle(origin.X, origin.Y, rect.Width, rect.Height);
        client.Intersect(desktop);
        return client.Width > 0 && client.Height > 0 ? client : null;
    }

    /// <summary>The client area (clipped to the desktop), narrowed to <paramref name="region"/> when given; null when empty.</summary>
    private static Rectangle? Target(IntPtr hwnd, Rectangle? region)
    {
        if (ClientRectOnScreen(hwnd) is not { } client) return null;
        if (region is not { } r) return client;
        var target = Rectangle.Intersect(client, r);
        return target.Width > 0 && target.Height > 0 ? target : null;
    }

    /// <summary>Waits until <see cref="ScreenSettleMs"/> after <paramref name="after"/>; the milliseconds waited.</summary>
    private static double Settle(long? after, CancellationToken cancel)
    {
        if (after is not { } ended) return 0;
        var remaining = ScreenSettleMs - Stopwatch.GetElapsedTime(ended).TotalMilliseconds;
        if (remaining <= 0) return 0;
        var start = Stopwatch.GetTimestamp();
        cancel.WaitHandle.WaitOne(TimeSpan.FromMilliseconds(remaining));
        cancel.ThrowIfCancellationRequested();
        return Stopwatch.GetElapsedTime(start).TotalMilliseconds;
    }

    private static ScreenCapture.Captured CropTo(ScreenCapture.Captured captured, Rectangle? region)
    {
        if (region is not { } r) return captured;
        using (captured.Bitmap)
        {
            return ScreenCapture.Crop(captured, r);
        }
    }
}
