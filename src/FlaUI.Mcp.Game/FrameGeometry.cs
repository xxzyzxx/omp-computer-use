using System.Drawing;
using PlaywrightWindows.Mcp.Core;

namespace PlaywrightWindows.Mcp.Game;

/// <summary>
/// The size of the frames of a run and the part of the client area they show. Both sides are multiples of the model's grid
/// (E5), so the engine resizes nothing and every frame costs the same tokens: <c>frameWidth</c> wide (never wider than the
/// client area), the height from the client area's aspect ratio, rounded to the grid. When the rounded size does not have the
/// client area's aspect exactly, the frame shows the middle part of the client area that has it (a few rows or columns at the
/// edges are left out), so the picture is never stretched and one scale maps it back (<see cref="GameFrameBinder"/>).
/// </summary>
public readonly record struct FrameGeometry(int Width, int Height, Rectangle? Crop, Size Client)
{
    /// <summary>The geometry for a client area of <paramref name="client"/> pixels; see the type.</summary>
    public static FrameGeometry For(Size client, int frameWidth, int grid)
    {
        grid = Math.Max(1, grid);
        if (client.Width < grid || client.Height < grid) return new FrameGeometry(Math.Max(1, client.Width), Math.Max(1, client.Height), null, client);
        var width = Math.Max(grid, frameWidth / grid * grid);
        if (width > client.Width) width = client.Width / grid * grid;
        var height = Math.Max(grid, (int)Math.Round((double)client.Height * width / client.Width / grid) * grid);
        if (height > client.Height) height = client.Height / grid * grid;
        var maxEdge = Math.Max(width, height);
        if (GameCapture.FitSize(client, maxEdge) == new Size(width, height)) return new FrameGeometry(width, height, null, client);

        // The middle part of the client area with the frame's aspect ratio; its scaled size is checked, and nudged by a pixel
        // or two where rounding lands one off.
        var wider = (long)client.Width * height > (long)width * client.Height;
        for (var nudge = 0; nudge <= 4; nudge++)
        {
            foreach (var sign in nudge == 0 ? new[] { 0 } : new[] { -nudge, nudge })
            {
                var crop = wider
                    ? new Size((int)Math.Round((double)client.Height * width / height) + sign, client.Height)
                    : new Size(client.Width, (int)Math.Round((double)client.Width * height / width) + sign);
                if (crop.Width <= 0 || crop.Height <= 0 || crop.Width > client.Width || crop.Height > client.Height) continue;
                if (GameCapture.FitSize(crop, maxEdge) != new Size(width, height)) continue;
                return new FrameGeometry(width, height,
                    new Rectangle((client.Width - crop.Width) / 2, (client.Height - crop.Height) / 2, crop.Width, crop.Height), client);
            }
        }
        // No crop scales to exactly that size (a client area barely larger than the frame): the whole area at its fitted size.
        var fit = GameCapture.FitSize(client, maxEdge);
        return new FrameGeometry(fit.Width, fit.Height, null, client);
    }
}
