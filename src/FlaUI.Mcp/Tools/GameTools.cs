using System.Diagnostics;
using System.Text.Json;
using PlaywrightWindows.Mcp.Core;

namespace PlaywrightWindows.Mcp.Tools;

/// <summary>
/// Game mode: an alternate control path that only applies to windows matching a <c>gameProfiles</c> entry.
/// Launchers, dialogs and every other application keep the UI Automation tools; once the game window exists
/// the model switches to windows_game_input + windows_screenshot, and back again when the game ends.
/// </summary>
public static class GameTools
{
    public static void Register(ToolRegistry registry, Services services)
    {
        var tracker = new GameProcessTracker();
        registry.RegisterTool(new GameStatusTool(services, tracker));
        registry.RegisterTool(new GameInputTool(services, tracker));
    }

    /// <summary>Open game windows, front to back, with the profile each one matched.</summary>
    internal static List<(WindowInfo Window, GameProfile Profile)> OpenGames(Services s)
    {
        var result = new List<(WindowInfo, GameProfile)>();
        if (s.Config.GameProfiles.Count == 0) return result;
        foreach (var window in s.Session.ListTopLevelWindows())
        {
            var profile = s.Config.MatchGame(window);
            if (profile != null) result.Add((window, profile));
        }
        return result;
    }

    internal const string FixProfile =
        "If one of these is the game, do NOT drive it with windows_click/windows_key: fix gameProfiles in config.json " +
        "(set windowClass/title to match the actual values shown, or add a profile for them), restart the MCP server " +
        "(config is read at startup only), then call windows_game_status again. If none is the game, ignore them.";

    /// <summary>
    /// Open windows of a profiled process that no profile accepts, with the constraints that failed.
    /// Informational only: nothing here is a game window, so game input and game capture still refuse them.
    /// </summary>
    internal static List<object> Candidates(Services s)
    {
        var result = new List<object>();
        if (s.Config.GameProfiles.Count == 0) return result;
        foreach (var window in s.Session.ListTopLevelWindows())
        {
            var misses = s.Config.NearMisses(window.ProcessName, window.Title, window.ClassName);
            if (misses.Count > 0) result.Add(DescribeCandidate(window, misses));
        }
        return result;
    }

    internal static object DescribeCandidate(WindowInfo window, List<(GameProfile Profile, IReadOnlyList<string> Failed)> misses) => new
    {
        handle = window.Handle,
        title = window.Title,
        process = window.ProcessName,
        pid = window.Pid,
        windowClass = window.ClassName,
        foreground = WindowActivation.IsForeground(window),
        profiles = misses.Select(m => new { profile = m.Profile.DisplayName, failed = m.Failed })
    };

    internal static object Describe(WindowInfo window, GameProfile profile)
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
}

/// <summary>
/// windows_game_status: which game windows are open, whether they respond, and how previously seen game
/// processes ended (exit code). Ungated like windows_list_windows — it is how the model decides which
/// control path applies right now.
/// </summary>
public sealed class GameStatusTool : ToolBase
{
    private readonly Services _s;
    private readonly GameProcessTracker _tracker;

    public GameStatusTool(Services services, GameProcessTracker tracker)
    {
        _s = services;
        _tracker = tracker;
    }

    public override string Name => "windows_game_status";
    public override ToolKind Kind => ToolKind.Control;

    public override string Description =>
        "Game mode status. Call it after launching a game and before any gameplay input. games lists open game " +
        "windows (windows matching a gameProfiles entry in config.json): handle, pid, foreground, maximized, " +
        "responding (false = hung), client size. mode is \"game\" when a game window is in front (use " +
        "windows_game_input + windows_screenshot) and \"desktop\" otherwise. detection is \"matched\", \"none\" (no " +
        "window of any profiled process is open) or \"candidate_unmatched\": candidates lists open windows whose " +
        "process matches a profile but whose title/windowClass constraint failed, with the actual Win32 windowClass " +
        "and the failed conditions — the game is probably running under a profile that does not fit it; fix the " +
        "profile and restart the server rather than playing through desktop input. Candidates are not game windows. " +
        "processes reports every game process seen this session with running and, once it has ended, exitCode. " +
        "held lists keys/buttons the game path is still holding down.";

    public override object InputSchema => new { type = "object", properties = new { } };

    public override McpToolAnnotations? Annotations => new() { ReadOnlyHint = true, DestructiveHint = false };

    public override Task<McpToolResult> ExecuteAsync(JsonElement? arguments, ToolContext ctx)
    {
        var profiles = _s.Config.GameProfiles;
        if (profiles.Count == 0)
        {
            return Task.FromResult(JsonResult(new
            {
                ok = true,
                mode = "desktop",
                configured = false,
                note = "No gameProfiles are configured, so game mode is off. Add an entry to config.json, e.g. " +
                       "{\"name\":\"minecraft\",\"process\":\"javaw.exe\",\"windowClass\":\"^GLFW30$\"} (use the game " +
                       "window's actual Win32 class; it varies by build), then restart the MCP server."
            }));
        }

        var games = GameTools.OpenGames(_s);
        foreach (var (window, profile) in games)
        {
            _tracker.Observe(window, profile);
        }
        var candidates = GameTools.Candidates(_s);
        var front = games.FirstOrDefault(g => WindowActivation.IsForeground(g.Window));
        var (keys, buttons) = GameInput.Held();
        var mode = front.Window != null ? "game" : "desktop";
        var detection = games.Count > 0 ? "matched" : candidates.Count > 0 ? "candidate_unmatched" : "none";
        var next = games.Count == 0
            ? candidates.Count > 0
                ? "No window matches a game profile, but candidates lists open windows of a profiled process that failed a title/windowClass constraint. " + GameTools.FixProfile
                : "No window of any profiled game process is open: use the normal windows_* tools (launcher, files), then call windows_game_status again."
            : front.Window != null
                ? "A game window is in front: drive it with windows_game_input and look with windows_screenshot window=<handle>."
                : "A game window exists but is not in front: windows_focus it (state=\"maximized\" to maximize), then use windows_game_input.";

        return Task.FromResult(JsonResult(new
        {
            ok = true,
            mode,
            detection,
            configured = true,
            profiles = profiles.Select(p => new { name = p.DisplayName, process = p.Process, title = p.Title, windowClass = p.WindowClass, usable = p.Validate() == null }),
            games = games.Select(g => GameTools.Describe(g.Window, g.Profile)),
            candidates,
            processes = _tracker.Report(),
            held = new { keys, buttons },
            next
        }));
    }
}

/// <summary>
/// windows_game_input: a timed sequence of hardware-level input events (scan-code keys, relative mouse
/// motion, buttons, wheel, Unicode text) sent to a game window. Refuses any window that is not a game window,
/// so it can never replace the UIA path for ordinary applications. Uses the same gates as every other action:
/// control grant, user-idle wait, foreground check before every event, kill switch, held-input cleanup.
/// </summary>
public sealed class GameInputTool : ToolBase
{
    private readonly Services _s;
    private readonly GameProcessTracker _tracker;

    public GameInputTool(Services services, GameProcessTracker tracker)
    {
        _s = services;
        _tracker = tracker;
    }

    public override string Name => "windows_game_input";
    public override ToolKind Kind => ToolKind.Action;
    public override TimeSpan? Timeout => TimeSpan.FromSeconds(50);

    public override string Description =>
        "Game mode input: runs a timed sequence of hardware-level events against a GAME window (one matching " +
        "gameProfiles in config.json; any other window is refused with not_game_window — use windows_click/" +
        "windows_key there). events is an array of {\"do\": ...}: key_down / key_up {key}; key {key, hold_ms=50} " +
        "(tap); mouse_move {dx, dy, ms=0} (RELATIVE mouse counts — turns a mouse-look camera; +dx right, +dy down); " +
        "mouse_to {x, y, image_id?, max_frame_age_ms?, verify?} (absolute, pixels of image_id, default the latest " +
        "image — for menus and inventories where the cursor is visible; pass image_id whenever more than one frame may " +
        "have been produced since you looked). mouse_to is bound to that frame: the pixel is placed in the game's client " +
        "area as the frame showed it, wherever the window is now, and refused with stale_image (data.reason) when the " +
        "frame is not a recent image of this game (unknown_frame), the client area changed size (window_resized), it is " +
        "older than max_frame_age_ms (frame_too_old) or, with verify=\"patch\", the picture around the target changed " +
        "since (pixels_changed_at_target; for menu and inventory clicks, not a moving scene, where it refuses everything; " +
        "the default \"geometry\" checks only the first two). A refusal stops the sequence there, releases what it " +
        "holds and reports executed. max_frame_age_ms and verify can also be given once for the whole sequence. The " +
        "result's bound lists, per mouse_to, the frame it used and its age_ms. button_down / button_up {button}; click {button=left, hold_ms=50}; scroll " +
        "{amount} (wheel notches, + = up); text {text} (types into a focused in-game text box); wait {ms}; " +
        "wait_change {timeout_ms, region?, min_change=0.02, since?} (until the picture, or region {x,y,width,height} in " +
        "pixels of image_id, differs in at least min_change of its grid cells from the frame when the wait starts, or " +
        "from image since); wait_still {timeout_ms, quiet_ms=200, region?, tolerance=0.005} (until no more than " +
        "tolerance of the cells change between samples for quiet_ms). Prefer these to a blind wait: they return as " +
        "soon as the screen answers. A wait that times out does not stop the sequence; the result lists every wait " +
        "with satisfied, waited_ms and its last ratio. In an animated 3D scene wait_change is satisfied at once and " +
        "wait_still never, unless region covers a HUD element or menu panel or tolerance is raised. Buttons " +
        "and the wheel act at the cursor: they are refused (cursor_outside_game) while it is not over the game " +
        "window, so mouse_to first when the game does not hold the cursor itself. Keys " +
        "are physical positions: a-z, 0-9, f1-f12, space, enter, esc, tab, shift, ctrl, alt, arrows, numpad0-9. " +
        "Up to 200 events / 30 s per call. Everything still held at the end is released unless keep_held=true " +
        "(then it stays down across calls, at most 60 s and only while the game stays in front). release_all=true " +
        "releases held input and does nothing else. screenshot=true appends a screenshot of the game: the first frame " +
        "captured after the sequence, or the newest when none comes within 250 ms (a static screen); its frame block " +
        "gives age_ms and which case applied. format picks its encoding (JPEG by default). If the game window " +
        "disappears mid-sequence the result has status game_exited — call windows_game_status for the exit code. " +
        "STATE instead of events (exactly one of them): state {keys: [...], buttons: [...], tap: [key names or " +
        "{\"button\": ...}], look: {dx, dy, ms=100}, ttl_ms=1000} says what should be held from now on and returns at " +
        "once: it presses what is missing, releases what is no longer listed (whatever held it), taps once (50 ms) " +
        "without holding, starts look spread over ms, and arms a dead-man limit: if no new state arrives within ttl_ms " +
        "(100..10000) everything is released and look stops. Send the next state before ttl_ms runs out to keep " +
        "holding (a game loop: state + screenshot=true, look at the frame, next state); each state replaces the " +
        "previous one completely, {} releases everything. The result lists held, pressed, released, tapped, " +
        "look_dropped (what a replaced look had not sent yet) and expires_in_ms. An events call starts from what a " +
        "state holds and ends its limit: it releases everything at its end, or with keep_held keeps it under the " +
        "state's ttl_ms again. The game losing the foreground, the kill switch, release_all, a cancelled call and " +
        "user activity seen by a state call release everything a state holds.";

    public override object InputSchema => new
    {
        type = "object",
        properties = new
        {
            window = new { type = "string", description = "Game window: handle (\"w3\"), pid:N, title substring or process name. Default: the frontmost open game window." },
            state = new
            {
                type = "object",
                description = "Instead of events: what should be held from now on, applied at once (replaces the previous state completely; {} releases everything).",
                properties = new
                {
                    keys = new { type = "array", items = new { type = "string" }, description = "Keys to hold (physical names)" },
                    buttons = new { type = "array", items = new { type = "string", @enum = new[] { "left", "right", "middle" } }, description = "Mouse buttons to hold" },
                    tap = new
                    {
                        type = "array",
                        description = "Keys (names) or buttons ({\"button\": \"left\"}) to press once for 50 ms without holding them",
                        items = new { }
                    },
                    look = new
                    {
                        type = "object",
                        description = "Relative mouse movement started now, spread over ms (replaces a look still running)",
                        properties = new { dx = new { type = "integer" }, dy = new { type = "integer" }, ms = new { type = "integer", description = "default 100" } }
                    },
                    ttl_ms = new { type = "integer", description = "Dead-man limit: everything is released unless another state arrives within this (100..10000, default 1000)" }
                }
            },
            events = new
            {
                type = "array",
                description = "Sequence of input events, run in order with their own timing.",
                items = new
                {
                    type = "object",
                    properties = new
                    {
                        @do = new { type = "string", @enum = new[] { "key_down", "key_up", "key", "mouse_move", "mouse_to", "button_down", "button_up", "click", "scroll", "text", "wait", "wait_change", "wait_still" } },
                        key = new { type = "string", description = "Physical key name, e.g. w, space, esc, shift, f3, up" },
                        button = new { type = "string", @enum = new[] { "left", "right", "middle" } },
                        dx = new { type = "integer", description = "mouse_move: relative counts, + = right" },
                        dy = new { type = "integer", description = "mouse_move: relative counts, + = down" },
                        x = new { type = "number", description = "mouse_to: image pixel x" },
                        y = new { type = "number", description = "mouse_to: image pixel y" },
                        max_frame_age_ms = new { type = "integer", description = "mouse_to: refuse the frame (stale_image frame_too_old) when it is older than this" },
                        verify = new { type = "string", @enum = new[] { GameSequence.VerifyGeometry, GameSequence.VerifyPatch }, description = "mouse_to: \"patch\" also refuses when the picture around the target changed since the frame (menus, inventories); default \"geometry\"" },
                        image_id = new { type = "string", description = "mouse_to: frame the x,y refer to; wait_change/wait_still: frame the region refers to (default latest image)" },
                        ms = new { type = "integer", description = "wait: delay; mouse_move: spread the motion over this long" },
                        hold_ms = new { type = "integer", description = "key/click: how long it is held (default 50)" },
                        amount = new { type = "integer", description = "scroll: wheel notches, + = up" },
                        text = new { type = "string", description = "text: characters to type" },
                        timeout_ms = new { type = "integer", description = "wait_change/wait_still: longest wait (1..10000); running out does not stop the sequence" },
                        region = new
                        {
                            type = "object",
                            description = "wait_change/wait_still: where to look, in pixels of image_id (default the whole picture)",
                            properties = new { x = new { type = "number" }, y = new { type = "number" }, width = new { type = "number" }, height = new { type = "number" } },
                            required = new[] { "x", "y", "width", "height" }
                        },
                        min_change = new { type = "number", description = "wait_change: share of the region's grid cells that must differ (default 0.02)" },
                        since = new { type = "string", description = "wait_change: image_id of an earlier screenshot whose picture is the baseline (default: the frame when the wait starts)" },
                        quiet_ms = new { type = "integer", description = "wait_still: how long the region must stay still (default 200)" },
                        tolerance = new { type = "number", description = "wait_still: share of the cells that may change between samples without counting as motion (default 0.005)" }
                    },
                    required = new[] { "do" }
                }
            },
            max_frame_age_ms = new { type = "integer", description = "Every mouse_to without its own: refuse a frame older than this" },
            verify = new { type = "string", @enum = new[] { GameSequence.VerifyGeometry, GameSequence.VerifyPatch }, description = "Every mouse_to without its own: \"geometry\" (default) or \"patch\"" },
            keep_held = new { type = "boolean", description = "Leave keys/buttons that are still down at the end held (default false)" },
            release_all = new { type = "boolean", description = "Release everything the game path holds and return (no events needed)" },
            screenshot = new { type = "boolean", description = "Append a screenshot of the game after the sequence (default false)" },
            format = ScreenshotTools.FormatSchema
        }
    };

    public override async Task<McpToolResult> ExecuteAsync(JsonElement? arguments, ToolContext ctx)
    {
        if (GetBoolArgument(arguments, "release_all"))
        {
            var before = GameInput.Held();
            GameInput.ReleaseAll();
            return JsonResult(new { ok = true, released = new { keys = before.Keys, buttons = before.Buttons } });
        }

        var (window, profile) = ResolveGame(GetStringArgument(arguments, "window"));
        _tracker.Observe(window, profile);
        if (GameSequence.IsStateCall(arguments))
        {
            return await ApplyStateAsync(arguments!.Value, window, profile, ctx);
        }
        var events = GameSequence.Parse(arguments);
        if (GameSequence.FirstKillChord(events, GameInput.HeldScanKeys(), GameInput.VirtualKeyOf, ctx.Config.IsKillChord) >= 0)
        {
            // Refused whole and before the first event: a half-run sequence would leave the game mid-move.
            throw KeyChords.KillSwitchChord(ctx.Config.KillSwitchHotkey);
        }
        var keepHeld = GetBoolArgument(arguments, "keep_held");
        var wantScreenshot = GetBoolArgument(arguments, "screenshot");
        var format = GetStringArgument(arguments, "format");
        if (format != null) ImageOps.ResolveFormat(format, game: true, ctx.Config.GameImageFormat); // refuse a bad format before any input
        var run = new SequenceRun(window, profile, ctx, WatchSpecs(events, window), GameSequence.ParseBinding(arguments),
            GameFrameBinder.For(profile, _s.GameFrames, window, ctx.Cancel));

        await ctx.Gate.EnsureControlAsync(window, ctx);
        ctx.ThrowIfCancelled();
        if (!WindowActivation.IsForeground(window))
        {
            WindowActivation.BringToForeground(window);
        }
        ctx.Gate.EnsureForeground(window);
        GameInput.Guard(window.Hwnd);
        // The sequence starts from what a state holds; the state's limit and look stop while it runs.
        GameInput.State.BeginSequence();

        var sw = Stopwatch.StartNew();
        ctx.Timing = new StageTiming();
        var executed = 0;
        var completed = false;
        var exited = false;
        try
        {
            for (var index = 0; index < events.Count; index++)
            {
                var ev = events[index];
                ctx.ThrowIfCancelled();
                if (!Native.IsWindow(window.Hwnd))
                {
                    exited = true;
                    break;
                }
                if (profile.IgnoreMouseMoveYield)
                {
                    GameInput.SuppressMouseMoveYield(ev.PlannedMs + 750);
                }
                ctx.Gate.ThrowIfUserActive("the game input sequence", ctx);
                ctx.Gate.EnsureForeground(window);
                try
                {
                    await RunAsync(ev, index, run);
                }
                catch (ToolException) when (!Native.IsWindow(window.Hwnd))
                {
                    // The game went away under the event (a wait on its picture fails then): game_exited, not that failure.
                    exited = true;
                    break;
                }
                catch (StaleImageException stale)
                {
                    // Nothing of this event was sent; the finally below releases what the sequence holds.
                    throw new ToolException(stale.Code, stale.Message, stale.Next)
                    {
                        Payload = new { image_id = stale.ImageId, reason = stale.Reason, executed, total = events.Count }
                    };
                }
                executed++;
            }
            completed = !exited;
        }
        finally
        {
            // Anything but a clean, complete run with keep_held releases every key and button (which also ends a state);
            // what a kept run holds is under a state's limit again when one was in force.
            if (!completed || !keepHeld)
            {
                GameInput.ReleaseAll();
            }
            else
            {
                GameInput.State.EndSequence();
            }
            ctx.Timing.InjectMs = sw.Elapsed.TotalMilliseconds;
        }

        var (keys, buttons) = GameInput.Held();
        if (exited)
        {
            throw new ToolException("game_exited",
                $"The game window {window.Handle} disappeared after {executed} of {events.Count} events; held input was released.",
                "Call windows_game_status for the exit code, then continue with the normal windows_* tools (launcher, files).")
            {
                IsError = false,
                Payload = new { executed, total = events.Count, pid = window.Pid, profile = profile.DisplayName }
            };
        }

        var result = JsonResult(new
        {
            ok = true,
            method = "game_input",
            window = window.Handle,
            profile = profile.DisplayName,
            executed,
            duration_ms = (int)sw.ElapsedMilliseconds,
            held = new { keys, buttons },
            waits = run.Waits.Count > 0 ? run.Waits : null,
            bound = run.Bound.Count > 0 ? run.Bound : null
        });

        await AppendScreenshotAsync(result, wantScreenshot, window, format, ctx);
        return result;
    }

    /// <summary>
    /// With screenshot=true, appends a screenshot of the game. No fixed wait: it takes the first game frame captured after
    /// this moment (a screen copy, when the capture falls back to one, waits GameCapture.ScreenSettleMs from it instead).
    /// </summary>
    private static async Task AppendScreenshotAsync(McpToolResult result, bool wantScreenshot, WindowInfo window, string? format, ToolContext ctx)
    {
        if (!wantScreenshot || ctx.CallTool == null) return;
        ctx.FrameAfter = Stopwatch.GetTimestamp();
        var shot = await ctx.CallTool("windows_screenshot",
            JsonSerializer.SerializeToElement(new { window = window.Handle, format }, McpProtocol.JsonOptions));
        result.Content.AddRange(shot.Content);
    }

    /// <summary>
    /// A <c>state</c> call: checks it whole (arguments, kill chord, control, foreground, user activity), applies it through
    /// <see cref="GameInput.ApplyState"/>, which returns at once, and reports what changed. The dead-man limit, the look and
    /// the tap releases then run in the core on their own timers.
    /// </summary>
    private static async Task<McpToolResult> ApplyStateAsync(JsonElement arguments, WindowInfo window, GameProfile profile, ToolContext ctx)
    {
        var desired = GameSequence.ParseState(arguments.GetProperty("state"));
        foreach (var eventsOnly in new[] { "keep_held", "max_frame_age_ms", "verify" })
        {
            if (arguments.TryGetProperty(eventsOnly, out var value) && value.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined or JsonValueKind.False))
            {
                throw new ToolException("bad_request", $"{eventsOnly} applies to events, not to state.",
                    "A state holds what it lists until the next state or its ttl_ms; omit " + eventsOnly + ".");
            }
        }
        if (GameSequence.StateKillChord(desired, GameInput.VirtualKeyOf, ctx.Config.IsKillChord))
        {
            throw KeyChords.KillSwitchChord(ctx.Config.KillSwitchHotkey);
        }
        var wantScreenshot = GetBoolArgument(arguments, "screenshot");
        var format = GetStringArgument(arguments, "format");
        if (format != null) ImageOps.ResolveFormat(format, game: true, ctx.Config.GameImageFormat);

        try
        {
            await ctx.Gate.EnsureControlAsync(window, ctx);
            ctx.ThrowIfCancelled();
            if (!WindowActivation.IsForeground(window))
            {
                WindowActivation.BringToForeground(window);
            }
            ctx.Gate.EnsureForeground(window);
            ctx.Gate.ThrowIfUserActive("the game input state", ctx);
        }
        catch (ToolException ex) when (ex.Code == "user_active")
        {
            // The user took over: whatever a previous state holds goes up now, not at its limit.
            GameInput.ReleaseAll();
            throw;
        }
        if (profile.IgnoreMouseMoveYield && desired.Look is { } look)
        {
            GameInput.SuppressMouseMoveYield(look.Ms + 750);
        }

        var sw = Stopwatch.StartNew();
        ctx.Timing = new StageTiming();
        var change = GameInput.ApplyState(window, desired);
        ctx.Timing.InjectMs = sw.Elapsed.TotalMilliseconds;

        static string Name(GameButton button) => button.ToString().ToLowerInvariant();
        static object Set(IReadOnlyList<ScanKey> keys, IReadOnlyList<GameButton> buttons)
            => new { keys = keys.Select(k => k.Name), buttons = buttons.Select(Name) };
        var result = JsonResult(new
        {
            ok = true,
            method = "game_state",
            window = window.Handle,
            profile = profile.DisplayName,
            held = Set(change.HeldKeys, change.HeldButtons),
            pressed = Set(change.PressedKeys, change.PressedButtons),
            released = Set(change.ReleasedKeys, change.ReleasedButtons),
            tapped = change.TappedKeys.Count + change.TappedButtons.Count > 0 ? Set(change.TappedKeys, change.TappedButtons) : null,
            look = desired.Look is { } started ? new { dx = started.Dx, dy = started.Dy, ms = started.Ms } : null,
            look_dropped = change.LookDropped is { } dropped ? new { dx = dropped.Dx, dy = dropped.Dy } : null,
            expires_in_ms = change.ExpiresInMs,
            duration_ms = Math.Round(sw.Elapsed.TotalMilliseconds, 1)
        });
        await AppendScreenshotAsync(result, wantScreenshot, window, format, ctx);
        return result;
    }

    private (WindowInfo Window, GameProfile Profile) ResolveGame(string? spec)
    {
        if (_s.Config.GameProfiles.Count == 0)
        {
            throw new ToolException("game_mode_off", "No gameProfiles are configured, so there are no game windows.",
                "Use the normal windows_* tools, or ask the user to add a gameProfiles entry to config.json and reload the MCP server.");
        }

        if (string.IsNullOrWhiteSpace(spec))
        {
            var games = GameTools.OpenGames(_s);
            if (games.Count == 0)
            {
                var candidates = GameTools.Candidates(_s);
                if (candidates.Count > 0)
                {
                    throw new ToolException("game_profile_mismatch",
                        "No window matches a game profile, but a window of a profiled process is open and failed a title/windowClass constraint.",
                        GameTools.FixProfile)
                    {
                        Payload = new { candidates }
                    };
                }
                throw new ToolException("no_game_window", "No window of any profiled game process is open.",
                    "Start the game with the normal windows_* tools (launcher), wait for its window, then call windows_game_status.");
            }
            return games[0];
        }

        var window = _s.Session.ResolveWindow(spec);
        var profile = _s.Config.MatchGame(window);
        if (profile == null)
        {
            var misses = _s.Config.NearMisses(window.ProcessName, window.Title, window.ClassName);
            if (misses.Count > 0)
            {
                throw new ToolException("game_profile_mismatch",
                    $"{window.Handle} (\"{window.Title}\", {window.ProcessName}, class {window.ClassName}) belongs to a profiled process but failed a title/windowClass constraint; game input is only sent to game windows.",
                    GameTools.FixProfile)
                {
                    Payload = new { candidates = new[] { GameTools.DescribeCandidate(window, misses) } }
                };
            }
            throw new ToolException("not_game_window",
                $"{window.Handle} (\"{window.Title}\", {window.ProcessName}) does not match any gameProfiles entry; game input is only sent to game windows.",
                "Use windows_snapshot / windows_click / windows_key for this window, or call windows_game_status to find the game window.");
        }
        return (window, profile);
    }

    /// <summary>
    /// One sequence's window, profile and call, the prepared waits by event index, the sequence's own frame-binding options
    /// and the binder that checks them; what its waits and absolute events reported.
    /// </summary>
    private sealed record SequenceRun(WindowInfo Window, GameProfile Profile, ToolContext Ctx, Dictionary<int, GameWatch.Spec> Watches,
        (int? MaxFrameAgeMs, string? Verify) Binding, GameFrameBinder Binder)
    {
        public List<object> Waits { get; } = new();
        public List<object> Bound { get; } = new();
    }

    /// <summary>
    /// The waits of a sequence by event index, their regions and baselines resolved and checked before the first event goes
    /// out: a wait that names an image of another window must not stop a manoeuvre half way.
    /// </summary>
    private Dictionary<int, GameWatch.Spec> WatchSpecs(IReadOnlyList<GameEvent> events, WindowInfo window)
    {
        var specs = new Dictionary<int, GameWatch.Spec>();
        for (var index = 0; index < events.Count; index++)
        {
            var ev = events[index];
            if (ev.Kind is not (GameEventKind.WaitChange or GameEventKind.WaitStill)) continue;
            var change = ev.Kind == GameEventKind.WaitChange;
            var region = ev.Region is { } rect ? new GameRegion(_s.Frames.Require(ev.ImageId), rect) : null;
            var since = ev.Since == null
                ? null
                : _s.Frames.Get(ev.Since) ?? throw new ToolException("bad_request", $"events[{index}].since={ev.Since} is not a recent screenshot.",
                    "Pass the image_id of a recent windows_screenshot of the game, or omit since to compare with the picture when the wait starts.");
            var spec = new GameWatch.Spec
            {
                TimeoutMs = ev.Ms,
                Change = change,
                ChangeRegion = change ? region : null,
                MinChange = ev.MinChange,
                Since = since,
                Still = !change,
                StillRegion = change ? null : region,
                QuietMs = ev.QuietMs,
                Tolerance = ev.Tolerance,
                MaxEdge = _s.Config.MaxScreenshotEdge
            };
            GameWatch.Validate(spec, window);
            specs[index] = spec;
        }
        return specs;
    }

    private async Task RunAsync(GameEvent ev, int index, SequenceRun run)
    {
        var (window, ctx) = (run.Window, run.Ctx);
        switch (ev.Kind)
        {
            case GameEventKind.KeyDown:
                GameInput.KeyDown(ev.Key, ctx.Cancel);
                break;
            case GameEventKind.KeyUp:
                GameInput.KeyUp(ev.Key);
                break;
            case GameEventKind.KeyTap:
                GameInput.KeyDown(ev.Key, ctx.Cancel);
                try
                {
                    await HoldAsync(ev.Ms, "the key hold", ctx);
                }
                finally
                {
                    GameInput.KeyUp(ev.Key);
                }
                break;
            case GameEventKind.ButtonDown:
                GameInput.EnsureCursorOnGame(window);
                GameInput.ButtonDown(ev.Button, ctx.Cancel);
                break;
            case GameEventKind.ButtonUp:
                GameInput.ButtonUp(ev.Button);
                break;
            case GameEventKind.Click:
                GameInput.EnsureCursorOnGame(window);
                GameInput.ButtonDown(ev.Button, ctx.Cancel);
                try
                {
                    await HoldAsync(ev.Ms, "the button hold", ctx);
                }
                finally
                {
                    GameInput.ButtonUp(ev.Button);
                }
                break;
            case GameEventKind.MouseMove:
                await MoveRelativeAsync(ev, ctx);
                break;
            case GameEventKind.MouseTo:
                MoveTo(ev, index, run);
                // Give the game a frame to see the new cursor position before a following click.
                await Task.Delay(30, ctx.Cancel);
                break;
            case GameEventKind.Scroll:
                for (var notch = 0; notch < Math.Abs(ev.Amount); notch++)
                {
                    ctx.ThrowIfCancelled();
                    GameInput.EnsureCursorOnGame(window);
                    GameInput.ScrollNotch(up: ev.Amount > 0);
                    await Task.Delay(GameSequence.ScrollNotchMs, ctx.Cancel);
                }
                break;
            case GameEventKind.Text:
                foreach (var c in ev.Text ?? "")
                {
                    ctx.ThrowIfCancelled();
                    ctx.Gate.ThrowIfUserActive("typing", ctx);
                    ctx.Gate.EnsureForeground(window);
                    GameInput.TypeChar(c);
                    await Task.Delay(GameSequence.TextCharMs, ctx.Cancel);
                }
                break;
            case GameEventKind.Wait:
                await HoldAsync(ev.Ms, "the wait", ctx);
                break;
            case GameEventKind.WaitChange:
            case GameEventKind.WaitStill:
                var outcome = await GameWatch.RunAsync(run.Profile, _s.GameFrames, window, run.Watches[index], FrameWatcher.System,
                    () => ctx.Gate.ThrowIfUserActive("the wait", ctx), ctx.Cancel);
                var change = ev.Kind == GameEventKind.WaitChange;
                run.Waits.Add(new
                {
                    @event = index,
                    @do = change ? "wait_change" : "wait_still",
                    satisfied = outcome.Satisfied,
                    waited_ms = outcome.WaitedMs,
                    ratio = Math.Round((change ? outcome.ChangeRatio : outcome.MotionRatio) ?? 0, 4),
                    method = outcome.Method
                });
                break;
        }
    }

    private static async Task MoveRelativeAsync(GameEvent ev, ToolContext ctx)
    {
        var steps = GameSequence.SplitDelta(ev.Dx, ev.Dy, GameSequence.StepsFor(ev.Dx, ev.Dy, ev.Ms));
        if (ev.Ms <= 0)
        {
            foreach (var (dx, dy) in steps) GameInput.MoveRelative(dx, dy);
            return;
        }
        var start = Environment.TickCount64;
        for (var i = 0; i < steps.Count; i++)
        {
            ctx.ThrowIfCancelled();
            GameInput.MoveRelative(steps[i].Dx, steps[i].Dy);
            var due = start + (long)ev.Ms * (i + 1) / steps.Count;
            var remaining = due - Environment.TickCount64;
            if (remaining > 0) await Task.Delay((int)remaining, ctx.Cancel);
        }
    }

    /// <summary>
    /// Moves the cursor to an image pixel of the frame the event names (default the latest image), checked and placed by
    /// <see cref="GameFrameBinder"/> right before the cursor moves.
    /// </summary>
    private void MoveTo(GameEvent ev, int index, SequenceRun run)
    {
        var frame = string.IsNullOrWhiteSpace(ev.ImageId) ? _s.Frames.Last : _s.Frames.Get(ev.ImageId);
        var bound = run.Binder.Bind(frame, ev.ImageId, run.Window, ev.X, ev.Y, GameSequence.BindingOf(ev, run.Binding));
        run.Ctx.Gate.EnsurePointerTarget(run.Window, bound.Screen, activate: false);
        Native.SetCursorPos(bound.Screen.X, bound.Screen.Y);
        run.Bound.Add(new { @event = index, image_id = bound.ImageId, age_ms = bound.AgeMs });
    }

    /// <summary>Cancellable wait in short slices that yields (releasing held input in the caller) on user activity.</summary>
    private static async Task HoldAsync(int ms, string what, ToolContext ctx)
    {
        var until = Environment.TickCount64 + ms;
        while (true)
        {
            var remaining = until - Environment.TickCount64;
            if (remaining <= 0) break;
            await Task.Delay((int)Math.Min(25, remaining), ctx.Cancel);
            ctx.Gate.ThrowIfUserActive(what, ctx);
        }
    }
}
