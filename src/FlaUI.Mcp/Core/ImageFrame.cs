using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Security.Cryptography;

namespace PlaywrightWindows.Mcp.Core;

/// <summary>
/// An image the model has seen, with the exact mapping from its pixels back to physical screen pixels:
/// <c>physical = SourcePhysical.Location + image / Scale</c>. Every screenshot and zoom returns one of these
/// and coordinates the model sends back are interpreted against a frame (the most recent one by default).
/// </summary>
public sealed record ImageFrame(
    string Id,
    string Kind,
    Rectangle SourcePhysical,
    int Width,
    int Height,
    double Scale,
    int MonitorId,
    string? WindowHandle,
    DateTime CreatedAt)
{
    /// <summary>Environment.TickCount64 just before the pixels were read; compared with the user-input clock.</summary>
    public long CreatedTick { get; init; } = Environment.TickCount64;

    /// <summary>GetWindowRect of the captured window at capture time; null for monitor and region frames.</summary>
    public Rectangle? WindowRect { get; init; }

    /// <summary>
    /// <see cref="ImageOps.Thumbnail"/> of <see cref="SourcePhysical"/> at capture time (before redaction and
    /// marks). The freshness gate recaptures the same scope and compares; null disables the pixel check.
    /// </summary>
    public byte[]? Thumbnail { get; init; }

    /// <summary>Captured from a game window (config gameProfiles): the freshness gate does not apply.</summary>
    public bool Game { get; init; }

    /// <summary>
    /// The pixels were drawn by the window itself (PrintWindow), so the image shows <see cref="WindowHandle"/>
    /// even where another window covers it on screen. An x,y on such a frame is aimed at that window, never
    /// at whatever lies on top of it. False for screen copies, which show the top window anyway.
    /// </summary>
    public bool RenderedByWindow { get; init; }

    public Point ToPhysical(double x, double y)
    {
        var px = SourcePhysical.X + x / Scale;
        var py = SourcePhysical.Y + y / Scale;
        return new Point((int)Math.Round(px), (int)Math.Round(py));
    }

    public PointF FromPhysical(int px, int py)
        => new((float)((px - SourcePhysical.X) * Scale), (float)((py - SourcePhysical.Y) * Scale));

    public Rectangle ToPhysicalRect(double x, double y, double w, double h)
    {
        var p = ToPhysical(x, y);
        return new Rectangle(p.X, p.Y, Math.Max(1, (int)Math.Round(w / Scale)), Math.Max(1, (int)Math.Round(h / Scale)));
    }

    public RectangleF FromPhysicalRect(Rectangle r)
    {
        var p = FromPhysical(r.X, r.Y);
        return new RectangleF(p.X, p.Y, (float)(r.Width * Scale), (float)(r.Height * Scale));
    }

    public bool ContainsImagePoint(double x, double y) => x >= 0 && y >= 0 && x < Width && y < Height;

    /// <summary>Mapping block included in every image result.</summary>
    public object Mapping => new
    {
        image_id = Id,
        kind = Kind,
        size = new { width = Width, height = Height },
        origin = new { x = SourcePhysical.X, y = SourcePhysical.Y },
        scale = Math.Round(Scale, 6),
        physical_rect = new { x = SourcePhysical.X, y = SourcePhysical.Y, width = SourcePhysical.Width, height = SourcePhysical.Height },
        monitor = MonitorId,
        window = WindowHandle,
        coordinates = "x,y you pass to actions are pixels of this image; physical = origin + xy/scale"
    };
}

/// <summary>Remembers recent frames so actions can resolve image coordinates.</summary>
public sealed class FrameStore
{
    private const int MaxFrames = 24;
    private readonly object _lock = new();
    private readonly List<ImageFrame> _frames = new();
    private int _counter;

    public string NextId(string kind)
    {
        lock (_lock)
        {
            return (kind == "zoom" ? "z" : "s") + (++_counter);
        }
    }

    public void Add(ImageFrame frame)
    {
        lock (_lock)
        {
            _frames.Add(frame);
            if (_frames.Count > MaxFrames)
            {
                _frames.RemoveAt(0);
            }
        }
    }

    public ImageFrame? Last
    {
        get
        {
            lock (_lock)
            {
                return _frames.Count == 0 ? null : _frames[^1];
            }
        }
    }

    public ImageFrame? LastOfKind(string kind)
    {
        lock (_lock)
        {
            return _frames.LastOrDefault(f => f.Kind == kind);
        }
    }

    public ImageFrame? Get(string id)
    {
        lock (_lock)
        {
            return _frames.FirstOrDefault(f => f.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
        }
    }

    /// <summary>Frame for a coordinate action: explicit image id, else the most recent image of any kind.</summary>
    public ImageFrame Require(string? imageId)
    {
        if (!string.IsNullOrWhiteSpace(imageId))
        {
            return Get(imageId) ?? throw new ToolException("unknown_image", $"Image {imageId} is not a recent screenshot/zoom.",
                "Take a new windows_screenshot and use its image_id (or omit image_id to use the latest image).");
        }
        return Last ?? throw new ToolException("no_screenshot", "No screenshot has been taken, so x,y have no coordinate space.",
            "Call windows_screenshot first, then pass x,y from that image (or use ref/mark instead).");
    }
}

public static class ImageOps
{
    /// <summary>Scales so the long edge fits <paramref name="maxEdge"/>; never upscales. Returns the scale applied.</summary>
    public static (Bitmap bitmap, double scale) FitLongEdge(Bitmap source, int maxEdge)
    {
        var longEdge = Math.Max(source.Width, source.Height);
        if (longEdge <= maxEdge)
        {
            return (source, 1.0);
        }
        var scale = (double)maxEdge / longEdge;
        var w = Math.Max(1, (int)Math.Round(source.Width * scale));
        var h = Math.Max(1, (int)Math.Round(source.Height * scale));
        var scaled = Resample(source, w, h);
        // Use the real ratio so rounding of w/h does not drift the mapping.
        return (scaled, (double)w / source.Width);
    }

    /// <summary>Upscales small crops so text stays legible (zoom). Returns the scale applied.</summary>
    public static (Bitmap bitmap, double scale) ScaleTo(Bitmap source, double scale)
    {
        if (Math.Abs(scale - 1.0) < 1e-9) return (source, 1.0);
        var w = Math.Max(1, (int)Math.Round(source.Width * scale));
        var h = Math.Max(1, (int)Math.Round(source.Height * scale));
        return (Resample(source, w, h), (double)w / source.Width);
    }

    public static Bitmap Resample(Bitmap source, int w, int h)
    {
        var result = new Bitmap(w, h, PixelFormat.Format32bppArgb);
        result.SetResolution(96, 96);
        using var g = Graphics.FromImage(result);
        g.InterpolationMode = w < source.Width ? InterpolationMode.HighQualityBicubic : InterpolationMode.NearestNeighbor;
        g.PixelOffsetMode = PixelOffsetMode.Half;
        g.CompositingQuality = CompositingQuality.HighQuality;
        g.SmoothingMode = SmoothingMode.None;
        g.DrawImage(source, new Rectangle(0, 0, w, h), new Rectangle(0, 0, source.Width, source.Height), GraphicsUnit.Pixel);
        return result;
    }

    public static byte[] ToPng(Bitmap bitmap)
    {
        using var ms = new MemoryStream();
        bitmap.Save(ms, ImageFormat.Png);
        return ms.ToArray();
    }

    public static string Sha256Hex(byte[] data) => Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();

    public const int ThumbnailWidth = 64, ThumbnailHeight = 40;

    /// <summary>
    /// A 64x40 grayscale thumbnail, one byte per cell, rows top to bottom. Each cell is the mean luminance of
    /// every pixel it covers, so a change anywhere in the cell moves it; alpha is ignored (PrintWindow output
    /// has none).
    /// </summary>
    public static byte[] Thumbnail(Bitmap bitmap)
    {
        var thumbnail = new byte[ThumbnailWidth * ThumbnailHeight];
        int w = bitmap.Width, h = bitmap.Height;
        if (w <= 0 || h <= 0) return thumbnail;
        var data = bitmap.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            unsafe
            {
                for (var cy = 0; cy < ThumbnailHeight; cy++)
                {
                    var y0 = cy * h / ThumbnailHeight;
                    var y1 = Math.Min(h, Math.Max(y0 + 1, (cy + 1) * h / ThumbnailHeight));
                    y0 = Math.Min(y0, h - 1);
                    for (var cx = 0; cx < ThumbnailWidth; cx++)
                    {
                        var x0 = cx * w / ThumbnailWidth;
                        var x1 = Math.Min(w, Math.Max(x0 + 1, (cx + 1) * w / ThumbnailWidth));
                        x0 = Math.Min(x0, w - 1);
                        long sum = 0;
                        for (var y = y0; y < y1; y++)
                        {
                            var p = (byte*)data.Scan0 + (long)y * data.Stride + x0 * 4;
                            for (var x = x0; x < x1; x++, p += 4)
                            {
                                sum += p[0] * 29 + p[1] * 150 + p[2] * 77; // B, G, R
                            }
                        }
                        var count = (long)Math.Max(1, y1 - y0) * Math.Max(1, x1 - x0);
                        thumbnail[cy * ThumbnailWidth + cx] = (byte)(sum / (count * 256));
                    }
                }
            }
        }
        finally
        {
            bitmap.UnlockBits(data);
        }
        return thumbnail;
    }

    /// <summary>The thumbnail cell that covers a physical point of the frame's source rectangle.</summary>
    public static (int X, int Y) ThumbnailCell(Rectangle source, Point physical)
    {
        var x = source.Width <= 0 ? 0 : (int)((long)(physical.X - source.X) * ThumbnailWidth / source.Width);
        var y = source.Height <= 0 ? 0 : (int)((long)(physical.Y - source.Y) * ThumbnailHeight / source.Height);
        return (Math.Clamp(x, 0, ThumbnailWidth - 1), Math.Clamp(y, 0, ThumbnailHeight - 1));
    }

    /// <summary>Mean absolute difference of two thumbnails over every cell, on the 0-255 scale.</summary>
    public static double ThumbnailMeanDifference(byte[] before, byte[] after)
    {
        long sum = 0;
        for (var i = 0; i < before.Length; i++)
        {
            sum += Math.Abs(before[i] - after[i]);
        }
        return (double)sum / before.Length;
    }

    /// <summary>
    /// Difference at one cell: the cell itself and the mean over its 3x3 neighbourhood (clipped at the edges).
    /// </summary>
    public static (double Neighborhood, int Cell) ThumbnailDifferenceAt(byte[] before, byte[] after, int cellX, int cellY)
    {
        long sum = 0;
        var count = 0;
        for (var y = Math.Max(0, cellY - 1); y <= Math.Min(ThumbnailHeight - 1, cellY + 1); y++)
        {
            for (var x = Math.Max(0, cellX - 1); x <= Math.Min(ThumbnailWidth - 1, cellX + 1); x++)
            {
                var i = y * ThumbnailWidth + x;
                sum += Math.Abs(before[i] - after[i]);
                count++;
            }
        }
        var center = cellY * ThumbnailWidth + cellX;
        return ((double)sum / count, Math.Abs(before[center] - after[center]));
    }

    /// <summary>Fraction of sampled pixels that differ by more than a small threshold (0..1). Images must match in size.</summary>
    public static double DifferenceRatio(Bitmap a, Bitmap b, int threshold = 24)
    {
        if (a.Width != b.Width || a.Height != b.Height) return 1.0;
        var rect = new Rectangle(0, 0, a.Width, a.Height);
        var da = a.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        var db = b.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            long differing = 0, total = 0;
            unsafe
            {
                for (var y = 0; y < a.Height; y++)
                {
                    var pa = (byte*)da.Scan0 + y * da.Stride;
                    var pb = (byte*)db.Scan0 + y * db.Stride;
                    for (var x = 0; x < a.Width; x++)
                    {
                        var i = x * 4;
                        var d = Math.Abs(pa[i] - pb[i]) + Math.Abs(pa[i + 1] - pb[i + 1]) + Math.Abs(pa[i + 2] - pb[i + 2]);
                        if (d > threshold) differing++;
                        total++;
                    }
                }
            }
            return total == 0 ? 0 : (double)differing / total;
        }
        finally
        {
            a.UnlockBits(da);
            b.UnlockBits(db);
        }
    }
}
