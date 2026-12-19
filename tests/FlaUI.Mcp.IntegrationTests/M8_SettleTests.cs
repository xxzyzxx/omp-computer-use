using System.Diagnostics;
using System.Drawing;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using FlaUI.Core.Definitions;
using PlaywrightWindows.Mcp.Core;
using PlaywrightWindows.Mcp.Safety;
using Xunit.Abstractions;

namespace FlaUI.Mcp.IntegrationTests;

/// <summary>
/// M8 — Screen settling and change reports against the WinForms test app: windows_wait stable speed and its
/// two fixed bugs (minimized window, timeout message), the screen member of action results (ref and x,y
/// clicks, settle=false, batch steps, a window that opens), the element an x,y click hit, and keyboard
/// activation through the risky-name gate (focused button, a dialog's default button), refused when the human
/// denies and carried out in the same call when the human allows.
/// </summary>
[Collection("TestApps")]
public class M8_SettleTests
{
    private readonly TestAppFixture _f;
    private readonly ITestOutputHelper _out;

    public M8_SettleTests(TestAppFixture fixture, ITestOutputHelper output)
    {
        _f = fixture;
        _out = output;
    }

    private static int ClickCount(string snapshot)
    {
        var m = Regex.Match(snapshot, @"Click count: (\d+)");
        return m.Success ? int.Parse(m.Groups[1].Value) : -1;
    }

    private static int DeleteCount(string snapshot)
    {
        var m = Regex.Match(snapshot, @"Delete count: (\d+)");
        return m.Success ? int.Parse(m.Groups[1].Value) : -1;
    }

    private async Task SelectTabAsync(string handle, string tab)
    {
        var tabRef = TestAppFixture.FindRef(_f.TakeSnapshot(handle), tab, "tab");
        Assert.NotNull(tabRef);
        var click = await _f.Call("windows_click", new Dictionary<string, object?> { ["ref"] = tabRef });
        Assert.False(click.IsError, click.RawText);
    }

    /// <summary>Screenshots the window and returns the image x,y (and image id) of a physical point.</summary>
    private async Task<(int X, int Y, string ImageId)> ShootAsync(string handle, int physicalX, int physicalY)
    {
        var shot = await _f.Call("windows_screenshot", new { window = handle });
        Assert.False(shot.IsError, shot.RawText);
        var frame = _f.FunctionalServices.Frames.Last!;
        var point = frame.FromPhysical(physicalX, physicalY);
        return ((int)Math.Round(point.X), (int)Math.Round(point.Y), frame.Id);
    }

    private Task<ToolCallResult> XyClickAsync((int X, int Y, string ImageId) at) =>
        _f.Call("windows_click", new Dictionary<string, object?> { ["x"] = at.X, ["y"] = at.Y, ["image_id"] = at.ImageId });

    private static Rectangle RegionOf(JsonNode screen)
    {
        var r = screen["region"];
        Assert.True(r != null, $"screen has no region: {screen.ToJsonString()}");
        return new Rectangle((int)r!["x"]!, (int)r["y"]!, (int)r["width"]!, (int)r["height"]!);
    }

    private static Rectangle BoundsOf(string snapshot, string name, string role)
    {
        var line = TestAppFixture.FindLine(snapshot, name, role);
        Assert.True(line != null, $"No {role} \"{name}\" in: {snapshot}");
        var b = TestAppFixture.Bounds(line!);
        Assert.NotNull(b);
        return new Rectangle(b!.Value.x, b.Value.y, b.Value.w, b.Value.h);
    }

    [Fact]
    public async Task WaitStable_OnAStaticWindow_IsSatisfiedFast()
    {
        var handle = _f.WinFormsHandle;
        Assert.False((await _f.Call("windows_focus", new { window = handle })).IsError);
        // The first call after the focus also absorbs the activation repaint.
        var warmup = await _f.Call("windows_wait", new { window = handle, stable = true });
        Assert.False(warmup.IsError, warmup.RawText);

        var sw = Stopwatch.StartNew();
        var wait = await _f.Call("windows_wait", new { window = handle, stable = true });
        sw.Stop();
        _out.WriteLine($"windows_wait stable on the static window: {sw.ElapsedMilliseconds} ms (waited_ms {wait.Header?["waited_ms"]})");
        Assert.False(wait.IsError, wait.RawText);
        Assert.Equal(true, (bool?)wait.Header!["satisfied"]);
        Assert.Equal(true, (bool?)wait.Header["conditions"]!["stable"]);
        Assert.True(sw.ElapsedMilliseconds < 600, $"windows_wait stable took {sw.ElapsedMilliseconds} ms on a static window.");
    }

    [Fact]
    public async Task WaitStable_OnAMinimizedWindow_FailsAtOnce()
    {
        var handle = _f.WinFormsHandle;
        var window = _f.GetWinFormsWindow()!;
        try
        {
            window.Patterns.Window.Pattern.SetWindowVisualState(WindowVisualState.Minimized);
            var until = Stopwatch.StartNew();
            while (!_f.SafetySession.ResolveWindow(handle).Minimized)
            {
                Assert.True(until.ElapsedMilliseconds < 3000, "The test window did not minimize.");
                await Task.Delay(50);
            }

            var sw = Stopwatch.StartNew();
            var wait = await _f.Call("windows_wait", new { window = handle, stable = true, timeout_ms = 5000 });
            sw.Stop();
            _out.WriteLine($"windows_wait stable on the minimized window: {sw.ElapsedMilliseconds} ms");
            Assert.True(wait.IsError, wait.RawText);
            Assert.Equal("window_minimized", wait.Header!["code"]?.ToString());
            Assert.Contains($"{handle} ('FlaUI-MCP Test App') is minimized.", wait.Header["message"]!.ToString());
            Assert.Contains($"windows_focus window={handle}", wait.Header["next"]!.ToString());
            Assert.True(sw.ElapsedMilliseconds < 500, $"window_minimized took {sw.ElapsedMilliseconds} ms.");
        }
        finally
        {
            window.Patterns.Window.Pattern.SetWindowVisualState(WindowVisualState.Normal);
            await _f.Call("windows_focus", new { window = handle });
        }
    }

    [Fact]
    public async Task WaitTimeout_PrintsTheConditionsAsJson()
    {
        var wait = await _f.Call("windows_wait", new Dictionary<string, object?>
        {
            ["window"] = _f.WinFormsHandle,
            ["element"] = new Dictionary<string, object?> { ["query"] = "No such element 7f3a" },
            ["timeout_ms"] = 300
        });
        Assert.False(wait.IsError, wait.RawText);
        Assert.Equal("timeout", wait.Header!["status"]?.ToString());
        var message = wait.Header["message"]!.ToString();
        Assert.Contains("\"element\":\"not_found\"", message);
        Assert.DoesNotContain("Dictionary", message);
    }

    [Fact]
    public async Task RefClick_ReportsTheChangedRegion()
    {
        var handle = _f.WinFormsHandle;
        await SelectTabAsync(handle, "Buttons");
        var snap = _f.TakeSnapshot(handle);
        var clickRef = TestAppFixture.FindRef(snap, "Click Me", "button");
        Assert.NotNull(clickRef);
        var label = BoundsOf(snap, "Click count", "text");
        var before = ClickCount(snap);

        var sw = Stopwatch.StartNew();
        var click = await _f.Call("windows_click", new Dictionary<string, object?> { ["ref"] = clickRef });
        sw.Stop();
        _out.WriteLine($"settled ref click: {sw.ElapsedMilliseconds} ms, screen {click.Header?["screen"]?.ToJsonString()}");
        Assert.False(click.IsError, click.RawText);
        var screen = click.Header!["screen"];
        Assert.True(screen != null, click.RawText);
        Assert.Equal(true, (bool?)screen!["changed"]);
        Assert.Equal(true, (bool?)screen["settled"]);
        var region = RegionOf(screen);
        Assert.True(region.IntersectsWith(label), $"region {region} misses the label {label}: {click.RawText}");
        Assert.Equal(before + 1, ClickCount(_f.TakeSnapshot(handle)));
    }

    [Fact]
    public async Task XyClick_OnAnInertArea_TheSecondReportsNoChange()
    {
        var handle = _f.WinFormsHandle;
        await SelectTabAsync(handle, "Buttons");
        Assert.False((await _f.Call("windows_focus", new { window = handle })).IsError);
        // Right of the Buttons tab's single column of controls: empty tab page.
        var bounds = _f.FunctionalSession.ResolveWindow(handle).Bounds;
        var px = bounds.X + bounds.Width * 3 / 4;
        var py = bounds.Y + bounds.Height * 2 / 3;

        var first = await XyClickAsync(await ShootAsync(handle, px, py));
        Assert.False(first.IsError, first.RawText);

        var sw = Stopwatch.StartNew();
        var second = await XyClickAsync(await ShootAsync(handle, px, py));
        sw.Stop();
        _out.WriteLine($"settled x,y click (inert area): {sw.ElapsedMilliseconds} ms including the screenshot, screen {second.Header?["screen"]?.ToJsonString()}");
        Assert.False(second.IsError, second.RawText);
        Assert.Equal("mouse", second.Header!["method"]?.ToString());
        Assert.Equal(false, (bool?)second.Header["screen"]!["changed"]);
        Assert.Equal(true, (bool?)second.Header["screen"]!["settled"]);
        Assert.Null(second.Header["screen"]!["region"]);
    }

    [Fact]
    public async Task XyClick_OnAButton_ReportsTheElementItHit()
    {
        var handle = _f.WinFormsHandle;
        await SelectTabAsync(handle, "Buttons");
        var snap = _f.TakeSnapshot(handle);
        var line = TestAppFixture.FindLine(snap, "Click Me", "button");
        Assert.NotNull(line);
        var snapshotRole = Regex.Match(line!, @"^-?\s*(\w+)\s+""Click Me""").Groups[1].Value;
        Assert.Equal("button", snapshotRole);
        var button = BoundsOf(snap, "Click Me", "button");
        var before = ClickCount(snap);

        var at = await ShootAsync(handle, button.X + button.Width / 2, button.Y + button.Height / 2);
        var sw = Stopwatch.StartNew();
        var click = await XyClickAsync(at);
        sw.Stop();
        _out.WriteLine($"settled x,y click (button): {sw.ElapsedMilliseconds} ms, screen {click.Header?["screen"]?.ToJsonString()}");
        Assert.False(click.IsError, click.RawText);
        Assert.Equal("Click Me", click.Header!["element"]?["name"]?.ToString());
        Assert.Equal(snapshotRole, click.Header["element"]?["role"]?.ToString());
        Assert.Equal(true, (bool?)click.Header["screen"]!["changed"]);
        Assert.Equal(before + 1, ClickCount(_f.TakeSnapshot(handle)));
    }

    [Fact]
    public async Task Click_WithSettleFalse_HasNoScreen()
    {
        var handle = _f.WinFormsHandle;
        await SelectTabAsync(handle, "Buttons");
        var clickRef = TestAppFixture.FindRef(_f.TakeSnapshot(handle), "Click Me", "button");
        Assert.NotNull(clickRef);
        var click = await _f.Call("windows_click", new Dictionary<string, object?> { ["ref"] = clickRef, ["settle"] = false });
        Assert.False(click.IsError, click.RawText);
        Assert.Null(click.Header!["screen"]);
    }

    [Fact]
    public async Task Batch_EveryStepReportsItsScreen_AndStaysFast()
    {
        var handle = _f.WinFormsHandle;
        await SelectTabAsync(handle, "Buttons");
        var snap = _f.TakeSnapshot(handle);
        var clickRef = TestAppFixture.FindRef(snap, "Click Me", "button");
        Assert.NotNull(clickRef);
        var before = ClickCount(snap);

        var batch = await _f.Call("windows_batch", new Dictionary<string, object?>
        {
            ["window"] = handle,
            ["return"] = "none",
            ["steps"] = new object[]
            {
                new Dictionary<string, object?> { ["action"] = "click", ["ref"] = clickRef },
                new Dictionary<string, object?> { ["action"] = "click", ["ref"] = clickRef },
                new Dictionary<string, object?> { ["action"] = "click", ["ref"] = clickRef }
            }
        });
        Assert.False(batch.IsError, batch.RawText);
        Assert.Equal(true, (bool?)batch.Header!["ok"]);
        var results = batch.Header["results"]!.AsArray();
        Assert.Equal(3, results.Count);
        foreach (var result in results)
        {
            _out.WriteLine($"batch step {result!["i"]}: {result["ms"]} ms, screen {result["screen"]?.ToJsonString()}");
            Assert.True(result["screen"] is JsonObject, result.ToJsonString());
            Assert.Equal(true, (bool?)result["screen"]!["settled"]);
            Assert.True((long)result["ms"]! < 1200, $"A batch step took {result["ms"]} ms.");
        }
        Assert.Equal(before + 3, ClickCount(_f.TakeSnapshot(handle)));
    }

    [Fact]
    public async Task Click_ThatOpensAWindow_NamesIt()
    {
        var handle = _f.WinFormsHandle;
        await SelectTabAsync(handle, "Dialogs");
        WindowInfo? dialog = null;
        try
        {
            var openRef = TestAppFixture.FindRef(_f.TakeSnapshot(handle), "Open Modeless Dialog", "button");
            Assert.NotNull(openRef);
            var click = await _f.Call("windows_click", new Dictionary<string, object?> { ["ref"] = openRef });
            Assert.False(click.IsError, click.RawText);
            dialog = await _f.WaitForWindowAsync("Test Modeless Dialog", 5000);
            Assert.NotNull(dialog);

            var screen = click.Header!["screen"]!;
            Assert.Equal(true, (bool?)screen["changed"]);
            var opened = screen["opened"]?.AsArray().Select(w => w!["handle"]?.ToString()) ?? Enumerable.Empty<string?>();
            var named = opened.Contains(dialog!.Handle) || screen["foreground"]?["handle"]?.ToString() == dialog.Handle;
            Assert.True(named, $"screen does not name {dialog.Handle}: {click.RawText}");
        }
        finally
        {
            dialog ??= await _f.WaitForWindowAsync("Test Modeless Dialog", 1000);
            if (dialog != null)
            {
                await _f.Call("windows_close", new { window = dialog.Handle });
                Assert.True(await _f.WaitForWindowGoneAsync(dialog.Hwnd), "The modeless dialog did not close.");
            }
            await SelectTabAsync(handle, "Buttons");
        }
    }

    [Fact]
    public async Task ActivationKeys_OnAFocusedRiskyButton_NeedConfirmation_InNormalModeOnly()
    {
        var handle = _f.WinFormsHandle;
        await SelectTabAsync(handle, "Buttons");
        _f.SafetyState.AddGrant("WinFormsTestApp", AccessTier.Control, false, "integration test", "test");
        try
        {
            var snap = _f.TakeSnapshot(handle);
            var deletesBefore = DeleteCount(snap);
            var deleteRef = TestAppFixture.FindRef(snap, "Delete permanently", "button");
            var clickMeRef = TestAppFixture.FindRef(snap, "Click Me", "button");
            Assert.NotNull(deleteRef);
            Assert.NotNull(clickMeRef);

            foreach (var key in new[] { "enter", "space" })
            {
                var refused = await _f.Call("windows_key", new Dictionary<string, object?> { ["ref"] = deleteRef, ["keys"] = key }, safety: true);
                Assert.False(refused.IsError, refused.RawText);
                Assert.Equal("needs_user_confirmation", refused.Header!["status"]?.ToString());
                Assert.Contains("The key was not sent.", refused.Header["message"]!.ToString());
                Assert.Equal("Delete permanently", refused.Header["data"]?["element"]?.ToString());
                Assert.Equal(0, (int?)refused.Header["data"]?["chords_sent"]);
            }

            // Per chord: the Tab goes out and moves the focus to the risky button, the Enter is then refused.
            var sequence = await _f.Call("windows_key", new Dictionary<string, object?> { ["ref"] = clickMeRef, ["keys"] = new[] { "tab", "enter" } }, safety: true);
            Assert.False(sequence.IsError, sequence.RawText);
            Assert.Equal("needs_user_confirmation", sequence.Header!["status"]?.ToString());
            Assert.Equal(1, (int?)sequence.Header["data"]?["chords_sent"]);

            var submit = await _f.Call("windows_type", new Dictionary<string, object?> { ["ref"] = deleteRef, ["text"] = "", ["submit"] = true }, safety: true);
            Assert.False(submit.IsError, submit.RawText);
            Assert.Equal("needs_user_confirmation", submit.Header!["status"]?.ToString());
            Assert.Contains("The key was not sent", submit.Header["message"]!.ToString());

            Assert.Equal(deletesBefore, DeleteCount(_f.TakeSnapshot(handle)));

            // YOLO answers the confirmation itself: the same Enter presses the button.
            var yolo = await _f.Call("windows_key", new Dictionary<string, object?> { ["ref"] = deleteRef, ["keys"] = "enter" });
            Assert.False(yolo.IsError, yolo.RawText);
            Assert.Null(yolo.Header!["status"]);
            Assert.Equal(deletesBefore + 1, DeleteCount(_f.TakeSnapshot(handle)));
        }
        finally
        {
            _f.SafetyState.RemoveGrant("WinFormsTestApp");
        }
    }

    [Fact]
    public async Task ApprovedEnter_OnAFocusedRiskyButton_IsSent()
    {
        var handle = _f.WinFormsHandle;
        await SelectTabAsync(handle, "Buttons");
        _f.SafetyState.AddGrant("WinFormsTestApp", AccessTier.Control, false, "integration test", "test");
        try
        {
            var snap = _f.TakeSnapshot(handle);
            var deletesBefore = DeleteCount(snap);
            var deleteRef = TestAppFixture.FindRef(snap, "Delete permanently", "button");
            Assert.NotNull(deleteRef);
            var promptsBefore = _f.SafetyPrompter.Confirmations;
            _f.SafetyPrompter.Allow = true;

            var enter = await _f.Call("windows_key", new Dictionary<string, object?> { ["ref"] = deleteRef, ["keys"] = "enter" }, safety: true);
            Assert.False(enter.IsError, enter.RawText);
            Assert.Equal(true, (bool?)enter.Header!["ok"]);
            Assert.Null(enter.Header["status"]);
            Assert.Equal(promptsBefore + 1, _f.SafetyPrompter.Confirmations);
            Assert.Equal(deletesBefore + 1, DeleteCount(_f.TakeSnapshot(handle)));
        }
        finally
        {
            _f.SafetyPrompter.Allow = false;
            _f.SafetyState.RemoveGrant("WinFormsTestApp");
        }
    }

    [Fact]
    public async Task ApprovedMouseClick_OnARiskyButton_ClicksIt()
    {
        var handle = _f.WinFormsHandle;
        await SelectTabAsync(handle, "Buttons");
        _f.SafetyState.AddGrant("WinFormsTestApp", AccessTier.Control, false, "integration test", "test");
        try
        {
            var snap = _f.TakeSnapshot(handle);
            var deletesBefore = DeleteCount(snap);
            var deleteRef = TestAppFixture.FindRef(snap, "Delete permanently", "button");
            Assert.NotNull(deleteRef);
            var promptsBefore = _f.SafetyPrompter.Confirmations;
            _f.SafetyPrompter.Allow = true;

            // The mouse path: the pointer move yields to user activity, and the approval itself is user input.
            var click = await _f.Call("windows_click", new Dictionary<string, object?> { ["ref"] = deleteRef, ["force_mouse"] = true }, safety: true);
            Assert.False(click.IsError, click.RawText);
            Assert.Equal(true, (bool?)click.Header!["ok"]);
            Assert.Equal("mouse", click.Header["method"]?.ToString());
            Assert.Equal(promptsBefore + 1, _f.SafetyPrompter.Confirmations);
            Assert.Equal(deletesBefore + 1, DeleteCount(_f.TakeSnapshot(handle)));
        }
        finally
        {
            _f.SafetyPrompter.Allow = false;
            _f.SafetyState.RemoveGrant("WinFormsTestApp");
        }
    }

    [Fact]
    public async Task ApprovedEnter_InADialogWhoseDefaultButtonIsRisky_PressesIt()
    {
        var handle = _f.WinFormsHandle;
        await SelectTabAsync(handle, "Buttons");
        var deletesBefore = DeleteCount(_f.TakeSnapshot(handle));
        _f.SafetyState.AddGrant("WinFormsTestApp", AccessTier.Control, false, "integration test", "test");
        WindowInfo? dialog = null;
        try
        {
            await SelectTabAsync(handle, "Dialogs");
            var openRef = TestAppFixture.FindRef(_f.TakeSnapshot(handle), "Open Delete Dialog", "button");
            Assert.NotNull(openRef);
            var open = await _f.Call("windows_click", new Dictionary<string, object?> { ["ref"] = openRef, ["force_mouse"] = true });
            Assert.False(open.IsError, open.RawText);
            dialog = await _f.WaitForWindowAsync("Delete Confirmation Dialog", 5000);
            Assert.NotNull(dialog);
            var reasonRef = TestAppFixture.FindRef(_f.TakeSnapshot(dialog!.Handle), "Reason", "textbox");
            Assert.NotNull(reasonRef);
            var promptsBefore = _f.SafetyPrompter.Confirmations;
            _f.SafetyPrompter.Allow = true;

            var enter = await _f.Call("windows_key", new Dictionary<string, object?> { ["ref"] = reasonRef, ["keys"] = "enter" }, safety: true);
            Assert.False(enter.IsError, enter.RawText);
            Assert.Equal(true, (bool?)enter.Header!["ok"]);
            Assert.Equal(promptsBefore + 1, _f.SafetyPrompter.Confirmations);
            // The default button counts and closes the dialog.
            Assert.True(await _f.WaitForWindowGoneAsync(dialog.Hwnd), $"The dialog is still open: {enter.RawText}");
            dialog = null;
        }
        finally
        {
            _f.SafetyPrompter.Allow = false;
            if (dialog != null)
            {
                await _f.Call("windows_close", new { window = dialog.Handle });
                await _f.WaitForWindowGoneAsync(dialog.Hwnd);
            }
            await SelectTabAsync(handle, "Buttons");
            _f.SafetyState.RemoveGrant("WinFormsTestApp");
        }
        Assert.Equal(deletesBefore + 1, DeleteCount(_f.TakeSnapshot(handle)));
    }

    [Fact]
    public async Task Enter_InADialogWhoseDefaultButtonIsRisky_NeedsConfirmation()
    {
        var handle = _f.WinFormsHandle;
        await SelectTabAsync(handle, "Buttons");
        var deletesBefore = DeleteCount(_f.TakeSnapshot(handle));
        _f.SafetyState.AddGrant("WinFormsTestApp", AccessTier.Control, false, "integration test", "test");
        WindowInfo? dialog = null;
        try
        {
            await SelectTabAsync(handle, "Dialogs");
            var openRef = TestAppFixture.FindRef(_f.TakeSnapshot(handle), "Open Delete Dialog", "button");
            Assert.NotNull(openRef);
            // A real click: Invoke on a button that opens a modal dialog would wait for the dialog to close.
            var open = await _f.Call("windows_click", new Dictionary<string, object?> { ["ref"] = openRef, ["force_mouse"] = true });
            Assert.False(open.IsError, open.RawText);
            dialog = await _f.WaitForWindowAsync("Delete Confirmation Dialog", 5000);
            Assert.NotNull(dialog);

            var reasonRef = TestAppFixture.FindRef(_f.TakeSnapshot(dialog!.Handle), "Reason", "textbox");
            Assert.NotNull(reasonRef);
            var enter = await _f.Call("windows_key", new Dictionary<string, object?> { ["ref"] = reasonRef, ["keys"] = "enter" }, safety: true);
            Assert.False(enter.IsError, enter.RawText);
            Assert.Equal("needs_user_confirmation", enter.Header!["status"]?.ToString());
            Assert.Equal("Delete permanently", enter.Header["data"]?["element"]?.ToString());
            await Task.Delay(200);
            Assert.NotNull(_f.SafetySession.TryGetWindowInfo(dialog.Hwnd));
        }
        finally
        {
            dialog ??= await _f.WaitForWindowAsync("Delete Confirmation Dialog", 1000);
            if (dialog != null)
            {
                await _f.Call("windows_close", new { window = dialog.Handle });
                Assert.True(await _f.WaitForWindowGoneAsync(dialog.Hwnd), "The delete dialog did not close.");
            }
            await SelectTabAsync(handle, "Buttons");
            _f.SafetyState.RemoveGrant("WinFormsTestApp");
        }
        Assert.Equal(deletesBefore, DeleteCount(_f.TakeSnapshot(handle)));
    }
}
