using System.Text.Json;
using System.Text.RegularExpressions;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Conditions;
using FlaUI.Core.Definitions;
using PlaywrightWindows.Mcp.Core;

namespace PlaywrightWindows.Mcp.Tools;

/// <summary>
/// Waits for conditions on one window (AND-combined): element appears/disappears (name substring, optionally
/// narrowed by role/automation_id), title regex, UI stability or a plain delay. Stable = no pixel motion and
/// no UI Automation structure change for 200 ms (<see cref="SettleProbe"/>, sampling about every 50 ms);
/// changes in under 0.5% of the sampled cells (a blinking caret, a small spinner) do not count. Perception
/// kind — no injection. On a game window (config gameProfiles) stable and the game-only condition changed watch the
/// game's picture instead (<see cref="GameWatch"/>): no UI Automation, frames rather than PrintWindow, with a region,
/// a tolerance and the satisfying frame on request. Those game-only arguments are refused on other windows.
/// </summary>
public sealed class WaitTool : ToolBase
{
    /// <summary>Arguments that exist only for game windows; any other window refuses them.</summary>
    private static readonly string[] GameOnly = { "changed", "quiet_ms", "tolerance", "region", "image_id", "screenshot", "format" };

    private readonly Services _s;

    public WaitTool(Services services)
    {
        _s = services;
    }

    public override string Name => "windows_wait";
    public override ToolKind Kind => ToolKind.Perception;
    public override TimeSpan? Timeout => TimeSpan.FromSeconds(60);

    public override string Description =>
        "Waits until all given conditions hold on one window (default foreground): element={query, role?, " +
        "automation_id?, state: \"appears\"(default)|\"disappears\"} — a name substring, optionally narrowed by " +
        "role (button, edit, listitem, …) and automation_id; title (regex over the window title); stable=true " +
        "(no pixel motion and no UI Automation structure change for 200 ms; changes in under 0.5% of the sampled " +
        "cells, such as a blinking caret or a small spinner, do not count); ms (plain delay). Actions already " +
        "wait for their window to settle (no pixel motion for 200 ms), so stable is rarely needed after one. " +
        "timeout_ms 100..60000 (default 5000); element, title and ms are polled every 150 ms. Returns " +
        "{ satisfied, waited_ms, conditions }; on timeout it returns status timeout — call " +
        "windows_snapshot/windows_screenshot to see the current state. GAME windows (gameProfiles) watch the picture " +
        "instead of UI Automation: stable=true is no motion for quiet_ms (default 200) where motion is more than " +
        "tolerance (default 0.005) of the grid cells changing between samples, and changed=true (or {region, " +
        "min_change=0.02, since}) is the picture differing from the frame at the start, or from image since, in at " +
        "least min_change of the cells; region {x,y,width,height} is in pixels of image_id (default latest image). " +
        "screenshot=true appends the frame that satisfied the wait (the newest on timeout), as windows_screenshot " +
        "returns it. In an animated 3D scene changed is satisfied at once and stable never: give a region over a HUD " +
        "element or menu panel, or a higher tolerance. These game arguments are refused (bad_request) on other windows.";

    public override object InputSchema => new
    {
        type = "object",
        properties = new
        {
            window = new { type = "string", description = "Window handle (\"w3\"), hwnd, pid:N, title substring or process name (default foreground)" },
            timeout_ms = new { type = "integer", description = "Wait budget, 100..60000 (default 5000)" },
            element = new
            {
                type = "object",
                description = "Wait for an element: name substring query, optional role and automation_id",
                properties = new
                {
                    query = new { type = "string", description = "Name substring (case-insensitive)" },
                    role = new { type = "string", description = "UIA control type, e.g. button, edit, listitem" },
                    automation_id = new { type = "string" },
                    state = new { type = "string", @enum = new[] { "appears", "disappears" } }
                },
                required = new[] { "query" }
            },
            title = new { type = "string", description = "Regex the window title must match" },
            stable = new { type = "boolean", description = "Wait until the window is UI-stable (game window: until its picture is still)" },
            ms = new { type = "integer", description = "Plain delay in ms" },
            changed = new
            {
                description = "Game windows only: true, or {region, min_change, since}: wait until the picture differs from the frame at the start (or from image since)",
                anyOf = new object[]
                {
                    new { type = "boolean" },
                    new
                    {
                        type = "object",
                        properties = new
                        {
                            region = RegionSchema,
                            min_change = new { type = "number", description = "Share of the region's grid cells that must differ (default 0.02)" },
                            since = new { type = "string", description = "image_id of an earlier screenshot of the game: its picture is the baseline" }
                        }
                    }
                }
            },
            quiet_ms = new { type = "integer", description = "Game windows, stable: how long the picture must stay still (default 200)" },
            tolerance = new { type = "number", description = "Game windows, stable: share of the cells that may change between samples without counting as motion (default 0.005)" },
            region = RegionSchema,
            image_id = new { type = "string", description = "Game windows: the image region coordinates refer to (default latest image)" },
            screenshot = new { type = "boolean", description = "Game windows: append the frame that satisfied the wait (the newest on timeout)" },
            format = ScreenshotTools.FormatSchema
        }
    };

    private static object RegionSchema => new
    {
        type = "object",
        description = "Game windows: where to look, {x, y, width, height} in pixels of image_id (default the whole picture)",
        properties = new
        {
            x = new { type = "number" },
            y = new { type = "number" },
            width = new { type = "number" },
            height = new { type = "number" }
        },
        required = new[] { "x", "y", "width", "height" }
    };

    public override async Task<McpToolResult> ExecuteAsync(JsonElement? arguments, ToolContext ctx)
    {
        var window = _s.Session.ResolveWindow(GetStringArgument(arguments, "window"));
        ctx.Gate.EnsureView(window);
        ctx.TargetApp = window.ProcessName;
        var profile = _s.Config.MatchGame(window);
        if (profile == null && GameOnly.Where(name => HasArgument(arguments, name)).ToList() is { Count: > 0 } gameOnly)
        {
            throw new ToolException("bad_request",
                $"{string.Join(", ", gameOnly)} {(gameOnly.Count == 1 ? "applies" : "apply")} only to game windows (gameProfiles); {window.Handle} is not one.",
                "Use stable=true, element, title or ms here, and windows_screenshot to look.");
        }

        var timeoutMs = ActionArgs.IntInRange(arguments, "timeout_ms", 5000, 100, 60000, "a wait budget of 100..60000 ms");
        var elementCond = GetElementCondition(arguments);
        var titlePattern = GetStringArgument(arguments, "title");
        var wantStable = GetBoolArgument(arguments, "stable");
        var delayMs = ActionArgs.IntInRange(arguments, "ms", 0, 0, 60000, "a plain delay of 0..60000 ms");
        var watch = profile != null ? GameWatchSpec(arguments, window, timeoutMs, wantStable) : null;

        if (elementCond == null && titlePattern == null && !wantStable && delayMs == 0 && watch?.Change != true)
        {
            throw new ToolException("bad_request", $"Pass at least one condition: element, title, stable{(profile != null ? ", changed" : "")} or ms.",
                "Combine conditions with AND, e.g. element={\"query\":\"Save\",\"role\":\"button\"} or stable=true.");
        }

        Regex? titleRegex = null;
        if (titlePattern != null)
        {
            try
            {
                titleRegex = new Regex(titlePattern, RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(250));
            }
            catch (ArgumentException)
            {
                throw new ToolException("bad_request", $"title is not a valid regex: '{titlePattern}'.",
                    "Pass a plain substring or a valid .NET regex.");
            }
        }

        if ((wantStable || watch?.Change == true) && window.Minimized)
        {
            // A minimized window has no pixels: stability could only ever time out.
            throw new ToolException("window_minimized", $"{window.Handle} ('{window.Title}') is minimized.",
                $"Call windows_focus window={window.Handle} first (it restores the window), then call windows_wait again.");
        }

        if (profile != null)
        {
            return await GameWaitAsync(arguments, ctx, window, profile, watch!, elementCond, titleRegex, delayMs);
        }

        var windowElement = _s.Session.GetWindow(window);
        var started = Environment.TickCount64;
        using var probe = wantStable ? SettleProbe.Begin(_s, window, trackStructure: true, allowScreenCopy: true) : null;
        var elementOk = false;
        var titleOk = false;
        var stableOk = false;
        var stableRatio = 1.0;
        var msOk = false;
        while (true)
        {
            ctx.ThrowIfCancelled();
            if (probe != null && !stableOk)
            {
                var change = await probe.WaitAsync((int)Math.Max(0, timeoutMs - (Environment.TickCount64 - started)), ctx.Cancel);
                // A window that closed is gone, not stable.
                stableOk = change.Settled && !change.Closed;
                stableRatio = probe.LastMotionRatio;
            }
            elementOk = elementCond == null || CheckElement(windowElement, elementCond);
            titleOk = titleRegex == null || titleRegex.IsMatch(Native.GetWindowText(window.Hwnd));
            msOk = delayMs == 0 || Environment.TickCount64 - started >= delayMs;

            if (elementOk && titleOk && (!wantStable || stableOk) && msOk)
            {
                return JsonResult(new
                {
                    ok = true,
                    satisfied = true,
                    waited_ms = Environment.TickCount64 - started,
                    conditions = Report(elementCond, titleRegex, wantStable, delayMs, elementOk, titleOk, stableOk, stableRatio, msOk)
                });
            }

            if (Environment.TickCount64 - started >= timeoutMs)
            {
                var conditions = Report(elementCond, titleRegex, wantStable, delayMs, elementOk, titleOk, stableOk, stableRatio, msOk);
                throw new ToolException("timeout",
                    $"Condition(s) not met within {timeoutMs}ms ({JsonSerializer.Serialize(conditions, McpProtocol.JsonOptions)}).",
                    "Call windows_snapshot or windows_screenshot to see the current state, then adjust the conditions or act.")
                {
                    IsError = false,
                    Payload = new { waited_ms = Environment.TickCount64 - started, conditions }
                };
            }

            await Task.Delay(150, ctx.Cancel);
        }
    }

    /// <summary>
    /// The picture conditions of a game window: stable (with quiet_ms, tolerance, region) and changed (true, or
    /// {region, min_change, since}), both regions in pixels of image_id. Refines are refused without the condition they refine.
    /// </summary>
    private GameWatch.Spec GameWatchSpec(JsonElement? arguments, WindowInfo window, int timeoutMs, bool wantStable)
    {
        var args = arguments ?? default;
        var changed = GetArgument<JsonElement?>(arguments, "changed");
        var wantChange = changed is { ValueKind: JsonValueKind.True or JsonValueKind.Object };
        if (changed is { } c && c.ValueKind is not (JsonValueKind.True or JsonValueKind.False or JsonValueKind.Object))
        {
            throw new ToolException("bad_request", "changed must be true or an object {region, min_change, since}.",
                "Pass changed=true to wait for any change of the game's picture, or changed={\"region\":{...},\"min_change\":0.05}.");
        }
        var refines = new[] { "quiet_ms", "tolerance", "region" }.Where(name => HasArgument(arguments, name)).ToList();
        if (!wantStable && refines.Count > 0)
        {
            throw new ToolException("bad_request", $"{string.Join(", ", refines)} refine stable=true, which was not given.",
                "Add stable=true, or pass the region of a change inside changed={\"region\":{...}}.");
        }

        ImageFrame? regionImage = null;
        GameRegion? Region(JsonElement source, string name, string what)
            => GameSequence.ParseRegion(source, name, what) is { } rect
                ? new GameRegion(regionImage ??= _s.Frames.Require(GetStringArgument(arguments, "image_id")), rect)
                : null;

        GameRegion? changeRegion = null;
        var minChange = FrameWatcher.DefaultMinChange;
        ImageFrame? since = null;
        if (changed is { ValueKind: JsonValueKind.Object } options)
        {
            changeRegion = Region(options, "region", "changed.region");
            minChange = GameSequence.Ratio(options, "min_change", FrameWatcher.DefaultMinChange, 0, false, "changed.min_change");
            if (options.TryGetProperty("since", out var s) && s.ValueKind == JsonValueKind.String)
            {
                since = _s.Frames.Get(s.GetString()!) ?? throw new ToolException("bad_request", $"changed.since={s.GetString()} is not a recent screenshot.",
                    "Pass the image_id of a recent windows_screenshot of the game, or omit since to compare with the picture when the wait starts.");
            }
        }
        var spec = new GameWatch.Spec
        {
            TimeoutMs = timeoutMs,
            Change = wantChange,
            ChangeRegion = changeRegion,
            MinChange = minChange,
            Since = since,
            Still = wantStable,
            StillRegion = wantStable ? Region(args, "region", "region") : null,
            QuietMs = ActionArgs.IntInRange(arguments, "quiet_ms", ScreenSettle.QuietMs, 1, 60000, "a quiet time of 1..60000 ms"),
            Tolerance = GameSequence.Ratio(args, "tolerance", ScreenSettle.MotionRatio, 0, true, "tolerance"),
            MaxEdge = _s.Config.MaxScreenshotEdge,
            KeepMaxEdge = GetBoolArgument(arguments, "screenshot") ? _s.Config.MaxScreenshotEdge : 0
        };
        GameWatch.Validate(spec, window);
        return spec;
    }

    /// <summary>
    /// windows_wait on a game window: the picture conditions through <see cref="GameWatch"/> first, then element, title and
    /// ms polled as for any window within what is left of the budget; with screenshot=true the frame that satisfied the
    /// picture conditions (or the newest one) is appended as windows_screenshot returns it.
    /// </summary>
    private async Task<McpToolResult> GameWaitAsync(JsonElement? arguments, ToolContext ctx, WindowInfo window, GameProfile profile,
        GameWatch.Spec watch, ElementCondition? elementCond, Regex? titleRegex, int delayMs)
    {
        var format = GetStringArgument(arguments, "format");
        if (format != null) ImageOps.ResolveFormat(format, game: true, ctx.Config.GameImageFormat);
        var started = Environment.TickCount64;
        GameWatch.Outcome? outcome = null;
        if (watch.Change || watch.Still)
        {
            outcome = await GameWatch.RunAsync(profile, _s.GameFrames, window, watch, FrameWatcher.System, null, ctx.Cancel);
        }
        var watchOk = outcome?.Satisfied ?? true;
        var windowElement = elementCond != null ? _s.Session.GetWindow(window) : null;
        bool elementOk, titleOk, msOk;
        while (true)
        {
            ctx.ThrowIfCancelled();
            elementOk = elementCond == null || CheckElement(windowElement!, elementCond);
            titleOk = titleRegex == null || titleRegex.IsMatch(Native.GetWindowText(window.Hwnd));
            msOk = delayMs == 0 || Environment.TickCount64 - started >= delayMs;
            if ((watchOk && elementOk && titleOk && msOk) || !watchOk || Environment.TickCount64 - started >= watch.TimeoutMs) break;
            await Task.Delay(150, ctx.Cancel);
        }
        var satisfied = watchOk && elementOk && titleOk && msOk;
        var conditions = Report(elementCond, titleRegex, false, delayMs, elementOk, titleOk, false, 0, msOk);
        if (watch.Still) conditions["stable"] = outcome!.Satisfied ? true : Math.Round(outcome.MotionRatio ?? 0, 4);
        if (watch.Change) conditions["changed"] = outcome!.Satisfied ? true : Math.Round(outcome.ChangeRatio ?? 0, 4);
        var waited = Environment.TickCount64 - started;

        McpToolResult result;
        if (satisfied)
        {
            result = JsonResult(new { ok = true, satisfied = true, waited_ms = waited, conditions, method = outcome?.Method, fallback = outcome?.Fallback });
        }
        else
        {
            result = FromToolException(new ToolException("timeout",
                $"Condition(s) not met within {watch.TimeoutMs}ms ({JsonSerializer.Serialize(conditions, McpProtocol.JsonOptions)}).",
                "Look at the returned frame or take a windows_screenshot, then adjust the conditions (a region, a higher tolerance) or act.")
            {
                IsError = false,
                Payload = new { waited_ms = waited, conditions, method = outcome?.Method, fallback = outcome?.Fallback }
            });
        }

        var kept = satisfied ? outcome?.Kept : null;
        if (outcome?.Kept is { } unused && !ReferenceEquals(unused, kept)) ScreenshotTools.DisposeCaptured(null, unused.Captured);
        if (watch.KeepMaxEdge > 0 && ctx.CallTool != null)
        {
            var handoff = kept != null ? new GameShotHandoff(kept) : null;
            ctx.GameShot = handoff;
            try
            {
                var shot = await ctx.CallTool("windows_screenshot",
                    JsonSerializer.SerializeToElement(new { window = window.Handle, format }, McpProtocol.JsonOptions));
                result.Content.AddRange(shot.Content);
            }
            finally
            {
                ctx.GameShot = null;
                if (handoff?.Take() is { } untaken) ScreenshotTools.DisposeCaptured(null, untaken.Captured);
            }
        }
        else if (kept != null)
        {
            ScreenshotTools.DisposeCaptured(null, kept.Captured);
        }
        return result;
    }

    private static bool CheckElement(Window windowElement, ElementCondition cond)
    {
        ConditionBase? condition = null;
        if (cond.Role != null || cond.AutomationId != null)
        {
            var cf = windowElement.Automation.ConditionFactory;
            if (cond.Role != null && cond.AutomationId != null)
            {
                condition = new AndCondition(cf.ByControlType(cond.Role.Value), cf.ByAutomationId(cond.AutomationId));
            }
            else
            {
                condition = cond.Role != null ? cf.ByControlType(cond.Role.Value) : cf.ByAutomationId(cond.AutomationId!);
            }
        }

        AutomationElement[] candidates;
        try
        {
            candidates = condition == null ? windowElement.FindAllDescendants() : windowElement.FindAllDescendants(condition);
        }
        catch
        {
            return false;
        }

        var wantPresent = cond.State != "disappears";
        foreach (var candidate in candidates)
        {
            try
            {
                if ((candidate.Properties.Name.ValueOrDefault ?? "")
                    .Contains(cond.Query, StringComparison.OrdinalIgnoreCase))
                {
                    return wantPresent;
                }
            }
            catch
            {
                // Element vanished mid-scan; keep looking.
            }
        }
        return !wantPresent;
    }

    private static Dictionary<string, object?> Report(ElementCondition? elementCond, Regex? titleRegex, bool wantStable, int delayMs,
        bool elementOk, bool titleOk, bool stableOk, double stableRatio, bool msOk)
    {
        var report = new Dictionary<string, object?>();
        if (elementCond != null)
        {
            report["element"] = elementOk
                ? (elementCond.State == "disappears" ? "absent" : "found")
                : (elementCond.State == "disappears" ? "still_present" : "not_found");
        }
        if (titleRegex != null)
        {
            report["title"] = titleOk;
        }
        if (wantStable)
        {
            report["stable"] = stableOk ? true : Math.Round(stableRatio, 4);
        }
        if (delayMs > 0)
        {
            report["ms"] = msOk;
        }
        return report;
    }

    private sealed record ElementCondition(string Query, ControlType? Role, string? AutomationId, string State);

    private static ElementCondition? GetElementCondition(JsonElement? arguments)
    {
        var obj = GetArgument<JsonElement?>(arguments, "element");
        if (obj is not { ValueKind: JsonValueKind.Object } o)
        {
            return null;
        }

        string? query = null;
        if (o.TryGetProperty("query", out var q) && q.ValueKind == JsonValueKind.String)
        {
            query = q.GetString();
        }
        if (string.IsNullOrEmpty(query))
        {
            throw new ToolException("bad_request", "element.query is required.",
                "Pass the name substring to wait for, e.g. element={\"query\":\"Save\",\"role\":\"button\"}.");
        }

        ControlType? role = null;
        if (o.TryGetProperty("role", out var r) && r.ValueKind == JsonValueKind.String)
        {
            var roleText = r.GetString() ?? "";
            if (!Enum.TryParse(roleText.Replace(" ", ""), true, out ControlType parsed) || !Enum.IsDefined(parsed))
            {
                throw new ToolException("bad_request", $"Unknown role '{roleText}'.",
                    "Use a UIA control type like button, checkbox, combobox, edit, hyperlink, list, listitem, menu, pane, tab, text, tree, treeitem, window.");
            }
            role = parsed;
        }

        string? automationId = null;
        if (o.TryGetProperty("automation_id", out var aid) && aid.ValueKind == JsonValueKind.String)
        {
            automationId = aid.GetString();
        }

        var state = "appears";
        if (o.TryGetProperty("state", out var st) && st.ValueKind == JsonValueKind.String)
        {
            state = st.GetString() ?? "appears";
            if (state is not ("appears" or "disappears"))
            {
                throw new ToolException("bad_request", $"element.state must be appears or disappears (got '{state}').",
                    "Use state \"appears\" (default) or \"disappears\".");
            }
        }

        return new ElementCondition(query!, role, automationId, state);
    }
}
