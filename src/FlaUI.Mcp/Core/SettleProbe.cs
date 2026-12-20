using System.Drawing;
using System.Runtime.InteropServices;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.AutomationElements.Infrastructure;
using FlaUI.Core.Definitions;
using FlaUI.Core.EventHandlers;

namespace PlaywrightWindows.Mcp.Core;

/// <summary>
/// Watches one window across an action: <see cref="Begin"/> samples it (and the set of top-level windows and
/// the foreground) right before the input, <see cref="WaitAsync"/> samples it about every
/// <see cref="ScreenSettle.SampleMs"/> after the input until it settles or the budget runs out, then reports
/// the change. Samples are the window's own PrintWindow render reduced to a
/// <see cref="ScreenSettle.GridColumns"/> x <see cref="ScreenSettle.GridRows"/> luma grid, so a window covered
/// by another one is still measured and the overlay never shows up in them. Actions settle on these pixels
/// alone (no motion for <see cref="ScreenSettle.QuietMs"/>); windows_wait stable also tracks UI Automation
/// structure changes.
///
/// A probe allocates its pixel buffers once (a <see cref="WindowSampler"/>, the baseline grid and two grids the
/// samples alternate between) and no sample allocates a bitmap or a grid.
/// </summary>
public sealed class SettleProbe : IDisposable
{
    private const int GridCells = ScreenSettle.GridColumns * ScreenSettle.GridRows;

    private readonly Services _services;
    private readonly WindowInfo _window;
    private readonly bool _allowScreenCopy;
    private readonly WindowSampler _sampler;
    private readonly Sample _baseline;
    // A sample is written into the grid that is not the tracker's last one, so the comparison never reads a grid
    // that is being overwritten; the baseline grid is never written after Begin.
    private readonly byte[][] _grids = { new byte[GridCells], new byte[GridCells] };
    private int _nextGrid;
    private readonly HashSet<IntPtr> _windowsBefore;
    private readonly IntPtr _foregroundBefore;
    private Window? _element;
    private StructureChangedEventHandlerBase? _handler;
    private long _structureTick = long.MinValue;

    private readonly record struct Sample(byte[] Grid, Rectangle Physical);

    private SettleProbe(Services services, WindowInfo window, bool allowScreenCopy, WindowSampler sampler, Sample baseline)
    {
        _services = services;
        _window = window;
        _allowScreenCopy = allowScreenCopy;
        _sampler = sampler;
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
        var sampler = new WindowSampler();
        var grid = new byte[GridCells];
        bool sampled;
        Rectangle physical;
        try
        {
            sampled = sampler.TrySample(window, allowScreenCopy, grid, ScreenSettle.GridColumns, ScreenSettle.GridRows, out physical);
        }
        catch (ExternalException)
        {
            // GDI could not render the sample: no baseline, so the caller does not settle.
            sampler.Dispose();
            return null;
        }
        catch
        {
            sampler.Dispose();
            throw;
        }
        if (!sampled)
        {
            sampler.Dispose();
            return null;
        }
        var probe = new SettleProbe(services, window, allowScreenCopy, sampler, new Sample(grid, physical));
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
        _sampler.Dispose();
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

    /// <summary>A sample during the wait, in the grid after the last one; null when none can be taken right now.</summary>
    private Sample? TrySample()
    {
        var grid = _grids[_nextGrid];
        try
        {
            if (!_sampler.TrySample(_window, _allowScreenCopy, grid, ScreenSettle.GridColumns, ScreenSettle.GridRows, out var physical)) return null;
            _nextGrid ^= 1;
            return new Sample(grid, physical);
        }
        catch (ToolException)
        {
            // The screen-copy fallback refused (minimized, no visible bounds).
            return null;
        }
        catch (ExternalException)
        {
            // GDI or the screen copy failed (secure desktop, display change).
            return null;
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
