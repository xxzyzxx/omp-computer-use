using System.Diagnostics;
using System.Drawing;
using FlaUI.Core;
using FlaUI.Core.AutomationElements;
using FlaUI.UIA2;
using FlaUI.UIA3;

namespace PlaywrightWindows.Mcp.Core;

/// <summary>
/// The core's <see cref="WindowDirectory"/> (window specs, stable <c>wN</c> handles) plus what needs UI Automation: picks
/// the UIA flavour per process (UIA3 by default, UIA2 for configured apps), live FlaUI windows, and launching applications.
/// </summary>
public class SessionManager : WindowDirectory, IDisposable
{
    private readonly UIA3Automation _automation;
    private readonly Lazy<UIA2Automation> _uia2;
    private readonly ServerConfig _config;

    public SessionManager(ServerConfig? config = null)
    {
        _config = config ?? new ServerConfig();
        _automation = new UIA3Automation
        {
            ConnectionTimeout = TimeSpan.FromMilliseconds(_config.UiaConnectionTimeoutMs),
            TransactionTimeout = TimeSpan.FromMilliseconds(_config.UiaTransactionTimeoutMs)
        };
        _uia2 = new Lazy<UIA2Automation>(() => new UIA2Automation());
    }

    public UIA3Automation Automation => _automation;
    public ServerConfig Config => _config;

    /// <summary>UIA flavour for a process (UIA2 only when configured for that exe).</summary>
    public AutomationBase AutomationFor(string? processName)
        => _config.IsUia2App(processName) ? _uia2.Value : _automation;

    public AutomationBase AutomationFor(WindowInfo window) => AutomationFor(window.ProcessName);

    public string RegisterWindow(Window window)
    {
        var hwnd = HwndOf(window);
        return HandleFor(hwnd);
    }

    /// <summary>Live FlaUI window for a resolved window (UIA2 or UIA3 per process).</summary>
    public Window GetWindow(WindowInfo info)
    {
        var element = AutomationFor(info).FromHandle(info.Hwnd);
        return element.AsWindow();
    }

    /// <summary>Compatibility helper for callers that only have a handle string.</summary>
    public Window? GetWindow(string handle)
    {
        var hwnd = HwndForHandle(handle);
        if (hwnd == null || !Native.IsWindow(hwnd.Value)) return null;
        var info = TryGetWindowInfo(hwnd.Value);
        return info == null ? null : GetWindow(info);
    }

    /// <summary>Top-level HWND that hosts an element (GA_ROOT of its native handle), or zero.</summary>
    public static IntPtr RootHwndOf(AutomationElement element)
    {
        try
        {
            if (element.Properties.NativeWindowHandle.TryGetValue(out var h) && h != IntPtr.Zero)
            {
                var root = Native.GetAncestor(h, Native.GA_ROOT);
                return root == IntPtr.Zero ? h : root;
            }
        }
        catch
        {
            // Fall through to the parent walk.
        }

        try
        {
            var current = element;
            for (var i = 0; i < 64 && current != null; i++)
            {
                if (current.Properties.NativeWindowHandle.TryGetValue(out var h) && h != IntPtr.Zero)
                {
                    var root = Native.GetAncestor(h, Native.GA_ROOT);
                    return root == IntPtr.Zero ? h : root;
                }
                current = current.Parent;
            }
        }
        catch
        {
            // Element vanished mid-walk.
        }
        return IntPtr.Zero;
    }

    public static IntPtr HwndOf(Window window)
    {
        if (window.Properties.NativeWindowHandle.TryGetValue(out var h)) return h;
        return RootHwndOf(window);
    }

    // ----- launching -----

    public sealed record LaunchResult(WindowInfo Window, bool NewWindow);

    /// <summary>
    /// Launches an application by path, name (resolved through the shell), protocol (<c>ms-settings:</c>) or AUMID
    /// (contains '!'), then waits for a new top-level window owned by the process or appearing after launch.
    /// Single-instance apps and protocol handlers that only activate an existing window return that window with
    /// <see cref="LaunchResult.NewWindow"/> false.
    /// </summary>
    public LaunchResult LaunchApp(string app, string[]? args = null, int timeoutMs = 15000)
    {
        var before = ListTopLevelWindows().Select(w => w.Hwnd).ToHashSet();
        var foregroundBefore = Native.GetForegroundWindow();
        var isAumid = app.Contains('!') && !File.Exists(app);
        var psi = isAumid
            ? new ProcessStartInfo { FileName = "explorer.exe", Arguments = "shell:AppsFolder\\" + app, UseShellExecute = true }
            : new ProcessStartInfo
            {
                FileName = app,
                Arguments = args != null ? string.Join(" ", args.Select(QuoteArg)) : "",
                UseShellExecute = true
            };

        Process? process;
        try
        {
            process = Process.Start(psi);
        }
        catch (Exception first)
        {
            // Shell/protocol activation fails transiently while a previous instance of the app is shutting down.
            Thread.Sleep(750);
            try
            {
                process = Process.Start(psi);
            }
            catch (Exception ex)
            {
                throw new ToolException("launch_failed", $"Failed to start {app}: {ex.Message} (first attempt: {first.Message})",
                    "Check the path/name; for Store apps pass the AUMID (e.g. Microsoft.WindowsCalculator_8wekyb3d8bbwe!App).");
            }
        }

        var launchedPid = process != null && !isAumid ? (uint)process.Id : 0u;
        var sw = Stopwatch.StartNew();
        var appName = Path.GetFileNameWithoutExtension(app);
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            var windows = ListTopLevelWindows(includeMinimized: false);
            var byPid = launchedPid != 0 ? windows.FirstOrDefault(w => w.Pid == launchedPid) : null;
            if (byPid != null) return new LaunchResult(byPid, true);

            var fresh = windows.Where(w => !before.Contains(w.Hwnd)).ToList();
            if (fresh.Count > 0)
            {
                var named = fresh.FirstOrDefault(w =>
                    (w.ProcessName != null && w.ProcessName.Contains(appName, StringComparison.OrdinalIgnoreCase)) ||
                    w.Title.Contains(appName, StringComparison.OrdinalIgnoreCase));
                if (named != null) return new LaunchResult(named, true);
                if (sw.ElapsedMilliseconds > 1500) return new LaunchResult(fresh[0], true);
            }

            // Single-instance apps and protocol launches (ms-settings:, mailto:) activate an existing window
            // instead of creating one: after a grace period the foreground window of another process is the result.
            if (sw.ElapsedMilliseconds > 1500)
            {
                var fg = Native.GetForegroundWindow();
                var isProtocol = !isAumid && app.IndexOf(':') > 1 && !File.Exists(app) && !app.Contains('\\') && !app.Contains('/');
                if (fg != IntPtr.Zero && (fg != foregroundBefore || isProtocol))
                {
                    var activated = TryGetWindowInfo(fg);
                    if (activated != null && !activated.Minimized && activated.Pid != (uint)Environment.ProcessId)
                    {
                        return new LaunchResult(activated, false);
                    }
                }
            }
            Thread.Sleep(150);
        }

        throw new ToolException("launch_timeout", $"Started {app} but no new window appeared within {timeoutMs}ms.",
            "Call windows_list_windows; the app may already be running (reuse its window) or still starting (call windows_wait with title).");
    }

    private static string QuoteArg(string a) => a.Contains(' ') && !a.StartsWith('"') ? $"\"{a}\"" : a;

    public void Dispose()
    {
        if (_uia2.IsValueCreated)
        {
            _uia2.Value.Dispose();
        }
        _automation.Dispose();
    }
}
