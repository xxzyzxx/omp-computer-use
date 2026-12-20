using System.Runtime.InteropServices;
using GameTestApp;
using PlaywrightWindows.Mcp.Core;

namespace FlaUI.Mcp.IntegrationTests;

/// <summary>
/// M9 — absolute game actions bound to a frame: <c>mouse_to</c> places an image pixel in the client area the frame
/// showed, wherever the window is now, and refuses (<c>stale_image</c>) a frame of another size, an old one with
/// <c>max_frame_age_ms</c>, a changed picture with <c>verify: "patch"</c> and an unknown one. The test moves and resizes
/// the game window it started; clicks are read from the game's side channel.
/// </summary>
[Collection("TestApps")]
public class M9_GameBindingTests
{
    private const uint SwpNoSize = 0x1, SwpNoMove = 0x2, SwpNoZOrder = 0x4, SwpNoActivate = 0x10;

    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hwnd, out RECT rect);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left, Top, Right, Bottom;
    }

    private readonly TestAppFixture _f;
    private readonly Xunit.Abstractions.ITestOutputHelper _output;

    public M9_GameBindingTests(TestAppFixture fixture, Xunit.Abstractions.ITestOutputHelper output)
    {
        _f = fixture;
        _output = output;
    }

    /// <summary>
    /// Runs a mouse_to + click call and returns it once the game reports the click within 2 physical pixels of
    /// <paramref name="expected"/> (client coordinates). The cursor of the development machine also moves by itself (a
    /// person's hand on the mouse, a remote-desktop client): a click displaced between the mouse_to and the click is
    /// run once more, as with any interference from outside the test, and reported when it is displaced again.
    /// </summary>
    private async Task<ToolCallResult> ClickAsync(GameTestAppProcess game, object arguments, (double X, double Y) expected, string what)
    {
        for (var attempt = 1; ; attempt++)
        {
            var clicks = game.State.Read().ClickCount;
            var result = await Input(arguments);
            GameTesting.AssertOk(result, what);
            var (seen, state) = await game.State.WaitAsync(s => s.ClickCount == clicks + 1, 1000);
            Assert.True(seen, $"{what}: the click never arrived.");
            var (_, cx, cy) = state.Click(state.ClickCount);
            if (Math.Abs(cx - expected.X) <= 2 && Math.Abs(cy - expected.Y) <= 2) return result;
            var message = $"{what}: click at client ({cx},{cy}), expected ({expected.X:0.#},{expected.Y:0.#}).";
            Assert.True(attempt == 1, message);
            _output.WriteLine($"{message} Running it once more (the cursor may have been moved from outside the test).");
        }
    }

    private Task<ToolCallResult> Input(object arguments) => _f.Call("windows_game_input", arguments);

    private static void AssertStale(ToolCallResult result, string reason, int executed, int total)
    {
        Assert.True(result.IsError, $"Expected stale_image: {result.RawText}");
        Assert.Equal("stale_image", result.Header?["code"]?.GetValue<string>());
        Assert.Equal(reason, result.Header!["data"]!["reason"]!.GetValue<string>());
        Assert.Equal(executed, result.Header["data"]!["executed"]!.GetValue<int>());
        Assert.Equal(total, result.Header["data"]!["total"]!.GetValue<int>());
    }

    private static (double X, double Y) Centre((double X, double Y, double W, double H) rect) => (Math.Round(rect.X + rect.W / 2), Math.Round(rect.Y + rect.H / 2));

    [Fact]
    public async Task MouseTo_AfterTheWindowMoved_ClicksTheSameClientPoint_AndNamesItsFrame()
    {
        var (game, handle) = await GameTesting.StartAsync(_f, "--pos", "120,120");
        using (game)
        {
            var (image, width, height) = await GameTesting.ScreenshotAsync(_f, handle);
            Assert.True(GetWindowRect(game.Hwnd, out var before));
            Assert.True(SetWindowPos(game.Hwnd, IntPtr.Zero, before.Left + 300, before.Top + 200, 0, 0, SwpNoSize | SwpNoZOrder | SwpNoActivate));
            Assert.True(GetWindowRect(game.Hwnd, out var after) && after.Left == before.Left + 300, "The game window did not move.");

            var (x, y) = (Math.Round(width * 0.6), Math.Round(height * 0.55));
            var client = game.State.Read();
            var result = await ClickAsync(game, new { window = handle, events = new object[] { new { @do = "mouse_to", x, y, image_id = image }, new { @do = "click" } } },
                (x * client.ClientWidth / width, y * client.ClientHeight / height), "mouse_to + click after the move");
            var bound = result.Header!["bound"]!.AsArray().Single()!;
            Assert.Equal(0, bound["event"]!.GetValue<int>());
            Assert.Equal(image, bound["image_id"]!.GetValue<string>());
            Assert.True(bound["age_ms"]!.GetValue<double>() > 0, result.RawText);

            // Without image_id the latest image is bound, as before.
            var (latest, _, _) = await GameTesting.ScreenshotAsync(_f, handle);
            var plain = await ClickAsync(game, new { window = handle, events = new object[] { new { @do = "mouse_to", x, y }, new { @do = "click" } } },
                (x * client.ClientWidth / width, y * client.ClientHeight / height), "mouse_to + click with the latest image");
            Assert.Equal(latest, plain.Header!["bound"]![0]!["image_id"]!.GetValue<string>());
        }
    }

    [Fact]
    public async Task MouseTo_AfterAResize_IsRefusedAsWindowResized_AndNothingIsSent()
    {
        var (game, handle) = await GameTesting.StartAsync(_f, "--pos", "120,120");
        using (game)
        {
            var (image, width, height) = await GameTesting.ScreenshotAsync(_f, handle);
            Assert.True(GetWindowRect(game.Hwnd, out var rect));
            Assert.True(SetWindowPos(game.Hwnd, IntPtr.Zero, 0, 0, rect.Right - rect.Left + 120, rect.Bottom - rect.Top, SwpNoMove | SwpNoZOrder | SwpNoActivate));
            Assert.True((await game.State.WaitAsync(s => s.ClientWidth == width + 120, 2000)).Met, "The game window did not change size.");

            var clicks = game.State.Read().ClickCount;
            var result = await Input(new { window = handle, events = new object[] { new { @do = "mouse_to", x = 100, y = 100, image_id = image }, new { @do = "click" } } });
            AssertStale(result, "window_resized", 0, 2);
            Assert.Equal(image, result.Header!["data"]!["image_id"]!.GetValue<string>());
            await Task.Delay(150);
            Assert.Equal(clicks, game.State.Read().ClickCount);
        }
    }

    [Fact]
    public async Task MouseTo_OnAnOldFrame_WithMaxFrameAgeMs_IsFrameTooOld()
    {
        var (game, handle) = await GameTesting.StartAsync(_f);
        using (game)
        {
            var (image, _, _) = await GameTesting.ScreenshotAsync(_f, handle);
            await Task.Delay(400);
            var perEvent = await Input(new { window = handle, events = new object[] { new { @do = "key", key = "w" }, new { @do = "mouse_to", x = 50, y = 50, image_id = image, max_frame_age_ms = 200 } } });
            AssertStale(perEvent, "frame_too_old", 1, 2);
            Assert.Empty(GameInput.Held().Keys);

            var perSequence = await Input(new { window = handle, max_frame_age_ms = 200, events = new object[] { new { @do = "mouse_to", x = 50, y = 50, image_id = image } } });
            AssertStale(perSequence, "frame_too_old", 0, 1);

            var generous = await Input(new { window = handle, max_frame_age_ms = 60000, events = new object[] { new { @do = "mouse_to", x = 50, y = 50, image_id = image } } });
            GameTesting.AssertOk(generous, "mouse_to within max_frame_age_ms");
        }
    }

    [Fact]
    public async Task VerifyPatch_RefusesWhenThePictureUnderTheTargetChanged_AndClicksWhereItDidNot()
    {
        var (game, handle) = await GameTesting.StartAsync(_f);
        using (game)
        {
            var (image, width, height) = await GameTesting.ScreenshotAsync(_f, handle);
            var before = game.State.Read();
            GameTesting.AssertOk(await Input(new { window = handle, events = new object[] { new { @do = "key", key = "p" } } }), "key p");
            Assert.True((await game.State.WaitAsync(s => s.PanelChanges == before.PanelChanges + 1, 2000)).Met, "The change panel did not switch.");
            await Task.Delay(100); // the switched frame reaches the capture

            var (px, py) = Centre(FrameLayout.ChangePanelRect(width, height));
            var refused = await Input(new { window = handle, events = new object[] { new { @do = "mouse_to", x = px, y = py, image_id = image, verify = "patch" }, new { @do = "click" } } });
            AssertStale(refused, "pixels_changed_at_target", 0, 2);
            await Task.Delay(150);
            Assert.Equal(before.ClickCount, game.State.Read().ClickCount);

            // The static panel looks as it did in the same frame: the click goes through.
            var (sx, sy) = Centre(FrameLayout.StaticPanelRect(width, height));
            await ClickAsync(game, new { window = handle, verify = "patch", events = new object[] { new { @do = "mouse_to", x = sx, y = sy, image_id = image }, new { @do = "click" } } },
                (sx, sy), "verify patch on the unchanged static panel");
        }
    }

    [Fact]
    public async Task MouseTo_WithAnUnknownImageOrAnotherWindowsImage_IsUnknownFrame()
    {
        var (game, handle) = await GameTesting.StartAsync(_f);
        using (game)
        {
            await GameTesting.ScreenshotAsync(_f, handle);
            var unknown = await Input(new { window = handle, events = new object[] { new { @do = "mouse_to", x = 10, y = 10, image_id = "s999999" } } });
            AssertStale(unknown, "unknown_frame", 0, 1);
            Assert.Equal("s999999", unknown.Header!["data"]!["image_id"]!.GetValue<string>());

            var desktop = await _f.Call("windows_screenshot", new { window = _f.WinFormsHandle });
            GameTesting.AssertOk(desktop, "windows_screenshot of the WinForms app");
            var other = await Input(new { window = handle, events = new object[] { new { @do = "mouse_to", x = 10, y = 10 } } });
            AssertStale(other, "unknown_frame", 0, 1);
            Assert.Equal(desktop.Header!["image"]!["image_id"]!.GetValue<string>(), other.Header!["data"]!["image_id"]!.GetValue<string>());
        }
    }
}
