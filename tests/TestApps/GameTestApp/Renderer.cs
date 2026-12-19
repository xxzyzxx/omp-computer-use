namespace GameTestApp;

/// <summary>
/// Draws one frame with OpenGL 1.1 flat quads in client pixels (origin top-left): a world grid that scrolls
/// with the accumulated Raw Input motion (mouse-look), a bar that moves every frame (consecutive frames always
/// differ), the marker at the last click, the reaction square and, on top of everything, the frame strip.
/// </summary>
internal static class Renderer
{
    public static void Draw(int w, int h, uint frame, long stampMs, long rawDx, long rawDy, bool reactionDown, (int X, int Y)? click)
    {
        Gl.glViewport(0, 0, w, h);
        Gl.glMatrixMode(Gl.PROJECTION);
        Gl.glLoadIdentity();
        Gl.glOrtho(0, w, h, 0, -1, 1);
        Gl.glMatrixMode(Gl.MODELVIEW);
        Gl.glLoadIdentity();
        Gl.glClearColor(0.10f, 0.12f, 0.18f, 1f);
        Gl.glClear(Gl.COLOR_BUFFER_BIT);

        var c = FrameLayout.Cell(w);
        Gl.glBegin(Gl.QUADS);

        // World grid, shifted against the mouse-look motion.
        var spacing = Math.Max(32, w / 12);
        var line = Math.Max(1.0, c / 8);
        Gl.glColor3ub(45, 55, 80);
        for (var x = Mod(-rawDx, spacing); x < w; x += spacing) Quad(x, 0, line, h);
        for (var y = Mod(-rawDy, spacing); y < h; y += spacing) Quad(0, y, w, line);

        // A bar sweeping across the frame.
        var barWidth = Math.Max(4, w / 40);
        Gl.glColor3ub(110, 120, 140);
        Quad((frame * 7L) % Math.Max(1, w - barWidth), 4 * c, barWidth, h - 14 * c);

        if (click is { } p)
        {
            var arm = 2 * c;
            var thick = Math.Max(2.0, c / 5);
            Gl.glColor3ub(255, 220, 0);
            Quad(p.X - arm, p.Y - thick / 2, 2 * arm, thick);
            Quad(p.X - thick / 2, p.Y - arm, thick, 2 * arm);
        }

        var (sx, sy, size) = FrameLayout.ReactionSquare(w, h);
        var colour = reactionDown ? FrameLayout.ReactionDown : FrameLayout.ReactionUp;
        Gl.glColor3ub(colour.R, colour.G, colour.B);
        Quad(sx, sy, size, size);

        var bits = FrameLayout.Encode(frame, stampMs);
        for (var i = 0; i < bits.Length; i++)
        {
            var (x, y, cw, ch) = FrameLayout.StripCell(i, w);
            var v = bits[i] ? (byte)255 : (byte)0;
            Gl.glColor3ub(v, v, v);
            Quad(x, y, cw, ch);
        }

        Gl.glEnd();
    }

    private static long Mod(long value, long modulus) => ((value % modulus) + modulus) % modulus;

    private static void Quad(double x, double y, double w, double h)
    {
        Gl.glVertex2d(x, y);
        Gl.glVertex2d(x + w, y);
        Gl.glVertex2d(x + w, y + h);
        Gl.glVertex2d(x, y + h);
    }
}
