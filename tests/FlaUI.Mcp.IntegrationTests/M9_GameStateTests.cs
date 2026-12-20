using System.Diagnostics;
using System.Runtime.InteropServices;
using GameTestApp;
using PlaywrightWindows.Mcp.Core;
using Xunit.Abstractions;

namespace FlaUI.Mcp.IntegrationTests;

/// <summary>
/// M9 — the state-style game input interface: a <c>state</c> call returns at once, replaces what is held, taps and looks on
/// its own timers, and releases everything at its dead-man limit, on foreground loss, on the kill switch, when an events
/// call ends without keep_held, and (through the input watchdog) when the server is killed. What the game received is read
/// from its side channel; the look is checked against the injected raw-input totals, which a physical mouse does not touch.
/// </summary>
[Collection("TestApps")]
public class M9_GameStateTests
{
    private static readonly int SlotW = GameStateBlock.KeySlot(0x11, false), SlotA = GameStateBlock.KeySlot(0x1E, false),
        SlotD = GameStateBlock.KeySlot(0x20, false), SlotE = GameStateBlock.KeySlot(0x12, false), SlotG = GameStateBlock.KeySlot(0x22, false),
        SlotF = GameStateBlock.KeySlot(0x21, false);

    private const int VkD = 0x44, VkF = 0x46;

    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int vk);

    private static bool IsDown(int vk) => (GetAsyncKeyState(vk) & 0x8000) != 0;

    private readonly TestAppFixture _f;
    private readonly ITestOutputHelper _output;

    public M9_GameStateTests(TestAppFixture fixture, ITestOutputHelper output)
    {
        _f = fixture;
        _output = output;
    }

    private Task<ToolCallResult> State(string handle, object state, bool screenshot = false)
        => _f.Call("windows_game_input", new { window = handle, state, screenshot });

    private static string[] Keys(ToolCallResult result, string set)
        => result.Header![set]!["keys"]!.AsArray().Select(k => k!.GetValue<string>()).ToArray();

    [Fact]
    public async Task State_ReturnsAtOnce_SwapsKeys_AndReleasesEverythingAtItsLimit()
    {
        var (game, handle) = await GameTesting.StartAsync(_f);
        using (game)
        {
            try
            {
                GameTesting.AssertOk(await State(handle, new { }), "empty state (warm-up)");
                var sw = Stopwatch.StartNew();
                var hold = await State(handle, new { keys = new[] { "w" }, ttl_ms = 1000 });
                var callMs = sw.Elapsed.TotalMilliseconds;
                GameTesting.AssertOk(hold, "state w");
                _output.WriteLine($"state with one key: {callMs:0.0} ms");
                Assert.True(callMs < 50, $"The state call took {callMs:0.0} ms.");
                Assert.Equal(new[] { "w" }, Keys(hold, "held"));
                Assert.Equal(new[] { "w" }, Keys(hold, "pressed"));
                Assert.Equal(1000, hold.Header!["expires_in_ms"]!.GetValue<int>());
                Assert.True((await game.State.WaitAsync(s => s.IsDown(SlotW), 1000)).Met, "W never went down.");

                var swap = await State(handle, new { keys = new[] { "a" }, ttl_ms = 1000 });
                GameTesting.AssertOk(swap, "state a");
                Assert.Equal(new[] { "w" }, Keys(swap, "released"));
                Assert.Equal(new[] { "a" }, Keys(swap, "pressed"));
                Assert.True((await game.State.WaitAsync(s => !s.IsDown(SlotW) && s.IsDown(SlotA), 1000)).Met, "W and A were not swapped.");

                // No further state: the limit lets A go 1000 ms after it went down (the game's own clock).
                var (up, state) = await game.State.WaitAsync(s => !s.IsDown(SlotA), 2500);
                Assert.True(up, "A never came up.");
                var held = state.LastHoldMs(SlotA);
                _output.WriteLine($"A held {held:0.0} ms under ttl_ms 1000");
                Assert.InRange(held, 950, 1150);
                Assert.Empty(GameInput.Held().Keys);
                Assert.False(GameInput.State.Active);
            }
            finally
            {
                GameInput.ReleaseAll();
            }
        }
    }

    [Fact]
    public async Task State_RefreshedBeforeItsLimit_KeepsTheKeyDownWithoutAGap()
    {
        var (game, handle) = await GameTesting.StartAsync(_f);
        using (game)
        {
            try
            {
                var before = game.State.Read();
                var sw = Stopwatch.StartNew();
                while (sw.ElapsedMilliseconds < 1500)
                {
                    GameTesting.AssertOk(await State(handle, new { keys = new[] { "d" }, ttl_ms = 300 }), "state d");
                    await Task.Delay(150);
                }
                var during = game.State.Read();
                Assert.True(during.IsDown(SlotD), "D is not down while the state is refreshed.");
                Assert.Equal(before.Downs(SlotD) + 1, during.Downs(SlotD));
                Assert.Equal(before.Ups(SlotD), during.Ups(SlotD));

                var (up, after) = await game.State.WaitAsync(s => !s.IsDown(SlotD), 1000);
                Assert.True(up, "D never came up after the refreshes stopped.");
                Assert.Equal(before.Ups(SlotD) + 1, after.Ups(SlotD));
                Assert.True(after.LastHoldMs(SlotD) >= 1500, $"D was held {after.LastHoldMs(SlotD):0} ms.");
            }
            finally
            {
                GameInput.ReleaseAll();
            }
        }
    }

    [Fact]
    public async Task Look_AddsUpExactlyInTheGamesRawInput_AndAReplacedLookReportsWhatItDropped()
    {
        var (game, handle) = await GameTesting.StartAsync(_f);
        using (game)
        {
            var before = game.State.Read();
            var look = await State(handle, new { look = new { dx = 437, dy = -211, ms = 200 } });
            GameTesting.AssertOk(look, "state look");
            var (met, state) = await game.State.WaitAsync(s => s.InjectedDx - before.InjectedDx == 437 && s.InjectedDy - before.InjectedDy == -211, 1500);
            Assert.True(met, $"Look reached ({state.InjectedDx - before.InjectedDx},{state.InjectedDy - before.InjectedDy}), expected (437,-211).");
            await Task.Delay(300);
            state = game.State.Read();
            Assert.Equal((437L, -211L), (state.InjectedDx - before.InjectedDx, state.InjectedDy - before.InjectedDy));

            before = state;
            GameTesting.AssertOk(await State(handle, new { look = new { dx = 1200, dy = 0, ms = 2000 } }), "a long look");
            await Task.Delay(300);
            var stop = await State(handle, new { });
            GameTesting.AssertOk(stop, "empty state stops the look");
            var dropped = stop.Header!["look_dropped"]!["dx"]!.GetValue<int>();
            Assert.InRange(dropped, 1, 1199);
            await Task.Delay(300);
            state = game.State.Read();
            Assert.Equal(1200L, state.InjectedDx - before.InjectedDx + dropped);
        }
    }

    [Fact]
    public async Task Tap_PressesOnceForAbout50Ms_WithoutJoiningTheHeldSet()
    {
        var (game, handle) = await GameTesting.StartAsync(_f);
        using (game)
        {
            try
            {
                var before = game.State.Read();
                var tap = await State(handle, new { keys = new[] { "w" }, tap = new[] { "e" } });
                GameTesting.AssertOk(tap, "state w + tap e");
                Assert.Equal(new[] { "w" }, Keys(tap, "held"));
                Assert.Equal(new[] { "e" }, Keys(tap, "tapped"));
                var (tapped, state) = await game.State.WaitAsync(s => s.Ups(SlotE) == before.Ups(SlotE) + 1, 1000);
                Assert.True(tapped, "E was not tapped.");
                Assert.Equal(before.Downs(SlotE) + 1, state.Downs(SlotE));
                Assert.InRange(state.LastHoldMs(SlotE), 30, 150);
                Assert.True(state.IsDown(SlotW), "W did not stay down.");

                // An events call (here the mouse_to that puts the cursor on the game) ends the state and releases W.
                var (image, width, height) = await GameTesting.ScreenshotAsync(_f, handle);
                var moved = await _f.Call("windows_game_input", new { window = handle, events = new object[] { new { @do = "mouse_to", x = width / 2, y = height / 2, image_id = image } } });
                GameTesting.AssertOk(moved, "mouse_to the centre");
                Assert.Empty(Keys(moved, "held"));
                Assert.True((await game.State.WaitAsync(s => !s.IsDown(SlotW), 1000)).Met, "The events call did not release W.");
                var clicks = game.State.Read().ClickCount;
                var click = await State(handle, new { tap = new object[] { new { button = "left" } } });
                GameTesting.AssertOk(click, "state tap left");
                Assert.Empty(Keys(click, "held"));
                Assert.Null(click.Header!["expires_in_ms"]);
                Assert.True((await game.State.WaitAsync(s => s.ClickCount == clicks + 1 && s.Buttons == 0, 1000)).Met, "The left button was not tapped.");
                Assert.Empty(GameInput.Held().Keys);
                Assert.Empty(GameInput.Held().Buttons);
            }
            finally
            {
                GameInput.ReleaseAll();
            }
        }
    }

    [Fact]
    public async Task State_IsReleased_WhenTheGameLosesTheForeground_AndByTheKillSwitch()
    {
        var (game, handle) = await GameTesting.StartAsync(_f);
        using (game)
        {
            try
            {
                GameTesting.AssertOk(await State(handle, new { keys = new[] { "d" }, ttl_ms = 10000 }), "state d");
                Assert.True((await game.State.WaitAsync(s => s.IsDown(SlotD), 1000)).Met, "D never went down.");
                GameTesting.AssertOk(await _f.Call("windows_focus", new { window = _f.WinFormsHandle }), "windows_focus WinForms");
                // The key-up goes to the window in front now, not to the game: Windows' key state is what shows it.
                var sw = Stopwatch.StartNew();
                while ((IsDown(VkD) || GameInput.Held().Keys.Count > 0) && sw.ElapsedMilliseconds < 2000) await Task.Delay(20);
                Assert.False(IsDown(VkD), "D stayed down after the game lost the foreground.");
                Assert.Empty(GameInput.Held().Keys);
                Assert.False(GameInput.State.Active);

                // A look with nothing held stops too, instead of moving the cursor in the window now in front.
                GameTesting.AssertOk(await State(handle, new { look = new { dx = 600, dy = 0, ms = 3000 }, ttl_ms = 10000 }), "state look");
                Assert.True(GameInput.State.Active, "The look-only state is not in force.");
                GameTesting.AssertOk(await _f.Call("windows_focus", new { window = _f.WinFormsHandle }), "windows_focus WinForms again");
                sw.Restart();
                while (GameInput.State.Active && sw.ElapsedMilliseconds < 2000) await Task.Delay(20);
                Assert.False(GameInput.State.Active, "The look kept running after the game lost the foreground.");

                // The next state brings the game back in front.
                GameTesting.AssertOk(await State(handle, new { keys = new[] { "d" }, ttl_ms = 10000 }), "state d again");
                Assert.True((await game.State.WaitAsync(s => s.IsDown(SlotD), 1000)).Met, "D never went down again.");
                try
                {
                    _f.SafetyGateInstance.KillSwitch("test");
                    var (released, _) = await game.State.WaitAsync(s => !s.IsDown(SlotD), 500);
                    Assert.True(released, "D stayed down after the kill switch.");
                    Assert.Empty(GameInput.Held().Keys);
                    Assert.False(GameInput.State.Active);
                }
                finally
                {
                    _f.SafetyState.ClearAbortIfStale(0);
                }
            }
            finally
            {
                GameInput.ReleaseAll();
            }
        }
    }

    [Fact]
    public async Task Events_StartFromAStatesHeldSet_ReleaseItAtTheirEnd_OrKeepItUnderTheStatesLimit()
    {
        var (game, handle) = await GameTesting.StartAsync(_f);
        using (game)
        {
            try
            {
                // Without keep_held: the state's 400 ms limit does not cut the 700 ms sequence short; its end releases W.
                GameTesting.AssertOk(await State(handle, new { keys = new[] { "w" }, ttl_ms = 400 }), "state w");
                var events = await _f.Call("windows_game_input", new { window = handle, events = new object[] { new { @do = "wait", ms = 700 } } });
                GameTesting.AssertOk(events, "wait 700 after the state");
                Assert.Empty(Keys(events, "held"));
                var (up, state) = await game.State.WaitAsync(s => !s.IsDown(SlotW), 1000);
                Assert.True(up, "W stayed down after the sequence.");
                Assert.True(state.LastHoldMs(SlotW) >= 650, $"W was released after {state.LastHoldMs(SlotW):0} ms, inside the sequence.");
                Assert.False(GameInput.State.Active);

                // With keep_held: W stays down past the sequence, then the state's limit releases it.
                GameTesting.AssertOk(await State(handle, new { keys = new[] { "w" }, ttl_ms = 400 }), "state w again");
                var kept = await _f.Call("windows_game_input", new { window = handle, keep_held = true, events = new object[] { new { @do = "wait", ms = 50 } } });
                GameTesting.AssertOk(kept, "wait 50 keep_held");
                var returned = Stopwatch.StartNew();
                Assert.Equal(new[] { "w" }, Keys(kept, "held"));
                Assert.True(game.State.Read().IsDown(SlotW), "W did not stay down after the keep_held sequence.");
                var (released, _) = await game.State.WaitAsync(s => !s.IsDown(SlotW), 1500);
                var afterMs = returned.ElapsedMilliseconds;
                Assert.True(released, "W was never released after the keep_held sequence.");
                _output.WriteLine($"W released {afterMs} ms after the keep_held sequence returned (ttl_ms 400)");
                Assert.InRange(afterMs, 300, 550);

                // A state replaces whatever was held, also what a keep_held sequence pressed.
                GameTesting.AssertOk(await _f.Call("windows_game_input", new { window = handle, keep_held = true, events = new object[] { new { @do = "key_down", key = "g" } } }), "key_down g keep_held");
                var replaced = await State(handle, new { keys = new[] { "w" } });
                GameTesting.AssertOk(replaced, "state w after g");
                Assert.Equal(new[] { "g" }, Keys(replaced, "released"));
                Assert.True((await game.State.WaitAsync(s => !s.IsDown(SlotG) && s.IsDown(SlotW), 1000)).Met, "G was not released for W.");
            }
            finally
            {
                GameInput.ReleaseAll();
            }
        }
    }

    [Fact]
    public async Task StateAndEvents_AreExactlyOneOf_AndEventsOnlyOptionsAreRefusedWithState()
    {
        var (game, handle) = await GameTesting.StartAsync(_f);
        using (game)
        {
            async Task BadRequest(object arguments, string what)
            {
                var result = await _f.Call("windows_game_input", arguments);
                Assert.True(result.IsError, $"{what}: {result.RawText}");
                Assert.Equal("bad_request", result.Header?["code"]?.GetValue<string>());
            }
            await BadRequest(new { window = handle, state = new { keys = new[] { "w" } }, events = new object[] { new { @do = "wait", ms = 10 } } }, "both");
            await BadRequest(new { window = handle }, "neither");
            await BadRequest(new { window = handle, state = new { keys = new[] { "w" } }, keep_held = true }, "keep_held with state");
            await BadRequest(new { window = handle, state = new { keys = new[] { "w" }, ttl_ms = 50 } }, "ttl_ms below 100");
            Assert.Empty(GameInput.Held().Keys);
            Assert.Equal(0, game.State.Read().Downs(SlotW));
        }
    }

    [Fact]
    public async Task State_WithScreenshot_AppendsAFrameOfTheGame()
    {
        var (game, handle) = await GameTesting.StartAsync(_f);
        using (game)
        {
            try
            {
                var result = await State(handle, new { keys = new[] { "w" }, ttl_ms = 500 }, screenshot: true);
                GameTesting.AssertOk(result, "state with screenshot");
                Assert.NotNull(result.Png);
                Assert.NotNull(StripDecoder.Decode(result.Png!));
            }
            finally
            {
                GameInput.ReleaseAll();
            }
        }
    }

    [Fact]
    public async Task ServerKilledWhileAStateHoldsAKey_WatchdogReleasesIt()
    {
        var (game, _) = await GameTesting.StartAsync(_f);
        using (game)
        {
            await using var server = await McpServerProcess.StartAsync(TestAppFixture.GameProfile());
            Process? watchdog = null;
            try
            {
                var hold = await server.CallToolAsync("windows_game_input", new
                {
                    window = game.HwndArgument,
                    state = new { keys = new[] { "f" }, ttl_ms = 10000 }
                }).WaitAsync(TimeSpan.FromSeconds(20));
                Assert.True(hold["isError"]?.GetValue<bool>() != true, hold.ToJsonString());
                var (down, before) = await game.State.WaitAsync(s => s.IsDown(SlotF), 1000);
                Assert.True(down, $"The game did not see F go down: {hold.ToJsonString()} {server.Stderr}");
                watchdog = server.Watchdog();
                Assert.NotNull(watchdog);

                server.Kill();
                var sw = Stopwatch.StartNew();
                while ((IsDown(VkF) || !watchdog.HasExited) && sw.ElapsedMilliseconds < 2000) await Task.Delay(10);
                Assert.True(!IsDown(VkF) && watchdog.HasExited, $"After 2 s: F down={IsDown(VkF)}, watchdog exited={watchdog.HasExited}");
                Assert.Equal(1, McpServerProcess.ExitCodeOf(watchdog));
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
