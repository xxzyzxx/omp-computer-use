using FlaUI.Core.Definitions;
using FlaUI.Core.WindowsAPI;
using PlaywrightWindows.Mcp.Core;

namespace PlaywrightWindows.Mcp.Tools;

/// <summary>What a chord does to the focused control when it is an activation key.</summary>
public enum KeyActivation
{
    None,
    /// <summary>Enter: activates the focused button, or from any other control the window's default button.</summary>
    Enter,
    /// <summary>Space: activates the focused control.</summary>
    Space
}

/// <summary>
/// Keyboard activation goes through the same risky-name confirmation as a click (normal mode only): Enter on
/// a focused "Delete permanently" button, or Enter in a text box whose dialog's default button is "Delete
/// permanently", presses that button exactly as a click on it would. Closing chords (Alt+F4, Ctrl+W) are not
/// gated: they act on the window's Close button, whose name matches no risky pattern, as clicking it would.
/// Used per chord by windows_key, before the submit Enter of windows_type and before each line break typed.
/// </summary>
internal static class KeyActivationGate
{
    private const int MaxButtons = 80;

    /// <summary>
    /// Enter/Return with no modifier, Ctrl, Shift or Ctrl+Shift (Alt and Win make it another command); Space
    /// with no modifier. Pure; unit-tested.
    /// </summary>
    public static KeyActivation Classify(IReadOnlyCollection<VirtualKeyShort> modifiers, VirtualKeyShort key)
    {
        if (key == VirtualKeyShort.RETURN)
        {
            return modifiers.All(m => m is VirtualKeyShort.CONTROL or VirtualKeyShort.LCONTROL or VirtualKeyShort.RCONTROL
                    or VirtualKeyShort.SHIFT or VirtualKeyShort.LSHIFT or VirtualKeyShort.RSHIFT)
                ? KeyActivation.Enter
                : KeyActivation.None;
        }
        return key == VirtualKeyShort.SPACE && modifiers.Count == 0 ? KeyActivation.Space : KeyActivation.None;
    }

    /// <summary>How long to wait for the window to come back to the foreground after a confirmation dialog.</summary>
    private const int RefocusWaitMs = 500;

    /// <summary>
    /// Runs the names of the controls an activation chord would press through the risky-name gate: the focused
    /// element, and for Enter on anything but a button also the default button of the foreground window (which
    /// the caller's focus check has just confirmed is the target or another window of its process). Call right
    /// before the chord goes out. Throws needs_user_confirmation ending in <paramref name="notSent"/> when the
    /// human does not confirm. When the human allows, the confirmation dialog has had the foreground: the
    /// window is brought back, and the key goes out only if it would still press exactly what was checked
    /// (otherwise focus_changed: an approval never covers another control). Returns true when it looked at
    /// the screen (normal mode, activation chord), so the caller checks user activity and the foreground again
    /// before sending.
    /// </summary>
    public static async Task<bool> ConfirmAsync(Services services, ToolContext ctx, WindowInfo window,
        IReadOnlyCollection<VirtualKeyShort> modifiers, VirtualKeyShort key, string notSent, int? chordsSent = null)
    {
        // YOLO answers every confirmation itself; skip the lookups as well.
        if (ctx.Config.Yolo) return false;
        var activation = Classify(modifiers, key);
        if (activation == KeyActivation.None) return false;

        // What the key would press, read before any prompt: a confirmation dialog takes the foreground.
        var top = ForegroundRoot(window);
        var (focusedName, isButton) = Focused(services, window);
        var defaultName = activation == KeyActivation.Enter && !isButton ? DefaultButtonName(services, window, top) : null;

        var action = activation == KeyActivation.Enter ? "press Enter on" : "press Space on";
        var approvedFocused = await ctx.Gate.ConfirmRiskyAsync(focusedName, action, window, ctx, notSent, chordsSent);
        var approvedDefault = defaultName != null && await ctx.Gate.ConfirmRiskyAsync(defaultName, action, window, ctx, notSent, chordsSent);
        if (approvedFocused || approvedDefault)
        {
            await RefocusAsync(services, top, ctx);
            var (nowName, nowButton) = Focused(services, window);
            var nowDefault = activation == KeyActivation.Enter && !nowButton ? DefaultButtonName(services, window, top) : null;
            if (nowName != focusedName || nowButton != isButton || nowDefault != defaultName)
            {
                var approved = approvedFocused ? focusedName : defaultName;
                throw new ToolException("focus_changed",
                    $"What the key would press changed while the confirmation was open (focus is now on \"{nowName}\"); the approval was for \"{approved}\". {notSent}",
                    "windows_snapshot the window, focus the control you mean and send the key again; an approval only covers the control it named.")
                {
                    Payload = new { approved, focused = nowName, chords_sent = chordsSent }
                };
            }
        }
        return true;
    }

    /// <summary>The top-level window that has the foreground (it receives the key); the target window when none does.</summary>
    private static IntPtr ForegroundRoot(WindowInfo window)
    {
        var foreground = Native.GetForegroundWindow();
        var root = foreground == IntPtr.Zero ? IntPtr.Zero : Native.GetAncestor(foreground, Native.GA_ROOT);
        return root != IntPtr.Zero ? root : window.Hwnd;
    }

    /// <summary>
    /// After an approval: brings <paramref name="top"/> back to the foreground when the confirmation dialog left
    /// it elsewhere, waiting up to <see cref="RefocusWaitMs"/> for it. A window that does not come back is left
    /// to the caller's foreground check.
    /// </summary>
    private static async Task RefocusAsync(Services services, IntPtr top, ToolContext ctx)
    {
        if (services.Session.TryGetWindowInfo(top) is not { } info || WindowActivation.IsForeground(info)) return;
        WindowActivation.BringToForeground(info);
        var until = Environment.TickCount64 + RefocusWaitMs;
        while (!WindowActivation.IsForeground(info) && Environment.TickCount64 < until)
        {
            await Task.Delay(25, ctx.Cancel);
        }
    }

    /// <summary>Name of the element with keyboard focus and whether it is a button; (null, false) when UIA does not answer.</summary>
    private static (string? Name, bool IsButton) Focused(Services services, WindowInfo window)
    {
        try
        {
            var element = services.Session.AutomationFor(window).FocusedElement();
            if (element == null) return (null, false);
            return (element.Properties.Name.ValueOrDefault, element.Properties.ControlType.ValueOrDefault == ControlType.Button);
        }
        catch
        {
            return (null, false);
        }
    }

    /// <summary>
    /// The first of at most <see cref="MaxButtons"/> buttons of the top-level window <paramref name="top"/> whose
    /// LegacyIAccessible state carries STATE_SYSTEM_DEFAULT; null when there is none, and when anything fails.
    /// </summary>
    private static string? DefaultButtonName(Services services, WindowInfo window, IntPtr top)
    {
        try
        {
            var automation = services.Session.AutomationFor(window);
            var root = automation.FromHandle(top);
            foreach (var button in root.FindAllDescendants(automation.ConditionFactory.ByControlType(ControlType.Button)).Take(MaxButtons))
            {
                var legacy = button.Patterns.LegacyIAccessible.PatternOrDefault;
                if (legacy != null && legacy.State.ValueOrDefault.HasFlag(AccessibilityState.STATE_SYSTEM_DEFAULT))
                {
                    return button.Properties.Name.ValueOrDefault;
                }
            }
        }
        catch
        {
            // Any failure means no default button was found.
        }
        return null;
    }
}
