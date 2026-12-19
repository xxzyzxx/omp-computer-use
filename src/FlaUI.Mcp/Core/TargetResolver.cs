using System.Drawing;
using System.Text.Json;
using FlaUI.Core.AutomationElements;
using PlaywrightWindows.Mcp.Safety;

namespace PlaywrightWindows.Mcp.Core;

/// <summary>
/// A click/type/scroll target resolved from <c>ref</c>, <c>mark</c> or image coordinates. All points are
/// physical pixels. Element targets get their point lazily (clickable point / live bounds centre) because
/// pattern-based actions may not need one.
/// </summary>
public sealed record ResolvedTarget(
    ResolvedElement? Element,
    Point? Physical,
    WindowInfo Window,
    string TargetDescription,
    ImageFrame? Frame);

/// <summary>
/// Shared target resolution for every action tool, in priority order: <c>ref</c> → <c>mark</c> →
/// <c>x,y</c> (interpreted against <see cref="FrameStore.Require"/>'s frame, default the latest image).
///
/// Coordinates are only as good as the image they came from, so x,y targets pass a freshness gate
/// (<c>stale_image</c>): the user must not have used the mouse or keyboard since the frame was captured, a
/// captured window must still be where it was, and a recapture must still look the same at the target.
/// Refs and marks resolve to live elements and need none of this; game windows are exempt.
/// </summary>
public static class TargetResolver
{
    /// <summary>Mean thumbnail difference (0-255) over the whole frame from which it counts as changed.</summary>
    public const double GlobalChangeLimit = 12;

    /// <summary>Mean difference over the 3x3 cells around the target from which it counts as changed.</summary>
    public const double NeighborhoodChangeLimit = 24;

    /// <summary>Difference of the target's own cell from which it counts as changed.</summary>
    public const int CellChangeLimit = 80;

    /// <summary>Resolves ref/mark to a live element; null when neither argument is present. Both given → bad_request.</summary>
    public static ResolvedElement? ResolveRefMark(ElementRegistry elements, JsonElement? args)
    {
        var refId = OptString(args, "ref");
        var mark = OptInt(args, "mark");
        if (refId != null && mark != null)
        {
            throw new ToolException("bad_request", "Pass either ref or mark, not both.",
                "Use the ref from windows_snapshot, or the mark number from the latest set-of-marks screenshot.");
        }
        if (refId != null)
        {
            return elements.Resolve(refId);
        }
        if (mark != null)
        {
            return elements.Resolve(elements.ResolveMark(mark.Value));
        }
        return null;
    }

    /// <summary>Full resolution for actions: element, point (when one exists) and the hosting window. Throws when no target is given.</summary>
    public static ResolvedTarget Resolve(Services services, JsonElement? args)
    {
        var target = ResolveOptional(services, args);
        if (target == null)
        {
            throw new ToolException("bad_request", "Provide ref, mark or x,y.",
                "Use a ref from windows_snapshot, a mark number from the latest set-of-marks screenshot, " +
                "or x,y in the pixels of a recent screenshot/zoom (optionally with image_id).");
        }
        return target;
    }

    /// <summary>Resolution that tolerates a missing target (tools where ref/mark/x,y are all optional); null when none given.</summary>
    public static ResolvedTarget? ResolveOptional(Services services, JsonElement? args)
    {
        var element = ResolveRefMark(services.Elements, args);
        if (element != null)
        {
            var window = services.WindowOf(element.Meta);
            return new ResolvedTarget(element, null, window, Describe(element.Meta), null);
        }

        var x = OptDouble(args, "x");
        var y = OptDouble(args, "y");
        if (x == null || y == null)
        {
            return null;
        }

        var (physical, frame) = ResolveImagePoint(services.Frames, OptString(args, "image_id"), x.Value, y.Value);
        var targetWindow = CapturedWindow(services, frame) ?? WindowAt(services, physical);
        if (!IsGame(services, frame, targetWindow))
        {
            EnsureNoUserInputSince(frame, services.State);
        }
        var description = $"x,y ({x:0.#},{y:0.#} in image {frame.Id} → physical ({physical.X},{physical.Y}))";
        return new ResolvedTarget(null, physical, targetWindow, description, frame);
    }

    /// <summary>
    /// Maps image coordinates to physical screen coordinates through the referenced frame and validates that
    /// the point lies inside the image. With <paramref name="state"/>, a frame older than the user's last
    /// input is refused as <c>stale_image</c> (game frames excepted).
    /// </summary>
    public static (Point physical, ImageFrame frame) ResolveImagePoint(FrameStore frames, string? imageId, double x, double y, SafetyState? state = null)
    {
        var frame = frames.Require(imageId);
        if (!frame.ContainsImagePoint(x, y))
        {
            throw new ToolException("bad_coordinates",
                $"x,y ({x:0.#},{y:0.#}) is outside image {frame.Id} ({frame.Width}x{frame.Height} px).",
                "Take a fresh windows_screenshot and use coordinates inside it, or pass the image_id the coordinates came from.");
        }
        if (state != null && !frame.Game)
        {
            EnsureNoUserInputSince(frame, state);
        }
        return (frame.ToPhysical(x, y), frame);
    }

    /// <summary>
    /// The freshness gate for pointer actions on x,y targets, run right before input goes out (after any wait
    /// for the user to go idle): frame age against the user-input clock, the captured window's rectangle, then
    /// a recapture of the frame's scope compared cell by cell. One recapture per frame covers every target on
    /// it, so a drag checks both of its endpoints. Ref and mark targets pass through untouched.
    /// </summary>
    public static void EnsureFresh(Services services, params ResolvedTarget[] targets)
    {
        foreach (var group in targets
                     .Where(t => t.Frame != null && t.Physical != null && !IsGame(services, t.Frame, t.Window))
                     .GroupBy(t => t.Frame!.Id))
        {
            var frame = group.First().Frame!;
            EnsureNoUserInputSince(frame, services.State);
            var window = EnsureWindowUnmoved(services, frame);
            if (frame.Thumbnail == null) continue;
            var now = Recapture(frame, window);
            var reason = PixelChange(frame.Thumbnail, now, frame.SourcePhysical, group.Select(t => t.Physical!.Value));
            if (reason != null)
            {
                throw Stale(frame, "pixels_changed", $"the screen no longer matches it ({reason})");
            }
        }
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

    private static void EnsureNoUserInputSince(ImageFrame frame, SafetyState state)
    {
        if (!state.Config.StaleImageOnUserInput) return;
        var last = state.LastUserInputTick;
        if (!UserInputSince(frame.CreatedTick, last)) return;
        throw Stale(frame, "user_input",
            $"the user used the {state.LastUserInputKind ?? "mouse or keyboard"} {(last - frame.CreatedTick) / 1000.0:0.#} s after it was captured");
    }

    /// <summary>For a window frame: the window, still at the rectangle it had when captured. Null for screen frames.</summary>
    private static WindowInfo? EnsureWindowUnmoved(Services services, ImageFrame frame)
    {
        if (string.IsNullOrEmpty(frame.WindowHandle)) return null;
        var hwnd = services.Session.HwndForHandle(frame.WindowHandle);
        var window = hwnd is { } h && Native.IsWindow(h) ? services.Session.TryGetWindowInfo(h) : null;
        if (window == null)
        {
            throw Stale(frame, "window_closed", $"window {frame.WindowHandle} no longer exists");
        }
        if (frame.WindowRect is { } then && WindowRect(window.Hwnd) is { } now && now != then)
        {
            throw Stale(frame, "window_moved",
                $"window {frame.WindowHandle} moved or was resized since it was captured ({then.X},{then.Y} {then.Width}x{then.Height} -> {now.X},{now.Y} {now.Width}x{now.Height})");
        }
        return window;
    }

    /// <summary>The frame's scope captured again the way it was captured the first time, as a thumbnail.</summary>
    private static byte[] Recapture(ImageFrame frame, WindowInfo? window)
    {
        try
        {
            if (window == null)
            {
                var screen = ScreenCapture.Region(frame.SourcePhysical);
                using (screen.Bitmap) return ImageOps.Thumbnail(screen.Bitmap);
            }
            var whole = ScreenCapture.Window(window);
            using (whole.Bitmap)
            {
                if (whole.Physical == frame.SourcePhysical) return ImageOps.Thumbnail(whole.Bitmap);
                if (frame.Kind != "zoom")
                {
                    throw Stale(frame, "window_moved", $"window {frame.WindowHandle} no longer covers the captured area");
                }
                var crop = ScreenCapture.Crop(whole, frame.SourcePhysical);
                using (crop.Bitmap)
                {
                    if (crop.Physical != frame.SourcePhysical)
                    {
                        throw Stale(frame, "window_moved", $"window {frame.WindowHandle} no longer covers the captured area");
                    }
                    return ImageOps.Thumbnail(crop.Bitmap);
                }
            }
        }
        catch (ToolException ex) when (ex.Code != "stale_image")
        {
            throw Stale(frame, "not_capturable", $"its source can no longer be captured ({ex.Message})");
        }
    }

    private static ToolException Stale(ImageFrame frame, string reason, string why) => new("stale_image",
        $"Image {frame.Id} is out of date: {why}. No input was sent.",
        "Take a fresh windows_screenshot and use x,y from that image, or act by ref/mark.")
    {
        Payload = new { image_id = frame.Id, reason }
    };

    private static bool IsGame(Services services, ImageFrame frame, WindowInfo window)
        => frame.Game || services.Config.MatchGame(window) != null;

    /// <summary>
    /// The window an x,y on <paramref name="frame"/> is aimed at when the window drew the frame itself: the
    /// image shows that window even while another one covers it, so the action belongs to it (the pointer
    /// gate then brings it forward and refuses with <c>occluded</c> if the point stays covered) and never to
    /// the window on top. Null for screen copies and when the window is gone.
    /// </summary>
    private static WindowInfo? CapturedWindow(Services services, ImageFrame frame)
    {
        if (!frame.RenderedByWindow || string.IsNullOrEmpty(frame.WindowHandle)) return null;
        return services.Session.HwndForHandle(frame.WindowHandle) is { } hwnd && Native.IsWindow(hwnd)
            ? services.Session.TryGetWindowInfo(hwnd)
            : null;
    }

    /// <summary>GetWindowRect as a rectangle; null when the window is gone.</summary>
    public static Rectangle? WindowRect(IntPtr hwnd)
        => Native.GetWindowRect(hwnd, out var rect) ? rect.ToRectangle() : null;

    /// <summary>The top-level window under a physical point; the desktop shell counts as a window too.</summary>
    public static WindowInfo WindowAt(Services services, Point physical)
    {
        var hwnd = Native.WindowFromPoint(new Native.POINT { X = physical.X, Y = physical.Y });
        var root = hwnd != IntPtr.Zero ? Native.GetAncestor(hwnd, Native.GA_ROOT) : IntPtr.Zero;
        if (root == IntPtr.Zero)
        {
            root = hwnd;
        }
        if (root != IntPtr.Zero)
        {
            var info = services.Session.TryGetWindowInfo(root);
            if (info != null)
            {
                return info;
            }
        }
        throw new ToolException("window_not_found",
            $"No application window found at physical ({physical.X},{physical.Y}).",
            "Take a new windows_screenshot and pick a point inside an application window, or use a ref/mark instead.");
    }

    /// <summary>Clickable point of a resolved element; falls back to the live bounds centre.</summary>
    public static Point PointOfElement(Services services, ResolvedElement element)
    {
        try
        {
            if (element.Element.TryGetClickablePoint(out var clickable))
            {
                return clickable;
            }
        }
        catch
        {
            // Fall through to the bounds centre.
        }
        var meta = services.Elements.RefreshBounds(element);
        if (!meta.Bounds.IsEmpty)
        {
            return meta.Center;
        }
        if (!element.Meta.Bounds.IsEmpty)
        {
            return element.Meta.Center;
        }
        throw new ToolException("bad_coordinates",
            $"Element {element.Meta.Ref} has no clickable point and no bounds.",
            "Call windows_snapshot to get fresh refs, or click by x,y from a screenshot instead.");
    }

    /// <summary>
    /// Best-effort UIA element at a physical point: its role, named as snapshot lines name it, and its name.
    /// Null when nothing answers. Coordinate clicks use it for the risky-click gate and to report what they hit.
    /// </summary>
    public static (string Role, string? Name)? TryElementAtPoint(Services services, WindowInfo window, Point physical)
    {
        try
        {
            var element = services.Session.AutomationFor(window).FromPoint(physical);
            if (element == null) return null;
            return (SnapshotBuilder.RoleName(element.Properties.ControlType.ValueOrDefault), element.Properties.Name.ValueOrDefault);
        }
        catch
        {
            return null;
        }
    }

    public static string Describe(ElementMeta meta) =>
        $"{meta.Ref} ({meta.Role}{(string.IsNullOrEmpty(meta.Name) ? "" : $" \"{Truncate(meta.Name, 64)}\"")})";

    public static string Truncate(string? text, int max) =>
        text == null ? "" : text.Length <= max ? text : text[..max];

    private static string? OptString(JsonElement? args, string name) =>
        args is { ValueKind: JsonValueKind.Object } a && a.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String
            ? p.GetString()
            : null;

    private static int? OptInt(JsonElement? args, string name) =>
        args is { ValueKind: JsonValueKind.Object } a && a.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.Number && p.TryGetInt32(out var i)
            ? i
            : null;

    private static double? OptDouble(JsonElement? args, string name) =>
        args is { ValueKind: JsonValueKind.Object } a && a.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.Number
            ? p.GetDouble()
            : null;
}
