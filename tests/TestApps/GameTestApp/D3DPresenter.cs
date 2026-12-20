using System.Runtime.InteropServices;

namespace GameTestApp;

/// <summary>
/// Presents a <see cref="Scene"/> through a Direct3D 11 flip-model swap chain, the way current Direct3D games
/// present (<c>--dxgi</c>): a borderless full-screen window then goes to the display by independent flip rather
/// than through a window surface DWM composes. No shaders: every rectangle is a ClearView of the back buffer and
/// the detail background is copied from a texture in tiles. Raw COM vtable calls, no packages. The frame queue is
/// one frame deep, as low-latency games keep it: with DXGI's default of three, a present reaches the screen (and
/// any capture) up to three refreshes after the game drew it, which is the game's latency, not the capture's.
/// </summary>
internal sealed unsafe class D3DPresenter : IDisposable
{
    private const int DriverHardware = 1;
    private const uint BgraSupport = 0x20, SdkVersion = 7, FormatBgra = 87, UsageRenderTargetOutput = 0x20, FlipDiscard = 4;

    // Vtable slots, counted from IUnknown.
    private const int SwapChainPresent = 8, SwapChainGetBuffer = 9, SwapChainResizeBuffers = 13;
    private const int DxgiDevice1SetMaximumFrameLatency = 12;
    private const int DeviceCreateTexture2D = 5, DeviceCreateRenderTargetView = 9;
    private const int ContextCopySubresourceRegion = 46, Context1ClearView = 132;

    private static readonly Guid IidTexture2D = new("6f15aaf2-d208-4e89-9ab4-489535d34f9c");
    private static readonly Guid IidContext1 = new("bb2c6faa-b5fb-4082-8e6b-388b8cfa90e1");
    private static readonly Guid IidDxgiDevice1 = new("77db970f-6276-48ba-ba28-070143b4392c");

    [StructLayout(LayoutKind.Sequential)]
    private struct SwapChainDesc
    {
        public uint Width, Height, RefreshNumerator, RefreshDenominator, Format, ScanlineOrdering, Scaling;
        public uint SampleCount, SampleQuality;
        public uint BufferUsage, BufferCount;
        public IntPtr OutputWindow;
        public int Windowed;
        public uint SwapEffect, Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TextureDesc
    {
        public uint Width, Height, MipLevels, ArraySize, Format, SampleCount, SampleQuality, Usage, BindFlags, CpuAccessFlags, MiscFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SubresourceData
    {
        public void* Data;
        public uint Pitch, SlicePitch;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Box
    {
        public uint Left, Top, Front, Right, Bottom, Back;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left, Top, Right, Bottom;
    }

    [DllImport("d3d11.dll")]
    private static extern int D3D11CreateDeviceAndSwapChain(IntPtr adapter, int driverType, IntPtr software, uint flags, IntPtr featureLevels,
        uint featureLevelCount, uint sdkVersion, SwapChainDesc* desc, out IntPtr swapChain, out IntPtr device, out int featureLevel, out IntPtr context);

    private IntPtr _swapChain, _device, _context, _context1, _backBuffer, _view, _detail;
    private int _width, _height;
    private readonly Dictionary<(byte, byte, byte), List<Rect>> _byColour = new();
    private readonly List<(byte, byte, byte)> _order = new();

    public D3DPresenter(IntPtr hwnd, int width, int height, bool detail)
    {
        var desc = new SwapChainDesc
        {
            Width = (uint)width, Height = (uint)height, Format = FormatBgra, SampleCount = 1, BufferUsage = UsageRenderTargetOutput,
            BufferCount = 2, OutputWindow = hwnd, Windowed = 1, SwapEffect = FlipDiscard
        };
        Check(D3D11CreateDeviceAndSwapChain(IntPtr.Zero, DriverHardware, IntPtr.Zero, BgraSupport, IntPtr.Zero, 0, SdkVersion, &desc,
            out _swapChain, out _device, out _, out _context), "D3D11CreateDeviceAndSwapChain");
        Check(Marshal.QueryInterface(_context, in IidContext1, out _context1), "QueryInterface(ID3D11DeviceContext1)");
        Check(Marshal.QueryInterface(_device, in IidDxgiDevice1, out var dxgiDevice), "QueryInterface(IDXGIDevice1)");
        try
        {
            Check(((delegate* unmanaged[Stdcall]<IntPtr, uint, int>)Vtable(dxgiDevice)[DxgiDevice1SetMaximumFrameLatency])(dxgiDevice, 1), "SetMaximumFrameLatency");
        }
        finally
        {
            Marshal.Release(dxgiDevice);
        }
        (_width, _height) = (width, height);
        CreateView();
        if (detail) _detail = CreateDetailTexture();
    }

    private static void** Vtable(IntPtr com) => *(void***)com;

    public void Draw(int w, int h, uint frame, IReadOnlyList<SceneRect> rects)
    {
        if (w != _width || h != _height) Resize(w, h);
        var background = Colour(Scene.Background.R, Scene.Background.G, Scene.Background.B);
        ClearView(background, null, 0);
        if (_detail != IntPtr.Zero) CopyDetail(frame);

        // ClearView takes one colour per call, so the rectangles are cleared in groups of one colour, the groups in
        // the order their colours first appear. A scene's colours stack in that order (grid, bar, click marker,
        // reaction square, strip), so the result is the back-to-front drawing the OpenGL path does.
        foreach (var list in _byColour.Values) list.Clear();
        _order.Clear();
        foreach (var r in rects)
        {
            var key = (r.R, r.G, r.B);
            if (!_byColour.TryGetValue(key, out var list)) _byColour[key] = list = new List<Rect>();
            if (list.Count == 0) _order.Add(key);
            list.Add(new Rect
            {
                Left = (int)Math.Round(r.X), Top = (int)Math.Round(r.Y),
                Right = (int)Math.Round(r.X + r.W), Bottom = (int)Math.Round(r.Y + r.H)
            });
        }
        foreach (var key in _order)
        {
            var group = CollectionsMarshal.AsSpan(_byColour[key]);
            fixed (Rect* p = group) ClearView(Colour(key.Item1, key.Item2, key.Item3), p, (uint)group.Length);
        }
    }

    /// <summary>Shows the frame; vsync off, as the OpenGL path has it.</summary>
    public void Present() => ((delegate* unmanaged[Stdcall]<IntPtr, uint, uint, int>)Vtable(_swapChain)[SwapChainPresent])(_swapChain, 0, 0);

    private static (float, float, float, float) Colour(byte r, byte g, byte b) => (r / 255f, g / 255f, b / 255f, 1f);

    private void ClearView((float, float, float, float) colour, Rect* rects, uint count)
    {
        var rgba = stackalloc float[] { colour.Item1, colour.Item2, colour.Item3, colour.Item4 };
        ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, float*, Rect*, uint, void>)Vtable(_context1)[Context1ClearView])(_context1, _view, rgba, rects, count);
    }

    /// <summary>Tiles the detail texture over the back buffer from this frame's offset.</summary>
    private void CopyDetail(uint frame)
    {
        var (u, v) = Scene.DetailOffset(frame);
        var size = Scene.DetailSize;
        for (var y = 0; y < _height;)
        {
            var sy = (v + y) % size;
            var rows = Math.Min(size - sy, _height - y);
            for (var x = 0; x < _width;)
            {
                var sx = (u + x) % size;
                var columns = Math.Min(size - sx, _width - x);
                var box = new Box { Left = (uint)sx, Top = (uint)sy, Front = 0, Right = (uint)(sx + columns), Bottom = (uint)(sy + rows), Back = 1 };
                ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, uint, uint, uint, uint, IntPtr, uint, Box*, void>)Vtable(_context)[ContextCopySubresourceRegion])(
                    _context, _backBuffer, 0, (uint)x, (uint)y, 0, _detail, 0, &box);
                x += columns;
            }
            y += rows;
        }
    }

    private IntPtr CreateDetailTexture()
    {
        var rgba = Scene.DetailPixels();
        for (var i = 0; i < rgba.Length; i += 4) (rgba[i], rgba[i + 2]) = (rgba[i + 2], rgba[i]); // RGBA to BGRA
        var desc = new TextureDesc
        {
            Width = Scene.DetailSize, Height = Scene.DetailSize, MipLevels = 1, ArraySize = 1, Format = FormatBgra, SampleCount = 1
        };
        IntPtr texture;
        fixed (byte* p = rgba)
        {
            var data = new SubresourceData { Data = p, Pitch = Scene.DetailSize * 4 };
            Check(((delegate* unmanaged[Stdcall]<IntPtr, TextureDesc*, SubresourceData*, IntPtr*, int>)Vtable(_device)[DeviceCreateTexture2D])(_device, &desc, &data, &texture), "CreateTexture2D");
        }
        return texture;
    }

    private void CreateView()
    {
        var iid = IidTexture2D;
        IntPtr buffer, view;
        Check(((delegate* unmanaged[Stdcall]<IntPtr, uint, Guid*, IntPtr*, int>)Vtable(_swapChain)[SwapChainGetBuffer])(_swapChain, 0, &iid, &buffer), "GetBuffer");
        _backBuffer = buffer;
        Check(((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr, IntPtr*, int>)Vtable(_device)[DeviceCreateRenderTargetView])(_device, _backBuffer, IntPtr.Zero, &view), "CreateRenderTargetView");
        _view = view;
    }

    private void Resize(int w, int h)
    {
        Release(ref _view);
        Release(ref _backBuffer);
        Check(((delegate* unmanaged[Stdcall]<IntPtr, uint, uint, uint, uint, uint, int>)Vtable(_swapChain)[SwapChainResizeBuffers])(_swapChain, 0, (uint)w, (uint)h, 0, 0), "ResizeBuffers");
        (_width, _height) = (w, h);
        CreateView();
    }

    private static void Release(ref IntPtr com)
    {
        if (com == IntPtr.Zero) return;
        Marshal.Release(com);
        com = IntPtr.Zero;
    }

    private static void Check(int hr, string call)
    {
        if (hr < 0) throw new COMException($"{call} failed (0x{hr:X8})", hr);
    }

    public void Dispose()
    {
        Release(ref _detail);
        Release(ref _view);
        Release(ref _backBuffer);
        Release(ref _context1);
        Release(ref _context);
        Release(ref _swapChain);
        Release(ref _device);
    }
}
