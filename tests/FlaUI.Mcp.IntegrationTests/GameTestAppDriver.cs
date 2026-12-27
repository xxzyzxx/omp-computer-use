using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using GameTestApp;
using PlaywrightWindows.Mcp.Core;

namespace FlaUI.Mcp.IntegrationTests;

/// <summary>
/// Reads the frame strip of a GameTestApp image: an image of exactly the game's client area at any scale (the
/// server's client-area capture, downscaled or not, re-encoded as JPEG or not). Every cell sits at the same
/// fraction of the image width (<see cref="FrameLayout"/>), so no size hint is needed; each cell is the mean
/// brightness of the middle half of its area. Null when the marker or the check byte does not match.
/// </summary>
public static class StripDecoder
{
    public static (uint Frame, long TimeMs)? Decode(byte[] encodedImage)
    {
        using var stream = new MemoryStream(encodedImage);
        using var bitmap = new Bitmap(stream);
        return Decode(bitmap);
    }

    public static unsafe (uint Frame, long TimeMs)? Decode(Bitmap bitmap)
    {
        int width = bitmap.Width, height = bitmap.Height;
        var data = bitmap.LockBits(new Rectangle(0, 0, width, height), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            var bits = new bool[FrameLayout.StripCells];
            for (var i = 0; i < bits.Length; i++)
            {
                var (x, y, w, h) = FrameLayout.StripCell(i, width);
                int x0 = (int)(x + w / 4), x1 = Math.Max(x0 + 1, (int)(x + 3 * w / 4));
                int y0 = (int)(y + h / 4), y1 = Math.Max(y0 + 1, (int)(y + 3 * h / 4));
                if (x1 > width || y1 > height) return null;
                long sum = 0, count = 0;
                for (var py = y0; py < y1; py++)
                {
                    var p = (byte*)data.Scan0 + (long)py * data.Stride + x0 * 4;
                    for (var px = x0; px < x1; px++, p += 4)
                    {
                        sum += p[0] + p[1] + p[2];
                        count += 3;
                    }
                }
                bits[i] = sum / count >= 128;
            }
            return FrameLayout.TryDecode(bits, out var frame, out var timeMs) ? (frame, timeMs) : null;
        }
        finally
        {
            bitmap.UnlockBits(data);
        }
    }

    /// <summary>The image downscaled to a long edge of <paramref name="longEdge"/> pixels (never up) and re-encoded as JPEG.</summary>
    public static byte[] ToJpeg(byte[] encodedImage, int longEdge, long quality)
    {
        using var stream = new MemoryStream(encodedImage);
        using var source = new Bitmap(stream);
        var (scaled, _) = ImageOps.FitLongEdge(source, longEdge);
        try
        {
            var codec = ImageCodecInfo.GetImageEncoders().First(c => c.FormatID == ImageFormat.Jpeg.Guid);
            using var parameters = new EncoderParameters(1);
            parameters.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, quality);
            using var output = new MemoryStream();
            scaled.Save(output, codec, parameters);
            return output.ToArray();
        }
        finally
        {
            if (!ReferenceEquals(scaled, source)) scaled.Dispose();
        }
    }
}

/// <summary>Starting a GameTestApp for a test and the checks every M9 test shares.</summary>
public static class GameTesting
{
    /// <summary>
    /// Starts the game, puts it in front and waits until the screen shows it whole: a screen copy taken during the
    /// window's open animation shows it faded over whatever was behind it.
    /// </summary>
    public static async Task<(GameTestAppProcess Game, string Handle)> StartAsync(TestAppFixture f, params string[] args)
    {
        var game = await GameTestAppProcess.StartAsync(args);
        try
        {
            var handle = f.FunctionalSession.TryGetWindowInfo(game.Hwnd)!.Handle;
            var focus = await f.Call("windows_focus", new { window = handle });
            Assert.False(focus.IsError, $"windows_focus failed: {focus.RawText}");
            var (inFront, _) = await game.State.WaitAsync(s => s.Foreground == 1, 3000);
            Assert.True(inFront, "The game window did not come to the front.");
            Assert.True(await game.WaitUntilOnScreenAsync(3000), "The game's strip never became readable on screen.");
            return (game, handle);
        }
        catch
        {
            game.Dispose();
            throw;
        }
    }

    public static void AssertOk(ToolCallResult result, string what)
    {
        Assert.False(result.IsError, $"{what} failed: {result.RawText}");
        Assert.True(result.Header?["ok"]?.GetValue<bool>() == true, $"{what} did not return ok: {result.RawText}");
    }

    /// <summary>A screenshot of the game: its image id and size (the client area, at this scale).</summary>
    public static async Task<(string ImageId, int Width, int Height)> ScreenshotAsync(TestAppFixture f, string handle, PlaywrightWindows.Mcp.ToolRegistry? registry = null)
    {
        var shot = registry == null ? await f.Call("windows_screenshot", new { window = handle }) : await f.Call("windows_screenshot", new { window = handle }, registry);
        AssertOk(shot, "windows_screenshot");
        var image = shot.Header!["image"]!;
        return (image["image_id"]!.GetValue<string>(), image["size"]!["width"]!.GetValue<int>(), image["size"]!["height"]!.GetValue<int>());
    }

    /// <summary>A layout rectangle (image pixels of a client-area image) shrunk by <paramref name="inset"/> on every side, as a region argument.</summary>
    public static object Region((double X, double Y, double W, double H) rect, double inset)
        => new { x = rect.X + inset, y = rect.Y + inset, width = rect.W - 2 * inset, height = rect.H - 2 * inset };

    /// <summary>The colour at the middle of a layout rectangle in an encoded image of the client area.</summary>
    public static Color ColourAt(byte[] encodedImage, (double X, double Y, double W, double H) rect)
    {
        using var stream = new MemoryStream(encodedImage);
        using var bitmap = new Bitmap(stream);
        return bitmap.GetPixel((int)(rect.X + rect.W / 2), (int)(rect.Y + rect.H / 2));
    }

    /// <summary>True when <paramref name="colour"/> is <paramref name="expected"/> within what JPEG compression changes.</summary>
    public static bool Near(Color colour, (byte R, byte G, byte B) expected, int tolerance = 30)
        => Math.Abs(colour.R - expected.R) <= tolerance && Math.Abs(colour.G - expected.G) <= tolerance && Math.Abs(colour.B - expected.B) <= tolerance;
}

/// <summary>Reads the GameTestApp state side channel (<see cref="GameStateBlock"/>) of one game process.</summary>
public sealed class GameStateReader : IDisposable
{
    private readonly MemoryMappedFile _file;
    private readonly MemoryMappedViewAccessor _view;
    private readonly unsafe GameStateBlock* _shared;

    private unsafe GameStateReader(MemoryMappedFile file)
    {
        _file = file;
        _view = file.CreateViewAccessor(0, sizeof(GameStateBlock), MemoryMappedFileAccess.Read);
        byte* pointer = null;
        _view.SafeMemoryMappedViewHandle.AcquirePointer(ref pointer);
        _shared = (GameStateBlock*)(pointer + _view.PointerOffset);
    }

    /// <summary>The reader for a game process, or null while it has not created its side channel yet.</summary>
    public static GameStateReader? TryOpen(int processId)
    {
        try
        {
            return new GameStateReader(MemoryMappedFile.OpenExisting(GameStateBlock.MappingName(processId), MemoryMappedFileRights.Read));
        }
        catch (FileNotFoundException)
        {
            return null;
        }
    }

    /// <summary>A consistent copy of the block: taken while no write was in progress and none happened during the copy.</summary>
    public unsafe GameStateBlock Read()
    {
        var spin = new SpinWait();
        while (true)
        {
            var before = Volatile.Read(ref _shared->Sequence);
            if ((before & 1) == 0)
            {
                Interlocked.MemoryBarrier();
                var copy = *_shared;
                Interlocked.MemoryBarrier();
                if (Volatile.Read(ref _shared->Sequence) == before) return copy;
            }
            spin.SpinOnce();
        }
    }

    /// <summary>Polls until <paramref name="condition"/> holds; the last state read, and whether it held.</summary>
    public async Task<(bool Met, GameStateBlock State)> WaitAsync(Func<GameStateBlock, bool> condition, int timeoutMs)
    {
        var sw = Stopwatch.StartNew();
        while (true)
        {
            var state = Read();
            if (condition(state)) return (true, state);
            if (sw.ElapsedMilliseconds > timeoutMs) return (false, state);
            await Task.Delay(5);
        }
    }

    public void Dispose()
    {
        _view.SafeMemoryMappedViewHandle.ReleasePointer();
        _view.Dispose();
        _file.Dispose();
    }
}

/// <summary>Convenience reads of a <see cref="GameStateBlock"/> copy.</summary>
public static unsafe class GameStateExtensions
{
    public static double QpcToMs(this in GameStateBlock state, long ticks) => ticks * 1000.0 / state.QpcFrequency;

    public static int Downs(this in GameStateBlock state, int slot) { fixed (int* p = state.KeyDowns) return p[slot]; }
    public static int Ups(this in GameStateBlock state, int slot) { fixed (int* p = state.KeyUps) return p[slot]; }
    public static bool IsDown(this in GameStateBlock state, int slot) { fixed (byte* p = state.KeyIsDown) return p[slot] != 0; }
    public static long DownQpc(this in GameStateBlock state, int slot) { fixed (long* p = state.KeyDownQpc) return p[slot]; }
    public static long UpQpc(this in GameStateBlock state, int slot) { fixed (long* p = state.KeyUpQpc) return p[slot]; }

    /// <summary>How long the key in <paramref name="slot"/> was held the last time it went down and up, in ms.</summary>
    public static double LastHoldMs(this in GameStateBlock state, int slot) => state.QpcToMs(state.UpQpc(slot) - state.DownQpc(slot));

    public static string Typed(this in GameStateBlock state)
    {
        fixed (char* p = state.Text) return new string(p, 0, Math.Min(state.TextLength, GameStateBlock.TextSlots));
    }

    /// <summary>Click number <paramref name="n"/> (1-based): button (0 left, 1 right, 2 middle) and client point.</summary>
    public static (int Button, int X, int Y) Click(this in GameStateBlock state, int n)
    {
        var slot = (n - 1) % GameStateBlock.ClickSlots;
        fixed (int* b = state.ClickButton, x = state.ClickX, y = state.ClickY) return (b[slot], x[slot], y[slot]);
    }
}

/// <summary>
/// One GameTestApp process started by a test: launched with the given arguments, its window found by process
/// id and window class, its side channel opened and its first frames drawn. Disposal kills it by PID; a test host
/// that ends without disposing takes it along (<see cref="TestChildren"/>).
/// </summary>
public sealed class GameTestAppProcess : IDisposable
{
    [DllImport("user32.dll")] private static extern IntPtr FindWindowExW(IntPtr parent, IntPtr after, [MarshalAs(UnmanagedType.LPWStr)] string className, IntPtr title);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);

    private GameTestAppProcess(Process process, IntPtr hwnd, GameStateReader reader)
    {
        Process = process;
        Hwnd = hwnd;
        State = reader;
    }

    public Process Process { get; }
    public IntPtr Hwnd { get; }
    public GameStateReader State { get; }

    /// <summary>The window as the server's <c>window</c> argument: its handle in decimal.</summary>
    public string HwndArgument => Hwnd.ToInt64().ToString();

    public static async Task<GameTestAppProcess> StartAsync(params string[] args)
    {
        var exe = TestAppFixture.FindTestAppPath("GameTestApp")
            ?? throw new Exception("GameTestApp not found. Build it first: dotnet build tests/TestApps/GameTestApp");
        var psi = new ProcessStartInfo(exe) { UseShellExecute = false };
        foreach (var arg in args) psi.ArgumentList.Add(arg);
        var process = Process.Start(psi) ?? throw new Exception($"Could not start {exe}");
        try
        {
            TestChildren.Own(process);
            var sw = Stopwatch.StartNew();
            var hwnd = IntPtr.Zero;
            GameStateReader? reader = null;
            while (sw.ElapsedMilliseconds < 15000)
            {
                if (process.HasExited) throw new Exception($"GameTestApp exited with {process.ExitCode}.");
                if (hwnd == IntPtr.Zero) hwnd = FindWindow(process.Id);
                reader ??= GameStateReader.TryOpen(process.Id);
                if (hwnd != IntPtr.Zero && reader != null && reader.Read().FrameCounter >= 3)
                {
                    return new GameTestAppProcess(process, hwnd, reader);
                }
                await Task.Delay(50);
            }
            reader?.Dispose();
            throw new Exception("GameTestApp did not show a window and draw frames within 15 s.");
        }
        catch
        {
            KillById(process);
            throw;
        }
    }

    private static IntPtr FindWindow(int processId)
    {
        for (var hwnd = FindWindowExW(IntPtr.Zero, IntPtr.Zero, GameStateBlock.WindowClass, IntPtr.Zero); hwnd != IntPtr.Zero;
             hwnd = FindWindowExW(IntPtr.Zero, hwnd, GameStateBlock.WindowClass, IntPtr.Zero))
        {
            GetWindowThreadProcessId(hwnd, out var pid);
            if (pid == processId) return hwnd;
        }
        return IntPtr.Zero;
    }

    /// <summary>
    /// Polls screen copies of the client area until its strip decodes: the window is then on screen whole, past
    /// the open animation (during it DWM shows the window faded and scaled over what is behind it).
    /// </summary>
    public async Task<bool> WaitUntilOnScreenAsync(int timeoutMs)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            if (GameCapture.ClientRectOnScreen(Hwnd) is { } client)
            {
                var captured = ScreenCapture.Region(client);
                using (captured.Bitmap)
                {
                    if (StripDecoder.Decode(captured.Bitmap) != null) return true;
                }
            }
            await Task.Delay(50);
        }
        return false;
    }

    /// <summary>Asks the game to close (WM_CLOSE to its window) and waits for it to exit.</summary>
    public bool Close(int timeoutMs = 5000)
    {
        Process.CloseMainWindow();
        return Process.WaitForExit(timeoutMs);
    }

    private static void KillById(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: false);
                process.WaitForExit(5000);
            }
        }
        catch (InvalidOperationException)
        {
            // already gone
        }
    }

    public void Dispose()
    {
        KillById(Process);
        State.Dispose();
        Process.Dispose();
    }
}
