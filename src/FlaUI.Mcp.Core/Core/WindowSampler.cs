using System.ComponentModel;
using System.Drawing;
using System.Drawing.Imaging;

namespace PlaywrightWindows.Mcp.Core;

/// <summary>
/// Repeated luma-grid samples of one window with buffers that are allocated once and reused: a GDI DIB
/// section selected into a memory DC that PrintWindow draws into and the thumbnail reads directly, and, for a
/// window that DWM stretches (not aware of its monitor's DPI), one stretch target. A sample costs no bitmap and
/// no grid allocation; the buffers grow only when the window does. The settle probe takes about twenty samples
/// a second and a full-size bitmap per sample was 17 MB on a 2358x1779 window, twice that when stretched.
///
/// The pixels and the grid are those <see cref="ScreenCapture.Window"/> plus <see cref="ImageOps.Thumbnail(Bitmap, int, int)"/>
/// produce: the same render size, crop, stretch and blank test (<see cref="ScreenCapture.RenderGeometry"/>,
/// <see cref="ScreenCapture.Stretch"/>, <c>ScreenCapture.IsBlankOrNearlyBlank</c>), with
/// the render area cleared before each PrintWindow as a new bitmap would be. Not thread-safe: one caller at a time.
/// </summary>
public sealed class WindowSampler : IDisposable
{
    private IntPtr _dc;
    private IntPtr _dib;
    private IntPtr _previousBitmap;
    private IntPtr _bits;
    private int _width, _height;
    private Bitmap? _view;
    private Bitmap? _stretched;
    private Graphics? _stretchGraphics;

    /// <summary>
    /// Writes the window's <paramref name="columns"/> x <paramref name="rows"/> luma grid into
    /// <paramref name="grid"/> and returns true, with the physical rectangle it covers. Without
    /// <paramref name="allowScreenCopy"/> only the window's own PrintWindow render counts: false when the window is
    /// minimized, has no visible bounds or renders blank. With it a missing render falls back to a screen copy of
    /// the visible bounds inside the capture scope, as <see cref="ScreenCapture.Window"/> does, and its
    /// window_minimized / window_empty errors propagate. GDI failures throw <see cref="Win32Exception"/>.
    /// </summary>
    public bool TrySample(WindowInfo window, bool allowScreenCopy, byte[] grid, int columns, int rows, out Rectangle physical)
    {
        if (!Native.IsIconic(window.Hwnd))
        {
            var visible = Native.GetVisibleWindowBounds(window.Hwnd);
            if (visible.Width > 0 && visible.Height > 0 && Render(window, visible, grid, columns, rows, out physical)) return true;
        }
        if (allowScreenCopy)
        {
            var visible = ScreenCapture.RequireCapturable(window);
            using var _ = ScreenCapture.CaptureScope?.Invoke();
            if (Render(window, visible, grid, columns, rows, out physical)) return true;
            CopyScreen(visible, grid, columns, rows);
            physical = visible;
            return true;
        }
        physical = default;
        return false;
    }

    private unsafe bool Render(WindowInfo window, Rectangle visible, byte[] grid, int columns, int rows, out Rectangle physical)
    {
        physical = default;
        if (!Native.GetWindowRect(window.Hwnd, out var rect) || rect.Width <= 0 || rect.Height <= 0) return false;
        var full = rect.ToRectangle();
        var dwmScale = ScreenCapture.DwmScale(window.Hwnd);
        var (render, crop, cropPhysical) = ScreenCapture.RenderGeometry(full, visible, dwmScale);
        Reserve(render.Width, render.Height);
        var stride = _width * 4;
        for (var y = 0; y < render.Height; y++)
        {
            new Span<byte>((byte*)_bits + (long)y * stride, render.Width * 4).Clear();
        }
        var ok = Native.PrintWindow(window.Hwnd, _dc, Native.PW_RENDERFULLCONTENT);
        Native.GdiFlush();
        if (!ok || ScreenCapture.IsBlankOrNearlyBlank((byte*)_bits, stride, render.Width, render.Height)) return false;

        physical = cropPhysical;
        if (render.Width != full.Width || render.Height != full.Height)
        {
            if (_view == null || _view.Width != render.Width || _view.Height != render.Height)
            {
                _view?.Dispose();
                _view = new Bitmap(render.Width, render.Height, stride, PixelFormat.Format32bppArgb, _bits);
                _view.SetResolution(96, 96);
            }
            if (_stretched == null || _stretched.Width != crop.Width || _stretched.Height != crop.Height)
            {
                _stretchGraphics?.Dispose();
                _stretched?.Dispose();
                _stretched = new Bitmap(crop.Width, crop.Height, PixelFormat.Format32bppArgb);
                _stretched.SetResolution(96, 96);
                _stretchGraphics = Graphics.FromImage(_stretched);
            }
            ScreenCapture.Stretch(_stretchGraphics!, _view, ScreenCapture.StretchSource(crop, dwmScale), crop.Size);
            ImageOps.Thumbnail(_stretched, grid, columns, rows);
            return true;
        }
        ImageOps.Thumbnail((byte*)_bits + (long)crop.Y * stride + crop.X * 4, stride, crop.Width, crop.Height, grid, columns, rows);
        return true;
    }

    /// <summary>Screen pixels of <paramref name="physical"/> (BitBlt SRCCOPY, as Graphics.CopyFromScreen does) into the buffer.</summary>
    private unsafe void CopyScreen(Rectangle physical, byte[] grid, int columns, int rows)
    {
        var bits = CopyScreen(physical, out var stride);
        ImageOps.Thumbnail(bits, stride, physical.Width, physical.Height, grid, columns, rows);
    }

    /// <summary>
    /// Copies the screen pixels of <paramref name="physical"/> (BitBlt SRCCOPY) to the top-left of the reused buffer and
    /// returns its first pixel and row stride, valid until the next call: a game's frame watcher reads the cells it
    /// samples from there. GDI failures throw <see cref="Win32Exception"/>.
    /// </summary>
    internal unsafe byte* CopyScreen(Rectangle physical, out int stride)
    {
        Reserve(physical.Width, physical.Height);
        var screen = Native.GetDC(IntPtr.Zero);
        try
        {
            if (!Native.BitBlt(_dc, 0, 0, physical.Width, physical.Height, screen, physical.Left, physical.Top, Native.SRCCOPY))
            {
                throw new Win32Exception();
            }
        }
        finally
        {
            Native.ReleaseDC(IntPtr.Zero, screen);
        }
        Native.GdiFlush();
        stride = _width * 4;
        return (byte*)_bits;
    }

    /// <summary>Makes the DIB section at least <paramref name="width"/> x <paramref name="height"/>; it only ever grows.</summary>
    private void Reserve(int width, int height)
    {
        if (_dib != IntPtr.Zero && width <= _width && height <= _height) return;
        width = Math.Max(width, _width);
        height = Math.Max(height, _height);
        if (_dc == IntPtr.Zero)
        {
            _dc = Native.CreateCompatibleDC(IntPtr.Zero);
            if (_dc == IntPtr.Zero) throw new Win32Exception();
        }
        ReleaseDib();
        var header = new Native.BITMAPINFOHEADER
        {
            biSize = (uint)System.Runtime.InteropServices.Marshal.SizeOf<Native.BITMAPINFOHEADER>(),
            biWidth = width,
            biHeight = -height, // top-down, like a locked Bitmap
            biPlanes = 1,
            biBitCount = 32,
            biCompression = Native.BI_RGB
        };
        _dib = Native.CreateDIBSection(_dc, ref header, Native.DIB_RGB_COLORS, out _bits, IntPtr.Zero, 0);
        if (_dib == IntPtr.Zero) throw new Win32Exception();
        _previousBitmap = Native.SelectObject(_dc, _dib);
        _width = width;
        _height = height;
    }

    private void ReleaseDib()
    {
        // The view wraps the DIB's memory, so it goes first.
        _view?.Dispose();
        _view = null;
        if (_dib == IntPtr.Zero) return;
        Native.SelectObject(_dc, _previousBitmap);
        Native.DeleteObject(_dib);
        _dib = IntPtr.Zero;
        _bits = IntPtr.Zero;
        _width = _height = 0;
    }

    public void Dispose()
    {
        ReleaseDib();
        _stretchGraphics?.Dispose();
        _stretchGraphics = null;
        _stretched?.Dispose();
        _stretched = null;
        if (_dc != IntPtr.Zero)
        {
            Native.DeleteDC(_dc);
            _dc = IntPtr.Zero;
        }
    }
}
