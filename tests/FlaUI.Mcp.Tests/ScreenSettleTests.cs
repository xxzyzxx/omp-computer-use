using System.Drawing;
using System.Drawing.Imaging;
using System.Text.Json;
using FlaUI.Core.WindowsAPI;
using PlaywrightWindows.Mcp;
using PlaywrightWindows.Mcp.Core;
using PlaywrightWindows.Mcp.Tools;
using Xunit;

namespace FlaUI.Mcp.Tests;

public class SettleTrackerTests
{
    private const int Cells = ScreenSettle.GridColumns * ScreenSettle.GridRows;

    private static byte[] Grid(byte level = 100) => Enumerable.Repeat(level, Cells).ToArray();

    /// <summary>A copy of <paramref name="grid"/> with its first <paramref name="cells"/> cells changed well past the cell threshold.</summary>
    private static byte[] Changed(byte[] grid, int cells)
    {
        var copy = (byte[])grid.Clone();
        for (var i = 0; i < cells; i++) copy[i] = (byte)(copy[i] + 50);
        return copy;
    }

    /// <summary>The largest number of changed cells between consecutive samples that is still quiet.</summary>
    private static readonly int QuietCells = (int)Math.Floor(ScreenSettle.MotionRatio * Cells);

    [Fact]
    public void StaticSeries_SettlesAtTheQuietWindow_AndNotBefore()
    {
        var baseline = Grid();
        var tracker = new SettleTracker(baseline, startMs: 1000);
        for (var t = 1000; t < 1000 + ScreenSettle.QuietMs; t += ScreenSettle.SampleMs)
        {
            Assert.False(tracker.Observe(Grid(), t), $"settled at {t}");
        }
        Assert.False(tracker.Observe(Grid(), 1000 + ScreenSettle.QuietMs - 1));
        Assert.True(tracker.Observe(Grid(), 1000 + ScreenSettle.QuietMs));
        Assert.Equal(0.0, tracker.LastMotionRatio);
    }

    [Fact]
    public void Motion_RestartsTheQuietWindow()
    {
        var baseline = Grid();
        var tracker = new SettleTracker(baseline, startMs: 0);
        var moved = Changed(baseline, QuietCells + 1);
        Assert.False(tracker.Observe(moved, 100));
        Assert.Equal((double)(QuietCells + 1) / Cells, tracker.LastMotionRatio, 6);
        Assert.False(tracker.Observe(moved, 250));
        Assert.False(tracker.Observe(moved, 299));
        Assert.True(tracker.Observe(moved, 300));
    }

    [Fact]
    public void FlickerAtOrBelowTheMotionRatio_DoesNotKeepItUnsettled()
    {
        var baseline = Grid();
        var tracker = new SettleTracker(baseline, startMs: 0);
        var flicker = Changed(baseline, QuietCells);
        Assert.False(tracker.Observe(flicker, 50));
        Assert.False(tracker.Observe(baseline, 100));
        Assert.False(tracker.Observe(flicker, 150));
        Assert.True(tracker.Observe(baseline, 200));
        Assert.True(QuietCells <= ScreenSettle.MotionRatio * Cells);
        Assert.False(ScreenSettle.IsMotion(baseline, flicker));
        Assert.True(ScreenSettle.IsMotion(baseline, Changed(baseline, QuietCells + 1)));
    }

    [Fact]
    public void StructureChange_RestartsTheQuietWindow()
    {
        var tracker = new SettleTracker(Grid(), startMs: 0);
        Assert.False(tracker.Observe(Grid(), 100));
        tracker.NoteExternalChange(150);
        Assert.False(tracker.Observe(Grid(), 200));
        Assert.False(tracker.Observe(Grid(), 349));
        Assert.True(tracker.Observe(Grid(), 350));
    }

    [Fact]
    public void SampleOfAnotherSize_IsMotion()
    {
        var tracker = new SettleTracker(Grid(), startMs: 0);
        var other = new byte[64 * 40];
        Assert.False(tracker.Observe(other, 100));
        Assert.Equal(1.0, tracker.LastMotionRatio);
        Assert.False(tracker.Observe(other, 299));
        Assert.True(tracker.Observe(other, 300));
    }

    [Fact]
    public void NothingSettles_BeforeASampleWasObserved()
    {
        var baseline = Grid();
        var tracker = new SettleTracker(baseline, startMs: 0);
        Assert.Same(baseline, tracker.Last);
        Assert.Equal(0.0, tracker.LastMotionRatio);

        // The quiet window starts at startMs, so even a long-quiet screen needs one observation, and an early
        // first sample is not settled; without a baseline the first sample has nothing to differ from.
        var noBaseline = new SettleTracker(null, startMs: 0);
        Assert.Null(noBaseline.Last);
        Assert.False(noBaseline.Observe(Grid(), 0));
        Assert.True(noBaseline.Observe(Grid(), ScreenSettle.QuietMs));
        Assert.True(new SettleTracker(baseline, startMs: 0).Observe(Grid(), 5000));
    }
}

public class ScreenSettleTests
{
    private const int Cells = ScreenSettle.GridColumns * ScreenSettle.GridRows;

    [Fact]
    public void ChangedCells_CountsCellsAtOrAboveTheDelta()
    {
        var a = new byte[Cells];
        var b = new byte[Cells];
        b[0] = ScreenSettle.CellDelta - 1;
        b[1] = ScreenSettle.CellDelta;
        b[2] = 255;
        Assert.Equal(2, ScreenSettle.ChangedCells(a, b));
        Assert.Equal(2, ScreenSettle.ChangedCells(b, a));
        Assert.Equal(0, ScreenSettle.ChangedCells(a, (byte[])a.Clone()));
        Assert.Equal(Cells, ScreenSettle.ChangedCells(a, new byte[10]));
    }

    private static void Set(byte[] grid, int cellX, int cellY, byte value) => grid[cellY * ScreenSettle.GridColumns + cellX] = value;

    [Fact]
    public void ChangedRegion_MapsCellsToPhysicalPixels()
    {
        // 1920x1200 at (100,50): every cell is 10x10 physical pixels.
        var source = new Rectangle(100, 50, 1920, 1200);
        var before = new byte[Cells];
        var after = new byte[Cells];
        Assert.Null(ScreenSettle.ChangedRegion(before, after, source));

        Set(after, 3, 2, 200);
        Assert.Equal(new Rectangle(130, 70, 10, 10), ScreenSettle.ChangedRegion(before, after, source));

        Set(after, 10, 5, 200);
        Assert.Equal(new Rectangle(130, 70, 80, 40), ScreenSettle.ChangedRegion(before, after, source));

        // Below the delta nothing counts.
        var faint = new byte[Cells];
        Set(faint, 50, 50, ScreenSettle.CellDelta - 1);
        Assert.Null(ScreenSettle.ChangedRegion(before, faint, source));
    }

    [Fact]
    public void ChangedRegion_SnapsOutwardToUnevenCellEdges()
    {
        // 1000x600: cell 3 covers x 15..19 (3*1000/192=15, 4*1000/192=20), cell 2 covers y 10..14.
        var source = new Rectangle(-500, 200, 1000, 600);
        var before = new byte[Cells];
        var after = new byte[Cells];
        Set(after, 3, 2, 255);
        Assert.Equal(new Rectangle(-485, 210, 5, 5), ScreenSettle.ChangedRegion(before, after, source));

        // The last cell ends at the source's edge.
        Set(after, ScreenSettle.GridColumns - 1, ScreenSettle.GridRows - 1, 255);
        Assert.Equal(Rectangle.FromLTRB(-485, 210, 500, 800), ScreenSettle.ChangedRegion(before, after, source));
    }

    [Fact]
    public void Thumbnail_DefaultSize_IsThePrevious64x40Output()
    {
        using var bmp = new Bitmap(333, 217, PixelFormat.Format32bppArgb);
        for (var y = 0; y < bmp.Height; y++)
        {
            for (var x = 0; x < bmp.Width; x++)
            {
                bmp.SetPixel(x, y, Color.FromArgb(255, (x * 7 + y * 3) % 256, (x * x + y) % 256, (x ^ y) % 256));
            }
        }
        var thumbnail = ImageOps.Thumbnail(bmp);
        Assert.Equal(ImageOps.ThumbnailWidth * ImageOps.ThumbnailHeight, thumbnail.Length);
        // SHA-256 of the 64x40 thumbnail before Thumbnail took a grid size.
        Assert.Equal("bba67ea96e04c21599c07f5645c6d83efc835eee2bdda43f351d95aba26f5c07", ImageOps.Sha256Hex(thumbnail));
        Assert.Equal(thumbnail, ImageOps.Thumbnail(bmp, ImageOps.ThumbnailWidth, ImageOps.ThumbnailHeight));
        Assert.Equal(Cells, ImageOps.Thumbnail(bmp, ScreenSettle.GridColumns, ScreenSettle.GridRows).Length);
    }

    [Fact]
    public void Thumbnail_SettleGrid_IsMeanLuminancePerCell()
    {
        // 1920x1200: 10x10 pixels per cell of the 192x120 grid.
        using var bmp = new Bitmap(1920, 1200, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.Clear(Color.FromArgb(255, 100, 100, 100));
            using var brush = new SolidBrush(Color.FromArgb(255, 200, 200, 200));
            g.FillRectangle(brush, 30, 20, 10, 10);
        }
        var grid = ImageOps.Thumbnail(bmp, ScreenSettle.GridColumns, ScreenSettle.GridRows);
        Assert.Equal(100, grid[0]);
        Assert.Equal(200, grid[2 * ScreenSettle.GridColumns + 3]);
        Assert.Equal(100, grid[2 * ScreenSettle.GridColumns + 4]);
    }
}

public class KeyActivationTests
{
    private static KeyActivation Classify(string chord)
    {
        var parsed = KeyChords.ParseChord(chord);
        return KeyActivationGate.Classify(parsed.Modifiers, parsed.Key);
    }

    [Theory]
    [InlineData("enter", KeyActivation.Enter)]
    [InlineData("return", KeyActivation.Enter)]
    [InlineData("ctrl+enter", KeyActivation.Enter)]
    [InlineData("shift+enter", KeyActivation.Enter)]
    [InlineData("ctrl+shift+enter", KeyActivation.Enter)]
    [InlineData("alt+enter", KeyActivation.None)]
    [InlineData("win+enter", KeyActivation.None)]
    [InlineData("ctrl+alt+enter", KeyActivation.None)]
    [InlineData("space", KeyActivation.Space)]
    [InlineData("ctrl+space", KeyActivation.None)]
    [InlineData("shift+space", KeyActivation.None)]
    [InlineData("tab", KeyActivation.None)]
    [InlineData("alt+f4", KeyActivation.None)]
    [InlineData("ctrl+w", KeyActivation.None)]
    [InlineData("a", KeyActivation.None)]
    public void Classify_ActivationChords(string chord, KeyActivation expected)
    {
        Assert.Equal(expected, Classify(chord));
    }

    [Fact]
    public void Classify_TypedLineBreak_IsEnter()
    {
        Assert.Equal(KeyActivation.Enter, KeyActivationGate.Classify(Array.Empty<VirtualKeyShort>(), VirtualKeyShort.RETURN));
        Assert.Equal(KeyActivation.None, KeyActivationGate.Classify(Array.Empty<VirtualKeyShort>(), VirtualKeyShort.TAB));
    }
}

public class ScreenChangeTests
{
    private static WindowInfo Window(string handle, string title, string? process = "app.exe") =>
        new(handle, IntPtr.Zero, title, 1, process, null, Rectangle.Empty, 0, false, false, "cls");

    private static JsonElement Json(ScreenChange change) =>
        JsonSerializer.SerializeToElement(change.ToJson(), McpProtocol.JsonOptions);

    private static string[] Members(JsonElement json) => json.EnumerateObject().Select(p => p.Name).ToArray();

    [Fact]
    public void PixelChange_HasRegionAndRatio()
    {
        var json = Json(new ScreenChange(true, 212, true, new Rectangle(795, 468, 240, 45), 0.004149, Array.Empty<WindowInfo>(), null, false));
        Assert.Equal(new[] { "changed", "region", "ratio", "settled", "waited_ms" }, Members(json));
        Assert.True(json.GetProperty("changed").GetBoolean());
        Assert.Equal(795, json.GetProperty("region").GetProperty("x").GetInt32());
        Assert.Equal(468, json.GetProperty("region").GetProperty("y").GetInt32());
        Assert.Equal(240, json.GetProperty("region").GetProperty("width").GetInt32());
        Assert.Equal(45, json.GetProperty("region").GetProperty("height").GetInt32());
        Assert.Equal(0.0041, json.GetProperty("ratio").GetDouble());
        Assert.Equal(212, json.GetProperty("waited_ms").GetInt32());
    }

    [Fact]
    public void NoChange_HasOnlyTheBasics()
    {
        var json = Json(new ScreenChange(true, 204, false, null, 0, Array.Empty<WindowInfo>(), null, false));
        Assert.Equal(new[] { "changed", "settled", "waited_ms" }, Members(json));
        Assert.False(json.GetProperty("changed").GetBoolean());
    }

    [Fact]
    public void OpenedWindows_AreNamedWithTruncatedTitles()
    {
        var longTitle = new string('t', 100);
        var json = Json(new ScreenChange(true, 230, true, null, 0, new[] { Window("w24", "(popup menu)", "explorer.exe"), Window("w25", longTitle, null) }, null, false));
        Assert.Equal(new[] { "changed", "opened", "settled", "waited_ms" }, Members(json));
        var opened = json.GetProperty("opened");
        Assert.Equal("w24", opened[0].GetProperty("handle").GetString());
        Assert.Equal("(popup menu)", opened[0].GetProperty("title").GetString());
        Assert.Equal("explorer.exe", opened[0].GetProperty("process").GetString());
        Assert.Equal(64, opened[1].GetProperty("title").GetString()!.Length);
        Assert.False(opened[1].TryGetProperty("process", out _));
    }

    [Fact]
    public void ForegroundAndClosed_AppearOnlyWhenSet()
    {
        var foreground = Json(new ScreenChange(true, 260, true, null, 0, Array.Empty<WindowInfo>(), Window("w7", "Save As"), false));
        Assert.Equal(new[] { "changed", "foreground", "settled", "waited_ms" }, Members(foreground));
        Assert.Equal("w7", foreground.GetProperty("foreground").GetProperty("handle").GetString());
        Assert.Equal("Save As", foreground.GetProperty("foreground").GetProperty("title").GetString());
        Assert.Equal(new[] { "handle", "title" }, Members(foreground.GetProperty("foreground")));

        var closed = Json(new ScreenChange(true, 60, true, null, 0, Array.Empty<WindowInfo>(), null, true));
        Assert.Equal(new[] { "changed", "closed", "settled", "waited_ms" }, Members(closed));
        Assert.True(closed.GetProperty("closed").GetBoolean());
    }
}
