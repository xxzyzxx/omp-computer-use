using System.Drawing;
using System.Drawing.Imaging;
using System.Text.Json;
using PlaywrightWindows.Mcp;
using PlaywrightWindows.Mcp.Core;
using Xunit;

namespace FlaUI.Mcp.Tests;

/// <summary>
/// The pure parts of game capture: where a window's client area lies in a captured frame and how image pixels
/// map back to it, which capture methods are tried in which order, image formats, the new config keys and the
/// resampler that scales frames. Nothing here starts a capture session.
/// </summary>
public class GameCaptureTests
{
    // ----- client-area crop and coordinate mapping -----

    public static TheoryData<string, Rectangle, Size, Rectangle, Rectangle> Crops() => new()
    {
        // A window with a title bar and borders at 100 %: the frame shows the DWM frame bounds; the client area
        // sits below the 31 px title bar, inside a 1 px border.
        { "title bar and borders, 100 %", new Rectangle(100, 50, 1282, 752), new Size(1282, 752), new Rectangle(101, 81, 1280, 720), new Rectangle(1, 31, 1280, 720) },
        // The same window at 300 %: every non-client length triples.
        { "title bar and borders, 300 %", new Rectangle(300, 150, 3846, 2256), new Size(3846, 2256), new Rectangle(303, 243, 3840, 2160), new Rectangle(3, 93, 3840, 2160) },
        // Borderless full screen: frame, client and monitor are one rectangle.
        { "borderless", new Rectangle(0, 0, 3840, 2160), new Size(3840, 2160), new Rectangle(0, 0, 3840, 2160), new Rectangle(0, 0, 3840, 2160) },
        // Borderless on a monitor left of the primary (negative origin).
        { "borderless, negative origin", new Rectangle(-3840, 0, 3840, 2160), new Size(3840, 2160), new Rectangle(-3840, 0, 3840, 2160), new Rectangle(0, 0, 3840, 2160) },
        // A frame delivered at a third of the size it has on screen (a window rendering at 96 dpi on a 288 dpi
        // monitor): the crop scales with it.
        { "DPI-scaled frame", new Rectangle(0, 0, 3846, 2256), new Size(1282, 752), new Rectangle(3, 93, 3840, 2160), new Rectangle(1, 31, 1280, 720) },
    };

    [Theory]
    [MemberData(nameof(Crops))]
    public void FrameCrop_CutsExactlyTheClientArea(string _, Rectangle frameBounds, Size content, Rectangle client, Rectangle expectedCrop)
    {
        var crop = GameCapture.FrameCrop(frameBounds, content, client);
        Assert.NotNull(crop);
        Assert.Equal(expectedCrop, crop!.Value.Crop);
        Assert.Equal(client, crop.Value.Physical);
    }

    [Theory]
    [MemberData(nameof(Crops))]
    public void FrameCrop_ImagePixelsMapOntoTheClientArea(string name, Rectangle frameBounds, Size content, Rectangle client, Rectangle _)
    {
        // As ScreenshotTool builds the frame of a game image: physical = the covered client area, scaled to 1568.
        var physical = GameCapture.FrameCrop(frameBounds, content, client)!.Value.Physical;
        var size = GameCapture.FitSize(physical.Size, 1568);
        var frame = new ImageFrame("s1", "screenshot", physical, size.Width, size.Height, (double)size.Width / physical.Width, 1, "w1", DateTime.UtcNow);
        Assert.Equal(client.Location, frame.ToPhysical(0, 0));
        foreach (var (fx, fy) in new[] { (0.5, 0.5), (0.25, 0.75), (0.999, 0.999) })
        {
            var expected = new PointF(client.X + (float)(client.Width * fx), client.Y + (float)(client.Height * fy));
            var mapped = frame.ToPhysical(size.Width * fx, size.Height * fy);
            Assert.True(Math.Abs(mapped.X - expected.X) <= 1.5 && Math.Abs(mapped.Y - expected.Y) <= 1.5,
                $"{name}: image ({fx}, {fy}) maps to {mapped}, expected about {expected}.");
        }
    }

    [Fact]
    public void FrameCrop_TakesOnlyTheRequestedRegion_AndNothingOutsideTheFrame()
    {
        var bounds = new Rectangle(100, 50, 1282, 752);
        var zoom = GameCapture.FrameCrop(bounds, bounds.Size, new Rectangle(301, 181, 200, 100))!.Value;
        Assert.Equal(new Rectangle(201, 131, 200, 100), zoom.Crop);
        Assert.Equal(new Rectangle(301, 181, 200, 100), zoom.Physical);

        // A client area that runs off the desktop arrives clipped; the crop follows it.
        var clipped = GameCapture.FrameCrop(bounds, bounds.Size, new Rectangle(101, 81, 1000, 720))!.Value;
        Assert.Equal(new Rectangle(1, 31, 1000, 720), clipped.Crop);

        Assert.Null(GameCapture.FrameCrop(bounds, bounds.Size, new Rectangle(5000, 5000, 10, 10)));
        Assert.Null(GameCapture.FrameCrop(bounds, Size.Empty, new Rectangle(101, 81, 10, 10)));
    }

    [Theory]
    [InlineData(1280, 720, 1568)]
    [InlineData(3840, 2160, 1568)]
    [InlineData(2560, 1440, 1000)]
    [InlineData(1001, 3333, 1568)]
    [InlineData(800, 600, 0)]
    public void FitSize_IsTheSizeFitLongEdgeProduces(int width, int height, int maxEdge)
    {
        var expected = new Size(width, height);
        if (maxEdge > 0)
        {
            using var source = new Bitmap(width, height, PixelFormat.Format32bppArgb);
            var (scaled, _) = ImageOps.FitLongEdge(source, maxEdge);
            expected = scaled.Size;
            if (!ReferenceEquals(scaled, source)) scaled.Dispose();
        }
        Assert.Equal(expected, GameCapture.FitSize(new Size(width, height), maxEdge));
    }

    // ----- selection and fallback -----

    [Fact]
    public void Order_Wgc_TriesTheCaptureThenTheScreenCopyThenTheWindowCapture()
    {
        var notes = new List<string>();
        Assert.Equal(new[] { "wgc", "screen-client", "printwindow" }, GameCapture.Order("wgc", wgcSupported: true, foreground: true, minimized: false, notes));
        Assert.Empty(notes);

        Assert.Equal(new[] { "wgc", "printwindow" }, GameCapture.Order("wgc", true, foreground: false, minimized: false, notes));
        Assert.Equal(new[] { "screen-client: the game is not in front" }, notes);

        notes.Clear();
        Assert.Equal(new[] { "screen-client", "printwindow" }, GameCapture.Order("wgc", wgcSupported: false, true, false, notes));
        Assert.Contains(notes, n => n.StartsWith("wgc: ", StringComparison.Ordinal));

        notes.Clear();
        Assert.Equal(new[] { "printwindow" }, GameCapture.Order("wgc", true, true, minimized: true, notes));
        Assert.Equal(2, notes.Count);
    }

    [Fact]
    public void Order_ScreenAndPrintWindow_NeverUseTheCapture()
    {
        var notes = new List<string>();
        Assert.Equal(new[] { "screen-client", "printwindow" }, GameCapture.Order("screen", wgcSupported: true, foreground: true, minimized: false, notes));
        Assert.Equal(new[] { "printwindow" }, GameCapture.Order("screen", true, foreground: false, minimized: false, notes));
        Assert.Equal(new[] { "printwindow" }, GameCapture.Order("printwindow", true, true, false, notes));
    }

    [Fact]
    public void Fallback_IsNamedOnlyWhenTheFirstChoiceWasNotUsed()
    {
        var notes = new List<string> { "wgc: no frame arrived" };
        Assert.Null(GameCapture.Fallback("wgc", "wgc", Array.Empty<string>()));
        Assert.Equal("wgc: no frame arrived", GameCapture.Fallback("wgc", "screen-client", notes));
        Assert.Null(GameCapture.Fallback("screen", "screen-client", Array.Empty<string>()));
        Assert.Equal("screen-client: the game is not in front", GameCapture.Fallback("screen", "printwindow", new[] { "screen-client: the game is not in front" }));
        Assert.Null(GameCapture.Fallback("printwindow", "printwindow", Array.Empty<string>()));
    }

    // ----- formats -----

    [Theory]
    [InlineData(null, true, "jpeg", "jpeg")]
    [InlineData(null, false, "jpeg", "png")]
    [InlineData(null, true, "png", "png")]
    [InlineData("png", true, "jpeg", "png")]
    [InlineData(" JPEG ", false, "jpeg", "jpeg")]
    public void ResolveFormat_DefaultsToJpegForGameFrames_PngOtherwise(string? requested, bool game, string gameFormat, string expected)
    {
        Assert.Equal(expected, ImageOps.ResolveFormat(requested, game, gameFormat));
    }

    [Fact]
    public void ResolveFormat_RefusesOtherFormats()
    {
        var ex = Assert.Throws<ToolException>(() => ImageOps.ResolveFormat("gif", true, "jpeg"));
        Assert.Equal("bad_request", ex.Code);
    }

    [Fact]
    public void Encode_ProducesTheBytesItsMimeTypeNames()
    {
        using var bitmap = new Bitmap(64, 48, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bitmap)) g.Clear(Color.SteelBlue);
        var jpeg = ImageOps.Encode(bitmap, ImageOps.Jpeg, 85);
        var png = ImageOps.Encode(bitmap, ImageOps.Png, 85);
        Assert.Equal("image/jpeg", ImageOps.MimeType(ImageOps.Jpeg));
        Assert.Equal("image/png", ImageOps.MimeType(ImageOps.Png));
        Assert.True(jpeg is [0xFF, 0xD8, 0xFF, ..], "JPEG bytes expected.");
        Assert.True(png is [0x89, 0x50, 0x4E, 0x47, ..], "PNG bytes expected.");
        using var decoded = new Bitmap(new MemoryStream(jpeg));
        Assert.Equal(bitmap.Size, decoded.Size);
    }

    [Fact]
    public void Encode_JpegQualityChangesTheSize()
    {
        using var bitmap = new Bitmap(256, 256, PixelFormat.Format32bppArgb);
        var random = new Random(7);
        for (var y = 0; y < 256; y++)
        for (var x = 0; x < 256; x++)
            bitmap.SetPixel(x, y, Color.FromArgb(random.Next(256), random.Next(256), random.Next(256)));
        Assert.True(ImageOps.Encode(bitmap, ImageOps.Jpeg, 50).Length < ImageOps.Encode(bitmap, ImageOps.Jpeg, 100).Length);
    }

    // ----- config -----

    [Fact]
    public void Config_DefaultsAreWgcCaptureAndJpegAt85()
    {
        var config = new ServerConfig();
        Assert.Equal("jpeg", config.GameImageFormat);
        Assert.Equal(85, config.JpegQuality);
        Assert.Equal("wgc", new GameProfile().Capture);
        Assert.Null(new GameProfile { Process = "game.exe" }.Validate());
        foreach (var capture in new[] { "wgc", "screen", "printwindow" })
        {
            Assert.Null(new GameProfile { Process = "game.exe", Capture = capture }.Validate());
        }
    }

    [Fact]
    public void ConfigLoader_NormalizesCapture_AndCorrectsBadFormatAndQuality()
    {
        var path = Path.Combine(Path.GetTempPath(), "flaui-mcp-config-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            File.WriteAllText(path, JsonSerializer.Serialize(new
            {
                gameImageFormat = "gif",
                jpegQuality = 30,
                gameProfiles = new object[]
                {
                    new { name = "a", process = "a.exe" },
                    new { name = "b", process = "b.exe", capture = " WGC " },
                    new { name = "c", process = "c.exe", capture = (string?)null }
                }
            }));
            var startup = ConfigLoader.Load(new[] { "--config", path });
            Assert.Equal("jpeg", startup.Config.GameImageFormat);
            Assert.Equal(50, startup.Config.JpegQuality);
            Assert.All(startup.Config.GameProfiles, p => Assert.Equal("wgc", p.Capture));
            Assert.All(startup.Config.GameProfiles, p => Assert.Null(p.Validate()));
            Assert.Contains(startup.Notes, n => n.Contains("gameImageFormat"));
            Assert.Contains(startup.Notes, n => n.Contains("jpegQuality"));

            File.WriteAllText(path, JsonSerializer.Serialize(new { gameImageFormat = "PNG", jpegQuality = 120 }));
            startup = ConfigLoader.Load(new[] { "--config", path });
            Assert.Equal("png", startup.Config.GameImageFormat);
            Assert.Equal(100, startup.Config.JpegQuality);
        }
        finally
        {
            File.Delete(path);
        }
    }

    // ----- the frame resampler -----

    private static unsafe uint[] Scale(uint[] source, int sourceWidth, int sourceHeight, int width, int height, int sourcePad = 0, int destinationPad = 0)
    {
        var sourceStride = sourceWidth + sourcePad;
        var padded = new uint[sourceStride * sourceHeight];
        for (var y = 0; y < sourceHeight; y++) Array.Copy(source, y * sourceWidth, padded, y * sourceStride, sourceWidth);
        var destinationStride = width + destinationPad;
        var output = new uint[destinationStride * height];
        fixed (uint* s = padded)
        fixed (uint* d = output)
        {
            new FrameScaler().Scale((byte*)s, sourceStride * 4, sourceWidth, sourceHeight, (byte*)d, destinationStride * 4, width, height);
        }
        var result = new uint[width * height];
        for (var y = 0; y < height; y++) Array.Copy(output, y * destinationStride, result, y * width, width);
        return result;
    }

    private static uint Bgra(int b, int g, int r, int a = 255) => (uint)(b | g << 8 | r << 16 | a << 24);

    [Fact]
    public void Scaler_EqualSizes_CopiesAndMakesItOpaque()
    {
        var source = new[] { Bgra(1, 2, 3, 0), Bgra(200, 100, 50, 7), Bgra(9, 8, 7, 255), Bgra(0, 0, 0, 0) };
        Assert.Equal(new[] { Bgra(1, 2, 3), Bgra(200, 100, 50), Bgra(9, 8, 7), Bgra(0, 0, 0) }, Scale(source, 2, 2, 2, 2, sourcePad: 3, destinationPad: 1));
    }

    [Fact]
    public void Scaler_HalvingAveragesEachBlock()
    {
        // 4x2 → 2x1: each output pixel is the mean of a 2x2 block.
        var source = new[]
        {
            Bgra(0, 0, 0), Bgra(100, 40, 8), Bgra(255, 255, 255), Bgra(255, 255, 255),
            Bgra(100, 40, 8), Bgra(200, 80, 16), Bgra(255, 255, 255), Bgra(251, 251, 251)
        };
        Assert.Equal(new[] { Bgra(100, 40, 8), Bgra(254, 254, 254) }, Scale(source, 4, 2, 2, 1, sourcePad: 2));
    }

    [Fact]
    public void Scaler_KeepsAFlatColourFlatAtAnyRatio()
    {
        var colour = Bgra(17, 130, 241);
        var source = Enumerable.Repeat(colour, 37 * 23).ToArray();
        Assert.All(Scale(source, 37, 23, 15, 9), p => Assert.Equal(colour, p));
        Assert.All(Scale(source, 37, 23, 50, 31), p => Assert.Equal(colour, p));
    }

    [Fact]
    public void Scaler_MatchesAnExactAreaAverageWithinOneLevel()
    {
        const int sw = 98, sh = 55, dw = 40, dh = 22; // a 2.45x reduction, as 3840 → 1568
        var random = new Random(11);
        var source = Enumerable.Range(0, sw * sh).Select(_ => Bgra(random.Next(256), random.Next(256), random.Next(256))).ToArray();
        var scaled = Scale(source, sw, sh, dw, dh);
        double rx = (double)sw / dw, ry = (double)sh / dh;
        for (var y = 0; y < dh; y++)
        {
            for (var x = 0; x < dw; x++)
            {
                for (var channel = 0; channel < 3; channel++)
                {
                    double sum = 0, area = 0;
                    for (var sy = (int)(y * ry); sy < Math.Min(sh, Math.Ceiling((y + 1) * ry)); sy++)
                    {
                        var oy = Math.Min(sy + 1, (y + 1) * ry) - Math.Max(sy, y * ry);
                        for (var sx = (int)(x * rx); sx < Math.Min(sw, Math.Ceiling((x + 1) * rx)); sx++)
                        {
                            var ox = Math.Min(sx + 1, (x + 1) * rx) - Math.Max(sx, x * rx);
                            sum += ((source[sy * sw + sx] >> (8 * channel)) & 0xFF) * ox * oy;
                            area += ox * oy;
                        }
                    }
                    var actual = (scaled[y * dw + x] >> (8 * channel)) & 0xFF;
                    Assert.InRange(actual, sum / area - 1, sum / area + 1);
                }
                Assert.Equal(0xFFu, scaled[y * dw + x] >> 24);
            }
        }
    }
}
