using System.Drawing;
using System.Drawing.Imaging;
using PlaywrightWindows.Mcp.Core;
using Xunit;

namespace FlaUI.Mcp.Tests;

/// <summary>
/// The freshness gate's patch check: a square of 64 logical pixels around an x,y target compared at quarter
/// scale, which sees a small control change that the 64x40 thumbnail of a large capture averages away.
/// </summary>
public class FreshnessPatchTests
{
    private static Bitmap Gray(byte level, int width, int height)
    {
        var bmp = new Bitmap(width, height, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(bmp);
        g.Clear(Color.FromArgb(255, level, level, level));
        return bmp;
    }

    private static void Fill(Bitmap bmp, Rectangle area, byte level)
    {
        using var g = Graphics.FromImage(bmp);
        using var brush = new SolidBrush(Color.FromArgb(255, level, level, level));
        g.FillRectangle(brush, area);
    }

    /// <summary>Patch result for a target, comparing the frame's copy with the same patch reduced from <paramref name="after"/>.</summary>
    private static string? Patch(Bitmap before, Bitmap after, Rectangle source, Point target, double scale)
    {
        var luma = ImageOps.QuarterLuma(before);
        var cells = TargetResolver.PatchCells(source, target, scale, luma.Columns, luma.Rows);
        return TargetResolver.PatchChange(luma, cells, ImageOps.QuarterLuma(after, cells), target, scale);
    }

    [Theory]
    [InlineData(1.0, 64, 16, 13)]
    [InlineData(1.5, 96, 24, 29)]
    [InlineData(3.0, 192, 48, 115)]
    public void PatchSize_FollowsTheMonitorDpi(double scale, int pixels, int cells, int limit)
    {
        Assert.Equal(pixels, TargetResolver.PatchSidePixels(scale));
        Assert.Equal(cells, TargetResolver.PatchSideCells(scale));
        Assert.Equal(limit, TargetResolver.PatchChangeLimit(scale));
        var rect = TargetResolver.PatchCells(new Rectangle(0, 0, 3840, 2160), new Point(1920, 1080), scale, 960, 540);
        Assert.Equal(new Rectangle(480 - cells / 2, 270 - cells / 2, cells, cells), rect);
    }

    [Fact]
    public void QuarterLuma_IsTheMeanOfEachFourByFourBlock_AndAPatchIsTheSameCells()
    {
        // 10x7 px: the last column of cells covers 2 px, the last row 3 px.
        using var bmp = Gray(100, 10, 7);
        Fill(bmp, new Rectangle(4, 0, 4, 4), 200);   // cell (1,0) exactly
        Fill(bmp, new Rectangle(8, 4, 1, 3), 250);   // half of edge cell (2,1), which covers 2x3 px
        var grid = ImageOps.QuarterLuma(bmp);
        Assert.Equal((3, 2), (grid.Columns, grid.Rows));
        Assert.Equal(100, grid.Cells[0]);
        Assert.Equal(200, grid.Cells[1]);
        Assert.Equal(175, grid.Cells[1 * 3 + 2]);    // (250 * 3 + 100 * 3) / 6

        var patch = ImageOps.QuarterLuma(bmp, new Rectangle(1, 1, 2, 1));
        Assert.Equal(new[] { grid.Cells[4], grid.Cells[5] }, patch);
    }

    [Fact]
    public void SmallControlFlip_On4kFrameAt100Percent_IsStaleOnlyWithThePatch()
    {
        // A 24x24 control inside one 60x54 thumbnail cell flips from light to dark.
        var source = new Rectangle(0, 0, 3840, 2160);
        var target = new Point(1232, 716);
        using var before = Gray(230, source.Width, source.Height);
        using var after = Gray(230, source.Width, source.Height);
        Fill(after, new Rectangle(1220, 704, 24, 24), 20);

        // The thumbnail check lets it through: the cell moves by about 37 of 255 (limit 80).
        Assert.Null(TargetResolver.PixelChange(ImageOps.Thumbnail(before), ImageOps.Thumbnail(after), source, new[] { target }));

        var reason = Patch(before, after, source, target, 1.0);
        Assert.NotNull(reason);
        Assert.Contains("36 of 256 cells changed", reason);
        Assert.Contains("limit 13", reason);
    }

    [Theory]
    [InlineData(1.0, 2, 20, 12)]
    [InlineData(1.5, 3, 30, 16)]
    [InlineData(3.0, 6, 60, 48)]
    public void CaretBlink_IsNotStale_WhereverItSitsOnTheCellGrid(double scale, int width, int height, int worstCells)
    {
        var source = new Rectangle(500, 300, 400, 300);
        using var before = Gray(255, source.Width, source.Height);
        var luma = ImageOps.QuarterLuma(before);
        var worst = 0;
        for (var ox = 0; ox < ImageOps.LumaCellSize; ox++)
        {
            for (var oy = 0; oy < ImageOps.LumaCellSize; oy++)
            {
                using var after = Gray(255, source.Width, source.Height);
                var caret = new Rectangle(200 + ox, 120 + oy, width, height);
                Fill(after, caret, 0);
                var target = new Point(source.X + caret.X, source.Y + caret.Y + height / 2);
                var cells = TargetResolver.PatchCells(source, target, scale, luma.Columns, luma.Rows);
                var now = ImageOps.QuarterLuma(after, cells);
                worst = Math.Max(worst, TargetResolver.ChangedCells(luma, cells, now));
                Assert.Null(TargetResolver.PatchChange(luma, cells, now, target, scale));
            }
        }
        // A caret that straddles a cell border changes up to twice the cells of one on the grid: the reason the
        // changed share is 5 % and not 3 % (8 cells at 100 %, which 12 exceeds).
        Assert.Equal(worstCells, worst);
        Assert.True(worst < TargetResolver.PatchChangeLimit(scale));
    }

    [Fact]
    public void ChangeJustOutsideThePatch_IsNotStale_TheSameChangeInsideIs()
    {
        // At 100 % the patch around (320,200) covers cells 72..87, physical x 288..351.
        var source = new Rectangle(0, 0, 640, 400);
        var target = new Point(320, 200);
        using var before = Gray(230, source.Width, source.Height);
        using var outside = Gray(230, source.Width, source.Height);
        Fill(outside, new Rectangle(352, 188, 24, 24), 20);
        using var inside = Gray(230, source.Width, source.Height);
        Fill(inside, new Rectangle(328, 188, 24, 24), 20);

        Assert.Null(Patch(before, outside, source, target, 1.0));
        Assert.NotNull(Patch(before, inside, source, target, 1.0));
    }

    [Fact]
    public void TargetAtTheFrameCorners_ClampsThePatchToTheFrame()
    {
        // 642x401 px: the grid is 161x101 cells and its last column and row are partial.
        var source = new Rectangle(-1000, 200, 642, 401);
        using var before = Gray(230, source.Width, source.Height);
        var luma = ImageOps.QuarterLuma(before);
        Assert.Equal((161, 101), (luma.Columns, luma.Rows));

        var topLeft = new Point(source.Left, source.Top);
        Assert.Equal(new Rectangle(0, 0, 8, 8), TargetResolver.PatchCells(source, topLeft, 1.0, luma.Columns, luma.Rows));
        var bottomRight = new Point(source.Right - 1, source.Bottom - 1);
        Assert.Equal(new Rectangle(152, 92, 9, 9), TargetResolver.PatchCells(source, bottomRight, 1.0, luma.Columns, luma.Rows));

        // A 24x24 control in either corner is caught; the limit stays that of the whole patch (13 cells at 100 %).
        using var cornerTopLeft = Gray(230, source.Width, source.Height);
        Fill(cornerTopLeft, new Rectangle(0, 0, 24, 24), 20);
        Assert.Contains("36 of 64 cells changed", Patch(before, cornerTopLeft, source, topLeft, 1.0));
        using var cornerBottomRight = Gray(230, source.Width, source.Height);
        Fill(cornerBottomRight, new Rectangle(source.Width - 24, source.Height - 24, 24, 24), 20);
        Assert.NotNull(Patch(before, cornerBottomRight, source, bottomRight, 1.0));
        Assert.Null(Patch(before, before, source, bottomRight, 1.0));
    }

    [Fact]
    public void TargetCellCheck_StillCatchesAChangeInTheTargetsThumbnailCellOutsideThePatch()
    {
        // Evidence for keeping CellChangeLimit: a 60x54 thumbnail cell of a 4K capture reaches beyond the
        // 64 px patch around a target at its corner, and a change there is refused by the cell check alone.
        var source = new Rectangle(0, 0, 3840, 2160);
        var target = new Point(1200, 702);   // top-left pixel of thumbnail cell (20,13)
        using var before = Gray(255, source.Width, source.Height);
        using var after = Gray(255, source.Width, source.Height);
        Fill(after, new Rectangle(1232, 702, 28, 54), 0);

        Assert.Null(Patch(before, after, source, target, 1.0));
        var reason = TargetResolver.PixelChange(ImageOps.Thumbnail(before), ImageOps.Thumbnail(after), source, new[] { target });
        Assert.Contains("at physical", reason);
    }
}
