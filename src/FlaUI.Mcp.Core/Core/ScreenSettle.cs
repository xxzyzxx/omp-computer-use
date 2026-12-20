using System.Drawing;

namespace PlaywrightWindows.Mcp.Core;

/// <summary>
/// Constants and pure comparisons behind "the window has stopped changing". Every sample of a window is
/// reduced to a luma grid; consecutive grids decide motion, tolerantly, so a blinking caret or a small spinner
/// is not motion; the first and the last grid decide what changed, sensitively: any cell counts. Pure;
/// unit-tested.
/// </summary>
public static class ScreenSettle
{
    /// <summary>Luma grid a sample is reduced to (cells of 10x9 physical pixels on a 1920x1080 window).</summary>
    public const int GridColumns = 192, GridRows = 120;

    /// <summary>Settled = no motion (and, where structure is tracked, no structure change) for this long.</summary>
    public const int QuietMs = 200;

    /// <summary>Target gap between sample starts.</summary>
    public const int SampleMs = 50;

    /// <summary>Mean-luma change (0..255) from which a cell counts as changed.</summary>
    public const int CellDelta = 12;

    /// <summary>
    /// Consecutive samples differing in at most this share of cells are still quiet. It keeps the tolerance
    /// windows_wait stable always had (under 0.5% pixel difference): a blinking caret or a small spinner must
    /// not keep a window from settling.
    /// </summary>
    public const double MotionRatio = 0.005;

    /// <summary>Cells whose values differ by at least <see cref="CellDelta"/>; every cell when the lengths differ.</summary>
    public static int ChangedCells(byte[] a, byte[] b)
    {
        if (a.Length != b.Length) return Math.Max(a.Length, b.Length);
        var changed = 0;
        for (var i = 0; i < a.Length; i++)
        {
            if (Math.Abs(a[i] - b[i]) >= CellDelta) changed++;
        }
        return changed;
    }

    /// <summary>
    /// True when more than <paramref name="tolerance"/> (default <see cref="MotionRatio"/>) of the cells changed between two
    /// consecutive samples.
    /// </summary>
    public static bool IsMotion(byte[] previous, byte[] current, double tolerance = MotionRatio)
        => ChangedCells(previous, current) > tolerance * Math.Max(previous.Length, current.Length);

    /// <summary>
    /// Bounding box of the changed cells of two <see cref="GridColumns"/> x <see cref="GridRows"/> grids in the
    /// physical pixels of <paramref name="source"/>, the rectangle the grids were sampled from, snapped outward
    /// to the cell edges <see cref="ImageOps.Thumbnail"/> uses; null when no cell changed. Grids of different
    /// lengths cannot be compared cell by cell: all of <paramref name="source"/> changed.
    /// </summary>
    public static Rectangle? ChangedRegion(byte[] before, byte[] after, Rectangle source)
    {
        if (before.Length != after.Length) return source;
        int minX = int.MaxValue, minY = int.MaxValue, maxX = -1, maxY = -1;
        for (var i = 0; i < before.Length; i++)
        {
            if (Math.Abs(before[i] - after[i]) < CellDelta) continue;
            int x = i % GridColumns, y = i / GridColumns;
            minX = Math.Min(minX, x);
            maxX = Math.Max(maxX, x);
            minY = Math.Min(minY, y);
            maxY = Math.Max(maxY, y);
        }
        if (maxX < 0) return null;
        var (left, right) = CellSpan(minX, maxX, source.Width, GridColumns);
        var (top, bottom) = CellSpan(minY, maxY, source.Height, GridRows);
        return Rectangle.FromLTRB(source.X + left, source.Y + top, source.X + right, source.Y + bottom);
    }

    /// <summary>Pixel span [start, end) covered by cells <paramref name="first"/>..<paramref name="last"/>, as Thumbnail splits them.</summary>
    private static (int Start, int End) CellSpan(int first, int last, int size, int cells)
    {
        var start = Math.Min(first * size / cells, size - 1);
        var end = Math.Min(size, Math.Max(last * size / cells + 1, (last + 1) * size / cells));
        return (start, end);
    }
}

/// <summary>
/// Decides when a series of samples has settled. Pure, no I/O: the caller passes the clock in. A sample that
/// differs from the previous one by more than the tolerance (<see cref="ScreenSettle.MotionRatio"/> unless given) of
/// its cells (the baseline counts as the previous one for the first sample), or has another length, is motion.
/// Settled means nothing moved or changed structure for the quiet window, which never starts before <c>startMs</c>;
/// only <see cref="Observe"/> reports it, so at least one sample has always been observed.
/// </summary>
public sealed class SettleTracker
{
    private readonly long _startMs;
    private readonly int _quietMs;
    private readonly double _tolerance;
    private long _lastMotionMs = long.MinValue;
    private long _lastExternalMs = long.MinValue;

    public SettleTracker(byte[]? baseline, long startMs, int quietMs = ScreenSettle.QuietMs, double tolerance = ScreenSettle.MotionRatio)
    {
        Last = baseline;
        _startMs = startMs;
        _quietMs = quietMs;
        _tolerance = tolerance;
    }

    /// <summary>Most recent sample; the baseline until one is observed.</summary>
    public byte[]? Last { get; private set; }

    /// <summary>Share of cells that differed between the last two samples (1 when their lengths differ).</summary>
    public double LastMotionRatio { get; private set; }

    /// <summary>
    /// A change the samples do not show restarts the quiet window: a UI Automation structure change, and for
    /// the probe also a window that moved or a sample that could not be taken.
    /// </summary>
    public void NoteExternalChange(long atMs) => _lastExternalMs = Math.Max(_lastExternalMs, atMs);

    /// <summary>Feeds one sample taken at <paramref name="nowMs"/>; true once settled.</summary>
    public bool Observe(byte[] sample, long nowMs)
    {
        if (Last != null)
        {
            var cells = Math.Max(Last.Length, sample.Length);
            LastMotionRatio = cells == 0 ? 0 : (double)ScreenSettle.ChangedCells(Last, sample) / cells;
            if (ScreenSettle.IsMotion(Last, sample, _tolerance)) _lastMotionMs = nowMs;
        }
        Last = sample;
        return nowMs - Math.Max(_startMs, Math.Max(_lastMotionMs, _lastExternalMs)) >= _quietMs;
    }
}

/// <summary>
/// What an action did to its window, as the result's <c>screen</c> member reports it. <see cref="Changed"/> is
/// true when any grid cell changed, a window opened, the foreground moved elsewhere or the window closed;
/// UI Automation structure events alone never make it true.
/// </summary>
public sealed record ScreenChange(bool Settled, int WaitedMs, bool Changed, Rectangle? Region, double Ratio,
    IReadOnlyList<WindowInfo> Opened, WindowInfo? Foreground, bool Closed)
{
    /// <summary>Result shape; members that do not apply are null, which the protocol serializer drops.</summary>
    public object ToJson() => new
    {
        changed = Changed,
        region = Region is { } r ? new { x = r.X, y = r.Y, width = r.Width, height = r.Height } : null,
        ratio = Region != null ? Math.Round(Ratio, 4) : (double?)null,
        opened = Opened.Count > 0
            ? Opened.Select(w => new { handle = w.Handle, title = TextLimit.Truncate(w.Title, 64), process = w.ProcessName }).ToArray()
            : null,
        foreground = Foreground is { } f ? new { handle = f.Handle, title = TextLimit.Truncate(f.Title, 64) } : null,
        closed = Closed ? true : (bool?)null,
        settled = Settled,
        waited_ms = WaitedMs
    };
}
