using System.Drawing;

namespace PlaywrightWindows.Mcp.Core;

/// <summary>
/// The <see cref="ImageFrame"/> of an image of a game window: what a later absolute action bound to it
/// (<see cref="GameFrameBinder"/>) and a change-driven wait that names it (<see cref="GameWatch"/>) read from it. The
/// server's game screenshots and the game driver's frames are both made here, so the two cannot disagree on a frame's
/// geometry.
/// </summary>
public static class GameImages
{
    /// <summary>
    /// The frame of <paramref name="image"/>, the (scaled) picture of <paramref name="captured"/>. With
    /// <paramref name="wholeClient"/> (Windows.Graphics.Capture or the screen copy, of exactly the client area) the frame
    /// keeps its <see cref="ImageFrame.Grid"/> and its client area is the captured rectangle; otherwise (the ordinary window
    /// capture, or a part of the client area) it keeps no grid and <paramref name="client"/> is its client area.
    /// <paramref name="keepLuma"/> adds the quarter-scale luminance that <c>verify: "patch"</c> compares (whole client
    /// images only). <paramref name="pictureTimestamp"/> is the <see cref="System.Diagnostics.Stopwatch"/> time of the
    /// picture.
    /// </summary>
    public static ImageFrame Frame(string id, Bitmap image, ScreenCapture.Captured captured, double scale, int monitorId, string windowHandle,
        Rectangle? client, ClientGeometry? geometry, long pictureTimestamp, long createdTick, Rectangle? windowRect, bool wholeClient, bool keepLuma)
    {
        var grid = wholeClient ? GameGrid.Of(image) : null;
        return new ImageFrame(id, "screenshot", captured.Physical, image.Width, image.Height, scale, monitorId, windowHandle, DateTime.UtcNow)
        {
            CreatedTick = createdTick,
            WindowRect = windowRect,
            Game = true,
            RenderedByWindow = captured.Method is ScreenCapture.WindowMethod or GameCapture.WgcMethod,
            Client = grid != null ? captured.Physical : client,
            Grid = grid,
            ClientOrigin = geometry?.Origin,
            ClientSize = geometry?.Size,
            PictureTimestamp = pictureTimestamp,
            ImageLuma = grid != null && keepLuma ? ImageOps.QuarterLuma(image) : null
        };
    }
}
