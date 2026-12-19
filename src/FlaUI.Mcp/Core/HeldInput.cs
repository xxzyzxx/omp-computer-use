using System.Drawing;
using FlaUI.Core.Input;
using FlaUI.Core.WindowsAPI;

namespace PlaywrightWindows.Mcp.Core;

/// <summary>
/// Tracks keys and mouse buttons this server is holding down (key chords, drags, clicks, hold_ms) so the kill
/// switch can release them instantly. All injection that holds state must go through <see cref="Press"/>/<see cref="MouseDown"/>.
/// The physical down and the tracking entry happen under the same lock, so a kill switch that fires before a
/// waiting press can never leave the input physically down after cleanup; pass a cancellation token to Press
/// so a press queued behind the lock is dropped instead of sent. Held input is a stack: everything is
/// released in reverse press order, the way a hand lets go of a chord.
/// </summary>
public static class HeldInput
{
    private readonly record struct Held(bool IsButton, VirtualKeyShort Key, MouseButton Button);

    private static readonly object Lock = new();
    private static readonly List<Held> Stack = new();

    public static void Press(VirtualKeyShort key, CancellationToken cancel = default)
    {
        lock (Lock)
        {
            cancel.ThrowIfCancellationRequested();
            var held = new Held(false, key, default);
            if (!Stack.Contains(held)) Stack.Add(held);
            Injector.KeyDown(key);
        }
    }

    public static void Release(VirtualKeyShort key)
    {
        lock (Lock)
        {
            var index = Stack.LastIndexOf(new Held(false, key, default));
            if (index < 0) return;
            Injector.KeyUp(key);
            Stack.RemoveAt(index);
        }
    }

    /// <summary>Button-down; with <paramref name="at"/> the pointer is placed there in the same input batch.</summary>
    public static void MouseDown(MouseButton button, CancellationToken cancel = default, Point? at = null)
    {
        lock (Lock)
        {
            cancel.ThrowIfCancellationRequested();
            var held = new Held(true, default, button);
            if (!Stack.Contains(held)) Stack.Add(held);
            Injector.ButtonDown(button, at);
        }
    }

    public static void MouseUp(MouseButton button, Point? at = null)
    {
        lock (Lock)
        {
            var index = Stack.LastIndexOf(new Held(true, default, button));
            if (index < 0) return;
            Injector.ButtonUp(button, at);
            Stack.RemoveAt(index);
        }
    }

    public static (int keys, int buttons) Snapshot()
    {
        var (gameKeys, gameButtons) = GameInput.Snapshot();
        lock (Lock)
        {
            var buttons = 0;
            foreach (var held in Stack)
            {
                if (held.IsButton) buttons++;
            }
            return (Stack.Count - buttons + gameKeys, buttons + gameButtons);
        }
    }

    /// <summary>Releases the tracked mouse buttons, newest first, and leaves keys alone (an aborted pointer move).</summary>
    public static void ReleaseButtons()
    {
        lock (Lock)
        {
            for (var i = Stack.Count - 1; i >= 0; i--)
            {
                if (!Stack[i].IsButton) continue;
                try { Injector.ButtonUp(Stack[i].Button); } catch { /* best effort */ }
                Stack.RemoveAt(i);
            }
        }
    }

    /// <summary>Releases exactly the tracked keys and buttons in reverse press order, swallowing injection errors.</summary>
    public static void ReleaseAll()
    {
        // Scan-code keys and buttons held by the game input path share the same kill-switch/timeout cleanup.
        try { GameInput.ReleaseAll(); } catch { /* best effort */ }
        lock (Lock)
        {
            for (var i = Stack.Count - 1; i >= 0; i--)
            {
                try
                {
                    if (Stack[i].IsButton) Injector.ButtonUp(Stack[i].Button);
                    else Injector.KeyUp(Stack[i].Key);
                }
                catch
                {
                    // best effort
                }
            }
            Stack.Clear();
        }
    }
}
