using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace PlaywrightWindows.Mcp.Core;

/// <summary>
/// One entry of <c>gameProfiles</c> in config.json. A top-level window is a "game window" when its process
/// matches <see cref="Process"/> and — when given — its title and window class match the regexes. Only game
/// windows accept <c>windows_game_input</c> and get the game capture (<see cref="GameCapture"/>); every other
/// window keeps the UI Automation path untouched. With no profiles configured the server behaves exactly as before.
/// </summary>
public sealed class GameProfile
{
    /// <summary>Label shown in tool results (e.g. "minecraft").</summary>
    [JsonPropertyName("name")]
    public string Name { get; set; } = "";

    /// <summary>Exe name of the game process, case-insensitive, with or without ".exe" (e.g. "javaw.exe").</summary>
    [JsonPropertyName("process")]
    public string Process { get; set; } = "";

    /// <summary>Optional case-insensitive regex over the window title (e.g. "^Minecraft").</summary>
    [JsonPropertyName("title")]
    public string? Title { get; set; }

    /// <summary>
    /// Optional case-insensitive regex over the Win32 window class, e.g. "^GLFW30$" or "^SDL_app$". The class
    /// depends on the windowing library the game build ships, not on the game: read it from the running window
    /// (windows_game_status lists it for unmatched candidates) instead of assuming one.
    /// </summary>
    [JsonPropertyName("windowClass")]
    public string? WindowClass { get; set; }

    /// <summary>
    /// "wgc" (default): frames of the window from Windows.Graphics.Capture, also while it is covered or borderless
    /// full screen. "screen": copy the client area from the screen while the game is in front. "printwindow": the
    /// ordinary window capture. Unavailable methods fall back in that order (see <see cref="GameCapture"/>).
    /// </summary>
    [JsonPropertyName("capture")]
    public string Capture { get; set; } = GameCapture.WgcProfile;

    /// <summary>Show the "agent is driving" overlay while this game holds the control lock.</summary>
    [JsonPropertyName("overlay")]
    public bool Overlay { get; set; } = true;

    /// <summary>
    /// While a game input sequence runs, ignore mouse *movement* in the user-activity detector: games that grab
    /// the cursor re-centre it constantly, which can look like the user moving the mouse. Real key presses and
    /// mouse buttons still pause the agent, and the kill switch always works.
    /// </summary>
    [JsonPropertyName("ignoreMouseMoveYield")]
    public bool IgnoreMouseMoveYield { get; set; } = true;

    /// <summary>
    /// Game driver only: free text for the local model's system prompt (what the game is, what the keys do). The server
    /// does not read it.
    /// </summary>
    [JsonPropertyName("brief")]
    public string? Brief { get; set; }

    /// <summary>
    /// Game driver only: when set, the local model may use only these key names (as the game input takes them) and the
    /// mouse buttons <c>lmb</c>, <c>rmb</c>, <c>mmb</c>. The driver's own forbidden keys stay forbidden either way.
    /// </summary>
    [JsonPropertyName("allowKeys")]
    public List<string>? AllowKeys { get; set; }

    /// <summary>
    /// Game driver only: lets the local model type text. Off by default: text typed into a game can be a chat message to
    /// other people.
    /// </summary>
    [JsonPropertyName("allowText")]
    public bool AllowText { get; set; }

    private Regex? _title;
    private Regex? _class;
    private bool _compiled;
    private string? _error;

    /// <summary>Null when the profile is usable; otherwise why it can never match.</summary>
    public string? Validate()
    {
        Compile();
        return _error;
    }

    public bool Matches(string? processName, string? title, string? className)
        => MatchFailures(processName, title, className) is { Count: 0 };

    /// <summary>
    /// Why a window of this profile's process is not this profile's game: one entry per failed title/class
    /// constraint, naming the window's actual value. Empty = the window matches. Null = the profile does not
    /// apply at all (other process, or the profile itself is unusable).
    /// </summary>
    public IReadOnlyList<string>? MatchFailures(string? processName, string? title, string? className)
    {
        Compile();
        if (_error != null || !ProcessMatches(processName)) return null;
        var failed = new List<string>();
        if (_title != null && !_title.IsMatch(title ?? ""))
        {
            failed.Add($"title \"{title}\" does not match /{Title}/");
        }
        if (_class != null && !_class.IsMatch(className ?? ""))
        {
            failed.Add($"windowClass \"{className}\" does not match /{WindowClass}/");
        }
        return failed;
    }

    public bool ProcessMatches(string? processName)
    {
        if (string.IsNullOrWhiteSpace(processName) || string.IsNullOrWhiteSpace(Process)) return false;
        return string.Equals(StripExe(processName), StripExe(Process), StringComparison.OrdinalIgnoreCase);
    }

    private static string StripExe(string name)
    {
        name = name.Trim();
        return name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? name[..^4] : name;
    }

    private void Compile()
    {
        if (_compiled) return;
        _compiled = true;
        if (string.IsNullOrWhiteSpace(Process))
        {
            _error = "process is required";
            return;
        }
        if (Capture is not (GameCapture.WgcProfile or GameCapture.ScreenProfile or GameCapture.PrintWindowProfile))
        {
            _error = $"capture must be \"wgc\", \"screen\" or \"printwindow\", got \"{Capture}\"";
            return;
        }
        try
        {
            const RegexOptions options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
            var timeout = TimeSpan.FromMilliseconds(100);
            if (!string.IsNullOrWhiteSpace(Title)) _title = new Regex(Title, options, timeout);
            if (!string.IsNullOrWhiteSpace(WindowClass)) _class = new Regex(WindowClass, options, timeout);
        }
        catch (ArgumentException ex)
        {
            _error = $"bad regex: {ex.Message}";
        }
    }

    public string DisplayName => string.IsNullOrWhiteSpace(Name) ? Process : Name;
}
