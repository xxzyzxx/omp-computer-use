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
    /// marks). The freshness gate recaptures the same scope and compares; null disables the pixel check. Null for
    /// game frames: the gate exempts them, and a captured game frame is never held at physical resolution.
    /// </summary>
    public byte[]? Thumbnail { get; init; }

    /// <summary>
    /// <see cref="ImageOps.QuarterLuma(Bitmap)"/> of the physical capture, taken with <see cref="Thumbnail"/>
    /// from the same pixels (before redaction and marks). On a large capture a thumbnail cell is far bigger
    /// than a small control, so the freshness gate also compares a patch around each target at this
    /// resolution. Never returned by a tool; null disables the patch check (game frames, which the gate
    /// exempts anyway).
    /// </summary>
    public LumaGrid? Luma { get; init; }

    /// <summary>
    /// Captured from a game window (config gameProfiles): the freshness gate does not apply and the frame keeps no
    /// thumbnail and no physical luma grid; a game screenshot keeps its <see cref="Grid"/> instead. A zoom of it
    /// captures the game window again.
    /// </summary>
    public bool Game { get; init; }

    /// <summary>
    /// Game frames: the client area on screen when the frame was taken, clipped to the desktop. A game screenshot shows
    /// exactly this (it equals <see cref="SourcePhysical"/>), a game zoom a part of it. A frame watcher's regions and
    /// baselines are fractions of it, so they keep their meaning when the window moves.
    /// </summary>
    public Rectangle? Client { get; init; }

    /// <summary>
    /// Game screenshots: the <see cref="GameGrid"/> of the returned image, 192 x 120 cells of mean luminance (23,040
    /// bytes), what a later <c>wait_change</c> or <c>windows_wait changed</c> compares with when it names this image as
    /// <c>since</c>. Null for zooms and every other frame.
    /// </summary>
    public byte[]? Grid { get; init; }

    /// <summary>
    /// Game frames: where the client area's top-left corner was on screen when the frame was taken. An x,y on a game
    /// frame goes to the same point of the client area wherever the window is now (<see cref="GameFrameBinder"/>), so
    /// this is the frame's own reference, not the screen.
    /// </summary>
    public Point? ClientOrigin { get; init; }

    /// <summary>Game frames: the client area's size when the frame was taken; an x,y is refused once the window has another size.</summary>
    public Size? ClientSize { get; init; }

    /// <summary>
    /// Game frames: the <see cref="System.Diagnostics.Stopwatch"/> timestamp of the picture, when a captured frame was
    /// composed (just before the pixels were read for a screen copy); <c>max_frame_age_ms</c> counts from it.
    /// </summary>
    public long? PictureTimestamp { get; init; }

    /// <summary>
    /// The newest few game screenshots (<see cref="FrameStore.GamePatchFrames"/>): <see cref="ImageOps.QuarterLuma(Bitmap)"/>
    /// of the returned image, one byte per 4x4 image pixels (57,600 bytes at 1280x720, 86,632 at 1568x882), what
    /// <c>verify: "patch"</c> compares around a target. Null on older game frames, zooms and every other frame.
    /// </summary>
    public LumaGrid? ImageLuma { get; init; }

    /// <summary>
    /// The pixels show the window itself (PrintWindow, or a Windows.Graphics.Capture frame of it), so the image
    /// shows <see cref="WindowHandle"/> even where another window covers it on screen. An x,y on such a frame is
    /// aimed at that window, never at whatever lies on top of it. False for screen copies, which show the top
    /// window anyway.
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

/// <summary>
/// Quarter-scale luminance of a capture: one byte per <see cref="ImageOps.LumaCellSize"/>-pixel square
/// block, rows top to bottom; blocks cut by the right or bottom edge average the pixels they cover.
/// </summary>
public sealed record LumaGrid(int Columns, int Rows, byte[] Cells);

/// <summary>
/// Remembers recent frames so actions can resolve image coordinates. Only the newest <see cref="GamePatchFrames"/> game
/// screenshots keep their <see cref="ImageFrame.ImageLuma"/>, so what verify "patch" needs costs at most four quarter-scale
/// images (about 350 KB at the default 1568-pixel edge), not one per remembered frame.
/// </summary>
public sealed class FrameStore
{
    private const int MaxFrames = 24;

    /// <summary>How many of the newest game screenshots keep the pixels verify "patch" compares.</summary>
    public const int GamePatchFrames = 4;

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
            if (frame.ImageLuma == null) return;
            var kept = 0;
            for (var i = _frames.Count - 1; i >= 0; i--)
            {
                if (_frames[i].ImageLuma != null && ++kept > GamePatchFrames) _frames[i] = _frames[i] with { ImageLuma = null };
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

    /// <summary>Image formats a tool can return (its <c>format</c> argument and config <c>gameImageFormat</c>).</summary>
    public const string Png = "png", Jpeg = "jpeg";

    private static readonly Lazy<ImageCodecInfo> JpegCodec = new(() => ImageCodecInfo.GetImageEncoders().First(c => c.FormatID == ImageFormat.Jpeg.Guid));

    /// <summary>
    /// The format of an image: <paramref name="requested"/> when given ("png" or "jpeg", else bad_request), otherwise
    /// <paramref name="gameFormat"/> (config gameImageFormat) for a frame of a game window and PNG for anything else.
    /// </summary>
    public static string ResolveFormat(string? requested, bool game, string gameFormat)
    {
        if (requested == null) return game ? gameFormat : Png;
        var format = requested.Trim().ToLowerInvariant();
        if (format is Png or Jpeg) return format;
        throw new ToolException("bad_request", $"format must be \"png\" or \"jpeg\", got '{requested}'.",
            "Omit format (JPEG for game windows, PNG otherwise) or pass \"png\" or \"jpeg\".");
    }

    /// <summary>The MIME type of an image in <paramref name="format"/>.</summary>
    public static string MimeType(string format) => format == Jpeg ? "image/jpeg" : "image/png";

    /// <summary>Encodes <paramref name="bitmap"/> as PNG or as JPEG at <paramref name="jpegQuality"/> (50..100).</summary>
    public static byte[] Encode(Bitmap bitmap, string format, int jpegQuality)
    {
        if (format != Jpeg) return ToPng(bitmap);
        using var ms = new MemoryStream();
        EncodeTo(bitmap, format, jpegQuality, ms);
        return ms.ToArray();
    }

    /// <summary>
    /// <see cref="Encode"/> written to <paramref name="output"/>, so a caller that encodes a frame several times a second keeps
    /// one buffer (the game driver).
    /// </summary>
    public static void EncodeTo(Bitmap bitmap, string format, int jpegQuality, Stream output)
    {
        if (format != Jpeg)
        {
            bitmap.Save(output, ImageFormat.Png);
            return;
        }
        using var parameters = new EncoderParameters(1);
        parameters.Param[0] = new EncoderParameter(Encoder.Quality, (long)Math.Clamp(jpegQuality, 50, 100));
        bitmap.Save(output, JpegCodec.Value, parameters);
    }

    public static string Sha256Hex(byte[] data) => Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();

    public const int ThumbnailWidth = 64, ThumbnailHeight = 40;

    /// <summary>
    /// A grayscale thumbnail of <paramref name="columns"/> x <paramref name="rows"/> cells (64x40 by default:
    /// the freshness gate's grid), one byte per cell, rows top to bottom. Each cell is the mean luminance of
    /// every pixel it covers, so a change anywhere in the cell moves it; alpha is ignored (PrintWindow output
    /// has none).
    /// </summary>
    public static byte[] Thumbnail(Bitmap bitmap, int columns = ThumbnailWidth, int rows = ThumbnailHeight)
    {
        var thumbnail = new byte[columns * rows];
        Thumbnail(bitmap, thumbnail, columns, rows);
        return thumbnail;
    }

    /// <summary>
    /// <see cref="Thumbnail(Bitmap, int, int)"/> written into <paramref name="into"/> (<paramref name="columns"/> x
    /// <paramref name="rows"/> bytes), so a caller that thumbnails twenty times a second keeps one buffer.
    /// </summary>
    public static void Thumbnail(Bitmap bitmap, byte[] into, int columns, int rows)
    {
        int w = bitmap.Width, h = bitmap.Height;
        if (w <= 0 || h <= 0)
        {
            Array.Clear(into, 0, columns * rows);
            return;
        }
        var data = bitmap.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            unsafe
            {
                Thumbnail((byte*)data.Scan0, data.Stride, w, h, into, columns, rows);
            }
        }
        finally
        {
            bitmap.UnlockBits(data);
        }
    }

    /// <summary>
    /// The thumbnail arithmetic over <paramref name="w"/> x <paramref name="h"/> BGRA pixels starting at
    /// <paramref name="scan0"/>, rows <paramref name="stride"/> bytes apart: a bitmap's locked bits or a region of
    /// any other pixel buffer, with identical results for identical pixels.
    /// </summary>
    internal static unsafe void Thumbnail(byte* scan0, int stride, int w, int h, byte[] into, int columns, int rows)
        => ThumbnailCells(scan0, stride, w, h, columns, rows, new Rectangle(0, 0, columns, rows), into);

    /// <summary>
    /// Only the cells in <paramref name="cells"/> of the <paramref name="columns"/> x <paramref name="rows"/> thumbnail of a
    /// <paramref name="w"/> x <paramref name="h"/> surface, row-major with <c>cells.Width</c> per row, into
    /// <paramref name="into"/>: the same values <see cref="Thumbnail(Bitmap, int, int)"/> gives those cells. Only the
    /// pixels of those cells (<see cref="ThumbnailPixels"/>) are read, so <paramref name="scan0"/> may be a pointer moved
    /// back from a buffer that holds just that part to where the surface's pixel (0, 0) would be. A game's frame watcher
    /// samples a region of a frame this way and compares it with the same cells of a grid kept for a whole image.
    /// </summary>
    internal static unsafe void ThumbnailCells(byte* scan0, int stride, int w, int h, int columns, int rows, Rectangle cells, byte[] into)
    {
        if (w <= 0 || h <= 0)
        {
            Array.Clear(into, 0, cells.Width * cells.Height);
            return;
        }
        for (var cy = cells.Top; cy < cells.Bottom; cy++)
        {
            var (y0, y1) = CellRange(cy, h, rows);
            for (var cx = cells.Left; cx < cells.Right; cx++)
            {
                var (x0, x1) = CellRange(cx, w, columns);
                long sum = 0;
                for (var y = y0; y < y1; y++)
                {
                    var p = scan0 + (long)y * stride + x0 * 4;
                    for (var x = x0; x < x1; x++, p += 4)
                    {
                        sum += p[0] * 29 + p[1] * 150 + p[2] * 77; // B, G, R
                    }
                }
                var count = (long)Math.Max(1, y1 - y0) * Math.Max(1, x1 - x0);
                into[(cy - cells.Top) * cells.Width + cx - cells.Left] = (byte)(sum / (count * 256));
            }
        }
    }

    /// <summary>The pixels [start, end) one thumbnail cell covers along an axis of <paramref name="size"/> pixels split into <paramref name="cells"/>.</summary>
    private static (int Start, int End) CellRange(int cell, int size, int cells)
    {
        var start = cell * size / cells;
        var end = Math.Min(size, Math.Max(start + 1, (cell + 1) * size / cells));
        return (Math.Min(start, size - 1), end);
    }

    /// <summary>The pixel rectangle of a <paramref name="w"/> x <paramref name="h"/> surface that <paramref name="cells"/> of its thumbnail cover.</summary>
    public static Rectangle ThumbnailPixels(int w, int h, int columns, int rows, Rectangle cells)
    {
        var (left, _) = CellRange(cells.Left, w, columns);
        var (_, right) = CellRange(cells.Right - 1, w, columns);
        var (top, _) = CellRange(cells.Top, h, rows);
        var (_, bottom) = CellRange(cells.Bottom - 1, h, rows);
        return Rectangle.FromLTRB(left, top, right, bottom);
    }

    /// <summary>Physical pixels per side of one <see cref="LumaGrid"/> cell.</summary>
    public const int LumaCellSize = 4;

    /// <summary>
    /// The whole bitmap at quarter scale: each cell is the mean luminance (weights as in <see cref="Thumbnail"/>)
    /// of the 4x4 pixels it covers. A 3840x2160 capture becomes 960x540 bytes.
    /// </summary>
    public static LumaGrid QuarterLuma(Bitmap bitmap)
    {
        var columns = (bitmap.Width + LumaCellSize - 1) / LumaCellSize;
        var rows = (bitmap.Height + LumaCellSize - 1) / LumaCellSize;
        return new LumaGrid(columns, rows, QuarterLuma(bitmap, new Rectangle(0, 0, columns, rows)));
    }

    /// <summary>
    /// Only the given cells of the bitmap's quarter-scale grid, row-major with <c>cells.Width</c> per row, so a
    /// check that needs a small patch reads that patch and not the whole capture. Cells must lie inside the grid.
    /// </summary>
    public static byte[] QuarterLuma(Bitmap bitmap, Rectangle cells)
    {
        var result = new byte[cells.Width * cells.Height];
        if (result.Length == 0) return result;
        var x0 = cells.X * LumaCellSize;
        var y0 = cells.Y * LumaCellSize;
        var pixels = Rectangle.Intersect(
            new Rectangle(x0, y0, cells.Width * LumaCellSize, cells.Height * LumaCellSize),
            new Rectangle(0, 0, bitmap.Width, bitmap.Height));
        var data = bitmap.LockBits(pixels, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        var fullColumns = pixels.Width / LumaCellSize;
        var sumsArray = new long[cells.Width];
        try
        {
            unsafe
            {
                fixed (long* sums = sumsArray)
                {
                    for (var cy = 0; cy < cells.Height; cy++)
                    {
                        new Span<long>(sums, cells.Width).Clear();
                        var top = cy * LumaCellSize;
                        var bottom = Math.Min(pixels.Height, top + LumaCellSize);
                        for (var y = top; y < bottom; y++)
                        {
                            // Four BGRA pixels per cell and row; a cell cut by the right edge takes what is left.
                            var p = (byte*)data.Scan0 + (long)y * data.Stride;
                            for (var cx = 0; cx < fullColumns; cx++, p += 4 * LumaCellSize)
                            {
                                sums[cx] += p[0] * 29 + p[1] * 150 + p[2] * 77 + p[4] * 29 + p[5] * 150 + p[6] * 77
                                    + p[8] * 29 + p[9] * 150 + p[10] * 77 + p[12] * 29 + p[13] * 150 + p[14] * 77;
                            }
                            for (var x = fullColumns * LumaCellSize; x < pixels.Width; x++, p += 4)
                            {
                                sums[fullColumns] += p[0] * 29 + p[1] * 150 + p[2] * 77;
                            }
                        }
                        var height = bottom - top;
                        for (var cx = 0; cx < cells.Width; cx++)
                        {
                            var width = Math.Min(LumaCellSize, pixels.Width - cx * LumaCellSize);
                            result[cy * cells.Width + cx] = (byte)(sums[cx] / ((long)Math.Max(1, width * height) * 256));
                        }
                    }
                }
            }
        }
        finally
        {
            bitmap.UnlockBits(data);
        }
        return result;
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
}
