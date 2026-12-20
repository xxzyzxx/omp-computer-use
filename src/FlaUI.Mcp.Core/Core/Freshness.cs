using System.Drawing;

namespace PlaywrightWindows.Mcp.Core;

/// <summary>
/// The pure comparisons behind the x,y freshness gate (<c>stale_image</c>): whether the user's input is newer
/// than a frame, whether a recapture still matches the frame's thumbnail as a whole and around each target, and
/// whether the quarter-scale patch around a target changed. No capture and no UI Automation: the server's
/// <c>TargetResolver</c> captures and decides, these functions compare. Pure; unit-tested.
/// </summary>
public static class Freshness
{
    /// <summary>Mean thumbnail difference (0-255) over the whole frame from which it counts as changed.</summary>
    public const double GlobalChangeLimit = 12;

    /// <summary>Mean difference over the 3x3 cells around the target from which it counts as changed.</summary>
    public const double NeighborhoodChangeLimit = 24;

    /// <summary>Difference of the target's own cell from which it counts as changed.</summary>
    public const int CellChangeLimit = 80;

    // The thumbnail limits above miss a small control that changed at the target: on a 3840x2160 capture one
    // thumbnail cell covers 60x54 pixels, so a 24x24 control flipping from light to dark moves its cell by
    // about 40, under CellChangeLimit. The patch check compares a square around each target at quarter scale
    // (4x4 physical pixels per cell, see ImageFrame.Luma) instead. At 100 % the patch is 16x16 = 256 cells
    // and that 24x24 control covers 36 of them (14 %), so it is caught. A blinking text caret must not be:
    // a 2x20 px caret covers 5 cells when it sits on the cell grid, but up to 12 when it straddles a cell
    // border (6 rows of 2 columns, every one changed by 32 or more). The changed share is therefore 5 %, not
    // the 3 % (8 cells) first planned, which the straddling caret exceeded: 5 % is 13 cells at 100 %, 20 at
    // 125 % (caret up to 14), 29 at 150 % (up to 16) and 115 at 300 %, where the patch is 48x48 cells and a
    // 6x60 px caret covers 30 to 48 while the 24x24 control covers 324.

    /// <summary>Side of the square compared around an x,y target, in logical pixels; times the frame's monitor DPI scale.</summary>
    public const int PatchLogicalSize = 64;

    /// <summary>Difference (0-255) from which one quarter-scale cell of the patch counts as changed.</summary>
    public const int PatchCellChangeLimit = 24;

    /// <summary>Share of the patch's cells that must change for the target to be stale (see the reasoning above).</summary>
    public const double PatchChangedShare = 0.05;

    /// <summary>Patch side in physical pixels: 64 at 100 %, 96 at 150 %, 192 at 300 %.</summary>
    public static int PatchSidePixels(double dpiScale) => Math.Max(1, (int)Math.Round(PatchLogicalSize * dpiScale));

    /// <summary>Patch side in quarter-scale cells: 16 at 100 %, 24 at 150 %, 48 at 300 %.</summary>
    public static int PatchSideCells(double dpiScale)
        => (PatchSidePixels(dpiScale) + ImageOps.LumaCellSize - 1) / ImageOps.LumaCellSize;

    /// <summary>
    /// Changed cells from which a target is stale: <see cref="PatchChangedShare"/> of the whole patch, also when
    /// the frame's edge clips the patch, so a caret near an edge or inside a small zoom is judged like any other.
    /// </summary>
    public static int PatchChangeLimit(double dpiScale)
    {
        var side = PatchSideCells(dpiScale);
        return Math.Max(1, (int)Math.Round(side * side * PatchChangedShare, MidpointRounding.AwayFromZero));
    }

    /// <summary>
    /// The quarter-scale cells of the patch centred on <paramref name="target"/> (physical) in a frame whose
    /// source is <paramref name="source"/>, clamped to the frame's grid of <paramref name="columns"/> x
    /// <paramref name="rows"/> cells. Pure; unit-tested.
    /// </summary>
    public static Rectangle PatchCells(Rectangle source, Point target, double dpiScale, int columns, int rows)
    {
        var side = PatchSideCells(dpiScale);
        var cx = (int)Math.Floor((target.X - source.X) / (double)ImageOps.LumaCellSize);
        var cy = (int)Math.Floor((target.Y - source.Y) / (double)ImageOps.LumaCellSize);
        return Rectangle.Intersect(new Rectangle(cx - side / 2, cy - side / 2, side, side), new Rectangle(0, 0, columns, rows));
    }

    /// <summary>
    /// Null when the patch <paramref name="cells"/> of the frame's quarter-scale copy still matches
    /// <paramref name="after"/> (the same cells of the recapture, row-major); otherwise how many cells changed
    /// against <see cref="PatchChangeLimit"/>. <paramref name="space"/> names the pixels <paramref name="target"/> is in
    /// (physical for a desktop capture, image for a game frame, whose copy is of its image). Pure; unit-tested.
    /// </summary>
    public static string? PatchChange(LumaGrid before, Rectangle cells, byte[] after, Point target, double dpiScale, string space = "physical")
    {
        var changed = ChangedCells(before, cells, after);
        var limit = PatchChangeLimit(dpiScale);
        return changed < limit
            ? null
            : $"{changed} of {cells.Width * cells.Height} cells changed around {space} ({target.X},{target.Y}), limit {limit}";
    }

    /// <summary>Cells of the patch whose luminance differs by <see cref="PatchCellChangeLimit"/> or more. Pure; unit-tested.</summary>
    public static int ChangedCells(LumaGrid before, Rectangle cells, byte[] after)
    {
        var changed = 0;
        for (var y = 0; y < cells.Height; y++)
        {
            var row = (cells.Y + y) * before.Columns + cells.X;
            for (var x = 0; x < cells.Width; x++)
            {
                if (Math.Abs(before.Cells[row + x] - after[y * cells.Width + x]) >= PatchCellChangeLimit) changed++;
            }
        }
        return changed;
    }

    /// <summary>
    /// Null when a recapture still matches the frame; otherwise which limit was reached: the whole frame, the
    /// 3x3 cells around a target, or a target's own cell. Pure; unit-tested.
    /// </summary>
    public static string? PixelChange(byte[] before, byte[] after, Rectangle source, IEnumerable<Point> targets)
    {
        if (before.Length != after.Length) return "the captured area changed size";
        var global = ImageOps.ThumbnailMeanDifference(before, after);
        if (global >= GlobalChangeLimit)
        {
            return $"mean change {global:0.#} of 255 across the image, limit {GlobalChangeLimit:0}";
        }
        foreach (var target in targets)
        {
            var (cx, cy) = ImageOps.ThumbnailCell(source, target);
            var (neighborhood, cell) = ImageOps.ThumbnailDifferenceAt(before, after, cx, cy);
            if (neighborhood >= NeighborhoodChangeLimit)
            {
                return $"mean change {neighborhood:0.#} around physical ({target.X},{target.Y}), limit {NeighborhoodChangeLimit:0}";
            }
            if (cell >= CellChangeLimit)
            {
                return $"change {cell} at physical ({target.X},{target.Y}), limit {CellChangeLimit}";
            }
        }
        return null;
    }

    /// <summary>True when the user's last input is newer than the frame. Pure; unit-tested.</summary>
    public static bool UserInputSince(long frameCreatedTick, long lastUserInputTick)
        => lastUserInputTick != long.MinValue && lastUserInputTick > frameCreatedTick;
}
