using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Globalization;
using System.Runtime.InteropServices;
using PlaywrightWindows.Mcp.Core;

namespace PlaywrightWindows.Mcp.Game;

/// <summary>
/// An orientation pass's montage as the supervisor hands it over: the picture (a <see cref="FrameEntry"/> that is no frame
/// of the ring: its <see cref="FrameEntry.File"/> names its episode file), the ring frames it shows, oldest first, with
/// their times in the run in seconds, and what composing it took.
/// </summary>
public sealed record MontagePicture(FrameEntry Picture, IReadOnlyList<long> Frames, IReadOnlyList<double> TimesS, double ComposeMs);

/// <summary>
/// The montage of an orientation pass: up to <see cref="Cells"/> frames of the ring in one picture of the ring's frame
/// size, <see cref="Columns"/> across and <see cref="Rows"/> down, oldest first in reading order. A cell is a quarter of
/// the picture's width and half of its height; a frame is drawn into the upper half of its cell at its own proportions (a
/// quarter of its size) and the lower half says when it was taken, in seconds of the run, the clock the pass's events are
/// told in. One picture costs the pass what one frame costs a policy turn, and one JPEG encode. Pure drawing
/// (System.Drawing) over the frames' encoded bytes: no window, no capture.
/// </summary>
public static class Montage
{
    public const int Columns = 4, Rows = 2, Cells = Columns * Rows;

    /// <summary>
    /// At most <paramref name="count"/> frames of <paramref name="ring"/> (oldest first), evenly spaced over it and always
    /// with its oldest and its newest; all of them when the ring holds no more than that.
    /// </summary>
    public static IReadOnlyList<FrameEntry> Sample(IReadOnlyList<FrameEntry> ring, int count = Cells)
    {
        if (ring.Count <= count) return ring;
        var sample = new FrameEntry[count];
        // Index i of count stands at i/(count-1) of the way from the oldest to the newest.
        for (var i = 0; i < count; i++) sample[i] = ring[(int)Math.Round(i * (ring.Count - 1) / (double)(count - 1), MidpointRounding.AwayFromZero)];
        return sample;
    }

    /// <summary>The rectangle of cell <paramref name="index"/> in a montage of that size.</summary>
    public static Rectangle Cell(int index, int width, int height)
    {
        int column = index % Columns, row = index / Columns;
        int left = column * width / Columns, right = (column + 1) * width / Columns;
        int top = row * height / Rows, bottom = (row + 1) * height / Rows;
        return new Rectangle(left, top, right - left, bottom - top);
    }

    /// <summary>Where a frame is drawn in its cell: the upper half, at the frame's own proportions, centred.</summary>
    public static Rectangle PictureIn(Rectangle cell, int frameWidth, int frameHeight)
    {
        var area = new Rectangle(cell.X, cell.Y, cell.Width, cell.Height / 2);
        var scale = Math.Min((double)area.Width / frameWidth, (double)area.Height / frameHeight);
        int w = Math.Max(1, (int)Math.Round(frameWidth * scale)), h = Math.Max(1, (int)Math.Round(frameHeight * scale));
        return new Rectangle(area.X + (area.Width - w) / 2, area.Y + (area.Height - h) / 2, w, h);
    }

    /// <summary>The caption of a frame taken <paramref name="seconds"/> into the run.</summary>
    public static string Caption(double seconds) => string.Create(CultureInfo.InvariantCulture, $"{Math.Max(0, seconds):0} s");

    /// <summary>
    /// The montage of <paramref name="frames"/> (at most <see cref="Cells"/>, oldest first) with one caption each, as a JPEG
    /// of <paramref name="width"/> x <paramref name="height"/>. A frame whose bytes are no picture leaves its cell dark with
    /// its caption; null when none of them is one (nothing to show).
    /// </summary>
    public static byte[]? Compose(IReadOnlyList<FrameEntry> frames, IReadOnlyList<string> captions, int width, int height, int quality)
    {
        if (frames.Count == 0 || width < Columns || height < Rows * 2) return null;
        using var canvas = new Bitmap(width, height, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
        using var graphics = Graphics.FromImage(canvas);
        graphics.Clear(Color.Black);
        graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
        graphics.PixelOffsetMode = PixelOffsetMode.HighQuality;
        graphics.TextRenderingHint = TextRenderingHint.AntiAlias;
        var drawn = 0;
        var count = Math.Min(frames.Count, Cells);
        var first = Cell(0, width, height);
        // The caption's height: most of the cell's lower half, and never wider than the cell for a time of five digits.
        var fontPx = Math.Max(6f, Math.Min(first.Height / 2 * 0.62f, first.Width / 4.2f));
        using var font = new Font(FontFamily.GenericSansSerif, fontPx, FontStyle.Bold, GraphicsUnit.Pixel);
        using var format = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap };
        for (var i = 0; i < count; i++)
        {
            var cell = Cell(i, width, height);
            if (Decode(frames[i]) is { } picture)
            {
                using (picture.Stream)
                using (picture.Bitmap)
                {
                    graphics.DrawImage(picture.Bitmap, PictureIn(cell, picture.Bitmap.Width, picture.Bitmap.Height));
                }
                drawn++;
            }
            if (i < captions.Count)
            {
                var band = new RectangleF(cell.X, cell.Y + cell.Height / 2, cell.Width, cell.Height - cell.Height / 2);
                graphics.DrawString(captions[i], font, Brushes.White, band, format);
            }
        }
        return drawn == 0 ? null : ImageOps.Encode(canvas, ImageOps.Jpeg, quality);
    }

    /// <summary>The frame's bytes as a bitmap (with the stream it reads from, which must outlive it), or null when they are no picture.</summary>
    private static (Bitmap Bitmap, MemoryStream Stream)? Decode(FrameEntry frame)
    {
        // The frame keeps its bytes for as long as it lives; the stream reads them where they are when they are an array's.
        var stream = MemoryMarshal.TryGetArray(frame.Encoded, out var segment)
            ? new MemoryStream(segment.Array!, segment.Offset, segment.Count, writable: false)
            : new MemoryStream(frame.Encoded.ToArray(), writable: false);
        try
        {
            return (new Bitmap(stream), stream);
        }
        catch (Exception ex) when (ex is ArgumentException or ExternalException or OutOfMemoryException)
        {
            // GDI+ answers bytes that are no picture with one of these.
            stream.Dispose();
            return null;
        }
    }
}
