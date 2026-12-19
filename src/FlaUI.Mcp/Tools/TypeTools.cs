using System.Globalization;
using System.Text.Json;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.WindowsAPI;
using PlaywrightWindows.Mcp.Core;

namespace PlaywrightWindows.Mcp.Tools;

/// <summary>
/// Remembers which element had keyboard focus when typing started and refuses to go on once it is another
/// one (<c>focus_changed</c>): text must never continue into a field the model did not choose. Elements are
/// compared by UIA RuntimeId. When nothing is focused or the provider exposes no RuntimeId at the start there
/// is nothing to compare, and only the foreground-window check applies.
/// </summary>
internal sealed class FocusWatch
{
    private const int SettleMs = 150, PollMs = 15;

    private readonly Services _s;
    private readonly WindowInfo _window;
    private int[]? _baseline;

    /// <param name="expected">The element the tool just focused; focus is given a moment to arrive there.</param>
    public FocusWatch(Services services, WindowInfo window, ResolvedElement? expected = null)
    {
        _s = services;
        _window = window;
        var wanted = expected == null ? null : RuntimeId(expected.Element);
        if (wanted != null)
        {
            var until = Environment.TickCount64 + SettleMs;
            while (Environment.TickCount64 < until && !(Focused()?.Id is { } id && id.AsSpan().SequenceEqual(wanted)))
            {
                Thread.Sleep(PollMs);
            }
        }
        Rebase();
    }

    /// <summary>Takes the currently focused element as the new reference (after a Tab or Enter we sent ourselves).</summary>
    public void Rebase() => _baseline = Focused()?.Id;

    /// <summary>Throws focus_changed when another element has the focus. <paramref name="typed"/> = UTF-16 units already sent.</summary>
    public void EnsureUnchanged(int typed)
    {
        if (_baseline == null) return;
        (int[]? Id, string Description)? now;
        try
        {
            now = Read();
        }
        catch
        {
            // The provider did not answer. That is not evidence of a focus change; the foreground check still runs.
            return;
        }
        if (now?.Id is { } id && id.AsSpan().SequenceEqual(_baseline)) return;
        var where = now == null ? "no element has keyboard focus" : $"keyboard focus is now on {now.Value.Description}";
        throw new ToolException("focus_changed",
            $"Keyboard focus moved while typing: {where}. {typed} character(s) were sent before that; nothing more was typed.",
            "windows_snapshot the window. If the newly focused element is where the text belongs (some apps swap in " +
            "an editor on the first keystroke), call windows_type again with the rest of the text; otherwise focus the intended field first.")
        {
            Payload = new { typed, focused = now?.Description }
        };
    }

    private (int[]? Id, string Description)? Focused()
    {
        try
        {
            return Read();
        }
        catch
        {
            return null;
        }
    }

    private (int[]? Id, string Description)? Read()
    {
        var element = _s.Session.AutomationFor(_window).FocusedElement();
        if (element == null) return null;
        var role = element.Properties.ControlType.ValueOrDefault.ToString().ToLowerInvariant();
        var name = TargetResolver.Truncate(element.Properties.Name.ValueOrDefault, 64);
        return (RuntimeId(element), name.Length == 0 ? role : $"{role} \"{name}\"");
    }

    private static int[]? RuntimeId(AutomationElement element)
    {
        try
        {
            var id = element.Properties.RuntimeId.ValueOrDefault;
            return id is { Length: > 0 } ? id : null;
        }
        catch
        {
            return null;
        }
    }
}

/// <summary>Text injection shared by windows_type and the windows_fill fallback.</summary>
internal static class TextTyper
{
    public const string Unicode = "unicode", Keys = "keys";

    /// <summary>Pause between chunks so the target drains its queue and a focus change it causes becomes visible.</summary>
    private const int ChunkGapMs = 20;

    public static string ParseMode(string? mode) => (mode ?? Unicode).ToLowerInvariant() switch
    {
        Unicode => Unicode,
        Keys => Keys,
        var other => throw new ToolException("bad_request", $"Unknown mode '{other}'.",
            "Use mode \"unicode\" (default: layout-independent Unicode input) or \"keys\" (virtual keys of the current layout, for apps that ignore Unicode input).")
    };

    /// <summary>
    /// Types <paramref name="text"/> chunk by chunk (at most 16 UTF-16 units, whole text elements). Before
    /// every chunk: cancellation and kill switch, user activity, the foreground window, and the focused
    /// element; between the text elements of a chunk everything but the focused element. A line break is an
    /// Enter, which in normal mode first goes through the risky-name gate like windows_key enter. Unicode
    /// input is paced by the injector (about 65 characters a second). Returns the UTF-16 units sent.
    /// </summary>
    public static async Task<int> TypeAsync(Services services, ToolContext ctx, WindowInfo window, FocusWatch focus, string text, string mode, int delayMs, string what)
    {
        var typed = 0;
        foreach (var chunk in TypingPlan.Chunks(text))
        {
            ctx.Gate.ThrowIfUserActive(what, ctx);
            ctx.Gate.EnsureForeground(window);
            focus.EnsureUnchanged(typed);
            if (chunk.IsKey)
            {
                if (await KeyActivationGate.ConfirmAsync(services, ctx, window, Array.Empty<VirtualKeyShort>(), chunk.Key,
                        $"The key was not sent; {typed} character(s) were typed before it."))
                {
                    // A confirmation dialog takes the foreground and answering it is user input: check both again.
                    ctx.Gate.ThrowIfUserActive(what, ctx);
                    ctx.Gate.EnsureForeground(window);
                }
                Injector.Tap(chunk.Key);
                typed += chunk.SourceLength;
                // Enter and Tab move the focus by design; whatever has it afterwards is the new reference.
                await Task.Delay(Math.Max(delayMs, 30), ctx.Cancel);
                focus.Rebase();
                continue;
            }
            // Within a chunk the cheap checks run between text elements; an element itself is never interrupted.
            var elements = StringInfo.GetTextElementEnumerator(chunk.Text!);
            var first = true;
            while (elements.MoveNext())
            {
                var element = elements.GetTextElement();
                if (!first)
                {
                    ctx.Gate.ThrowIfUserActive(what, ctx);
                    ctx.Gate.EnsureForeground(window);
                }
                first = false;
                if (mode == Unicode)
                {
                    Injector.TypeUnicode(element);
                }
                else
                {
                    foreach (var unit in element) Injector.TypeWithKeys(unit, ctx.Config.IsKillChord);
                }
                typed += element.Length;
                if (delayMs > 0) await Task.Delay(delayMs, ctx.Cancel);
            }
            await Task.Delay(ChunkGapMs, ctx.Cancel);
        }
        return typed;
    }
}

/// <summary>
/// Types text into the focused element (or a ref/mark target it focuses first). Password fields are
/// refused; the window is brought forward and focus-checked right before the keystrokes, and the focused
/// element is re-checked before every chunk. The submit Enter goes through the risky-name gate in normal
/// mode; afterwards the window settles and the result reports what changed.
/// </summary>
public sealed class TypeTool : ToolBase
{
    private readonly Services _s;

    public TypeTool(Services services)
    {
        _s = services;
    }

    public override string Name => "windows_type";
    public override ToolKind Kind => ToolKind.Action;
    public override IReadOnlyList<string> RedactedArguments => new[] { "text" };

    /// <summary>Paced Unicode input needs about 15 ms per character: room for a few thousand of them.</summary>
    public override TimeSpan? Timeout => TimeSpan.FromSeconds(120);

    public override string Description =>
        "Types text into the focused element of the target window. Optional ref/mark: the element is focused " +
        "first (and its window brought forward). Options: submit (press Enter afterwards, default false), " +
        "delay_ms (extra per-character delay in ms, default 0), mode \"unicode\" (default: Unicode input that does " +
        "not depend on the keyboard layout; emoji and accents arrive whole; about 65 characters a second) or " +
        "\"keys\" (virtual keys of the current layout: much faster, and for the rare app that ignores Unicode " +
        "input). For long text prefer windows_fill or a clipboard paste. Line breaks are sent as Enter and tabs as Tab. " +
        "Text is not read back or verified. The target window must be in the foreground or focus is lost with an " +
        "error (focus_lost); if the focused element changes while typing, typing stops with focus_changed, which " +
        "names the newly focused element and reports how many characters were sent. Password fields are refused " +
        "in normal mode (YOLO bypasses the check) (password_field). An Enter (submit or a line break) that would " +
        "press a risky control (pay, delete permanently, …) requires human confirmation first, like a click. " +
        "Returns the number of characters sent. " + ActionArgs.ScreenDescription + " Coordinates are physical " +
        "screen pixels; nothing here uses coordinates except ref/mark resolution.";

    public override object InputSchema => new
    {
        type = "object",
        properties = new
        {
            text = new { type = "string", description = "Text to type (required)" },
            @ref = new { type = "string", description = "Element ref from windows_snapshot to focus first" },
            mark = new { type = "integer", description = "Mark number from the latest set-of-marks screenshot" },
            window = new { type = "string", description = "Window handle/title when no ref is given (default foreground)" },
            submit = new { type = "boolean", description = "Press Enter after the text (default false)" },
            delay_ms = new { type = "integer", description = "Delay between characters in ms (default 0)" },
            mode = new { type = "string", @enum = new[] { TextTyper.Unicode, TextTyper.Keys }, description = "unicode (default) or keys (layout virtual keys, for apps that ignore Unicode input)" },
            settle = ActionArgs.SettleProperty
        },
        required = new[] { "text" }
    };

    public override async Task<McpToolResult> ExecuteAsync(JsonElement? arguments, ToolContext ctx)
    {
        var text = GetStringArgument(arguments, "text") ?? throw new ToolException("bad_request", "text is required.",
            "Pass the text to type as a string; use windows_key for chords like ctrl+s.");
        var submit = GetBoolArgument(arguments, "submit");
        var delayMs = ActionArgs.IntInRange(arguments, "delay_ms", 0, 0, 1000, "a per-character delay of 0..1000 ms");
        var mode = TextTyper.ParseMode(GetStringArgument(arguments, "mode"));

        var target = TargetResolver.ResolveOptional(_s, arguments);
        var element = target?.Element;
        var window = target?.Window ?? _s.Session.ResolveWindow(GetStringArgument(arguments, "window"));

        await ctx.Gate.EnsureControlAsync(window, ctx);
        ctx.ThrowIfCancelled();

        var isPassword = IsPasswordField(_s, window, element, target);
        ctx.Gate.EnsureNotPasswordField(isPassword, target == null ? "the focused element" : target.TargetDescription);

        var wasForeground = WindowActivation.IsForeground(window);
        if (!wasForeground)
        {
            WindowActivation.BringToForeground(window);
        }
        element?.Element.Focus();
        ctx.Gate.EnsureForeground(window);
        ctx.ThrowIfCancelled();

        // The focus watch gives the focus a moment to arrive, so the probe's baseline already shows it.
        var focus = text.Length > 0 ? new FocusWatch(_s, window, element) : null;
        using var probe = ActionArgs.WantSettle(arguments, ctx, _s, window) ? SettleProbe.Begin(_s, window) : null;
        var typed = 0;
        if (focus != null)
        {
            typed = await TextTyper.TypeAsync(_s, ctx, window, focus, text, mode, delayMs, "the typing");

            if (probe == null)
            {
                // Give the injected keystrokes a moment to be consumed by the target before anything
                // else happens. The synthetic input sits in the thread/input queue while the next UIA
                // call (e.g. an Invoke on a button) can be dispatched first and overtake it, so a
                // subsequent action may observe stale text. This is a best-effort grace period, not a
                // guaranteed OS queue drain.
                await Task.Delay(100, ctx.Cancel);
            }
        }
        if (submit)
        {
            ctx.ThrowIfCancelled();
            ctx.Gate.ThrowIfUserActive("the submit key", ctx);
            ctx.Gate.EnsureForeground(window);
            if (await KeyActivationGate.ConfirmAsync(_s, ctx, window, Array.Empty<VirtualKeyShort>(), VirtualKeyShort.RETURN,
                    $"The key was not sent; {typed} character(s) were typed before it."))
            {
                // A confirmation dialog takes the foreground and answering it is user input: check both again.
                ctx.Gate.ThrowIfUserActive("the submit key", ctx);
                ctx.Gate.EnsureForeground(window);
            }
            try
            {
                HeldInput.Press(VirtualKeyShort.RETURN, ctx.Cancel);
                await Task.Delay(15, ctx.Cancel);
            }
            finally
            {
                HeldInput.Release(VirtualKeyShort.RETURN);
            }
            if (probe == null)
            {
                // Same best-effort grace after the Enter release so a following UIA action cannot
                // overtake the just-submitted input.
                await Task.Delay(100, ctx.Cancel);
            }
        }
        var screen = probe == null ? null : await probe.WaitAsync(ctx.Config.SettleMaxMs, ctx.Cancel);

        return JsonResult(new
        {
            ok = true,
            method = "type",
            mode,
            target = target?.TargetDescription ?? "focused element",
            typed,
            submit,
            window = window.Handle,
            screen = screen?.ToJson()
        });
    }

    /// <summary>Live IsPassword when readable; falls back to what the snapshot recorded.</summary>
    internal static bool IsPasswordField(Services services, WindowInfo window, ResolvedElement? element, ResolvedTarget? target)
    {
        try
        {
            if (element != null && element.Element.Properties.IsPassword.ValueOrDefault)
            {
                return true;
            }
            if (element == null)
            {
                var focused = services.Session.AutomationFor(window).FocusedElement();
                return focused?.Properties.IsPassword.ValueOrDefault ?? false;
            }
        }
        catch
        {
            // Fall back to what the snapshot recorded.
        }
        return target?.Element?.Meta.IsPassword ?? false;
    }
}

/// <summary>
/// Fills a ref/mark element with a value: ValuePattern.SetValue when supported and writable (with read-back
/// verification), otherwise focus + select-all + type. Password fields are refused. Audit-redacted. Either
/// way the window settles afterwards and the result reports what changed.
/// </summary>
public sealed class FillTool : ToolBase
{
    private readonly Services _s;

    public FillTool(Services services)
    {
        _s = services;
    }

    public override string Name => "windows_fill";
    public override ToolKind Kind => ToolKind.Action;
    public override IReadOnlyList<string> RedactedArguments => new[] { "value" };

    /// <summary>The typing fallback is paced like windows_type.</summary>
    public override TimeSpan? Timeout => TimeSpan.FromSeconds(120);

    public override string Description =>
        "Sets the value of an input element (ref or mark required). Prefers the UIA Value pattern (works even " +
        "when the window is not foreground, verified by reading the value back), otherwise focuses the element " +
        "and types with ctrl+a first. Password fields are refused in normal mode (YOLO bypasses the check) " +
        "(password_field). Returns method (value|type) and verified (read-back true/false; null when typed). " +
        ActionArgs.ScreenDescription;

    public override object InputSchema => new
    {
        type = "object",
        properties = new
        {
            @ref = new { type = "string", description = "Element ref from windows_snapshot (required)" },
            mark = new { type = "integer", description = "Mark number from the latest set-of-marks screenshot" },
            value = new { type = "string", description = "New value (empty string clears via select-all + delete)" },
            settle = ActionArgs.SettleProperty
        },
        required = new[] { "value" }
    };

    public override async Task<McpToolResult> ExecuteAsync(JsonElement? arguments, ToolContext ctx)
    {
        if (!HasArgument(arguments, "value"))
        {
            throw new ToolException("bad_request", "value is required.",
                "Pass the new value as a string (empty string clears the field).");
        }
        var value = GetStringArgument(arguments, "value") ?? "";
        var target = TargetResolver.Resolve(_s, arguments);
        if (target.Element == null)
        {
            throw new ToolException("bad_request", "windows_fill needs ref or mark.",
                "Snapshot the window (windows_snapshot) and pass a ref, or use windows_type to type into the focused element.");
        }

        var window = target.Window;
        var element = target.Element;
        await ctx.Gate.EnsureControlAsync(window, ctx);
        ctx.ThrowIfCancelled();
        ctx.Gate.EnsureNotPasswordField(TypeTool.IsPasswordField(_s, window, element, target), target.TargetDescription);

        var wantSettle = ActionArgs.WantSettle(arguments, ctx, _s, window);
        SettleProbe? probe = null;
        try
        {
            var method = "";
            bool? verified = null;
            try
            {
                if (element.Element.Patterns.Value.IsSupported)
                {
                    var vp = element.Element.Patterns.Value.Pattern;
                    if (!vp.IsReadOnly.ValueOrDefault)
                    {
                        probe = wantSettle ? SettleProbe.Begin(_s, window) : null;
                        vp.SetValue(value);
                        verified = string.Equals(vp.Value.ValueOrDefault, value, StringComparison.Ordinal);
                        method = "value";
                    }
                }
            }
            catch
            {
                // Value pattern advertised but failed; fall back to focus + type.
            }

            if (method.Length == 0)
            {
                // The typing fallback activates the window and focuses the element first, so it takes its
                // own baseline once that is done.
                probe?.Dispose();
                probe = null;
                var wasForeground = WindowActivation.IsForeground(window);
                if (!wasForeground)
                {
                    WindowActivation.BringToForeground(window);
                }
                element.Element.Focus();
                ctx.Gate.EnsureForeground(window);
                ctx.ThrowIfCancelled();
                var focus = new FocusWatch(_s, window, element);
                probe = wantSettle ? SettleProbe.Begin(_s, window) : null;
                try
                {
                    HeldInput.Press(VirtualKeyShort.CONTROL, ctx.Cancel);
                    HeldInput.Press(VirtualKeyShort.KEY_A, ctx.Cancel);
                    await Task.Delay(15, ctx.Cancel);
                }
                finally
                {
                    HeldInput.Release(VirtualKeyShort.KEY_A);
                    HeldInput.Release(VirtualKeyShort.CONTROL);
                }
                await Task.Delay(15, ctx.Cancel);
                if (value.Length > 0)
                {
                    await TextTyper.TypeAsync(_s, ctx, window, focus, value, TextTyper.Unicode, 0, "the fill typing");
                }
                else
                {
                    ctx.ThrowIfCancelled();
                    ctx.Gate.ThrowIfUserActive("the clear key", ctx);
                    ctx.Gate.EnsureForeground(window);
                    try
                    {
                        HeldInput.Press(VirtualKeyShort.DELETE, ctx.Cancel);
                        await Task.Delay(15, ctx.Cancel);
                    }
                    finally
                    {
                        HeldInput.Release(VirtualKeyShort.DELETE);
                    }
                }
                method = "type";

                if (probe == null)
                {
                    // Same best-effort grace as windows_type: injected keystrokes can still be sitting in
                    // the input queue when a subsequent UIA call runs, and that call can overtake them.
                    // Not a guaranteed OS queue drain — just a short window for the target to consume
                    // the input before the typed value is verified/returned.
                    await Task.Delay(100, ctx.Cancel);
                }
            }
            var screen = probe == null ? null : await probe.WaitAsync(ctx.Config.SettleMaxMs, ctx.Cancel);

            return JsonResult(new
            {
                ok = true,
                method,
                target = target.TargetDescription,
                value_length = value.Length,
                verified,
                window = window.Handle,
                screen = screen?.ToJson()
            });
        }
        finally
        {
            probe?.Dispose();
        }
    }
}
