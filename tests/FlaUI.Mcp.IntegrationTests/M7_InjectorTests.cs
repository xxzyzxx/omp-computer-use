using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Definitions;
using FlaUI.Core.WindowsAPI;
using PlaywrightWindows.Mcp.Core;
using PlaywrightWindows.Mcp.Safety;

namespace FlaUI.Mcp.IntegrationTests;

/// <summary>
/// M7 — The shared injector and the freshness gate against live windows: fast x,y clicks that land where
/// they should, stale_image (user input, moved window, per batch step), userInputSinceObservation, Unicode
/// and key-mode typing, focus_changed, and the kill chord through the keyboard hook.
/// </summary>
[Collection("TestApps")]
public class M7_InjectorTests
{
    private readonly TestAppFixture _f;

    public M7_InjectorTests(TestAppFixture fixture) => _f = fixture;

    private static int ClickCount(string snapshot)
    {
        var m = Regex.Match(snapshot, @"Click count: (\d+)");
        return m.Success ? int.Parse(m.Groups[1].Value) : -1;
    }

    /// <summary>Screenshots the window and returns image x,y of the centre of a named element plus the image id.</summary>
    private async Task<(int X, int Y, string ImageId, int PhysicalX, int PhysicalY)> ShootAsync(string handle, string name, string role)
    {
        var snap = await _f.Call("windows_snapshot", new { window = handle });
        Assert.False(snap.IsError, snap.RawText);
        var line = TestAppFixture.FindLine(snap.Untrusted, name, role);
        Assert.True(line != null, $"No {role} \"{name}\" in: {snap.Untrusted}");
        var bounds = TestAppFixture.Bounds(line!);
        Assert.NotNull(bounds);
        var cx = bounds!.Value.x + bounds.Value.w / 2;
        var cy = bounds.Value.y + bounds.Value.h / 2;

        var shot = await _f.Call("windows_screenshot", new { window = handle });
        Assert.False(shot.IsError, shot.RawText);
        var frame = _f.FunctionalServices.Frames.Last!;
        var point = frame.FromPhysical(cx, cy);
        return ((int)Math.Round(point.X), (int)Math.Round(point.Y), frame.Id, cx, cy);
    }

    private async Task SelectTabAsync(string handle, string tab)
    {
        var tabRef = TestAppFixture.FindRef(_f.TakeSnapshot(handle), tab, "tab");
        Assert.NotNull(tabRef);
        var click = await _f.Call("windows_click", new Dictionary<string, object?> { ["ref"] = tabRef });
        Assert.False(click.IsError, click.RawText);
    }

    private async Task<string> ReadAsync(string elementRef)
    {
        var text = await _f.Call("windows_get_text", new Dictionary<string, object?> { ["ref"] = elementRef });
        Assert.False(text.IsError, text.RawText);
        return text.Untrusted ?? "";
    }

    [Fact]
    public async Task XyClick_IsFast_LandsOnTarget_AndGoesStaleAfterUserInput()
    {
        var handle = _f.WinFormsHandle;
        Assert.False((await _f.Call("windows_focus", new { window = handle })).IsError);
        var before = ClickCount(_f.TakeSnapshot(handle));
        var (x, y, imageId, cx, cy) = await ShootAsync(handle, "Click Me", "button");

        // settle=false: the bound is about the pointer move, not the wait for the window to settle afterwards.
        var sw = Stopwatch.StartNew();
        var click = await _f.Call("windows_click", new Dictionary<string, object?> { ["x"] = x, ["y"] = y, ["image_id"] = imageId, ["settle"] = false });
        sw.Stop();
        Assert.False(click.IsError, click.RawText);
        Assert.Equal("mouse", click.Header!["method"]?.ToString());
        Assert.True(Math.Abs((int)click.Header["physical"]!["x"]! - cx) <= 2 && Math.Abs((int)click.Header["physical"]!["y"]! - cy) <= 2, click.RawText);
        // The FlaUI pointer move this replaced took a median of 1.8 s per mouse click.
        Assert.True(sw.ElapsedMilliseconds < 600, $"An x,y click took {sw.ElapsedMilliseconds} ms.");
        Assert.Null(click.Header["userInputSinceObservation"]);
        Assert.Equal(before + 1, ClickCount(_f.TakeSnapshot(handle)));

        // The user touches the mouse: the image the coordinates came from is now older than their input.
        (x, y, imageId, _, _) = await ShootAsync(handle, "Click Me", "button");
        await Task.Delay(40);
        _f.FunctionalState.NoteUserInput("mouse");
        var stale = await _f.Call("windows_click", new Dictionary<string, object?> { ["x"] = x, ["y"] = y, ["image_id"] = imageId });
        Assert.True(stale.IsError, stale.RawText);
        Assert.Equal("stale_image", stale.Header!["code"]?.ToString());
        Assert.Equal("user_input", stale.Header["data"]?["reason"]?.ToString());
        Assert.True((bool?)stale.Header["userInputSinceObservation"], stale.RawText);
        Assert.Equal(before + 1, ClickCount(_f.TakeSnapshot(handle)));

        // A fresh screenshot makes the same click valid again, and the notice is not repeated.
        await Task.Delay(40);
        (x, y, imageId, _, _) = await ShootAsync(handle, "Click Me", "button");
        var again = await _f.Call("windows_click", new Dictionary<string, object?> { ["x"] = x, ["y"] = y, ["image_id"] = imageId });
        Assert.False(again.IsError, again.RawText);
        Assert.Null(again.Header!["userInputSinceObservation"]);
        Assert.Equal(before + 2, ClickCount(_f.TakeSnapshot(handle)));
    }

    [Fact]
    public async Task XyClick_AfterASmallControlAtTheTargetChanged_IsStale_AndGoesThroughWhenNothingChanged()
    {
        var handle = _f.WinFormsHandle;
        Assert.False((await _f.Call("windows_focus", new { window = handle })).IsError);
        var window = _f.GetWinFormsWindow()!;
        var swatch = window.FindFirstDescendant(cf => cf.ByAutomationId("Swatch"));
        var clicks = window.FindFirstDescendant(cf => cf.ByAutomationId("SwatchClicksLabel"));
        var darken = window.FindFirstDescendant(cf => cf.ByAutomationId("DarkenSwatchCheckbox"))?.AsCheckBox();
        Assert.True(swatch != null && clicks != null && darken != null, "The test app has no swatch row.");
        var darkenRef = TestAppFixture.FindRef(_f.TakeSnapshot(handle), "Darken swatch", "checkbox");
        Assert.NotNull(darkenRef);
        if (darken!.IsChecked == true) darken.Toggle();
        var bounds = swatch!.BoundingRectangle;
        int cx = bounds.X + bounds.Width / 2, cy = bounds.Y + bounds.Height / 2;
        int Clicks() => int.Parse(Regex.Match(clicks!.Name, @"\d+").Value);
        var before = Clicks();

        // A monitor capture (the foreground window's monitor): there the swatch is a fraction of one 64x40
        // thumbnail cell, so only the patch around the target can see it change.
        async Task<(double X, double Y, string ImageId)> ShootMonitorAsync()
        {
            var shot = await _f.Call("windows_screenshot", new { });
            Assert.False(shot.IsError, shot.RawText);
            var frame = _f.FunctionalServices.Frames.Last!;
            var point = frame.FromPhysical(cx, cy);
            return (point.X, point.Y, frame.Id);
        }

        try
        {
            var (x, y, imageId) = await ShootMonitorAsync();
            // The checkbox darkens the swatch through a UI Automation pattern: the pointer stays where it was.
            var toggle = await _f.Call("windows_click", new Dictionary<string, object?> { ["ref"] = darkenRef });
            Assert.False(toggle.IsError, toggle.RawText);
            Assert.Contains(toggle.Header!["method"]?.ToString(), new[] { "invoke", "toggle" });
            Assert.Equal(true, darken.IsChecked);

            var stale = await _f.Call("windows_click", new Dictionary<string, object?> { ["x"] = x, ["y"] = y, ["image_id"] = imageId });
            Assert.True(stale.IsError, stale.RawText);
            Assert.Equal("stale_image", stale.Header!["code"]?.ToString());
            // The thumbnail checks run first and report pixels_changed: this reason means only the patch saw it.
            Assert.Equal("pixels_changed_at_target", stale.Header["data"]?["reason"]?.ToString());
            Assert.Contains("cells changed around physical", stale.Header["message"]!.ToString());
            Assert.Equal(before, Clicks());

            // Nothing changed since this screenshot: the same click goes through.
            (x, y, imageId) = await ShootMonitorAsync();
            var click = await _f.Call("windows_click", new Dictionary<string, object?> { ["x"] = x, ["y"] = y, ["image_id"] = imageId });
            Assert.False(click.IsError, click.RawText);
            Assert.Equal("mouse", click.Header!["method"]?.ToString());
            Assert.Equal(before + 1, Clicks());
        }
        finally
        {
            if (darken.IsChecked == true) darken.Toggle();
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left, Top, Right, Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X, Y;
    }

    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hWnd, out RECT rect);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr hWnd, IntPtr after, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(POINT point);
    [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr hWnd, uint flags);

    private static IntPtr TopWindowAt(int x, int y) => GetAncestor(WindowFromPoint(new POINT { X = x, Y = y }), 2);

    [Fact]
    public async Task XyClick_OnWindowCapture_GoesToThatWindow_NeverToTheOneCoveringIt()
    {
        const uint NoActivate = 0x0010;
        IntPtr top = IntPtr.Zero, topMost = new(-1), notTopMost = new(-2);
        var handle = _f.WinFormsHandle;
        var target = _f.FunctionalSession.HwndForHandle(handle)!.Value;
        var cover = _f.FunctionalSession.HwndForHandle(_f.WpfHandle)!.Value;
        Assert.True(GetWindowRect(target, out var area));
        Assert.True(GetWindowRect(cover, out var home));
        var before = ClickCount(_f.TakeSnapshot(handle));
        try
        {
            // Another application's window lies over the whole target. A window capture still shows the target.
            Assert.True(SetWindowPos(cover, top, area.Left, area.Top, area.Right - area.Left, area.Bottom - area.Top, NoActivate));
            Assert.False((await _f.Call("windows_focus", new { window = _f.WpfHandle })).IsError);
            var (x, y, imageId, cx, cy) = await ShootAsync(handle, "Click Me", "button");
            Assert.Equal(cover, TopWindowAt(cx, cy));

            // The click belongs to the window in the image: it is brought forward and receives the click.
            var click = await _f.Call("windows_click", new Dictionary<string, object?> { ["x"] = x, ["y"] = y, ["image_id"] = imageId });
            Assert.False(click.IsError, click.RawText);
            Assert.Equal(handle, click.Header!["window"]?.ToString());
            Assert.Equal(before + 1, ClickCount(_f.TakeSnapshot(handle)));

            // A cover that stays on top: nothing is clicked, least of all the covering window.
            Assert.True(SetWindowPos(cover, topMost, area.Left, area.Top, area.Right - area.Left, area.Bottom - area.Top, NoActivate));
            (x, y, imageId, cx, cy) = await ShootAsync(handle, "Click Me", "button");
            Assert.Equal(cover, TopWindowAt(cx, cy));
            var refused = await _f.Call("windows_click", new Dictionary<string, object?> { ["x"] = x, ["y"] = y, ["image_id"] = imageId });
            Assert.True(refused.IsError, refused.RawText);
            Assert.Equal("occluded", refused.Header!["code"]?.ToString());
            Assert.Equal(before + 1, ClickCount(_f.TakeSnapshot(handle)));
        }
        finally
        {
            SetWindowPos(cover, notTopMost, home.Left, home.Top, home.Right - home.Left, home.Bottom - home.Top, NoActivate);
        }
    }

    [Fact]
    public async Task Key_RefusesTheKillSwitchChord_BeforeSendingAnything()
    {
        var handle = _f.WinFormsHandle;
        var hotkey = _f.FunctionalConfig.KillSwitchHotkey;

        var alone = await _f.Call("windows_key", new Dictionary<string, object?> { ["window"] = handle, ["keys"] = hotkey });
        Assert.True(alone.IsError, alone.RawText);
        Assert.Equal("kill_switch_chord", alone.Header!["code"]?.ToString());

        // In a sequence the refusal comes before the first chord: no half-sent sequence.
        await SelectTabAsync(handle, "Forms");
        try
        {
            var name = TestAppFixture.FindRef(_f.TakeSnapshot(handle), "Name", "textbox");
            Assert.NotNull(name);
            Assert.False((await _f.Call("windows_fill", new Dictionary<string, object?> { ["ref"] = name, ["value"] = "kept" })).IsError);
            var sequence = await _f.Call("windows_key", new Dictionary<string, object?>
            {
                ["ref"] = name, ["keys"] = new[] { "ctrl+a", "delete", hotkey }
            });
            Assert.True(sequence.IsError, sequence.RawText);
            Assert.Equal("kill_switch_chord", sequence.Header!["code"]?.ToString());
            Assert.Equal("kept", (await ReadAsync(name!)).Trim());
        }
        finally
        {
            await SelectTabAsync(handle, "Buttons");
        }
    }

    [Fact]
    public async Task RefClick_AfterUserInput_SaysSoOnce()
    {
        var handle = _f.WinFormsHandle;
        var clickMe = TestAppFixture.FindRef(_f.TakeSnapshot(handle), "Click Me", "button");
        Assert.NotNull(clickMe);
        await Task.Delay(40);
        _f.FunctionalState.NoteUserInput("keyboard");

        var first = await _f.Call("windows_click", new Dictionary<string, object?> { ["ref"] = clickMe });
        Assert.False(first.IsError, first.RawText);
        Assert.True((bool?)first.Header!["userInputSinceObservation"], first.RawText);

        var second = await _f.Call("windows_click", new Dictionary<string, object?> { ["ref"] = clickMe });
        Assert.False(second.IsError, second.RawText);
        Assert.Null(second.Header!["userInputSinceObservation"]);
    }

    [Fact]
    public async Task Batch_ChecksEveryStep_AnXyStepAfterTheWindowMovedIsStale()
    {
        var handle = _f.WinFormsHandle;
        var window = _f.GetWinFormsWindow()!;
        window.Patterns.Window.Pattern.SetWindowVisualState(WindowVisualState.Normal);
        Assert.False((await _f.Call("windows_focus", new { window = handle })).IsError);
        try
        {
            var before = ClickCount(_f.TakeSnapshot(handle));
            var (x, y, imageId, _, _) = await ShootAsync(handle, "Click Me", "button");

            var batch = await _f.Call("windows_batch", new Dictionary<string, object?>
            {
                ["window"] = handle,
                ["return"] = "none",
                ["steps"] = new object[]
                {
                    new { action = "focus", window = handle, state = "maximized" },
                    new { action = "click", x, y, image_id = imageId },
                    new { action = "click", x, y, image_id = imageId }
                }
            });

            Assert.False(batch.IsError, batch.RawText);
            Assert.False((bool)batch.Header!["ok"]!);
            var results = batch.Header["results"]!.AsArray();
            Assert.Equal(2, results.Count);
            Assert.True((bool)results[0]!["ok"]!, results[0]!.ToJsonString());
            Assert.Equal("stale_image", results[1]!["code"]?.ToString());
            Assert.Contains("moved or was resized", results[1]!["summary"]!.ToString());
            Assert.Equal(1, (int)batch.Header["stopped_at"]!);
            Assert.Equal(before, ClickCount(_f.TakeSnapshot(handle)));
        }
        finally
        {
            window.Patterns.Window.Pattern.SetWindowVisualState(WindowVisualState.Normal);
        }
    }

    [Fact]
    public async Task Type_UnicodeAndKeysModes_ArriveExactly()
    {
        var handle = _f.WinFormsHandle;
        await SelectTabAsync(handle, "Forms");
        try
        {
            var snap = _f.TakeSnapshot(handle);
            var name = TestAppFixture.FindRef(snap, "Name", "textbox");
            var notes = TestAppFixture.FindRef(snap, "Notes", "textbox");
            Assert.NotNull(name);
            Assert.NotNull(notes);

            // Accents, an em dash, an emoji outside the BMP and a combining mark: none of them is on a US layout.
            const string text = "Zoë — naïve 😀 e\u0301 done";
            Assert.False((await _f.Call("windows_fill", new Dictionary<string, object?> { ["ref"] = name, ["value"] = "" })).IsError);
            var typed = await _f.Call("windows_type", new Dictionary<string, object?> { ["ref"] = name, ["text"] = text });
            Assert.False(typed.IsError, typed.RawText);
            Assert.Equal("unicode", typed.Header!["mode"]?.ToString());
            Assert.Equal(text.Length, (int)typed.Header["typed"]!);
            Assert.Equal(text, await ReadAsync(name!));

            Assert.False((await _f.Call("windows_fill", new Dictionary<string, object?> { ["ref"] = name, ["value"] = "" })).IsError);
            const string ascii = "Hello, World! (123) + [abc]";
            var keys = await _f.Call("windows_type", new Dictionary<string, object?> { ["ref"] = name, ["text"] = ascii, ["mode"] = "keys" });
            Assert.False(keys.IsError, keys.RawText);
            Assert.Equal("keys", keys.Header!["mode"]?.ToString());
            Assert.Equal(ascii, await ReadAsync(name!));

            // Line breaks are Enter key presses, whatever form they have in the text.
            Assert.False((await _f.Call("windows_fill", new Dictionary<string, object?> { ["ref"] = notes, ["value"] = "" })).IsError);
            var lines = await _f.Call("windows_type", new Dictionary<string, object?> { ["ref"] = notes, ["text"] = "one\ntwo\r\nthree" });
            Assert.False(lines.IsError, lines.RawText);
            Assert.Equal(new[] { "one", "two", "three" }, (await ReadAsync(notes!)).Split("\r\n"));

            var bad = await _f.Call("windows_type", new Dictionary<string, object?> { ["ref"] = name, ["text"] = "x", ["mode"] = "telepathy" });
            Assert.Equal("bad_request", bad.Header!["code"]?.ToString());
        }
        finally
        {
            await SelectTabAsync(handle, "Buttons");
        }
    }

    [Fact]
    public async Task Type_WhenFocusMovesToAnotherField_StopsWithFocusChanged()
    {
        var handle = _f.WinFormsHandle;
        await SelectTabAsync(handle, "Forms");
        try
        {
            var snap = _f.TakeSnapshot(handle);
            var name = TestAppFixture.FindRef(snap, "Name", "textbox");
            var jump = TestAppFixture.FindRef(snap, "Jump", "textbox");
            Assert.NotNull(name);
            Assert.True(jump != null, $"The test app has no Jump box: {snap}");
            Assert.False((await _f.Call("windows_fill", new Dictionary<string, object?> { ["ref"] = name, ["value"] = "" })).IsError);
            Assert.False((await _f.Call("windows_fill", new Dictionary<string, object?> { ["ref"] = jump, ["value"] = "" })).IsError);

            // The Jump box hands the focus to the Name box after five characters.
            var text = new string('x', 80);
            var typed = await _f.Call("windows_type", new Dictionary<string, object?> { ["ref"] = jump, ["text"] = text });

            Assert.True(typed.IsError, $"Expected focus_changed, got: {typed.RawText}");
            Assert.Equal("focus_changed", typed.Header!["code"]?.ToString());
            Assert.Contains("\"Name\"", typed.Header["message"]!.ToString());
            var sent = (int)typed.Header["data"]!["typed"]!;
            // Typing stops at the first chunk boundary after the app moved the focus, far short of the text.
            Assert.InRange(sent, TypingPlan.MaxUnits, 3 * TypingPlan.MaxUnits);
            Assert.Equal(5, (await ReadAsync(jump!)).Length);
            Assert.Equal(sent - 5, (await ReadAsync(name!)).Length);
        }
        finally
        {
            await SelectTabAsync(handle, "Buttons");
        }
    }

    // ----- kill chord and input classification through real low-level hooks -----

    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT
    {
        public ushort wVk;
        public ushort wScan;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Explicit, Size = 32)]
    private struct InputUnion
    {
        [FieldOffset(0)] public KEYBDINPUT ki;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT
    {
        public uint type;
        public InputUnion U;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

    /// <summary>Key events as any other program would inject them: flagged injected by Windows, no signature.</summary>
    private static void SendUnsigned(params (ushort Vk, bool Up)[] keys)
    {
        var inputs = keys.Select(k => new INPUT
        {
            type = 1,
            U = new InputUnion { ki = new KEYBDINPUT { wVk = k.Vk, dwFlags = k.Up ? 2u : 0u } }
        }).ToArray();
        Assert.Equal((uint)inputs.Length, SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<INPUT>()));
    }

    [Fact]
    public async Task KillChord_ReachesEveryInstanceOnce_AndOnlyUnsignedInputCountsAsTheUser()
    {
        const ushort Ctrl = 0xA2, Alt = 0xA4, Shift = 0xA0, F22 = 0x85;
        const string hotkey = "ctrl+alt+shift+f22";
        var config = new ServerConfig { GrantsPath = "", BlockHarnessTerminal = false };
        var state = new SafetyState(config);
        int firstFired = 0, secondFired = 0;

        // Two "server instances": the first owns the system hotkey, the second cannot register it.
        using var first = new KillSwitch(_f.Ui, hotkey, () => Interlocked.Increment(ref firstFired));
        using var firstHooks = new InputMonitor(_f.Ui, state, config, first);
        using var second = new KillSwitch(_f.Ui, hotkey, () => Interlocked.Increment(ref secondFired));
        using var secondHooks = new InputMonitor(_f.Ui, state, config, second);
        Assert.True(first.Registered, "The first instance should own the hotkey.");
        Assert.False(second.Registered, "A hotkey has one owner system-wide.");
        Assert.Equal("active", firstHooks.KillChordStatus);
        Assert.Equal("active", secondHooks.KillChordStatus);

        SendUnsigned((Ctrl, false), (Alt, false), (Shift, false), (F22, false), (F22, true), (Shift, true), (Alt, true), (Ctrl, true));

        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < 3000 && (Volatile.Read(ref firstFired) == 0 || Volatile.Read(ref secondFired) == 0))
        {
            await Task.Delay(20);
        }
        await Task.Delay(400); // past the debounce: a second fire for the same press would have arrived by now
        Assert.Equal(1, Volatile.Read(ref firstFired));   // hook and hotkey saw the press: one fire
        Assert.Equal(1, Volatile.Read(ref secondFired));  // hook only: still fires
        Assert.Equal("keyboard", state.LastUserInputKind); // injected without our signature = the user

        // The same key from this server's injector is signed and must not count as user input. The real
        // user may touch the keyboard or mouse during a test run, so allow a few attempts.
        var quiet = false;
        for (var attempt = 0; attempt < 6 && !quiet; attempt++)
        {
            var tick = state.LastUserInputTick;
            Injector.Tap(VirtualKeyShort.F22);
            await Task.Delay(150);
            quiet = state.LastUserInputTick == tick;
        }
        Assert.True(quiet, "Signed input from the injector was counted as user input.");
        Assert.Equal(1, Volatile.Read(ref firstFired));
    }
}
