using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using GameTestApp;
using PlaywrightWindows.Mcp.Core;

namespace FlaUI.Mcp.IntegrationTests;

/// <summary>
/// M9 — Game mode against a real window: GameTestApp, an OpenGL window that reads keys by scan code and
/// mouse-look from Raw Input, stamps every frame with a decodable strip and publishes what it received in a
/// side channel. The fixture has a game profile for it. These tests pin what windows_game_status,
/// windows_game_input and the client-area capture do today; every game process is killed by PID afterwards.
/// </summary>
[Collection("TestApps")]
public class M9_GameModeTests
{
    private const int VkD = 0x44, VkF = 0x46;
    private static readonly int SlotW = GameStateBlock.KeySlot(0x11, false), SlotA = GameStateBlock.KeySlot(0x1E, false),
        SlotD = GameStateBlock.KeySlot(0x20, false), SlotF = GameStateBlock.KeySlot(0x21, false),
        SlotUp = GameStateBlock.KeySlot(0x48, true), SlotNumpad8 = GameStateBlock.KeySlot(0x48, false);

    private readonly TestAppFixture _f;

    public M9_GameModeTests(TestAppFixture fixture) => _f = fixture;

    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int vKey);
    [DllImport("user32.dll")] private static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hwnd, out RECT rect);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left, Top, Right, Bottom;
    }

    private static bool IsDown(int vk) => (GetAsyncKeyState(vk) & 0x8000) != 0;

    /// <summary>
    /// Starts the game, finds its window handle, puts it in front and waits until the screen shows it whole: a
    /// screen copy taken during the window's open animation shows it faded over whatever was behind it.
    /// </summary>
    private async Task<(GameTestAppProcess Game, string Handle)> StartGameAsync(params string[] args)
    {
        var game = await GameTestAppProcess.StartAsync(args);
        try
        {
            var handle = _f.FunctionalSession.TryGetWindowInfo(game.Hwnd)!.Handle;
            var focus = await _f.Call("windows_focus", new { window = handle });
            Assert.False(focus.IsError, $"windows_focus failed: {focus.RawText}");
            var (inFront, _) = await game.State.WaitAsync(s => s.Foreground == 1, 3000);
            Assert.True(inFront, "The game window did not come to the front.");
            Assert.True(await game.WaitUntilOnScreenAsync(3000), "The game's strip never became readable on screen.");
            return (game, handle);
        }
        catch
        {
            game.Dispose();
            throw;
        }
    }

    private Task<ToolCallResult> GameInputAsync(string handle, object[] events, bool keepHeld = false, bool screenshot = false)
        => _f.Call("windows_game_input", new { window = handle, events, keep_held = keepHeld, screenshot });

    private static void AssertOk(ToolCallResult result, string what)
    {
        Assert.False(result.IsError, $"{what} failed: {result.RawText}");
        Assert.True(result.Header?["ok"]?.GetValue<bool>() == true, $"{what} did not return ok: {result.RawText}");
    }

    [Fact]
    public async Task GameStatus_ListsTheGameWithItsProfile_AndNoOrdinaryWindow()
    {
        var (game, handle) = await StartGameAsync();
        using (game)
        {
            var status = await _f.Call("windows_game_status", new { });
            AssertOk(status, "windows_game_status");
            Assert.Equal("matched", status.Header!["detection"]!.GetValue<string>());
            Assert.Equal("game", status.Header["mode"]!.GetValue<string>());
            var games = status.Header["games"]!.AsArray();
            var entry = games.Single(g => g!["handle"]!.GetValue<string>() == handle)!;
            Assert.Equal("gametestapp", entry["profile"]!.GetValue<string>());
            Assert.Equal("GameTestApp.exe", entry["process"]!.GetValue<string>());
            Assert.Equal(game.Process.Id, entry["pid"]!.GetValue<int>());
            Assert.True(entry["foreground"]!.GetValue<bool>());
            Assert.True(entry["responding"]!.GetValue<bool>());
            Assert.Equal("screen", entry["capture"]!.GetValue<string>());
            Assert.Equal(1280, entry["client"]!["width"]!.GetValue<int>());
            Assert.Equal(720, entry["client"]!["height"]!.GetValue<int>());

            Assert.DoesNotContain(games, g => g!["handle"]!.GetValue<string>() == _f.WinFormsHandle);
            var refused = await GameInputAsync(_f.WinFormsHandle, new object[] { new { @do = "key", key = "w" } });
            Assert.True(refused.IsError);
            Assert.Equal("not_game_window", refused.Header?["code"]?.GetValue<string>());
        }
    }

    [Fact]
    public async Task Keys_ArriveAsScanCodes_HeldForTheRequestedTime()
    {
        var (game, handle) = await StartGameAsync();
        using (game)
        {
            try
            {
                var before = game.State.Read();
                AssertOk(await GameInputAsync(handle, new object[] { new { @do = "key", key = "w", hold_ms = 150 } }), "key w");
                var (seen, after) = await game.State.WaitAsync(s => s.Ups(SlotW) == before.Ups(SlotW) + 1, 1000);
                Assert.True(seen, "The W release never arrived.");
                Assert.Equal(before.Downs(SlotW) + 1, after.Downs(SlotW));
                Assert.InRange(after.LastHoldMs(SlotW), 150 - 40, 150 + 40);

                // An extended key arrives with its E0 flag: the arrow, not numpad 8 on the same scan code.
                before = after;
                AssertOk(await GameInputAsync(handle, new object[] { new { @do = "key", key = "up", hold_ms = 80 } }), "key up");
                (seen, after) = await game.State.WaitAsync(s => s.Ups(SlotUp) == before.Ups(SlotUp) + 1, 1000);
                Assert.True(seen, "The Up release never arrived.");
                Assert.Equal(before.Downs(SlotUp) + 1, after.Downs(SlotUp));
                Assert.Equal(before.Downs(SlotNumpad8), after.Downs(SlotNumpad8));
                Assert.InRange(after.LastHoldMs(SlotUp), 80 - 40, 80 + 40);

                before = after;
                AssertOk(await GameInputAsync(handle, new object[]
                {
                    new { @do = "key_down", key = "a" }, new { @do = "wait", ms = 250 }, new { @do = "key_up", key = "a" }
                }), "key_down/wait/key_up a");
                (seen, after) = await game.State.WaitAsync(s => s.Ups(SlotA) == before.Ups(SlotA) + 1, 1000);
                Assert.True(seen, "The A release never arrived.");
                Assert.Equal(before.Downs(SlotA) + 1, after.Downs(SlotA));
                Assert.InRange(after.LastHoldMs(SlotA), 250 - 40, 250 + 40);
            }
            finally
            {
                GameInput.ReleaseAll();
            }
        }
    }

    [Fact]
    public async Task MouseMove_DeltasAddUpExactlyInRawInput_WithAndWithoutMs()
    {
        var (game, handle) = await StartGameAsync();
        using (game)
        {
            async Task MoveAndCheck(object[] events, long dx, long dy)
            {
                var before = game.State.Read();
                AssertOk(await GameInputAsync(handle, events), "mouse_move");
                var (seen, after) = await game.State.WaitAsync(
                    s => s.InjectedDx - before.InjectedDx == dx && s.InjectedDy - before.InjectedDy == dy, 1000);
                Assert.True(seen, $"Raw input totals moved by ({after.InjectedDx - before.InjectedDx},{after.InjectedDy - before.InjectedDy}), expected ({dx},{dy}).");
                await Task.Delay(100);
                after = game.State.Read();
                Assert.Equal(dx, after.InjectedDx - before.InjectedDx);
                Assert.Equal(dy, after.InjectedDy - before.InjectedDy);
            }

            await MoveAndCheck(new object[] { new { @do = "mouse_move", dx = 137, dy = -59 } }, 137, -59);
            await MoveAndCheck(new object[] { new { @do = "mouse_move", dx = -401, dy = 253, ms = 300 } }, -401, 253);
            await MoveAndCheck(new object[]
            {
                new { @do = "mouse_move", dx = 3, dy = 4 }, new { @do = "mouse_move", dx = -10, dy = 0, ms = 50 }, new { @do = "mouse_move", dx = 1000, dy = -1 }
            }, 993, 3);
        }
    }

    [Fact]
    public async Task MouseTo_FromAScreenshot_ThenClick_LandsAtTheMatchingClientPoint()
    {
        var (game, handle) = await StartGameAsync();
        using (game)
        {
            var shot = await _f.Call("windows_screenshot", new { window = handle });
            AssertOk(shot, "windows_screenshot");
            var image = shot.Header!["image"]!;
            var imageId = image["image_id"]!.GetValue<string>();
            var scale = image["scale"]!.GetValue<double>();
            var origin = new Point(image["origin"]!["x"]!.GetValue<int>(), image["origin"]!["y"]!.GetValue<int>());
            var width = image["size"]!["width"]!.GetValue<int>();
            var height = image["size"]!["height"]!.GetValue<int>();
            var client = GameCapture.ClientRectOnScreen(game.Hwnd)!.Value;

            foreach (var (fx, fy, button, code) in new[] { (0.6, 0.55, "left", 0), (0.3, 0.7, "right", 1) })
            {
                var x = Math.Round(width * fx);
                var y = Math.Round(height * fy);
                var before = game.State.Read();
                AssertOk(await GameInputAsync(handle, new object[]
                {
                    new { @do = "mouse_to", x, y, image_id = imageId }, new { @do = "click", button }
                }), $"mouse_to + click {button}");
                var (seen, after) = await game.State.WaitAsync(s => s.ClickCount == before.ClickCount + 1, 1000);
                Assert.True(seen, $"The {button} click never arrived.");
                var (clicked, cx, cy) = after.Click(after.ClickCount);
                Assert.Equal(code, clicked);
                var expectedX = origin.X + x / scale - client.X;
                var expectedY = origin.Y + y / scale - client.Y;
                Assert.True(Math.Abs(cx - expectedX) <= 2 && Math.Abs(cy - expectedY) <= 2,
                    $"{button} click at client ({cx},{cy}), expected ({expectedX:0.#},{expectedY:0.#}).");
            }
        }
    }

    [Fact]
    public async Task Scroll_And_Text_Arrive_AndAClickOrScrollOffTheGameIsRefused()
    {
        var (game, handle) = await StartGameAsync("--pos", "120,120");
        using (game)
        {
            var shot = await _f.Call("windows_screenshot", new { window = handle });
            AssertOk(shot, "windows_screenshot");
            var size = shot.Header!["image"]!["size"]!;
            var centre = new { @do = "mouse_to", x = size["width"]!.GetValue<int>() / 2, y = size["height"]!.GetValue<int>() / 2 };

            var before = game.State.Read();
            AssertOk(await GameInputAsync(handle, new object[] { centre, new { @do = "scroll", amount = 3 } }), "scroll up");
            var (seen, after) = await game.State.WaitAsync(s => s.WheelDelta - before.WheelDelta == 360, 1000);
            Assert.True(seen, $"Wheel moved by {after.WheelDelta - before.WheelDelta}, expected +360.");
            before = after;
            AssertOk(await GameInputAsync(handle, new object[] { new { @do = "scroll", amount = -2 } }), "scroll down");
            (seen, after) = await game.State.WaitAsync(s => s.WheelDelta - before.WheelDelta == -240, 1000);
            Assert.True(seen, $"Wheel moved by {after.WheelDelta - before.WheelDelta}, expected -240.");
            Assert.Equal(before.WheelEvents + 2, after.WheelEvents);

            const string text = "Hello, wörld! 123";
            before = after;
            AssertOk(await GameInputAsync(handle, new object[] { new { @do = "text", text } }), "text");
            (seen, after) = await game.State.WaitAsync(s => s.TextLength - before.TextLength == text.Length, 2000);
            Assert.True(seen, $"Typed text is '{after.Typed()}'.");
            Assert.EndsWith(text, after.Typed());

            // With the cursor beside the game window, a click or a wheel notch would go to another window.
            Assert.True(GetWindowRect(game.Hwnd, out var rect));
            var screen = Monitors.VirtualScreen();
            var outside = rect.Right + 40 < screen.Right ? new Point(rect.Right + 40, rect.Top + 40) : new Point(rect.Left - 40, rect.Top + 40);
            before = game.State.Read();
            foreach (var ev in new object[] { new { @do = "scroll", amount = 1 }, new { @do = "click" } })
            {
                Assert.True(SetCursorPos(outside.X, outside.Y));
                var refused = await GameInputAsync(handle, new[] { ev });
                Assert.True(refused.IsError, $"Expected a refusal: {refused.RawText}");
                Assert.Equal("cursor_outside_game", refused.Header?["code"]?.GetValue<string>());
            }
            await Task.Delay(200);
            after = game.State.Read();
            Assert.Equal(before.WheelEvents, after.WheelEvents);
            Assert.Equal(before.ClickCount, after.ClickCount);
        }
    }

    [Fact]
    public async Task KeepHeld_LeavesTheKeyDown_ReleaseAllReleasesIt_AndLosingTheForegroundReleasesIt()
    {
        var (game, handle) = await StartGameAsync();
        using (game)
        {
            try
            {
                var before = game.State.Read();
                AssertOk(await GameInputAsync(handle, new object[] { new { @do = "key_down", key = "d" } }, keepHeld: true), "key_down d keep_held");
                var (down, _) = await game.State.WaitAsync(s => s.IsDown(SlotD), 1000);
                Assert.True(down, "D is not down in the game.");
                Assert.Contains("d", GameInput.Held().Keys);
                Assert.True(IsDown(VkD), "D is not down for Windows.");

                var release = await _f.Call("windows_game_input", new { release_all = true });
                AssertOk(release, "release_all");
                Assert.Contains("d", release.Header!["released"]!["keys"]!.AsArray().Select(k => k!.GetValue<string>()));
                var (up, after) = await game.State.WaitAsync(s => !s.IsDown(SlotD), 1000);
                Assert.True(up, "D is still down in the game after release_all.");
                Assert.Equal(before.Ups(SlotD) + 1, after.Ups(SlotD));
                Assert.Empty(GameInput.Held().Keys);
                Assert.False(IsDown(VkD));

                AssertOk(await GameInputAsync(handle, new object[] { new { @do = "key_down", key = "d" } }, keepHeld: true), "key_down d keep_held again");
                Assert.True(IsDown(VkD), "D is not down for Windows.");
                AssertOk(await _f.Call("windows_focus", new { window = _f.WinFormsHandle }), "windows_focus WinForms");
                var sw = Stopwatch.StartNew();
                while ((IsDown(VkD) || GameInput.Held().Keys.Count > 0) && sw.ElapsedMilliseconds < 2000) await Task.Delay(20);
                Assert.False(IsDown(VkD), "D stayed down after the game lost the foreground.");
                Assert.Empty(GameInput.Held().Keys);
            }
            finally
            {
                GameInput.ReleaseAll();
            }
        }
    }

    [Fact]
    public async Task ScreenshotTrue_ReturnsTheClientArea_WithAFrameDrawnAfterTheLastEvent()
    {
        var (game, handle) = await StartGameAsync();
        using (game)
        {
            var result = await GameInputAsync(handle, new object[]
            {
                new { @do = "key", key = "w", hold_ms = 50 }, new { @do = "mouse_move", dx = 25, dy = 0 }
            }, screenshot: true);
            AssertOk(result, "game input with screenshot");
            Assert.NotNull(result.Png);
            var state = game.State.Read();
            using (var bitmap = new Bitmap(new MemoryStream(result.Png!)))
            {
                Assert.Equal(new Size(state.ClientWidth, state.ClientHeight), bitmap.Size);
            }
            var decoded = StripDecoder.Decode(result.Png!);
            Assert.NotNull(decoded);
            Assert.True(decoded!.Value.Frame > state.LastInputFrame,
                $"The screenshot shows frame {decoded.Value.Frame}; the last event arrived after frame {state.LastInputFrame}.");
        }
    }

    [Fact]
    public async Task WindowsScreenshot_IsAClientAreaScreenCopyThatDecodes_AndWindowsKeyIsNotRefused()
    {
        var (game, handle) = await StartGameAsync();
        using (game)
        {
            var first = game.State.Read().FrameCounter;
            var shot = await _f.Call("windows_screenshot", new { window = handle });
            var last = game.State.Read().FrameCounter;
            AssertOk(shot, "windows_screenshot");
            Assert.Equal(GameCapture.Method, shot.Header!["method"]!.GetValue<string>());
            Assert.Equal(1280, shot.Header["image"]!["size"]!["width"]!.GetValue<int>());
            Assert.Equal(720, shot.Header["image"]!["size"]!["height"]!.GetValue<int>());
            var decoded = StripDecoder.Decode(shot.Png!);
            Assert.NotNull(decoded);
            Assert.InRange(decoded!.Value.Frame, (uint)first, (uint)last);
            // The strip survives what a vision pipeline does to the image: downscaling and JPEG.
            Assert.Equal(decoded, StripDecoder.Decode(StripDecoder.ToJpeg(shot.Png!, 1568, 50)));
            Assert.Equal(decoded, StripDecoder.Decode(StripDecoder.ToJpeg(shot.Png!, 1000, 40)));

            // Today a non-game input tool does not refuse a game window: windows_key sends the virtual key, which
            // carries the scan code Windows maps it to, so the game sees A by its scan code (and types 'a').
            var before = game.State.Read();
            var key = await _f.Call("windows_key", new { window = handle, keys = "a" });
            AssertOk(key, "windows_key on the game window");
            Assert.Equal("keys", key.Header!["method"]!.GetValue<string>());
            var (seen, after) = await game.State.WaitAsync(s => s.Ups(SlotA) == before.Ups(SlotA) + 1, 1000);
            Assert.True(seen, "The game did not receive A from windows_key.");
            Assert.Equal(before.Downs(SlotA) + 1, after.Downs(SlotA));
        }
    }

    [Fact]
    public async Task GameClosingMidSequence_GivesGameExited()
    {
        var (game, handle) = await StartGameAsync();
        using (game)
        {
            var call = GameInputAsync(handle, new object[]
            {
                new { @do = "wait", ms = 600 }, new { @do = "key", key = "w" }, new { @do = "key", key = "e" }
            });
            await Task.Delay(150);
            Assert.True(game.Close(), "The game did not exit on WM_CLOSE.");
            var result = await call;
            Assert.False(result.IsError, $"game_exited is a status, not an error: {result.RawText}");
            Assert.Equal("game_exited", result.Header?["status"]?.GetValue<string>());
            Assert.Equal(1, result.Header!["data"]!["executed"]!.GetValue<int>());
            Assert.Equal(3, result.Header["data"]!["total"]!.GetValue<int>());
            Assert.Empty(GameInput.Held().Keys);

            var status = await _f.Call("windows_game_status", new { });
            var process = status.Header!["processes"]!.AsArray().Single(p => p!["pid"]!.GetValue<int>() == game.Process.Id)!;
            Assert.False(process["running"]!.GetValue<bool>());
            Assert.Equal(0, process["exitCode"]!.GetValue<int>());
        }
    }

    [Fact]
    public async Task ServerKilledWhileHoldingAGameKey_WatchdogReleasesIt_AndExits()
    {
        var (game, _) = await StartGameAsync();
        using (game)
        {
            await using var server = await McpServerProcess.StartAsync(TestAppFixture.GameProfile());
            Process? watchdog = null;
            try
            {
                var hold = await server.CallToolAsync("windows_game_input", new
                {
                    window = game.HwndArgument,
                    events = new object[] { new { @do = "key_down", key = "f" } },
                    keep_held = true
                }).WaitAsync(TimeSpan.FromSeconds(20));
                Assert.True(hold["isError"]?.GetValue<bool>() != true, hold.ToJsonString());
                Assert.True(IsDown(VkF), $"F is not held: {hold.ToJsonString()} {server.Stderr}");
                var (down, before) = await game.State.WaitAsync(s => s.IsDown(SlotF), 1000);
                Assert.True(down, "The game did not see F go down.");
                watchdog = server.Watchdog();
                Assert.NotNull(watchdog);

                server.Kill();
                var sw = Stopwatch.StartNew();
                while ((IsDown(VkF) || !watchdog.HasExited) && sw.ElapsedMilliseconds < 2000) await Task.Delay(10);
                Assert.True(!IsDown(VkF) && watchdog.HasExited, $"After 2 s: F down={IsDown(VkF)}, watchdog exited={watchdog.HasExited}");
                Assert.Equal(1, McpServerProcess.ExitCodeOf(watchdog)); // it released exactly one item
                var (up, after) = await game.State.WaitAsync(s => !s.IsDown(SlotF), 1000);
                Assert.True(up, "The game did not see F go up.");
                Assert.Equal(before.Ups(SlotF) + 1, after.Ups(SlotF));
            }
            finally
            {
                McpServerProcess.KillById(watchdog);
            }
        }
    }
}
