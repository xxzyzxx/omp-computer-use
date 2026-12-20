using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Text.Json;
using PlaywrightWindows.Mcp;
using PlaywrightWindows.Mcp.Core;
using Xunit;

namespace FlaUI.Mcp.Tests;

/// <summary>
/// Absolute game actions bound to a frame: how an image pixel becomes a client point through the frame's geometry and a
/// screen point through the window's client origin now (title bar and borders, borderless, DPI-scaled, scaled to 1568,
/// clipped, the ordinary window capture), and every refusal, with a fake clock, fake window geometry and fake pictures.
/// </summary>
public class GameFrameBinderTests
{
    private static readonly WindowInfo Game = new("w7", new IntPtr(0x1234), "Game", 42, "game.exe", null, new Rectangle(100, 50, 1282, 752), 1, false, true, "GameClass");

    /// <summary>A game screenshot as ScreenshotTool builds it: the client area within the frame bounds, scaled to <paramref name="maxEdge"/>.</summary>
    private static ImageFrame Screenshot(Rectangle frameBounds, Size content, Rectangle client, int maxEdge = 1568, long taken = 1_000_000, string window = "w7", string id = "s1")
    {
        var physical = GameCapture.FrameCrop(frameBounds, content, client)!.Value.Physical;
        var size = GameCapture.FitSize(physical.Size, maxEdge);
        return new ImageFrame(id, "screenshot", physical, size.Width, size.Height, (double)size.Width / physical.Width, 1, window, DateTime.UtcNow)
        {
            Game = true, Client = physical, ClientOrigin = client.Location, ClientSize = client.Size, PictureTimestamp = taken
        };
    }

    private sealed class Fakes
    {
        public ClientGeometry? Client;
        public long Now = 1_000_000;
        public Func<ImageFrame, Rectangle, byte[]?> Patch = (_, _) => throw new InvalidOperationException("No picture was expected.");
        public double DpiScale = 1;

        public GameFrameBinder Binder() => new(_ => Client, () => Now, (frame, cells) => Patch(frame, cells), _ => DpiScale);
    }

    private static readonly BindOptions Geometry = new(null, false);

    // ----- the mapping -----

    [Fact]
    public void TitleBarAndBorders_ThePixelLandsAtTheSameClientPoint_WhereverTheWindowIsNow()
    {
        // 100 %: a 1 px border and a 31 px title bar around a 1280x720 client area.
        var frame = Screenshot(new Rectangle(100, 50, 1282, 752), new Size(1282, 752), new Rectangle(101, 81, 1280, 720));
        Assert.Equal(new PointF(640, 360), GameFrameBinder.ToClient(frame, 640, 360));
        var fakes = new Fakes { Client = new ClientGeometry(new Point(101, 81), new Size(1280, 720)) };
        Assert.Equal(new Point(741, 441), fakes.Binder().Bind(frame, "s1", Game, 640, 360, Geometry).Screen);

        // Today's mapping went through the screen rectangle stored with the frame: after a move it pointed at the old place.
        Assert.Equal(new Point(741, 441), frame.ToPhysical(640, 360));
        fakes.Client = new ClientGeometry(new Point(401, 281), new Size(1280, 720));
        var moved = fakes.Binder().Bind(frame, "s1", Game, 640, 360, Geometry);
        Assert.Equal(new Point(1041, 641), moved.Screen);
        Assert.Equal(new PointF(640, 360), moved.Client);
    }

    [Fact]
    public void Borderless_ScaledTo1568_MapsBackToPhysicalClientPixels()
    {
        // 3840x2160 borderless full screen at 300 %, returned at 1568x882.
        var frame = Screenshot(new Rectangle(0, 0, 3840, 2160), new Size(3840, 2160), new Rectangle(0, 0, 3840, 2160));
        Assert.Equal((1568, 882), (frame.Width, frame.Height));
        var fakes = new Fakes { Client = new ClientGeometry(Point.Empty, new Size(3840, 2160)) };
        foreach (var (x, y) in new[] { (0.0, 0.0), (784.0, 441.0), (1567.0, 881.0), (312.5, 77.25) })
        {
            var bound = fakes.Binder().Bind(frame, "s1", Game, x, y, Geometry);
            Assert.True(Math.Abs(bound.Client.X - x * 3840 / 1568) < 0.01 && Math.Abs(bound.Client.Y - y * 2160 / 882) < 0.01, $"({x},{y}) -> {bound.Client}");
        }

        // The same window moved to the monitor to the right of the primary: the same client point there.
        fakes.Client = new ClientGeometry(new Point(3840, 0), new Size(3840, 2160));
        Assert.Equal(new Point(3840 + 1920, 1080), fakes.Binder().Bind(frame, "s1", Game, 784, 441, Geometry).Screen);
    }

    [Fact]
    public void DpiScaledFrame_AndAClippedClient_AndTheWholeWindowCapture_AllMapThroughTheClientOrigin()
    {
        // A frame delivered at a third of its size on screen (a DPI-unaware window at 300 %): the crop scales, the image
        // still covers the client area in physical pixels.
        var dpiScaled = Screenshot(new Rectangle(0, 0, 3846, 2256), new Size(1282, 752), new Rectangle(3, 93, 3840, 2160));
        var fakes = new Fakes { Client = new ClientGeometry(new Point(3, 93), new Size(3840, 2160)) };
        var centre = fakes.Binder().Bind(dpiScaled, "s1", Game, dpiScaled.Width / 2.0, dpiScaled.Height / 2.0, Geometry);
        Assert.Equal(new PointF(1920, 1080), centre.Client);
        Assert.Equal(new Point(1923, 1173), centre.Screen);

        // A client area that runs off the left of the desktop arrives clipped: image pixel 0 is client x 100.
        var clipped = new ImageFrame("s2", "screenshot", new Rectangle(0, 81, 1180, 720), 1180, 720, 1, 1, "w7", DateTime.UtcNow)
        {
            Game = true, Client = new Rectangle(0, 81, 1180, 720), ClientOrigin = new Point(-100, 81), ClientSize = new Size(1280, 720), PictureTimestamp = 1_000_000
        };
        Assert.Equal(new PointF(100, 0), GameFrameBinder.ToClient(clipped, 0, 0));

        // The last fallback, the ordinary window capture, shows the whole window: the title bar and border are not client.
        var whole = new ImageFrame("s3", "screenshot", new Rectangle(100, 50, 1282, 752), 1282, 752, 1, 1, "w7", DateTime.UtcNow)
        {
            Game = true, Client = new Rectangle(101, 81, 1280, 720), ClientOrigin = new Point(101, 81), ClientSize = new Size(1280, 720), PictureTimestamp = 1_000_000
        };
        Assert.Equal(new PointF(0, 0), GameFrameBinder.ToClient(whole, 1, 31));
        fakes.Client = new ClientGeometry(new Point(601, 81), new Size(1280, 720));
        Assert.Equal(new Point(601 + 640, 81 + 360), fakes.Binder().Bind(whole, "s3", Game, 641, 391, Geometry).Screen);
    }

    // ----- refusals -----

    private static ImageFrame Window720(long taken = 1_000_000) => Screenshot(new Rectangle(100, 50, 1282, 752), new Size(1282, 752), new Rectangle(101, 81, 1280, 720), taken: taken);

    private static StaleImageException Refused(Action bind)
    {
        var ex = Assert.Throws<StaleImageException>(bind);
        Assert.Equal("stale_image", ex.Code);
        Assert.Contains("No input was sent", ex.Message);
        return ex;
    }

    [Fact]
    public void UnknownFrame_WhenMissing_OfAnotherWindow_NotAGameFrame_OrWithoutGeometry()
    {
        var fakes = new Fakes { Client = new ClientGeometry(new Point(101, 81), new Size(1280, 720)) };
        var binder = fakes.Binder();
        Assert.Equal("unknown_frame", Refused(() => binder.Bind(null, "s99", Game, 10, 10, Geometry)).Reason);
        Assert.Equal("s99", Refused(() => binder.Bind(null, "s99", Game, 10, 10, Geometry)).ImageId);
        Assert.Contains("no screenshot", Refused(() => binder.Bind(null, null, Game, 10, 10, Geometry)).Message);

        var other = Screenshot(new Rectangle(100, 50, 1282, 752), new Size(1282, 752), new Rectangle(101, 81, 1280, 720), window: "w3");
        Assert.Equal("unknown_frame", Refused(() => binder.Bind(other, null, Game, 10, 10, Geometry)).Reason);

        var desktop = new ImageFrame("s4", "screenshot", new Rectangle(0, 0, 1920, 1080), 1568, 882, 1568 / 1920.0, 1, "w7", DateTime.UtcNow);
        Assert.Equal("unknown_frame", Refused(() => binder.Bind(desktop, "s4", Game, 10, 10, Geometry)).Reason);
        Assert.Equal("unknown_frame", Refused(() => binder.Bind(Window720() with { ClientOrigin = null }, "s1", Game, 10, 10, Geometry)).Reason);
    }

    [Fact]
    public void WindowResized_WhenTheClientAreaHasAnotherSize_OrIsGone_ButNotWhenItOnlyMoved()
    {
        var fakes = new Fakes { Client = new ClientGeometry(new Point(500, 300), new Size(1280, 720)) };
        Assert.Equal(new Point(500 + 10, 300 + 10), fakes.Binder().Bind(Window720(), "s1", Game, 10, 10, Geometry).Screen);

        fakes.Client = new ClientGeometry(new Point(101, 81), new Size(1024, 720));
        var ex = Refused(() => fakes.Binder().Bind(Window720(), "s1", Game, 10, 10, Geometry));
        Assert.Equal("window_resized", ex.Reason);
        Assert.Contains("1280x720", ex.Message);
        Assert.Contains("1024x720", ex.Message);

        fakes.Client = null;
        Assert.Equal("window_resized", Refused(() => fakes.Binder().Bind(Window720(), "s1", Game, 10, 10, Geometry)).Reason);
    }

    [Fact]
    public void FrameTooOld_OnlyWithMaxFrameAgeMs_AndTheAgeIsReported()
    {
        var taken = 5_000_000L;
        var fakes = new Fakes { Client = new ClientGeometry(new Point(101, 81), new Size(1280, 720)), Now = taken + Stopwatch.Frequency * 3 / 10 };
        var frame = Window720(taken);
        Assert.Equal(300, fakes.Binder().Bind(frame, "s1", Game, 10, 10, Geometry).AgeMs, 1);
        Assert.Equal(300, fakes.Binder().Bind(frame, "s1", Game, 10, 10, new BindOptions(500, false)).AgeMs, 1);
        var ex = Refused(() => fakes.Binder().Bind(frame, "s1", Game, 10, 10, new BindOptions(250, false)));
        Assert.Equal("frame_too_old", ex.Reason);
        Assert.Contains("250", ex.Message);
    }

    [Fact]
    public void OutsideTheImage_IsBadCoordinates()
    {
        var fakes = new Fakes { Client = new ClientGeometry(new Point(101, 81), new Size(1280, 720)) };
        Assert.Equal("bad_coordinates", Assert.Throws<ToolException>(() => fakes.Binder().Bind(Window720(), "s1", Game, 1280, 5, Geometry)).Code);
    }

    private static Bitmap Picture(Color background, Rectangle? control = null, Color controlColour = default)
    {
        var bitmap = new Bitmap(1280, 720, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(bitmap);
        g.Clear(background);
        if (control is { } c)
        {
            using var brush = new SolidBrush(controlColour);
            g.FillRectangle(brush, c);
        }
        return bitmap;
    }

    [Fact]
    public void VerifyPatch_RefusesAChangeAtTheTarget_IgnoresOneElsewhere_AndNeedsTheFramesPixels()
    {
        using var before = Picture(Color.SlateGray);
        var frame = Window720() with { ImageLuma = ImageOps.QuarterLuma(before) };
        var fakes = new Fakes { Client = new ClientGeometry(new Point(101, 81), new Size(1280, 720)) };
        var verify = new BindOptions(null, true);

        // A 24x24 button under the target turned light: refused.
        using var changed = Picture(Color.SlateGray, new Rectangle(628, 348, 24, 24), Color.White);
        fakes.Patch = (f, cells) => ImageOps.QuarterLuma(changed, cells);
        var ex = Refused(() => fakes.Binder().Bind(frame, "s1", Game, 640, 360, verify));
        Assert.Equal("pixels_changed_at_target", ex.Reason);
        Assert.Contains("image (640,360)", ex.Message);

        // The same change far from the target, and the default geometry check, let it through.
        Assert.Equal(new Point(201, 681), fakes.Binder().Bind(frame, "s1", Game, 100, 600, verify).Screen);
        Assert.Equal(new Point(741, 441), fakes.Binder().Bind(frame, "s1", Game, 640, 360, Geometry).Screen);

        // At 300 % the patch is 192 image pixels at 1:1 and the same button is 72 pixels: a target 80 px from its centre is
        // still refused, which it is not at 100 %.
        using var changed300 = Picture(Color.SlateGray, new Rectangle(604, 324, 72, 72), Color.White);
        fakes.Patch = (f, cells) => ImageOps.QuarterLuma(changed300, cells);
        fakes.DpiScale = 3;
        Assert.Equal("pixels_changed_at_target", Refused(() => fakes.Binder().Bind(frame, "s1", Game, 720, 360, verify)).Reason);
        fakes.DpiScale = 1;
        Assert.Equal(new Point(821, 441), fakes.Binder().Bind(frame, "s1", Game, 720, 360, verify).Screen);

        // A picture of another size cannot be compared; a frame that no longer keeps its pixels cannot either.
        fakes.Patch = (_, _) => null;
        Assert.Equal("pixels_changed_at_target", Refused(() => fakes.Binder().Bind(frame, "s1", Game, 640, 360, verify)).Reason);
        var ex2 = Refused(() => fakes.Binder().Bind(frame with { ImageLuma = null }, "s1", Game, 640, 360, verify));
        Assert.Equal("frame_too_old", ex2.Reason);
        Assert.Contains($"{FrameStore.GamePatchFrames}", ex2.Message);
    }

    [Fact]
    public void FrameStore_KeepsThePatchPixelsOfTheNewestFourGameScreenshotsOnly()
    {
        var store = new FrameStore();
        var luma = new LumaGrid(1, 1, new byte[1]);
        var desktop = new ImageFrame("s0", "screenshot", new Rectangle(0, 0, 10, 10), 10, 10, 1, 1, null, DateTime.UtcNow) { Luma = luma };
        store.Add(desktop);
        for (var i = 1; i <= 6; i++) store.Add(Window720() with { Id = $"s{i}", ImageLuma = luma });
        Assert.All(new[] { "s1", "s2" }, id => Assert.Null(store.Get(id)!.ImageLuma));
        Assert.All(new[] { "s3", "s4", "s5", "s6" }, id => Assert.NotNull(store.Get(id)!.ImageLuma));
        Assert.Same(luma, store.Get("s0")!.Luma);
        Assert.Equal("s6", store.Last!.Id);
    }

    // ----- the options -----

    private static IReadOnlyList<GameEvent> Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return GameSequence.Parse(doc.RootElement.Clone());
    }

    [Fact]
    public void Options_PerEventOverrideTheSequence_AndDefaultToGeometryWithoutAnAgeLimit()
    {
        using var doc = JsonDocument.Parse("""
            {"max_frame_age_ms": 400, "verify": "patch", "events": [
              {"do":"mouse_to","x":1,"y":2},
              {"do":"mouse_to","x":1,"y":2,"max_frame_age_ms":90,"verify":"geometry"},
              {"do":"mouse_to","x":1,"y":2,"verify":"PATCH"}
            ]}
            """);
        var args = doc.RootElement.Clone();
        var events = GameSequence.Parse(args);
        var sequence = GameSequence.ParseBinding(args);
        Assert.Equal(((int?)400, (string?)"patch"), sequence);
        Assert.Equal(new BindOptions(400, true), GameSequence.BindingOf(events[0], sequence));
        Assert.Equal(new BindOptions(90, false), GameSequence.BindingOf(events[1], sequence));
        Assert.Equal(new BindOptions(400, true), GameSequence.BindingOf(events[2], sequence));
        Assert.Equal(new BindOptions(null, false), GameSequence.BindingOf(events[0], GameSequence.ParseBinding(null)));
    }

    [Theory]
    [InlineData("""{"events":[{"do":"mouse_to","x":1,"y":2,"verify":"pixels"}]}""")]
    [InlineData("""{"events":[{"do":"mouse_to","x":1,"y":2,"max_frame_age_ms":0}]}""")]
    [InlineData("""{"events":[{"do":"mouse_to","x":1,"y":2,"max_frame_age_ms":"soon"}]}""")]
    public void Options_RejectBadEventValues(string json)
    {
        Assert.Equal("bad_request", Assert.Throws<ToolException>(() => Parse(json)).Code);
    }

    [Theory]
    [InlineData("""{"verify":"all","events":[]}""")]
    [InlineData("""{"max_frame_age_ms":-5,"events":[]}""")]
    [InlineData("""{"max_frame_age_ms":1.5,"events":[]}""")]
    public void Options_RejectBadSequenceValues(string json)
    {
        using var doc = JsonDocument.Parse(json);
        Assert.Equal("bad_request", Assert.Throws<ToolException>(() => GameSequence.ParseBinding(doc.RootElement.Clone())).Code);
    }
}
