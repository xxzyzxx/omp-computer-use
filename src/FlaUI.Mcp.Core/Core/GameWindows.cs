namespace PlaywrightWindows.Mcp.Core;

/// <summary>
/// The game windows open now, by the user's <c>gameProfiles</c>: which windows match, which windows of a profiled process
/// fail a title or class constraint (diagnostics only), how they are described in results, and the one way a window spec
/// becomes a game window (the server's game tools and the game driver both resolve through <see cref="Resolve"/>).
/// </summary>
public static class GameWindows
{
    /// <summary>Open game windows, front to back, with the profile each one matched.</summary>
    public static List<(WindowInfo Window, GameProfile Profile)> Open(ServerConfig config, WindowDirectory windows)
    {
        var result = new List<(WindowInfo, GameProfile)>();
        if (config.GameProfiles.Count == 0) return result;
        foreach (var window in windows.ListTopLevelWindows())
        {
            var profile = config.MatchGame(window);
            if (profile != null) result.Add((window, profile));
        }
        return result;
    }

    public const string FixProfile =
        "If one of these is the game, do NOT drive it with windows_click/windows_key: fix gameProfiles in config.json " +
        "(set windowClass/title to match the actual values shown, or add a profile for them), restart the MCP server " +
        "(config is read at startup only), then call windows_game_status again. If none is the game, ignore them.";

    /// <summary>
    /// Open windows of a profiled process that no profile accepts, with the constraints that failed.
    /// Informational only: nothing here is a game window, so game input and game capture still refuse them.
    /// </summary>
    public static List<object> Candidates(ServerConfig config, WindowDirectory windows)
    {
        var result = new List<object>();
        if (config.GameProfiles.Count == 0) return result;
        foreach (var window in windows.ListTopLevelWindows())
        {
            var misses = config.NearMisses(window.ProcessName, window.Title, window.ClassName);
            if (misses.Count > 0) result.Add(DescribeCandidate(window, misses));
        }
        return result;
    }

    public static object DescribeCandidate(WindowInfo window, List<(GameProfile Profile, IReadOnlyList<string> Failed)> misses) => new
    {
        handle = window.Handle,
        title = window.Title,
        process = window.ProcessName,
        pid = window.Pid,
        windowClass = window.ClassName,
        foreground = WindowActivation.IsForeground(window),
        profiles = misses.Select(m => new { profile = m.Profile.DisplayName, failed = m.Failed })
    };

    public static object Describe(WindowInfo window, GameProfile profile)
    {
        var client = GameCapture.ClientRectOnScreen(window.Hwnd);
        return new
        {
            handle = window.Handle,
            title = window.Title,
            process = window.ProcessName,
            pid = window.Pid,
            profile = profile.DisplayName,
            foreground = WindowActivation.IsForeground(window),
            minimized = window.Minimized,
            maximized = Native.IsZoomed(window.Hwnd),
            responding = !Native.IsHungAppWindow(window.Hwnd),
            client = client == null ? null : new { x = client.Value.X, y = client.Value.Y, width = client.Value.Width, height = client.Value.Height },
            capture = profile.Capture
        };
    }

    /// <summary>
    /// The game window a spec names (null or blank: the frontmost open game window) and the profile it matches. Refuses with
    /// game_mode_off (no profiles), no_game_window, game_profile_mismatch (a profiled process whose window fails a
    /// title/class constraint; the candidates are in the payload) or not_game_window.
    /// </summary>
    public static (WindowInfo Window, GameProfile Profile) Resolve(ServerConfig config, WindowDirectory windows, string? spec)
    {
        if (config.GameProfiles.Count == 0)
        {
            throw new ToolException("game_mode_off", "No gameProfiles are configured, so there are no game windows.",
                "Use the normal windows_* tools, or ask the user to add a gameProfiles entry to config.json and reload the MCP server.");
        }

        if (string.IsNullOrWhiteSpace(spec))
        {
            var games = Open(config, windows);
            if (games.Count == 0)
            {
                var candidates = Candidates(config, windows);
                if (candidates.Count > 0)
                {
                    throw new ToolException("game_profile_mismatch",
                        "No window matches a game profile, but a window of a profiled process is open and failed a title/windowClass constraint.",
                        FixProfile)
                    {
                        Payload = new { candidates }
                    };
                }
                throw new ToolException("no_game_window", "No window of any profiled game process is open.",
                    "Start the game with the normal windows_* tools (launcher), wait for its window, then call windows_game_status.");
            }
            return games[0];
        }

        var window = windows.ResolveWindow(spec);
        var profile = config.MatchGame(window);
        if (profile == null)
        {
            var misses = config.NearMisses(window.ProcessName, window.Title, window.ClassName);
            if (misses.Count > 0)
            {
                throw new ToolException("game_profile_mismatch",
                    $"{window.Handle} (\"{window.Title}\", {window.ProcessName}, class {window.ClassName}) belongs to a profiled process but failed a title/windowClass constraint; game input is only sent to game windows.",
                    FixProfile)
                {
                    Payload = new { candidates = new[] { DescribeCandidate(window, misses) } }
                };
            }
            throw new ToolException("not_game_window",
                $"{window.Handle} (\"{window.Title}\", {window.ProcessName}) does not match any gameProfiles entry; game input is only sent to game windows.",
                "Use windows_snapshot / windows_click / windows_key for this window, or call windows_game_status to find the game window.");
        }
        return (window, profile);
    }
}
