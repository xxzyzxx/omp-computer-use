using System.Runtime.InteropServices;

namespace PlaywrightWindows.Mcp.Core;

/// <summary>
/// The handful of Direct3D 11 and DXGI calls the Windows.Graphics.Capture frame source needs, as raw COM vtable
/// calls: create a device, wrap it for WinRT, take the texture out of a capture surface, create one staging
/// texture, copy a region into it, map and unmap it. Hand-written rather than a wrapper package because these
/// are about ten calls, and a package (Vortice.Direct3D11 with its DXGI, SharpGen and math dependencies) would
/// ship five assemblies to call them. Every pointer returned here carries one reference the caller releases
/// with <see cref="Release"/>.
/// </summary>
internal static unsafe class Direct3D11
{
    private const int D3D_DRIVER_TYPE_HARDWARE = 1;
    private const uint D3D11_CREATE_DEVICE_BGRA_SUPPORT = 0x20;
    private const uint D3D11_SDK_VERSION = 7;
    private const uint DXGI_FORMAT_B8G8R8A8_UNORM = 87;
    private const uint D3D11_USAGE_STAGING = 3;
    private const uint D3D11_CPU_ACCESS_READ = 0x20000;
    private const uint D3D11_MAP_READ = 1;

    // Vtable slots, counted from IUnknown (0-2) through each interface's base interfaces.
    private const int DeviceCreateTexture2D = 5;
    private const int ContextMap = 14, ContextUnmap = 15, ContextCopySubresourceRegion = 46;
    private const int Texture2DGetDesc = 10;
    private const int MultithreadSetProtected = 5;
    private const int DxgiInterfaceAccessGetInterface = 3;
    private const int CaptureFrameGetSurface = 6; // IInspectable (0-5), then get_Surface

    private static readonly Guid IidDxgiDevice = new("54ec77fa-1377-44e6-8c32-88fd5f44c84c");
    private static readonly Guid IidTexture2D = new("6f15aaf2-d208-4e89-9ab4-489535d34f9c");
    private static readonly Guid IidMultithread = new("9b7e4e00-342c-4106-a19f-4f2704f689f0");
    private static readonly Guid IidDxgiInterfaceAccess = new("a9b3d012-3df2-4ee3-b8d1-8695f457d3c1");
    private static readonly Guid IidCaptureFrame = new("fa50c623-38da-4b32-acf3-fa9734ad800e");

    [StructLayout(LayoutKind.Sequential)]
    public struct Texture2DDesc
    {
        public uint Width, Height, MipLevels, ArraySize, Format, SampleCount, SampleQuality, Usage, BindFlags, CpuAccessFlags, MiscFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Box
    {
        public uint Left, Top, Front, Right, Bottom, Back;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Mapped
    {
        public byte* Data;
        public uint RowPitch, DepthPitch;
    }

    [DllImport("d3d11.dll")]
    private static extern int D3D11CreateDevice(IntPtr adapter, int driverType, IntPtr software, uint flags, IntPtr featureLevels,
        uint featureLevelCount, uint sdkVersion, out IntPtr device, out int featureLevel, out IntPtr immediateContext);

    [DllImport("d3d11.dll")]
    private static extern int CreateDirect3D11DeviceFromDXGIDevice(IntPtr dxgiDevice, out IntPtr graphicsDevice);

    private static void** Vtable(IntPtr com) => *(void***)com;

    /// <summary>
    /// A hardware device on the default adapter with its immediate context. The capture system writes frames into
    /// the frame pool from its own threads, so the device is made thread-safe (ID3D10Multithread).
    /// </summary>
    public static (IntPtr Device, IntPtr Context) CreateDevice()
    {
        Check(D3D11CreateDevice(IntPtr.Zero, D3D_DRIVER_TYPE_HARDWARE, IntPtr.Zero, D3D11_CREATE_DEVICE_BGRA_SUPPORT, IntPtr.Zero, 0,
            D3D11_SDK_VERSION, out var device, out _, out var context), "D3D11CreateDevice");
        var multithread = QueryInterface(device, IidMultithread);
        try
        {
            ((delegate* unmanaged[Stdcall]<IntPtr, int, int>)Vtable(multithread)[MultithreadSetProtected])(multithread, 1);
        }
        finally
        {
            Marshal.Release(multithread);
        }
        return (device, context);
    }

    /// <summary>The IInspectable of the WinRT IDirect3DDevice that wraps <paramref name="device"/>.</summary>
    public static IntPtr CreateWinRTDevice(IntPtr device)
    {
        var dxgi = QueryInterface(device, IidDxgiDevice);
        try
        {
            Check(CreateDirect3D11DeviceFromDXGIDevice(dxgi, out var inspectable), "CreateDirect3D11DeviceFromDXGIDevice");
            return inspectable;
        }
        finally
        {
            Marshal.Release(dxgi);
        }
    }

    /// <summary>The ID3D11Texture2D behind a Direct3D11CaptureFrame (its native pointer, any interface).</summary>
    public static IntPtr TextureOfFrame(IntPtr frame)
    {
        var captureFrame = QueryInterface(frame, IidCaptureFrame);
        IntPtr surface;
        try
        {
            Check(((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)Vtable(captureFrame)[CaptureFrameGetSurface])(captureFrame, &surface), "get_Surface");
        }
        finally
        {
            Marshal.Release(captureFrame);
        }
        try
        {
            var access = QueryInterface(surface, IidDxgiInterfaceAccess);
            try
            {
                var iid = IidTexture2D;
                IntPtr texture;
                Check(((delegate* unmanaged[Stdcall]<IntPtr, Guid*, IntPtr*, int>)Vtable(access)[DxgiInterfaceAccessGetInterface])(access, &iid, &texture), "GetInterface");
                return texture;
            }
            finally
            {
                Marshal.Release(access);
            }
        }
        finally
        {
            Marshal.Release(surface);
        }
    }

    public static Texture2DDesc Describe(IntPtr texture)
    {
        Texture2DDesc desc;
        ((delegate* unmanaged[Stdcall]<IntPtr, Texture2DDesc*, void>)Vtable(texture)[Texture2DGetDesc])(texture, &desc);
        return desc;
    }

    /// <summary>A BGRA texture the CPU can map for reading.</summary>
    public static IntPtr CreateStagingTexture(IntPtr device, int width, int height)
    {
        var desc = new Texture2DDesc
        {
            Width = (uint)width, Height = (uint)height, MipLevels = 1, ArraySize = 1, Format = DXGI_FORMAT_B8G8R8A8_UNORM,
            SampleCount = 1, Usage = D3D11_USAGE_STAGING, CpuAccessFlags = D3D11_CPU_ACCESS_READ
        };
        IntPtr texture;
        Check(((delegate* unmanaged[Stdcall]<IntPtr, Texture2DDesc*, IntPtr, IntPtr*, int>)Vtable(device)[DeviceCreateTexture2D])(device, &desc, IntPtr.Zero, &texture), "CreateTexture2D");
        return texture;
    }

    /// <summary>Queues a copy of <paramref name="width"/> x <paramref name="height"/> pixels at (x, y) of <paramref name="source"/> to the top-left of <paramref name="destination"/>.</summary>
    public static void CopyRegion(IntPtr context, IntPtr destination, IntPtr source, int x, int y, int width, int height)
    {
        var box = new Box { Left = (uint)x, Top = (uint)y, Front = 0, Right = (uint)(x + width), Bottom = (uint)(y + height), Back = 1 };
        ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, uint, uint, uint, uint, IntPtr, uint, Box*, void>)Vtable(context)[ContextCopySubresourceRegion])(
            context, destination, 0, 0, 0, 0, source, 0, &box);
    }

    /// <summary>Maps a staging texture for reading; waits for the copies queued into it.</summary>
    public static Mapped Map(IntPtr context, IntPtr texture)
    {
        Mapped mapped;
        Check(((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, uint, uint, uint, Mapped*, int>)Vtable(context)[ContextMap])(context, texture, 0, D3D11_MAP_READ, 0, &mapped), "Map");
        return mapped;
    }

    public static void Unmap(IntPtr context, IntPtr texture)
        => ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, uint, void>)Vtable(context)[ContextUnmap])(context, texture, 0);

    /// <summary>Releases one reference and clears the field; a no-op on a cleared field.</summary>
    public static void Release(ref IntPtr com)
    {
        if (com == IntPtr.Zero) return;
        Marshal.Release(com);
        com = IntPtr.Zero;
    }

    private static IntPtr QueryInterface(IntPtr com, Guid iid)
    {
        Check(Marshal.QueryInterface(com, in iid, out var result), "QueryInterface");
        return result;
    }

    private static void Check(int hr, string call)
    {
        if (hr < 0) throw new COMException($"{call} failed (0x{hr:X8})", hr);
    }
}
