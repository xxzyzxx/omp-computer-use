namespace GameTestApp;

/// <summary>
/// Presents a <see cref="Scene"/> with OpenGL 1.1 in client pixels (origin top-left): the detail texture as one
/// textured quad when there is one, then every rectangle as a flat quad.
/// </summary>
internal static class Renderer
{
    /// <summary>Uploads <see cref="Scene.DetailPixels"/> as a repeating, unfiltered texture.</summary>
    public static unsafe uint CreateDetailTexture()
    {
        var pixels = Scene.DetailPixels();
        uint texture;
        Gl.glGenTextures(1, &texture);
        Gl.glBindTexture(Gl.TEXTURE_2D, texture);
        Gl.glTexParameteri(Gl.TEXTURE_2D, Gl.TEXTURE_MIN_FILTER, (int)Gl.NEAREST);
        Gl.glTexParameteri(Gl.TEXTURE_2D, Gl.TEXTURE_MAG_FILTER, (int)Gl.NEAREST);
        Gl.glTexParameteri(Gl.TEXTURE_2D, Gl.TEXTURE_WRAP_S, (int)Gl.REPEAT);
        Gl.glTexParameteri(Gl.TEXTURE_2D, Gl.TEXTURE_WRAP_T, (int)Gl.REPEAT);
        fixed (byte* p = pixels)
        {
            Gl.glTexImage2D(Gl.TEXTURE_2D, 0, (int)Gl.RGBA, Scene.DetailSize, Scene.DetailSize, 0, Gl.RGBA, Gl.UNSIGNED_BYTE, p);
        }
        Gl.glBindTexture(Gl.TEXTURE_2D, 0);
        return texture;
    }

    public static void Draw(int w, int h, uint frame, IReadOnlyList<SceneRect> rects, uint detailTexture)
    {
        Gl.glViewport(0, 0, w, h);
        Gl.glMatrixMode(Gl.PROJECTION);
        Gl.glLoadIdentity();
        Gl.glOrtho(0, w, h, 0, -1, 1);
        Gl.glMatrixMode(Gl.MODELVIEW);
        Gl.glLoadIdentity();
        Gl.glClearColor(Scene.Background.R / 255f, Scene.Background.G / 255f, Scene.Background.B / 255f, 1f);
        Gl.glClear(Gl.COLOR_BUFFER_BIT);
        if (detailTexture != 0) DrawDetail(w, h, frame, detailTexture);

        Gl.glBegin(Gl.QUADS);
        foreach (var r in rects)
        {
            Gl.glColor3ub(r.R, r.G, r.B);
            Gl.glVertex2d(r.X, r.Y);
            Gl.glVertex2d(r.X + r.W, r.Y);
            Gl.glVertex2d(r.X + r.W, r.Y + r.H);
            Gl.glVertex2d(r.X, r.Y + r.H);
        }
        Gl.glEnd();
    }

    /// <summary>The detail texture over the whole client area, one texel per pixel, from this frame's offset.</summary>
    private static void DrawDetail(int w, int h, uint frame, uint texture)
    {
        var (u, v) = Scene.DetailOffset(frame);
        double size = Scene.DetailSize;
        Gl.glEnable(Gl.TEXTURE_2D);
        Gl.glBindTexture(Gl.TEXTURE_2D, texture);
        Gl.glColor3ub(255, 255, 255);
        Gl.glBegin(Gl.QUADS);
        Gl.glTexCoord2d(u / size, v / size);
        Gl.glVertex2d(0, 0);
        Gl.glTexCoord2d((u + w) / size, v / size);
        Gl.glVertex2d(w, 0);
        Gl.glTexCoord2d((u + w) / size, (v + h) / size);
        Gl.glVertex2d(w, h);
        Gl.glTexCoord2d(u / size, (v + h) / size);
        Gl.glVertex2d(0, h);
        Gl.glEnd();
        Gl.glBindTexture(Gl.TEXTURE_2D, 0);
        Gl.glDisable(Gl.TEXTURE_2D);
    }
}
