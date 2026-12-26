namespace PlaywrightWindows.Mcp.Core;

/// <summary>
/// Top-level windows by Win32 alone: resolves window specs to live windows and hands out stable <c>wN</c> handles (one
/// per HWND). No UI Automation, so every host shares it: the MCP server's <c>SessionManager</c> extends it with the UI
/// Automation side, the game driver uses it as it is.
/// </summary>
public class WindowDirectory
{
    private readonly Dictionary<IntPtr, string> _handlesByHwnd = new();
    private readonly Dictionary<string, IntPtr> _hwndsByHandle = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _lock = new();
    private int _windowCounter;

    // ----- handles -----

    public string HandleFor(IntPtr hwnd)
    {
        lock (_lock)
        {
            if (_handlesByHwnd.TryGetValue(hwnd, out var existing)) return existing;
            var handle = $"w{++_windowCounter}";
            _handlesByHwnd[hwnd] = handle;
            _hwndsByHandle[handle] = hwnd;
            return handle;
        }
    }

    public IntPtr? HwndForHandle(string handle)
    {
        lock (_lock)
        {
            return _hwndsByHandle.TryGetValue(handle, out var h) ? h : null;
        }
    }

    // ----- window info -----

    public WindowInfo? TryGetWindowInfo(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero || !Native.IsWindow(hwnd)) return null;
        var pid = Native.GetWindowProcessId(hwnd);
        // Packaged apps: the frame belongs to ApplicationFrameHost.exe, the app owns the CoreWindow child.
        var hosted = Native.GetHostedAppProcessId(hwnd);
        if (hosted != 0) pid = hosted;
        var exe = Native.GetProcessImagePath(pid);
        var className = Native.GetClassName(hwnd);
        var title = Native.GetWindowText(hwnd);
        if (string.IsNullOrWhiteSpace(title))
        {
            title = ShellSurfaceTitle(className) ?? title;
        }
        var bounds = Native.GetVisibleWindowBounds(hwnd);
        var monitor = Monitors.ForWindow(hwnd);
        return new WindowInfo(
            HandleFor(hwnd),
            hwnd,
            title,
            pid,
            exe != null ? Path.GetFileName(exe) : Native.GetProcessExeName(pid),
            exe,
            bounds,
            monitor?.Id ?? 0,
            Native.IsIconic(hwnd),
            Native.GetForegroundWindow() == hwnd,
            className);
    }

    public WindowInfo GetWindowInfo(IntPtr hwnd)
        => TryGetWindowInfo(hwnd) ?? throw new ToolException("window_not_found", $"Window 0x{hwnd.ToInt64():X} no longer exists.",
            "Call windows_list_windows and pick a current window.");

    public WindowInfo? ForegroundWindow()
    {
        var fg = Native.GetForegroundWindow();
        return fg == IntPtr.Zero ? null : TryGetWindowInfo(fg);
    }

    /// <summary>
    /// Untitled tool windows that still carry UI an agent needs: open popup menus that no application window
    /// owns (classic context menus, tray-icon menus) and the taskbar. Null for every other class.
    /// </summary>
    public static string? ShellSurfaceTitle(string? className) => className switch
    {
        "#32768" => "(popup menu)",
        "Shell_TrayWnd" or "Shell_SecondaryTrayWnd" => "(taskbar)",
        _ => null
    };

    /// <summary>
    /// Enumerates top-level windows front to back: visible, not cloaked, titled, and not tool windows —
    /// except the shell surfaces named by <see cref="ShellSurfaceTitle"/>.
    /// </summary>
    public List<WindowInfo> ListTopLevelWindows(bool includeMinimized = true, bool includeUntitled = false)
    {
        var shell = Native.GetShellWindow();
        var result = new List<WindowInfo>();
        foreach (var hwnd in Native.TopLevelWindows())
        {
            if (hwnd == shell || !Native.IsWindowVisible(hwnd) || Native.IsCloaked(hwnd)) continue;
            // Owned windows stay: dialogs (Save As, message boxes) are owned by their main window.
            var ex = Native.GetWindowLongPtr(hwnd, Native.GWL_EXSTYLE).ToInt64();
            if ((ex & Native.WS_EX_TOOLWINDOW) != 0 && ShellSurfaceTitle(Native.GetClassName(hwnd)) == null) continue;
            var minimized = Native.IsIconic(hwnd);
            if (minimized && !includeMinimized) continue;
            var info = TryGetWindowInfo(hwnd);
            if (info == null) continue;
            if (!includeUntitled && string.IsNullOrWhiteSpace(info.Title)) continue;
            if (!minimized && (info.Bounds.Width <= 0 || info.Bounds.Height <= 0)) continue;
            result.Add(info);
        }
        return result;
    }

    /// <summary>
    /// Resolves a window spec: null/empty = foreground window; "wN" = handle; integer = HWND; "pid:N";
    /// otherwise case-insensitive title substring, then process name (with or without .exe).
    /// </summary>
    public WindowInfo ResolveWindow(string? spec)
    {
        if (string.IsNullOrWhiteSpace(spec))
        {
            return ForegroundWindow() ?? throw new ToolException("window_not_found", "No foreground window.",
                "Call windows_list_windows and pass window=<handle> explicitly.");
        }

        spec = spec.Trim();
        if (spec.StartsWith("w", StringComparison.OrdinalIgnoreCase) && spec.Length > 1 && spec[1..].All(char.IsDigit))
        {
            var hwnd = HwndForHandle(spec.ToLowerInvariant());
            if (hwnd == null)
            {
                throw new ToolException("window_not_found", $"Unknown window handle {spec}.",
                    "Call windows_list_windows to get current handles.");
            }
            return TryGetWindowInfo(hwnd.Value) ?? throw new ToolException("window_not_found", $"Window {spec} was closed.",
                "Call windows_list_windows and pick a current window.");
        }

        if (long.TryParse(spec, out var raw) && raw > 0)
        {
            var info = TryGetWindowInfo(new IntPtr(raw));
            if (info != null) return info;
        }

        if (spec.StartsWith("pid:", StringComparison.OrdinalIgnoreCase) && uint.TryParse(spec[4..], out var pid))
        {
            // Shell surfaces are topmost, so they enumerate first; an application window wins when one exists.
            var byPid = ListTopLevelWindows().Where(w => w.Pid == pid)
                .OrderBy(w => ShellSurfaceTitle(w.ClassName) != null).FirstOrDefault();
            if (byPid != null) return byPid;
            throw new ToolException("window_not_found", $"No top-level window for pid {pid}.",
                "Call windows_list_windows to see available windows.");
        }

        var windows = ListTopLevelWindows();
        var byTitle = windows.Where(w => w.Title.Contains(spec, StringComparison.OrdinalIgnoreCase)).ToList();
        if (byTitle.Count == 1) return byTitle[0];
        if (byTitle.Count > 1)
        {
            // Prefer the exact title, then the frontmost match.
            return byTitle.FirstOrDefault(w => string.Equals(w.Title, spec, StringComparison.OrdinalIgnoreCase)) ?? byTitle[0];
        }

        var exe = spec.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? spec : spec + ".exe";
        var byProcess = windows.Where(w => string.Equals(w.ProcessName, exe, StringComparison.OrdinalIgnoreCase))
            .OrderBy(w => ShellSurfaceTitle(w.ClassName) != null).ToList();
        if (byProcess.Count > 0) return byProcess[0];

        throw new ToolException("window_not_found", $"No window matches '{spec}'.",
            "Call windows_list_windows and use one of the listed handles, titles or process names.");
    }
}
