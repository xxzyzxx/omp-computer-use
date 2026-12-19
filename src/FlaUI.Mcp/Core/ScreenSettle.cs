using System.Drawing;
using System.Runtime.InteropServices;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.AutomationElements.Infrastructure;
using FlaUI.Core.Definitions;
using FlaUI.Core.EventHandlers;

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

    /// <summary>True when more than <see cref="MotionRatio"/> of the cells changed between two consecutive samples.</summary>
    public static bool IsMotion(byte[] previous, byte[] current)
        => ChangedCells(previous, current) > MotionRatio * Math.Max(previous.Length, current.Length);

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
/// differs from the previous one by more than <see cref="ScreenSettle.MotionRatio"/> of its cells (the
/// baseline counts as the previous one for the first sample), or has another length, is motion. Settled
/// means nothing moved or changed structure for the quiet window, which never starts before <c>startMs</c>;
/// only <see cref="Observe"/> reports it, so at least one sample has always been observed.
/// </summary>
public sealed class SettleTracker
{
    private readonly long _startMs;
    private readonly int _quietMs;
    private long _lastMotionMs = long.MinValue;
    private long _lastExternalMs = long.MinValue;

    public SettleTracker(byte[]? baseline, long startMs, int quietMs = ScreenSettle.QuietMs)
    {
        Last = baseline;
        _startMs = startMs;
        _quietMs = quietMs;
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
            if (ScreenSettle.IsMotion(Last, sample)) _lastMotionMs = nowMs;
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
            ? Opened.Select(w => new { handle = w.Handle, title = TargetResolver.Truncate(w.Title, 64), process = w.ProcessName }).ToArray()
            : null,
        foreground = Foreground is { } f ? new { handle = f.Handle, title = TargetResolver.Truncate(f.Title, 64) } : null,
        closed = Closed ? true : (bool?)null,
        settled = Settled,
        waited_ms = WaitedMs
    };
}

/// <summary>
/// Watches one window across an action: <see cref="Begin"/> samples it (and the set of top-level windows and
/// the foreground) right before the input, <see cref="WaitAsync"/> samples it about every
/// <see cref="ScreenSettle.SampleMs"/> after the input until it settles or the budget runs out, then reports
/// the change. Samples are the window's own PrintWindow render reduced to a
/// <see cref="ScreenSettle.GridColumns"/> x <see cref="ScreenSettle.GridRows"/> luma grid, so a window covered
/// by another one is still measured and the overlay never shows up in them. Actions settle on these pixels
/// alone (no motion for <see cref="ScreenSettle.QuietMs"/>); windows_wait stable also tracks UI Automation
/// structure changes.
/// </summary>
public sealed class SettleProbe : IDisposable
{
    private readonly Services _services;
    private readonly WindowInfo _window;
    private readonly bool _allowScreenCopy;
    private readonly Sample _baseline;
    private readonly HashSet<IntPtr> _windowsBefore;
    private readonly IntPtr _foregroundBefore;
    private Window? _element;
    private StructureChangedEventHandlerBase? _handler;
    private long _structureTick = long.MinValue;

    private readonly record struct Sample(byte[] Grid, Rectangle Physical);

    private SettleProbe(Services services, WindowInfo window, bool allowScreenCopy, Sample baseline)
    {
        _services = services;
        _window = window;
        _allowScreenCopy = allowScreenCopy;
        _baseline = baseline;
        _windowsBefore = Native.TopLevelWindows().Where(Native.IsWindowVisible).ToHashSet();
        _foregroundBefore = ForegroundRoot();
    }

    /// <summary>
    /// The top-level window that has the foreground. GetForegroundWindow can name a child window (a UI
    /// Automation Invoke on a Win32 button leaves the button itself there), which must not read as another
    /// window having taken the foreground.
    /// </summary>
    private static IntPtr ForegroundRoot()
    {
        var foreground = Native.GetForegroundWindow();
        if (foreground == IntPtr.Zero) return IntPtr.Zero;
        var root = Native.GetAncestor(foreground, Native.GA_ROOT);
        return root != IntPtr.Zero ? root : foreground;
    }

    /// <summary>Share of cells that differed between the last two samples of the latest <see cref="WaitAsync"/>.</summary>
    public double LastMotionRatio { get; private set; }

    /// <summary>
    /// Call after the window was activated and immediately before the first injected event. Null when the
    /// window cannot be sampled (minimized, no visible bounds, no PrintWindow render): the caller then does not
    /// settle. With <paramref name="allowScreenCopy"/> a missing render falls back to
    /// <see cref="ScreenCapture.Window"/>, whose window_minimized / window_empty errors propagate. With
    /// <paramref name="trackStructure"/> a UI Automation StructureChanged subscription on the window's subtree
    /// also restarts the quiet window; it is off by default because a subscription per action costs tens of
    /// milliseconds (more on large trees) and makes Chromium-based apps compute accessibility events.
    /// </summary>
    public static SettleProbe? Begin(Services services, WindowInfo window, bool trackStructure = false, bool allowScreenCopy = false)
    {
        Sample? baseline;
        try
        {
            baseline = TakeSample(window, allowScreenCopy);
        }
        catch (ExternalException)
        {
            // GDI+ could not render the sample: no baseline, so the caller does not settle.
            return null;
        }
        if (baseline == null) return null;
        var probe = new SettleProbe(services, window, allowScreenCopy, baseline.Value);
        if (trackStructure) probe.Subscribe();
        return probe;
    }

    /// <summary>
    /// Call after the input was sent (and held keys and buttons released). Samples until the window settled
    /// or <paramref name="maxMs"/> passed; a closed window finishes at once. Cancellation (kill switch, tool
    /// timeout) propagates. No user-activity check here: the input has already been sent.
    /// </summary>
    public async Task<ScreenChange> WaitAsync(int maxMs, CancellationToken cancel, int quietMs = ScreenSettle.QuietMs)
    {
        var start = Environment.TickCount64;
        var tracker = new SettleTracker(_baseline.Grid, start, quietMs);
        var last = _baseline;
        var lastFailed = false;
        var settled = false;
        var closed = false;
        long now;
        while (true)
        {
            cancel.ThrowIfCancellationRequested();
            var sampleStart = Environment.TickCount64;
            var sample = TrySample();
            now = Environment.TickCount64;
            var structure = Volatile.Read(ref _structureTick);
            if (structure != long.MinValue) tracker.NoteExternalChange(structure);
            if (sample is { } s)
            {
                // A window that moved or was resized changed even where its own pixels did not.
                if (s.Physical != last.Physical) tracker.NoteExternalChange(now);
                settled = tracker.Observe(s.Grid, now);
                last = s;
                lastFailed = false;
            }
            else if (!Native.IsWindow(_window.Hwnd))
            {
                closed = true;
                break;
            }
            else
            {
                tracker.NoteExternalChange(now);
                lastFailed = true;
            }
            if (settled || now - start >= maxMs) break;
            await Task.Delay((int)Math.Max(15, ScreenSettle.SampleMs - (now - sampleStart)), cancel);
        }
        LastMotionRatio = tracker.LastMotionRatio;

        var changedCells = 0;
        Rectangle? region = null;
        var ratio = 0.0;
        if (!closed)
        {
            var cells = _baseline.Grid.Length;
            if (lastFailed || last.Physical != _baseline.Physical)
            {
                // The window can no longer be seen, or no longer covers the same pixels: the grids are not
                // comparable cell by cell, so every cell counts as changed.
                changedCells = cells;
                region = lastFailed ? _baseline.Physical : Rectangle.Union(_baseline.Physical, last.Physical);
                ratio = 1;
            }
            else
            {
                changedCells = ScreenSettle.ChangedCells(_baseline.Grid, last.Grid);
                region = ScreenSettle.ChangedRegion(_baseline.Grid, last.Grid, last.Physical);
                ratio = cells == 0 ? 0 : (double)changedCells / cells;
            }
        }

        var opened = OpenedWindows();
        var foreground = ForegroundRoot();
        var movedTo = foreground != IntPtr.Zero && foreground != _foregroundBefore && foreground != _window.Hwnd
            ? _services.Session.TryGetWindowInfo(foreground)
            : null;
        var changed = changedCells > 0 || opened.Count > 0 || movedTo != null || closed;
        return new ScreenChange(settled || closed, (int)(now - start), changed, region, ratio, opened, movedTo, closed);
    }

    public void Dispose()
    {
        var handler = _handler;
        _handler = null;
        if (handler == null || _element == null) return;
        try
        {
            if (_element.FrameworkAutomationElement is IAutomationElementEventUnsubscriber unsubscriber)
            {
                unsubscriber.UnregisterStructureChangedEventHandler(handler);
            }
        }
        catch
        {
            // The provider may already be gone (the window closed); nothing is left to unsubscribe.
        }
    }

    private void Subscribe()
    {
        try
        {
            _element = _services.Session.GetWindow(_window);
            _handler = _element.RegisterStructureChangedEvent(TreeScope.Subtree,
                (_, _, _) => Volatile.Write(ref _structureTick, Environment.TickCount64));
        }
        catch
        {
            // Not every provider accepts the subscription; settling then rests on the pixels alone.
            _handler = null;
        }
    }

    /// <summary>A sample during the wait; null when none can be taken right now.</summary>
    private Sample? TrySample()
    {
        try
        {
            return TakeSample(_window, _allowScreenCopy);
        }
        catch (ToolException)
        {
            // The screen-copy fallback refused (minimized, no visible bounds).
            return null;
        }
        catch (ExternalException)
        {
            // GDI+ or the screen copy failed (secure desktop, display change).
            return null;
        }
    }

    private static Sample? TakeSample(WindowInfo window, bool allowScreenCopy)
    {
        var captured = ScreenCapture.TryPrintWindow(window) ?? (allowScreenCopy ? ScreenCapture.Window(window) : null);
        if (captured == null) return null;
        using (captured.Bitmap)
        {
            return new Sample(ImageOps.Thumbnail(captured.Bitmap, ScreenSettle.GridColumns, ScreenSettle.GridRows), captured.Physical);
        }
    }

    /// <summary>
    /// Visible, non-cloaked top-level windows with a non-empty frame that did not exist at <see cref="Begin"/>,
    /// front to back, at most three; this server's own windows (overlay, prompts) and tooltips excluded.
    /// </summary>
    private List<WindowInfo> OpenedWindows()
    {
        var opened = new List<WindowInfo>();
        var ownPid = (uint)Environment.ProcessId;
        foreach (var hwnd in Native.TopLevelWindows())
        {
            if (opened.Count == 3) break;
            if (_windowsBefore.Contains(hwnd) || !Native.IsWindowVisible(hwnd) || Native.IsCloaked(hwnd)) continue;
            if (Native.GetWindowProcessId(hwnd) == ownPid || Native.GetClassName(hwnd) == "tooltips_class32") continue;
            var bounds = Native.GetVisibleWindowBounds(hwnd);
            if (bounds.Width <= 0 || bounds.Height <= 0) continue;
            if (_services.Session.TryGetWindowInfo(hwnd) is { } info) opened.Add(info);
        }
        return opened;
    }
}
