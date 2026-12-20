namespace GameTestApp;

/// <summary>One flat-coloured rectangle of a frame, in client pixels (origin top-left).</summary>
internal readonly record struct SceneRect(double X, double Y, double W, double H, byte R, byte G, byte B);

/// <summary>
/// What one frame shows, independent of how it is presented (OpenGL in <see cref="Renderer"/>, a Direct3D 11
/// flip-model swap chain in <see cref="D3DPresenter"/>): a world grid that scrolls with the accumulated Raw Input
/// motion (mouse-look), a bar that moves every frame (consecutive frames always differ), the marker at the last
/// click, two panels (the change panel, which switches colour a fixed delay after the panel key goes down, and the
/// static panel, which never changes: named parts of the picture a change-driven wait can watch), the reaction square
/// and, on top of everything, the frame strip. With <c>--detail</c> the background under all of it is
/// <see cref="DetailPixels"/> at one texel per pixel, shifted by <see cref="DetailOffset"/>: fine, high-entropy detail
/// that changes everywhere every frame, as a real game frame does, so image sizes and encode times mean something.
/// </summary>
internal static class Scene
{
    public const int DetailSize = 1024;

    /// <summary>The background colour where there is no detail.</summary>
    public static readonly (byte R, byte G, byte B) Background = (26, 31, 46);

    /// <summary>The rectangles of one frame, back to front, into <paramref name="into"/> (cleared first).</summary>
    public static void Build(List<SceneRect> into, int w, int h, uint frame, long stampMs, long rawDx, long rawDy, bool reactionDown, (int X, int Y)? click,
        int panelState)
    {
        into.Clear();
        var c = FrameLayout.Cell(w);

        // World grid, shifted against the mouse-look motion.
        var spacing = Math.Max(32, w / 12);
        var line = Math.Max(1.0, c / 8);
        for (var x = Mod(-rawDx, spacing); x < w; x += spacing) into.Add(new SceneRect(x, 0, line, h, 45, 55, 80));
        for (var y = Mod(-rawDy, spacing); y < h; y += spacing) into.Add(new SceneRect(0, y, w, line, 45, 55, 80));

        // A bar sweeping across the frame.
        var barWidth = Math.Max(4, w / 40);
        into.Add(new SceneRect((frame * 7L) % Math.Max(1, w - barWidth), 4 * c, barWidth, h - 14 * c, 110, 120, 140));

        if (click is { } p)
        {
            var arm = 2 * c;
            var thick = Math.Max(2.0, c / 5);
            into.Add(new SceneRect(p.X - arm, p.Y - thick / 2, 2 * arm, thick, 255, 220, 0));
            into.Add(new SceneRect(p.X - thick / 2, p.Y - arm, thick, 2 * arm, 255, 220, 0));
        }

        var (px, py, pw, ph) = FrameLayout.ChangePanelRect(w, h);
        var panel = panelState == 0 ? FrameLayout.PanelA : FrameLayout.PanelB;
        into.Add(new SceneRect(px, py, pw, ph, panel.R, panel.G, panel.B));
        (px, py, pw, ph) = FrameLayout.StaticPanelRect(w, h);
        into.Add(new SceneRect(px, py, pw, ph, FrameLayout.StaticPanel.R, FrameLayout.StaticPanel.G, FrameLayout.StaticPanel.B));

        var (sx, sy, size) = FrameLayout.ReactionSquare(w, h);
        var colour = reactionDown ? FrameLayout.ReactionDown : FrameLayout.ReactionUp;
        into.Add(new SceneRect(sx, sy, size, size, colour.R, colour.G, colour.B));

        var bits = FrameLayout.Encode(frame, stampMs);
        for (var i = 0; i < bits.Length; i++)
        {
            var (x, y, cw, ch) = FrameLayout.StripCell(i, w);
            var v = bits[i] ? (byte)255 : (byte)0;
            into.Add(new SceneRect(x, y, cw, ch, v, v, v));
        }
    }

    /// <summary>Where frame <paramref name="frame"/> starts reading the detail texture: a different texel every frame.</summary>
    public static (int U, int V) DetailOffset(uint frame) => ((int)((frame * 7919L) % DetailSize), (int)((frame * 104729L) % DetailSize));

    /// <summary>
    /// The <see cref="DetailSize"/>² detail texture as RGBA bytes: a smooth colour field with per-texel noise of ±64 on
    /// top (a fixed seed, so every run draws the same pixels).
    /// </summary>
    public static byte[] DetailPixels()
    {
        var pixels = new byte[DetailSize * DetailSize * 4];
        var random = new Random(20261219);
        for (var y = 0; y < DetailSize; y++)
        {
            for (var x = 0; x < DetailSize; x++)
            {
                var i = (y * DetailSize + x) * 4;
                var r = 128 + 80 * Math.Sin(x * 0.031) * Math.Cos(y * 0.017);
                var g = 128 + 80 * Math.Sin((x + y) * 0.023);
                var b = 128 + 80 * Math.Cos(x * 0.011 - y * 0.029);
                pixels[i] = (byte)Math.Clamp(r + random.Next(-64, 65), 0, 255);
                pixels[i + 1] = (byte)Math.Clamp(g + random.Next(-64, 65), 0, 255);
                pixels[i + 2] = (byte)Math.Clamp(b + random.Next(-64, 65), 0, 255);
                pixels[i + 3] = 255;
            }
        }
        return pixels;
    }

    private static long Mod(long value, long modulus) => ((value % modulus) + modulus) % modulus;
}
