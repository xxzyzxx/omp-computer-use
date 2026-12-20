using System.Drawing;

namespace PlaywrightWindows.Mcp.Core;

/// <summary>A top-level window as the model sees it. All coordinates are physical pixels.</summary>
public sealed record WindowInfo(
    string Handle,
    IntPtr Hwnd,
    string Title,
    uint Pid,
    string? ProcessName,
    string? ExePath,
    Rectangle Bounds,
    int MonitorId,
    bool Minimized,
    bool Focused,
    string ClassName)
{
    public object ToJson() => new
    {
        handle = Handle,
        hwnd = Hwnd.ToInt64(),
        title = Title,
        process = ProcessName,
        pid = Pid,
        monitor = MonitorId,
        bounds = new { x = Bounds.X, y = Bounds.Y, width = Bounds.Width, height = Bounds.Height },
        minimized = Minimized,
        focused = Focused
    };
}
