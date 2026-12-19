using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;

namespace PlaywrightWindows.Mcp.Core;

/// <summary>
/// Pixel capture in physical coordinates. Windows are captured with PrintWindow(PW_RENDERFULLCONTENT), which
/// renders occluded windows too; monitors and regions use a screen BitBlt. Capture scopes (the overlay hides
/// itself) are entered around every capture except <see cref="TryPrintWindow"/>, whose output cannot show it.
/// </summary>
public static class ScreenCapture
{
    /// <summary>Optional scope entered around every capture (used by the overlay to hide while pixels are read).</summary>
    public static Func<IDisposable>? CaptureScope { get; set; }

    public sealed record Captured(Bitmap Bitmap, Rectangle Physical, string Method);

    /// <summary>Capture method of pixels drawn by the window itself (PrintWindow): they show it even where it is covered.</summary>
    public const string WindowMethod = "printwindow";

    public static Captured Region(Rectangle physical)
    {
        if (physical.Width <= 0 || physical.Height <= 0)
        {
            throw new ToolException("bad_region", "Capture region is empty.", "Pass a region with positive width and height.");
        }
        using var _ = CaptureScope?.Invoke();
        var bmp = new Bitmap(physical.Width, physical.Height, PixelFormat.Format32bppArgb);
        bmp.SetResolution(96, 96);
        using (var g = Graphics.FromImage(bmp))
        {
            g.CopyFromScreen(physical.Left, physical.Top, 0, 0, physical.Size, CopyPixelOperation.SourceCopy);
        }
        return new Captured(bmp, physical, "bitblt");
    }

    public static Captured Monitor(MonitorInfo monitor) => Region(monitor.Bounds);

    /// <summary>
    /// Captures a top-level window. Occluded windows render via PrintWindow; a blank PrintWindow result falls
    /// back to a screen copy of the window's visible bounds (which then includes anything covering it).
    /// </summary>
    public static Captured Window(WindowInfo window)
    {
        if (window.Minimized)
        {
            throw new ToolException("window_minimized", $"Window {window.Handle} is minimized and has no pixels to capture.",
                $"Call windows_focus window={window.Handle} (restores it), then screenshot again.");
        }

        var visible = Native.GetVisibleWindowBounds(window.Hwnd);
        if (visible.Width <= 0 || visible.Height <= 0)
        {
            throw new ToolException("window_empty", $"Window {window.Handle} has no visible bounds.",
                "Call windows_list_windows to pick a visible window.");
        }

        using var _ = CaptureScope?.Invoke();
        return Render(window, visible) ?? Region(visible) with { Method = "bitblt-fallback" };
    }

    /// <summary>
    /// The window's own PrintWindow render, cropped to its visible bounds like <see cref="Window"/>; null when
    /// the window is minimized, has no visible bounds, PrintWindow fails or the render is blank. No capture
    /// scope and no screen-copy fallback: the settle probe samples about twenty times a second, and hiding
    /// the "agent is driving" overlay that often would make it flicker, while a window's own render never
    /// contains the overlay anyway.
    /// </summary>
    public static Captured? TryPrintWindow(WindowInfo window)
    {
        if (Native.IsIconic(window.Hwnd)) return null;
        var visible = Native.GetVisibleWindowBounds(window.Hwnd);
        return visible.Width <= 0 || visible.Height <= 0 ? null : Render(window, visible);
    }

    /// <summary>
    /// PrintWindow(PW_RENDERFULLCONTENT) at the window's on-screen size, cropped to <paramref name="visible"/>;
    /// null when it fails or comes back blank. A window that is not aware of its monitor's DPI (DPI-unaware, or
    /// system-aware on a monitor with another DPI) is stretched by DWM on screen, but PrintWindow draws it at
    /// its own DPI: it is rendered at that size and scaled to the physical size the screen shows, so the pixels
    /// line up with the physical rectangle like any other window's.
    /// </summary>
    private static Captured? Render(WindowInfo window, Rectangle visible)
    {
        if (!Native.GetWindowRect(window.Hwnd, out var full) || full.Width <= 0 || full.Height <= 0) return null;

        var dwmScale = DwmScale(window.Hwnd);
        var renderWidth = Math.Max(1, (int)Math.Round(full.Width / dwmScale));
        var renderHeight = Math.Max(1, (int)Math.Round(full.Height / dwmScale));
        var bmp = new Bitmap(renderWidth, renderHeight, PixelFormat.Format32bppArgb);
        bmp.SetResolution(96, 96);
        var ok = false;
        using (var g = Graphics.FromImage(bmp))
        {
            var hdc = g.GetHdc();
            try
            {
                ok = Native.PrintWindow(window.Hwnd, hdc, Native.PW_RENDERFULLCONTENT);
            }
            finally
            {
                g.ReleaseHdc(hdc);
            }
        }

        if (!ok || IsBlankOrNearlyBlank(bmp))
        {
            bmp.Dispose();
            return null;
        }

        // Crop the invisible resize border so the image matches the visible bounds exactly.
        var crop = new Rectangle(visible.X - full.Left, visible.Y - full.Top, visible.Width, visible.Height);
        crop.Intersect(new Rectangle(0, 0, full.Width, full.Height));
        if (crop.Width <= 0 || crop.Height <= 0) crop = new Rectangle(0, 0, full.Width, full.Height);
        var physical = new Rectangle(full.Left + crop.X, full.Top + crop.Y, crop.Width, crop.Height);
        if (renderWidth != full.Width || renderHeight != full.Height)
        {
            var stretched = Stretch(bmp, new RectangleF((float)(crop.X / dwmScale), (float)(crop.Y / dwmScale),
                (float)(crop.Width / dwmScale), (float)(crop.Height / dwmScale)), crop.Size);
            bmp.Dispose();
            return new Captured(stretched, physical, WindowMethod);
        }
        if (crop.Size != bmp.Size)
        {
            var cropped = bmp.Clone(crop, PixelFormat.Format32bppArgb);
            bmp.Dispose();
            return new Captured(cropped, physical, WindowMethod);
        }
        return new Captured(bmp, physical, WindowMethod);
    }

    /// <summary>
    /// One nearest-neighbour pass from <paramref name="from"/> of <paramref name="source"/> to a new bitmap of
    /// <paramref name="size"/>: the DPI stretch and the crop at once, fast enough to sample twenty times a second.
    /// </summary>
    private static Bitmap Stretch(Bitmap source, RectangleF from, Size size)
    {
        var result = new Bitmap(size.Width, size.Height, PixelFormat.Format32bppArgb);
        result.SetResolution(96, 96);
        using var g = Graphics.FromImage(result);
        g.CompositingMode = CompositingMode.SourceCopy;
        g.CompositingQuality = CompositingQuality.HighSpeed;
        g.InterpolationMode = InterpolationMode.NearestNeighbor;
        g.PixelOffsetMode = PixelOffsetMode.Half;
        g.DrawImage(source, new Rectangle(Point.Empty, size), from, GraphicsUnit.Pixel);
        return result;
    }

    /// <summary>How much DWM stretches the window on screen: its monitor's DPI over the DPI it renders at (1 when DPI-aware).</summary>
    private static double DwmScale(IntPtr hwnd)
    {
        var windowDpi = Native.GetDpiForWindow(hwnd);
        var monitorDpi = Monitors.ForWindow(hwnd)?.Dpi ?? 0;
        return windowDpi == 0 || monitorDpi == 0 ? 1 : (double)monitorDpi / windowDpi;
    }

    /// <summary>Crops a captured bitmap to a physical rectangle (clamped to the capture).</summary>
    public static Captured Crop(Captured source, Rectangle physical)
    {
        var rel = new Rectangle(physical.X - source.Physical.X, physical.Y - source.Physical.Y, physical.Width, physical.Height);
        rel.Intersect(new Rectangle(0, 0, source.Bitmap.Width, source.Bitmap.Height));
        if (rel.Width <= 0 || rel.Height <= 0)
        {
            throw new ToolException("bad_region", "Region lies outside the captured area.",
                "Pass a region inside the last screenshot (use its size from the mapping).");
        }
        var bmp = source.Bitmap.Clone(rel, PixelFormat.Format32bppArgb);
        return new Captured(bmp, new Rectangle(source.Physical.X + rel.X, source.Physical.Y + rel.Y, rel.Width, rel.Height), source.Method);
    }

    /// <summary>Samples up to 1024 pixels; true when none has visible colour (PrintWindow failure signature).</summary>
    public static bool IsBlankOrNearlyBlank(Bitmap bitmap)
    {
        const int maxSamples = 1024;
        var stepX = Math.Max(1, bitmap.Width / 32);
        var stepY = Math.Max(1, bitmap.Height / 32);
        var samples = 0;
        for (var y = 0; y < bitmap.Height && samples < maxSamples; y += stepY)
        {
            for (var x = 0; x < bitmap.Width && samples < maxSamples; x += stepX)
            {
                samples++;
                var pixel = bitmap.GetPixel(x, y);
                if (pixel.A > 0 && (pixel.R > 8 || pixel.G > 8 || pixel.B > 8))
                {
                    return false;
                }
            }
        }
        return samples > 0;
    }
}
