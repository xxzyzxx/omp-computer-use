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
/// kind — no injection.
/// </summary>
public sealed class WaitTool : ToolBase
{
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
        "windows_snapshot/windows_screenshot to see the current state.";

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
            stable = new { type = "boolean", description = "Wait until the window is UI-stable" },
            ms = new { type = "integer", description = "Plain delay in ms" }
        }
    };

    public override async Task<McpToolResult> ExecuteAsync(JsonElement? arguments, ToolContext ctx)
    {
        var window = _s.Session.ResolveWindow(GetStringArgument(arguments, "window"));
        ctx.Gate.EnsureView(window);
        ctx.TargetApp = window.ProcessName;

        var timeoutMs = ActionArgs.IntInRange(arguments, "timeout_ms", 5000, 100, 60000, "a wait budget of 100..60000 ms");
        var elementCond = GetElementCondition(arguments);
        var titlePattern = GetStringArgument(arguments, "title");
        var wantStable = GetBoolArgument(arguments, "stable");
        var delayMs = ActionArgs.IntInRange(arguments, "ms", 0, 0, 60000, "a plain delay of 0..60000 ms");

        if (elementCond == null && titlePattern == null && !wantStable && delayMs == 0)
        {
            throw new ToolException("bad_request", "Pass at least one condition: element, title, stable or ms.",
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

        if (wantStable && window.Minimized)
        {
            // A minimized window has no pixels: stability could only ever time out.
            throw new ToolException("window_minimized", $"{window.Handle} ('{window.Title}') is minimized.",
                $"Call windows_focus window={window.Handle} first (it restores the window), then call windows_wait again.");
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

    private static object Report(ElementCondition? elementCond, Regex? titleRegex, bool wantStable, int delayMs,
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
