using System.Diagnostics;
using System.Runtime.InteropServices;

namespace GameTestApp;

/// <summary>
/// The window, its OpenGL context, the frame loop and the input handling of the test game. One thread does
/// everything, as many games do: the loop waits for input or the next frame time, handles every queued message
/// (input is stamped with QPC when it is handled, which is within a millisecond of its arrival because the wait
/// wakes on input), and draws a frame when one is due.
/// </summary>
internal sealed unsafe class Game : IDisposable
{
    private const string WindowClass = GameStateBlock.WindowClass, Title = "GameTestApp";

    private readonly GameOptions _options;
    private readonly Win32.WndProc _wndProc; // kept alive: the window class points at it
    private readonly StateChannel _channel;
    private IntPtr _hwnd, _dc, _gl;
    private uint _detailTexture;
    private D3DPresenter? _d3d;
    private readonly List<SceneRect> _scene = new();
    private bool _clipped;

    public Game(GameOptions options)
    {
        _options = options;
        _wndProc = WindowProc;
        _channel = new StateChannel(Environment.ProcessId);
        _channel.State.ReactionSlot = options.ReactionSlot;
        _channel.State.PanelSlot = options.PanelSlot;
        _channel.State.PanelDelayMs = options.PanelDelayMs;
    }

    private ref GameStateBlock S => ref _channel.State;

    public int Run()
    {
        if (!CreateWindowAndContext()) return 3;
        Win32.timeBeginPeriod(1);
        try
        {
            var period = Stopwatch.Frequency / _options.Fps;
            var next = Stopwatch.GetTimestamp();
            while (true)
            {
                var input = false;
                while (Win32.PeekMessageW(out var msg, IntPtr.Zero, 0, 0, Win32.PM_REMOVE))
                {
                    if (msg.message == Win32.WM_QUIT) return 0;
                    Win32.TranslateMessage(ref msg);
                    Win32.DispatchMessageW(ref msg);
                    input = true;
                }
                if (input) _channel.Publish();

                var now = Stopwatch.GetTimestamp();
                var frozen = _options.FreezeAfter is { } last && S.FrameCounter >= last;
                if (now >= next && !frozen)
                {
                    DrawFrame(now);
                    next += period;
                    if (now - next > period) next = now + period; // fell behind: do not try to catch up
                    continue;
                }
                // Frozen: no frame is due any more, so wait for input alone.
                var waitMs = frozen ? 100 : (next - now) * 1000 / Stopwatch.Frequency;
                if (waitMs >= 1)
                {
                    Win32.MsgWaitForMultipleObjectsEx(0, IntPtr.Zero, (uint)waitMs, Win32.QS_ALLINPUT, Win32.MWMO_INPUTAVAILABLE);
                }
                else
                {
                    Thread.Yield();
                }
            }
        }
        finally
        {
            Win32.timeEndPeriod(1);
        }
    }

    private bool CreateWindowAndContext()
    {
        var instance = Win32.GetModuleHandleW(null);
        var wc = new Win32.WNDCLASSEX
        {
            cbSize = (uint)Marshal.SizeOf<Win32.WNDCLASSEX>(),
            style = Win32.CS_OWNDC | Win32.CS_HREDRAW | Win32.CS_VREDRAW,
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProc),
            hInstance = instance,
            hCursor = Win32.LoadCursorW(IntPtr.Zero, Win32.IdcArrow),
            lpszClassName = WindowClass
        };
        if (Win32.RegisterClassExW(ref wc) == 0)
        {
            Console.Error.WriteLine($"RegisterClassEx failed: {Marshal.GetLastWin32Error()}");
            return false;
        }

        if (_options.FullscreenMonitor is { } monitorNumber)
        {
            var monitor = MonitorBounds(monitorNumber);
            if (monitor == null)
            {
                Console.Error.WriteLine($"No monitor {monitorNumber}.");
                return false;
            }
            var m = monitor.Value;
            _hwnd = Win32.CreateWindowExW(0, WindowClass, Title, Win32.WS_POPUP,
                m.Left, m.Top, m.Right - m.Left, m.Bottom - m.Top, IntPtr.Zero, IntPtr.Zero, instance, IntPtr.Zero);
        }
        else
        {
            _hwnd = Win32.CreateWindowExW(0, WindowClass, Title, Win32.WS_OVERLAPPEDWINDOW,
                _options.X ?? Win32.CW_USEDEFAULT, _options.Y ?? Win32.CW_USEDEFAULT, _options.Width, _options.Height,
                IntPtr.Zero, IntPtr.Zero, instance, IntPtr.Zero);
        }
        if (_hwnd == IntPtr.Zero)
        {
            Console.Error.WriteLine($"CreateWindowEx failed: {Marshal.GetLastWin32Error()}");
            return false;
        }
        if (_options.FullscreenMonitor == null) FitClientSize();
        if (_options.Dxgi)
        {
            Win32.GetClientRect(_hwnd, out var client);
            _d3d = new D3DPresenter(_hwnd, client.Right - client.Left, client.Bottom - client.Top, _options.Detail);
        }
        else if (!CreateGlContext())
        {
            return false;
        }

        var mouse = new[] { new Win32.RAWINPUTDEVICE { usUsagePage = 0x01, usUsage = 0x02, dwFlags = 0, hwndTarget = _hwnd } };
        if (!Win32.RegisterRawInputDevices(mouse, 1, (uint)Marshal.SizeOf<Win32.RAWINPUTDEVICE>()))
        {
            Console.Error.WriteLine("RegisterRawInputDevices failed.");
            return false;
        }

        Win32.ShowWindow(_hwnd, Win32.SW_SHOW);
        Win32.SetForegroundWindow(_hwnd);
        return true;
    }

    private bool CreateGlContext()
    {
        _dc = Win32.GetDC(_hwnd);
        var pfd = new Win32.PIXELFORMATDESCRIPTOR
        {
            nSize = (ushort)Marshal.SizeOf<Win32.PIXELFORMATDESCRIPTOR>(),
            nVersion = 1,
            dwFlags = Win32.PFD_DRAW_TO_WINDOW | Win32.PFD_SUPPORT_OPENGL | Win32.PFD_DOUBLEBUFFER,
            iPixelType = Win32.PFD_TYPE_RGBA,
            cColorBits = 32,
            iLayerType = Win32.PFD_MAIN_PLANE
        };
        var format = Win32.ChoosePixelFormat(_dc, ref pfd);
        if (format == 0 || !Win32.SetPixelFormat(_dc, format, ref pfd))
        {
            Console.Error.WriteLine("No OpenGL pixel format.");
            return false;
        }
        _gl = Gl.wglCreateContext(_dc);
        if (_gl == IntPtr.Zero || !Gl.wglMakeCurrent(_dc, _gl))
        {
            Console.Error.WriteLine("No OpenGL context.");
            return false;
        }
        // The loop paces frames itself; vsync would tie the rate to the display instead.
        var swapInterval = Gl.wglGetProcAddress("wglSwapIntervalEXT");
        if (swapInterval != IntPtr.Zero) Marshal.GetDelegateForFunctionPointer<Gl.SwapIntervalProc>(swapInterval)(0);
        if (_options.Detail) _detailTexture = Renderer.CreateDetailTexture();
        return true;
    }

    /// <summary>Resizes the window so its client area is exactly the requested size at the monitor's DPI.</summary>
    private void FitClientSize()
    {
        Win32.GetClientRect(_hwnd, out var client);
        Win32.GetWindowRect(_hwnd, out var window);
        var width = (window.Right - window.Left) + _options.Width - (client.Right - client.Left);
        var height = (window.Bottom - window.Top) + _options.Height - (client.Bottom - client.Top);
        Win32.SetWindowPos(_hwnd, IntPtr.Zero, 0, 0, width, height, Win32.SWP_NOZORDER | Win32.SWP_NOACTIVATE | Win32.SWP_NOMOVE);
    }

    /// <summary>Monitor <paramref name="number"/> in the server's numbering: primary first, then by top, then by left.</summary>
    private static Win32.RECT? MonitorBounds(int number)
    {
        var monitors = new List<(bool Primary, Win32.RECT Bounds)>();
        Win32.EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr handle, IntPtr _, ref Win32.RECT _, IntPtr _) =>
        {
            var info = new Win32.MONITORINFO { cbSize = Marshal.SizeOf<Win32.MONITORINFO>() };
            if (Win32.GetMonitorInfoW(handle, ref info)) monitors.Add(((info.dwFlags & Win32.MONITORINFOF_PRIMARY) != 0, info.rcMonitor));
            return true;
        }, IntPtr.Zero);
        var ordered = monitors.OrderByDescending(m => m.Primary).ThenBy(m => m.Bounds.Top).ThenBy(m => m.Bounds.Left).ToList();
        return number >= 1 && number <= ordered.Count ? ordered[number - 1].Bounds : null;
    }

    // ----- frames -----

    private void DrawFrame(long qpc)
    {
        Win32.GetClientRect(_hwnd, out var client);
        int w = client.Right - client.Left, h = client.Bottom - client.Top;
        var foreground = Win32.GetForegroundWindow() == _hwnd;
        S.Foreground = foreground ? 1 : 0;
        S.ClientWidth = w;
        S.ClientHeight = h;
        if (_options.GrabCursor) GrabCursor(foreground, w, h);
        if (w <= 0 || h <= 0) return; // minimized: nothing to draw

        var frame = S.FrameCounter + 1;
        var reactionDown = S.ReactionDown != 0;
        var panelSwitches = S.PanelDueQpc != 0 && qpc >= S.PanelDueQpc;
        if (panelSwitches)
        {
            S.PanelState ^= 1;
            S.PanelDueQpc = 0;
        }
        Scene.Build(_scene, w, h, (uint)frame, FrameLayout.StampMs(qpc, Stopwatch.Frequency), S.RawDx, S.RawDy, reactionDown, LastClick(), S.PanelState);
        if (_d3d != null)
        {
            _d3d.Draw(w, h, (uint)frame, _scene);
            _d3d.Present();
        }
        else
        {
            Renderer.Draw(w, h, (uint)frame, _scene, _detailTexture);
            Win32.SwapBuffers(_dc);
        }

        if (reactionDown && S.ReactionFrame == 0)
        {
            S.ReactionFrame = frame;
            S.ReactionFrameQpc = qpc;
        }
        if (panelSwitches)
        {
            S.PanelChanges++;
            S.PanelChangeQpc = qpc;
            S.PanelChangeFrame = frame;
        }
        S.FrameCounter = frame;
        S.LastFrameQpc = qpc;
        _channel.Publish();
    }

    private (int X, int Y)? LastClick()
    {
        if (S.ClickCount == 0) return null;
        var slot = (S.ClickCount - 1) % GameStateBlock.ClickSlots;
        return (S.ClickX[slot], S.ClickY[slot]);
    }

    /// <summary>Mouse-look: while in front, confine the cursor to the client area and put it back in the middle.</summary>
    private void GrabCursor(bool foreground, int w, int h)
    {
        if (!foreground || w <= 0 || h <= 0)
        {
            if (_clipped) Win32.ClipCursorOff(IntPtr.Zero);
            _clipped = false;
            return;
        }
        var origin = new Win32.POINT();
        Win32.ClientToScreen(_hwnd, ref origin);
        var clip = new Win32.RECT { Left = origin.X, Top = origin.Y, Right = origin.X + w, Bottom = origin.Y + h };
        Win32.ClipCursor(ref clip);
        _clipped = true;
        Win32.SetCursorPos(origin.X + w / 2, origin.Y + h / 2);
    }

    // ----- input -----

    private IntPtr WindowProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        switch (msg)
        {
            case Win32.WM_INPUT:
                RawInput(lParam);
                break; // DefWindowProc releases the input buffer
            case Win32.WM_KEYDOWN:
            case Win32.WM_SYSKEYDOWN:
                if ((int)wParam != Win32.VK_PACKET) Key(lParam, down: true);
                if (msg == Win32.WM_SYSKEYDOWN && (int)wParam == Win32.VK_F4) break; // Alt+F4 still closes
                return IntPtr.Zero; // no menu activation on Alt or F10
            case Win32.WM_KEYUP:
            case Win32.WM_SYSKEYUP:
                if ((int)wParam != Win32.VK_PACKET) Key(lParam, down: false);
                return IntPtr.Zero;
            case Win32.WM_CHAR:
                if (S.TextLength < GameStateBlock.TextSlots) S.Text[S.TextLength] = (char)(ushort)wParam;
                S.TextLength++;
                NoteInput();
                return IntPtr.Zero;
            case Win32.WM_SYSCHAR:
                return IntPtr.Zero;
            case Win32.WM_LBUTTONDOWN: Button(0, lParam, down: true); return IntPtr.Zero;
            case Win32.WM_RBUTTONDOWN: Button(1, lParam, down: true); return IntPtr.Zero;
            case Win32.WM_MBUTTONDOWN: Button(2, lParam, down: true); return IntPtr.Zero;
            case Win32.WM_LBUTTONUP: Button(0, lParam, down: false); return IntPtr.Zero;
            case Win32.WM_RBUTTONUP: Button(1, lParam, down: false); return IntPtr.Zero;
            case Win32.WM_MBUTTONUP: Button(2, lParam, down: false); return IntPtr.Zero;
            case Win32.WM_MOUSEWHEEL:
                S.WheelDelta += (short)(((long)wParam >> 16) & 0xFFFF);
                S.WheelEvents++;
                NoteInput();
                return IntPtr.Zero;
            case Win32.WM_ACTIVATE:
                if (((long)wParam & 0xFFFF) != 0) ResyncKeys();
                S.Foreground = Win32.GetForegroundWindow() == hwnd ? 1 : 0;
                break;
            case Win32.WM_SETCURSOR:
                if (_options.GrabCursor && ((long)lParam & 0xFFFF) == Win32.HTCLIENT)
                {
                    Win32.SetCursor(IntPtr.Zero);
                    return new IntPtr(1);
                }
                break;
            case Win32.WM_ERASEBKGND:
                return new IntPtr(1);
            case Win32.WM_PAINT:
                Win32.ValidateRect(hwnd, IntPtr.Zero); // frames are drawn by the loop
                return IntPtr.Zero;
            case Win32.WM_DPICHANGED:
                if (_options.FullscreenMonitor == null)
                {
                    var suggested = Marshal.PtrToStructure<Win32.RECT>(lParam);
                    Win32.SetWindowPos(hwnd, IntPtr.Zero, suggested.Left, suggested.Top, suggested.Right - suggested.Left,
                        suggested.Bottom - suggested.Top, Win32.SWP_NOZORDER | Win32.SWP_NOACTIVATE);
                }
                return IntPtr.Zero;
            case Win32.WM_DESTROY:
                Win32.PostQuitMessage(0);
                return IntPtr.Zero;
        }
        return Win32.DefWindowProcW(hwnd, msg, wParam, lParam);
    }

    private void NoteInput() => S.LastInputFrame = S.FrameCounter;

    /// <summary>Relative motion from Raw Input: what a mouse-look camera reads, independent of the cursor.</summary>
    private void RawInput(IntPtr handle)
    {
        var header = (uint)(8 + 2 * IntPtr.Size); // RAWINPUTHEADER: dwType, dwSize, hDevice, wParam
        var buffer = stackalloc byte[64];
        uint size = 64;
        if (Win32.GetRawInputData(handle, Win32.RID_INPUT, buffer, ref size, header) == unchecked((uint)-1)) return;
        if (*(uint*)buffer != Win32.RIM_TYPEMOUSE) return;
        var mouse = buffer + header; // RAWMOUSE: usFlags, (pad), buttons union, ulRawButtons, lLastX, lLastY, ...
        var flags = *(ushort*)mouse;
        int dx = *(int*)(mouse + 12), dy = *(int*)(mouse + 16);
        if ((flags & Win32.MOUSE_MOVE_ABSOLUTE) != 0 || (dx == 0 && dy == 0)) return;
        S.RawDx += dx;
        S.RawDy += dy;
        S.RawMoves++;
        if (*(IntPtr*)(buffer + 8) == IntPtr.Zero) // RAWINPUTHEADER.hDevice: none for SendInput
        {
            S.InjectedDx += dx;
            S.InjectedDy += dy;
        }
        NoteInput();
    }

    private void Key(IntPtr lParam, bool down)
    {
        var bits = (long)lParam;
        var slot = GameStateBlock.KeySlot((int)((bits >> 16) & 0xFF), ((bits >> 24) & 1) != 0);
        var now = Stopwatch.GetTimestamp();
        if (down)
        {
            if (S.KeyIsDown[slot] != 0) return; // auto-repeat
            S.KeyIsDown[slot] = 1;
            S.KeyDownQpc[slot] = now;
            S.KeyDowns[slot]++;
            if (slot == S.ReactionSlot)
            {
                S.ReactionDown = 1;
                S.ReactionFrame = 0;
            }
            if (slot == S.PanelSlot) S.PanelDueQpc = now + (long)S.PanelDelayMs * Stopwatch.Frequency / 1000;
        }
        else
        {
            S.KeyIsDown[slot] = 0;
            S.KeyUpQpc[slot] = now;
            S.KeyUps[slot]++;
            if (slot == S.ReactionSlot) S.ReactionDown = 0;
        }
        NoteInput();
    }

    private void Button(int button, IntPtr lParam, bool down)
    {
        if (!down)
        {
            S.Buttons &= ~(1 << button);
            NoteInput();
            return;
        }
        S.Buttons |= 1 << button;
        var slot = S.ClickCount % GameStateBlock.ClickSlots;
        S.ClickButton[slot] = button;
        S.ClickX[slot] = (short)((long)lParam & 0xFFFF);
        S.ClickY[slot] = (short)(((long)lParam >> 16) & 0xFFFF);
        S.ClickQpc[slot] = Stopwatch.GetTimestamp();
        S.ClickCount++;
        NoteInput();
    }

    /// <summary>
    /// Key-up messages go to whichever window is in front, so a key released while the game was in the
    /// background is still down here. On activation, keys the keyboard no longer reports down are marked up
    /// (without counting a key-up message), as games re-read the keyboard when they get the focus back.
    /// </summary>
    private void ResyncKeys()
    {
        var now = Stopwatch.GetTimestamp();
        for (var slot = 0; slot < GameStateBlock.KeySlots; slot++)
        {
            if (S.KeyIsDown[slot] == 0) continue;
            var scan = (uint)(slot & 0xFF) | ((slot & 0x100) != 0 ? 0xE000u : 0u);
            var vk = (int)Win32.MapVirtualKeyW(scan, 3 /* MAPVK_VSC_TO_VK_EX */);
            if (vk != 0 && (Win32.GetAsyncKeyState(vk) & 0x8000) != 0) continue;
            S.KeyIsDown[slot] = 0;
            S.KeyUpQpc[slot] = now;
            if (slot == S.ReactionSlot) S.ReactionDown = 0;
        }
    }

    public void Dispose()
    {
        if (_clipped) Win32.ClipCursorOff(IntPtr.Zero);
        _d3d?.Dispose();
        if (_gl != IntPtr.Zero)
        {
            if (_detailTexture != 0)
            {
                var texture = _detailTexture;
                Gl.glDeleteTextures(1, &texture);
            }
            Gl.wglMakeCurrent(IntPtr.Zero, IntPtr.Zero);
            Gl.wglDeleteContext(_gl);
        }
        if (_dc != IntPtr.Zero) Win32.ReleaseDC(_hwnd, _dc);
        _channel.Dispose();
    }
}
