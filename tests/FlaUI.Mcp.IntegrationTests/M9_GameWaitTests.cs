using System.Diagnostics;
using System.Text.Json.Nodes;
using GameTestApp;
using PlaywrightWindows.Mcp.Core;
using Xunit.Abstractions;

namespace FlaUI.Mcp.IntegrationTests;

/// <summary>
/// M9 — change-driven waits on GameTestApp's picture: <c>wait_change</c> / <c>wait_still</c> inside a sequence and
/// <c>windows_wait changed / stable</c> on the game window. The change panel switches colour a known delay after the panel
/// key goes down, the static panel never changes; the side channel says when the switch was drawn.
/// </summary>
[Collection("TestApps")]
public class M9_GameWaitTests
{
    private readonly TestAppFixture _f;
    private readonly ITestOutputHelper _output;

    public M9_GameWaitTests(TestAppFixture fixture, ITestOutputHelper output)
    {
        _f = fixture;
        _output = output;
    }

    private static (double X, double Y, double W, double H) ChangePanel(int width, int height) => FrameLayout.ChangePanelRect(width, height);

    private static (double X, double Y, double W, double H) StaticPanel(int width, int height) => FrameLayout.StaticPanelRect(width, height);

    private Task<ToolCallResult> Input(string handle, object[] events, bool screenshot = false, PlaywrightWindows.Mcp.ToolRegistry? registry = null)
        => registry == null
            ? _f.Call("windows_game_input", new { window = handle, events, screenshot })
            : _f.Call("windows_game_input", new { window = handle, events, screenshot }, registry);

    private static JsonNode Wait(ToolCallResult result, int index) => result.Header!["waits"]!.AsArray()[index]!;

    private static double Ms(long from, long to, long frequency) => (to - from) * 1000.0 / frequency;

    [Fact]
    public async Task WaitChange_OnThePanel_IsSatisfiedWithin100msOfTheChange_AndARegionElsewhereTimesOut()
    {
        var (game, handle) = await GameTesting.StartAsync(_f);
        using (game)
        {
            var (image, width, height) = await GameTesting.ScreenshotAsync(_f, handle);
            for (var round = 0; round < 3; round++)
            {
                var before = game.State.Read();
                var result = await Input(handle, new object[]
                {
                    new { @do = "key", key = "p" },
                    new { @do = "wait_change", timeout_ms = 2000, region = GameTesting.Region(ChangePanel(width, height), 20), image_id = image }
                });
                var returned = Stopwatch.GetTimestamp();
                GameTesting.AssertOk(result, "key p + wait_change on the panel");
                var wait = Wait(result, 0);
                Assert.True(wait["satisfied"]!.GetValue<bool>(), $"The wait was not satisfied: {result.RawText}");
                Assert.Equal(GameCapture.WgcMethod, wait["method"]!.GetValue<string>());
                Assert.True(wait["ratio"]!.GetValue<double>() >= 0.9, $"Only {wait["ratio"]} of the panel changed.");
                var after = game.State.Read();
                Assert.Equal(before.PanelChanges + 1, after.PanelChanges);
                var late = Ms(after.PanelChangeQpc, returned, after.QpcFrequency);
                _output.WriteLine($"round {round}: the panel switched {late:0.0} ms before the call returned; waited {wait["waited_ms"]} ms.");
                Assert.InRange(late, 0, 100);
            }

            // Nothing changes on the static panel: that wait runs out, and the sequence still completes.
            var elsewhere = await Input(handle, new object[]
            {
                new { @do = "key", key = "p" },
                new { @do = "wait_change", timeout_ms = 800, region = GameTesting.Region(StaticPanel(width, height), 20), image_id = image }
            });
            GameTesting.AssertOk(elsewhere, "wait_change on the static panel");
            Assert.Equal(2, elsewhere.Header!["executed"]!.GetValue<int>());
            var missed = Wait(elsewhere, 0);
            Assert.False(missed["satisfied"]!.GetValue<bool>());
            Assert.True(missed["waited_ms"]!.GetValue<int>() >= 800, $"The wait ran out after {missed["waited_ms"]} ms.");
            Assert.Equal(0.0, missed["ratio"]!.GetValue<double>());
        }
    }

    [Fact]
    public async Task WaitStill_OnAFrozenGame_IsSatisfied_OnTheDetailedSceneTimesOut_AndOnItsStaticPanelIsSatisfied()
    {
        var (frozen, frozenHandle) = await GameTesting.StartAsync(_f, "--freeze-after", "30");
        using (frozen)
        {
            Assert.True((await frozen.State.WaitAsync(s => s.FrameCounter == 30, 3000)).Met, "The game did not stop at frame 30.");
            var result = await Input(frozenHandle, new object[] { new { @do = "wait_still", timeout_ms = 2000 } });
            GameTesting.AssertOk(result, "wait_still on the frozen game");
            Assert.True(Wait(result, 0)["satisfied"]!.GetValue<bool>(), result.RawText);
            Assert.InRange(Wait(result, 0)["waited_ms"]!.GetValue<int>(), ScreenSettle.QuietMs, 1000);
        }

        var (detailed, handle) = await GameTesting.StartAsync(_f, "--detail");
        using (detailed)
        {
            var moving = await Input(handle, new object[] { new { @do = "wait_still", timeout_ms = 1000 } });
            GameTesting.AssertOk(moving, "wait_still on the detailed scene");
            Assert.False(Wait(moving, 0)["satisfied"]!.GetValue<bool>(), moving.RawText);
            Assert.True(Wait(moving, 0)["ratio"]!.GetValue<double>() > ScreenSettle.MotionRatio, moving.RawText);

            var (image, width, height) = await GameTesting.ScreenshotAsync(_f, handle);
            var panel = await Input(handle, new object[]
            {
                new { @do = "wait_still", timeout_ms = 2000, region = GameTesting.Region(StaticPanel(width, height), 20), image_id = image }
            });
            GameTesting.AssertOk(panel, "wait_still on the static panel of the detailed scene");
            Assert.True(Wait(panel, 0)["satisfied"]!.GetValue<bool>(), panel.RawText);
        }
    }

    [Fact]
    public async Task KeyThenWaitChangeThenWaitStill_WithScreenshot_ReturnsAFrameShowingTheChangedPanel()
    {
        var (game, handle) = await GameTesting.StartAsync(_f);
        using (game)
        {
            var (image, width, height) = await GameTesting.ScreenshotAsync(_f, handle);
            var panel = GameTesting.Region(ChangePanel(width, height), 20);
            var result = await Input(handle, new object[]
            {
                new { @do = "key", key = "p" },
                new { @do = "wait_change", timeout_ms = 2000, region = panel, image_id = image },
                new { @do = "wait_still", timeout_ms = 2000, region = panel, image_id = image }
            }, screenshot: true);
            GameTesting.AssertOk(result, "key, wait_change, wait_still, screenshot");
            Assert.True(Wait(result, 0)["satisfied"]!.GetValue<bool>() && Wait(result, 1)["satisfied"]!.GetValue<bool>(), result.RawText);
            Assert.Equal(1, game.State.Read().PanelState);
            var colour = GameTesting.ColourAt(result.Png!, ChangePanel(width, height));
            Assert.True(GameTesting.Near(colour, FrameLayout.PanelB), $"The returned frame shows the panel as {colour}, not the switched colour.");
        }
    }

    [Fact]
    public async Task WindowsWait_ChangedAndStable_OnTheGameWindow_ReturnTheSatisfyingFrame()
    {
        var (game, handle) = await GameTesting.StartAsync(_f);
        using (game)
        {
            var (image, width, height) = await GameTesting.ScreenshotAsync(_f, handle);
            GameTesting.AssertOk(await Input(handle, new object[] { new { @do = "key", key = "p" } }), "key p");
            var changed = await _f.Call("windows_wait", new
            {
                window = handle, timeout_ms = 3000, image_id = image, screenshot = true,
                changed = new { region = GameTesting.Region(ChangePanel(width, height), 20) }
            });
            GameTesting.AssertOk(changed, "windows_wait changed");
            Assert.True(changed.Header!["conditions"]!["changed"]!.GetValue<bool>());
            Assert.Equal(GameCapture.WgcMethod, changed.Header["method"]!.GetValue<string>());
            var frame = JsonNode.Parse(changed.Texts[1])!;
            Assert.Equal(FrameCases.WaitSatisfied, frame["frame"]!["case"]!.GetValue<string>());
            Assert.Equal("image/jpeg", changed.ImageMimeType);
            Assert.True(GameTesting.Near(GameTesting.ColourAt(changed.Png!, ChangePanel(width, height)), FrameLayout.PanelB), "The satisfying frame does not show the switched panel.");

            var stable = await _f.Call("windows_wait", new
            {
                window = handle, timeout_ms = 3000, image_id = image, screenshot = true, stable = true,
                region = GameTesting.Region(StaticPanel(width, height), 20)
            });
            GameTesting.AssertOk(stable, "windows_wait stable on the static panel");
            Assert.True(stable.Header!["conditions"]!["stable"]!.GetValue<bool>());
            Assert.Equal(FrameCases.WaitSatisfied, JsonNode.Parse(stable.Texts[1])!["frame"]!["case"]!.GetValue<string>());
            Assert.NotNull(StripDecoder.Decode(stable.Png!));

            // The whole flat scene never stands still (the bar moves, the strip changes every frame): a timeout status
            // that still carries the newest frame.
            var moving = await _f.Call("windows_wait", new { window = handle, timeout_ms = 600, stable = true, screenshot = true });
            Assert.False(moving.IsError, moving.RawText);
            Assert.Equal("timeout", moving.Header!["status"]!.GetValue<string>());
            Assert.Equal(FrameCases.Newest, JsonNode.Parse(moving.Texts[1])!["frame"]!["case"]!.GetValue<string>());
            Assert.NotNull(moving.Png);

            // Other windows refuse the game-only arguments.
            foreach (var args in new object[]
            {
                new { window = _f.WinFormsHandle, changed = true },
                new { window = _f.WinFormsHandle, stable = true, region = new { x = 0, y = 0, width = 10, height = 10 } },
                new { window = _f.WinFormsHandle, stable = true, screenshot = true }
            })
            {
                var refused = await _f.Call("windows_wait", args);
                Assert.True(refused.IsError, refused.RawText);
                Assert.Equal("bad_request", refused.Header?["code"]?.GetValue<string>());
            }
        }
    }

    [Fact]
    public async Task ScreenCopyProfile_GivesTheSameResultsThroughTheFallback()
    {
        var profile = TestAppFixture.GameProfile();
        profile.Capture = GameCapture.ScreenProfile;
        var (registry, _) = _f.GameGraph(profile, _f.GameFrames);

        var (game, handle) = await GameTesting.StartAsync(_f);
        using (game)
        {
            var (image, width, height) = await GameTesting.ScreenshotAsync(_f, handle, registry);
            var before = game.State.Read();
            var result = await Input(handle, new object[]
            {
                new { @do = "key", key = "p" },
                new { @do = "wait_change", timeout_ms = 2000, region = GameTesting.Region(ChangePanel(width, height), 20), image_id = image }
            }, registry: registry);
            var returned = Stopwatch.GetTimestamp();
            GameTesting.AssertOk(result, "wait_change through screen copies");
            Assert.True(Wait(result, 0)["satisfied"]!.GetValue<bool>(), result.RawText);
            Assert.Equal(GameCapture.ScreenClientMethod, Wait(result, 0)["method"]!.GetValue<string>());
            var after = game.State.Read();
            Assert.Equal(before.PanelChanges + 1, after.PanelChanges);
            _output.WriteLine($"screen copy: the panel switched {Ms(after.PanelChangeQpc, returned, after.QpcFrequency):0.0} ms before the call returned.");

            var elsewhere = await Input(handle, new object[]
            {
                new { @do = "wait_change", timeout_ms = 600, region = GameTesting.Region(StaticPanel(width, height), 20), image_id = image }
            }, registry: registry);
            GameTesting.AssertOk(elsewhere, "wait_change on the static panel through screen copies");
            Assert.False(Wait(elsewhere, 0)["satisfied"]!.GetValue<bool>(), elsewhere.RawText);

            var stable = await _f.Call("windows_wait", new
            {
                window = handle, timeout_ms = 3000, image_id = image, screenshot = true, stable = true,
                region = GameTesting.Region(StaticPanel(width, height), 20)
            }, registry);
            GameTesting.AssertOk(stable, "windows_wait stable through screen copies");
            Assert.Equal(GameCapture.ScreenClientMethod, stable.Header!["method"]!.GetValue<string>());
            Assert.Equal(GameCapture.ScreenClientMethod, JsonNode.Parse(stable.Texts[1])!["method"]!.GetValue<string>());

            var moving = await Input(handle, new object[] { new { @do = "wait_still", timeout_ms = 600 } }, registry: registry);
            GameTesting.AssertOk(moving, "wait_still on the whole scene through screen copies");
            Assert.False(Wait(moving, 0)["satisfied"]!.GetValue<bool>(), moving.RawText);
        }

        var (frozen, frozenHandle) = await GameTesting.StartAsync(_f, "--freeze-after", "30");
        using (frozen)
        {
            Assert.True((await frozen.State.WaitAsync(s => s.FrameCounter == 30, 3000)).Met, "The game did not stop at frame 30.");
            var still = await Input(frozenHandle, new object[] { new { @do = "wait_still", timeout_ms = 2000 } }, registry: registry);
            GameTesting.AssertOk(still, "wait_still on the frozen game through screen copies");
            Assert.True(Wait(still, 0)["satisfied"]!.GetValue<bool>(), still.RawText);
            Assert.Equal(GameCapture.ScreenClientMethod, Wait(still, 0)["method"]!.GetValue<string>());
        }
    }
}
