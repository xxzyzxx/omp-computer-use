using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using GameTestApp;
using PlaywrightWindows.Mcp;
using PlaywrightWindows.Mcp.Core;

namespace FlaUI.Mcp.IntegrationTests;

/// <summary>
/// A fact that runs only from <c>scripts/measure-game-latency.ps1</c>, which names the output file in
/// <see cref="GameLatencyMeasurements.OutputVariable"/>; anywhere else it is skipped, so a plain
/// <c>dotnet test</c> does not spend minutes measuring. run-acceptance.ps1 never selects it either.
/// </summary>
public sealed class LatencyFactAttribute : FactAttribute
{
    public LatencyFactAttribute()
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable(GameLatencyMeasurements.OutputVariable)))
        {
            Skip = "Latency measurement: run scripts/measure-game-latency.ps1.";
        }
    }
}

/// <summary>
/// The game-loop latency harness: GameTestApp at its default window size and borderless full screen on the
/// primary monitor, with the flat scene and with the detailed one (<c>--detail</c>), drawn with OpenGL, plus
/// borderless full screen presented through a Direct3D 11 flip-model swap chain (<c>--dxgi</c>). Measured through
/// the in-process tool registry (the fixture's YOLO graph), the core input API and, for the loop rate, the built
/// server executable over stdio. Writes Markdown tables. Every figure is a median and a 90th percentile over at
/// least <see cref="Samples"/> samples.
/// </summary>
[Collection("TestApps")]
[Trait("Category", "Latency")]
public class GameLatencyMeasurements
{
    public const string OutputVariable = "GAME_LATENCY_OUT";
    private const int Samples = 30, LoopMs = 5000;
    private static readonly ScanKey Reaction = ScanCodes.Require("space");
    private static readonly int ReactionSlot = GameStateBlock.KeySlot(Reaction.Code, Reaction.Extended);

    private readonly TestAppFixture _f;

    public GameLatencyMeasurements(TestAppFixture fixture) => _f = fixture;

    /// <summary>One table row; <paramref name="Missing"/> says why it has no values.</summary>
    private sealed record Series(string Name, List<double> Values, string Unit = "ms", string? Missing = null);

    private sealed record Mode(string Label, List<Series> Rows, Dictionary<string, string> Notes);

    [LatencyFact]
    public async Task MeasureGameLoopLatency()
    {
        var window = await MeasureAsync("default window", Array.Empty<string>());
        var fullscreen = await MeasureAsync("borderless full screen, primary monitor", new[] { "--fullscreen", "1" });
        var detailedWindow = await MeasureAsync("default window, detailed scene", new[] { "--detail" });
        var detailedFullscreen = await MeasureAsync("borderless full screen, detailed scene", new[] { "--fullscreen", "1", "--detail" });
        var flip = await MeasureAsync("Direct3D flip model, borderless full screen", new[] { "--dxgi", "--fullscreen", "1" });
        var flipDetailed = await MeasureAsync("Direct3D flip model, borderless full screen, detailed scene", new[] { "--dxgi", "--fullscreen", "1", "--detail" });
        var markdown = Markdown(
            ("Flat scene, OpenGL", window, fullscreen),
            ("Detailed scene, OpenGL", detailedWindow, detailedFullscreen),
            ("Direct3D 11 flip-model swap chain, borderless full screen (flat | detailed)", flip, flipDetailed));
        File.WriteAllText(Environment.GetEnvironmentVariable(OutputVariable)!, markdown, Encoding.UTF8);
    }

    private async Task<Mode> MeasureAsync(string label, string[] args)
    {
        using var game = await GameTestAppProcess.StartAsync(args);
        var window = _f.FunctionalSession.TryGetWindowInfo(game.Hwnd)!;
        var focus = await _f.Call("windows_focus", new { window = window.Handle });
        Assert.False(focus.IsError, $"windows_focus failed: {focus.RawText}");
        Assert.True((await game.State.WaitAsync(s => s.Foreground == 1, 3000)).Met, "The game did not come to the front.");
        Assert.True(await game.WaitUntilOnScreenAsync(3000), "The game's strip never became readable on screen.");
        // A guard left on an earlier game window would release the keys pressed below.
        GameInput.Guard(game.Hwnd);
        var state = game.State.Read();
        var notes = new Dictionary<string, string> { ["client"] = $"{state.ClientWidth}x{state.ClientHeight}" };
        var rows = new List<Series>();

        rows.AddRange(await ScreenshotsAsync(game, window.Handle, notes));
        rows.Add(await InputToStateAsync(game));
        rows.Add(await InputToPixelAsync(game, window));
        rows.AddRange(await InProcessLoopAsync(window.Handle, notes, EventsLoop));
        rows.AddRange(await StdioLoopAsync(game, notes, EventsLoop));
        rows.AddRange(await InProcessLoopAsync(window.Handle, notes, StateLoop));
        rows.AddRange(await StdioLoopAsync(game, notes, StateLoop));
        return new Mode(label, rows, notes);
    }

    // ----- one game screenshot: stages (from the audit log), tool-call time, frame age; JPEG and PNG -----

    private async Task<IEnumerable<Series>> ScreenshotsAsync(GameTestAppProcess game, string handle, Dictionary<string, string> notes)
    {
        var jpegArgs = JsonSerializer.SerializeToElement(new { window = handle });
        var pngArgs = JsonSerializer.SerializeToElement(new { window = handle, format = "png" });
        for (var i = 0; i < 3; i++) await _f.FunctionalRegistry.ExecuteToolAsync("windows_screenshot", jpegArgs); // warm-up
        var auditMark = AuditRecords().Count;
        var total = new List<double>();
        var age = new List<double>();
        var behind = new List<double>();
        for (var i = 0; i < Samples; i++)
        {
            var start = Stopwatch.GetTimestamp();
            var result = await _f.FunctionalRegistry.ExecuteToolAsync("windows_screenshot", jpegArgs);
            var returned = Stopwatch.GetTimestamp();
            var drawn = game.State.Read().FrameCounter;
            Assert.True(result.IsError != true, $"windows_screenshot failed: {result.Content[0].Text}");
            total.Add(Ms(start, returned));
            var image = Convert.FromBase64String(result.Content.First(c => c.Type == "image").Data!);
            var decoded = StripDecoder.Decode(image) ?? throw new Exception("A game screenshot's strip did not decode.");
            age.Add(FrameLayout.StampMs(returned, Stopwatch.Frequency) - decoded.TimeMs);
            behind.Add(drawn - decoded.Frame);
            await Task.Delay(20);
        }
        var jpeg = ScreenshotTimings(auditMark);
        auditMark = AuditRecords().Count;
        for (var i = 0; i < Samples; i++)
        {
            var result = await _f.FunctionalRegistry.ExecuteToolAsync("windows_screenshot", pngArgs);
            Assert.True(result.IsError != true, $"windows_screenshot format=png failed: {result.Content[0].Text}");
            await Task.Delay(20);
        }
        var png = ScreenshotTimings(auditMark);
        notes["method"] = (string)jpeg[0]["method"]!;
        notes["image"] = $"{(int)jpeg[0]["image_bytes"]! / 1024} KiB JPEG, {(int)png[0]["image_bytes"]! / 1024} KiB PNG";
        return new[]
        {
            new Series("screenshot: capture", Values(jpeg, "capture_ms")),
            new Series("screenshot: frame wait", Values(jpeg, "wait_ms")),
            new Series("screenshot: scale", Values(jpeg, "scale_ms")),
            new Series("screenshot: JPEG encode (default)", Values(jpeg, "encode_ms")),
            new Series("screenshot: JPEG bytes", Values(jpeg, "image_bytes"), "bytes"),
            new Series("screenshot: PNG encode (format png)", Values(png, "encode_ms")),
            new Series("screenshot: PNG bytes", Values(png, "image_bytes"), "bytes"),
            new Series("screenshot: whole tool call, in-process (JPEG)", total),
            new Series("frame age at return (strip QPC stamp to call return)", age),
            new Series("frames behind the game at return", behind, "frames")
        };
    }

    private List<JsonNode> ScreenshotTimings(int auditMark)
    {
        var timings = AuditRecords().Skip(auditMark).Where(r => (string?)r["tool"] == "windows_screenshot").Select(r => r["timing"]!).ToList();
        Assert.Equal(Samples, timings.Count);
        return timings;
    }

    /// <summary>A timing member over all records, 0 where a record has none (no wait, nothing to scale).</summary>
    private static List<double> Values(IEnumerable<JsonNode> timings, string member)
        => timings.Select(t => t[member] is { } value ? (double)value : 0).ToList();

    // ----- input to state / input to pixel: from the core injection call -----

    private static async Task<Series> InputToStateAsync(GameTestAppProcess game)
    {
        var values = new List<double>();
        for (var i = 0; i < Samples; i++)
        {
            await Task.Delay(40 + 7 * (i % 5)); // spread the presses over the frame interval
            var start = Stopwatch.GetTimestamp();
            GameInput.KeyDown(Reaction);
            var seen = SpinUntil(() => game.State.Read().IsDown(ReactionSlot), 1000);
            values.Add(Ms(start, Stopwatch.GetTimestamp()));
            GameInput.KeyUp(Reaction);
            Assert.True(seen, "The game never showed the key down.");
            Assert.True((await game.State.WaitAsync(s => !s.IsDown(ReactionSlot), 1000)).Met, "The key never came back up.");
        }
        return new Series("input to state (key_down sent to side channel shows it)", values);
    }

    private async Task<Series> InputToPixelAsync(GameTestAppProcess game, WindowInfo window)
    {
        var state = game.State.Read();
        var (sx, sy, size) = FrameLayout.ReactionSquare(state.ClientWidth, state.ClientHeight);
        var client = GameCapture.ClientRectOnScreen(game.Hwnd) ?? throw new Exception("The game has no client area on screen.");
        // A 4x4 region in the middle of the reaction square, captured the way the server captures the game.
        var region = new Rectangle(client.X + (int)(sx + size / 2) - 2, client.Y + (int)(sy + size / 2) - 2, 4, 4);
        var profile = _f.FunctionalConfig.MatchGame(window)!;
        Color Probe()
        {
            var shot = GameCapture.Capture(profile, _f.GameFrames, window, new GameCapture.Request(0, region, null), CancellationToken.None);
            try
            {
                return shot.Captured.Bitmap.GetPixel(2, 2);
            }
            finally
            {
                shot.Captured.Bitmap.Dispose();
                shot.Captured.Owner?.Dispose();
            }
        }
        bool ShowsDown()
        {
            var pixel = Probe();
            return pixel.G > 150 && pixel.R < 100;
        }

        const string name = "input to pixel (key_down sent to a game capture showing it)";
        var values = new List<double>();
        for (var i = 0; i < Samples; i++)
        {
            var up = Stopwatch.StartNew();
            while (ShowsDown() && up.ElapsedMilliseconds < 1000) await Task.Delay(5);
            await Task.Delay(40 + 7 * (i % 5));
            var start = Stopwatch.GetTimestamp();
            GameInput.KeyDown(Reaction);
            bool seen, drawn;
            try
            {
                seen = SpinUntil(ShowsDown, 2000);
                if (seen) values.Add(Ms(start, Stopwatch.GetTimestamp()));
                drawn = game.State.Read().ReactionFrame != 0;
            }
            finally
            {
                GameInput.KeyUp(Reaction);
            }
            if (!seen && i == 0 && drawn)
            {
                // The game drew the change but no capture showed it: the capture is frozen.
                return new Series(name, new List<double>(), Missing: "never: the game drew the change, no capture showed it within 2 s (frozen capture)");
            }
            Assert.True(seen, $"No capture showed the reaction square change: pixel {Probe()} at physical {region.Location}, game drew it {drawn}, foreground {game.State.Read().Foreground}.");
        }
        return new Series(name, values);
    }

    // ----- loop rate, back to back: one key tap + screenshot per call (events), or one held key + screenshot (state) -----

    /// <summary>One kind of game loop: its row prefix, its call arguments for a window, what one call sends and what that is.</summary>
    private sealed record Loop(string Prefix, Func<string, object> Arguments, string Subject, string Detail);

    private static readonly Loop EventsLoop = new("loop", window => new
    {
        window,
        events = new object[] { new { @do = "key", key = "x" } },
        screenshot = true
    }, "the sequence", "one 50 ms tap");

    /// <summary>A model driving a game frame by frame: the same key held under a 500 ms limit, a screenshot with every state.</summary>
    private static readonly Loop StateLoop = new("state loop", window => new
    {
        window,
        state = new { keys = new[] { "x" }, ttl_ms = 500 },
        screenshot = true
    }, "the state", "applied, returns at once");

    private async Task<IEnumerable<Series>> InProcessLoopAsync(string handle, Dictionary<string, string> notes, Loop loop)
    {
        var args = JsonSerializer.SerializeToElement(loop.Arguments(handle));
        await _f.FunctionalRegistry.ExecuteToolAsync("windows_game_input", args); // warm-up
        var auditMark = AuditRecords().Count;
        var (perCall, rate) = await LoopAsync(async () =>
        {
            var result = await _f.FunctionalRegistry.ExecuteToolAsync("windows_game_input", args);
            Assert.True(result.IsError != true && result.Content.Any(c => c.Type == "image"), $"windows_game_input failed: {result.Content[0].Text}");
        });
        GameInput.ReleaseAll(); // a state loop leaves its key held until its limit
        notes[$"{loop.Prefix} in-process"] = rate;
        var records = AuditRecords().Skip(auditMark).Where(r => (string?)r["tool"] == "windows_game_input").ToList();
        var timings = records.Select(r => r["timing"]!).ToList();
        var stages = timings.Select(t => (t["capture_ms"] is { } c ? (double)c : 0) + (t["scale_ms"] is { } s ? (double)s : 0) + (t["encode_ms"] is { } e ? (double)e : 0)).ToList();
        var rest = records.Select((r, i) => (int)r["duration_ms"]! - (double)timings[i]["inject_ms"]! - Values(new[] { timings[i] }, "wait_ms")[0] - stages[i]).ToList();
        return new[]
        {
            new Series($"{loop.Prefix} in-process: ms per call", perCall),
            new Series($"{loop.Prefix} in-process: inject_ms of {loop.Subject} ({loop.Detail})", Values(timings, "inject_ms")),
            new Series($"{loop.Prefix} in-process: wait for the first frame after {loop.Subject}", Values(timings, "wait_ms")),
            new Series($"{loop.Prefix} in-process: capture + scale + encode", stages),
            new Series($"{loop.Prefix} in-process: rest of the call (registry, audit, JSON, base64)", rest)
        };
    }

    private static async Task<IEnumerable<Series>> StdioLoopAsync(GameTestAppProcess game, Dictionary<string, string> notes, Loop loop)
    {
        await using var server = await McpServerProcess.StartAsync(TestAppFixture.GameProfile());
        var args = loop.Arguments(game.HwndArgument);
        async Task Call()
        {
            var result = await server.CallToolAsync("windows_game_input", args).WaitAsync(TimeSpan.FromSeconds(30));
            Assert.True(result["isError"]?.GetValue<bool>() != true && result["content"]!.AsArray().Any(c => (string?)c!["type"] == "image"),
                $"windows_game_input over stdio failed: {result.ToJsonString()[..Math.Min(400, result.ToJsonString().Length)]} {server.Stderr}");
        }
        await Call(); // warm-up
        var (perCall, rate) = await LoopAsync(Call);
        await server.CallToolAsync("windows_game_input", new { release_all = true }).WaitAsync(TimeSpan.FromSeconds(30));
        notes[$"{loop.Prefix} stdio"] = rate;
        return new[] { new Series($"{loop.Prefix} stdio (server exe, JSON + base64): ms per call", perCall) };
    }

    /// <summary>Calls back to back for at least <see cref="LoopMs"/> and <see cref="Samples"/> calls.</summary>
    private static async Task<(List<double> PerCall, string Rate)> LoopAsync(Func<Task> call)
    {
        var perCall = new List<double>();
        var total = Stopwatch.StartNew();
        while (total.ElapsedMilliseconds < LoopMs || perCall.Count < Samples)
        {
            var start = Stopwatch.GetTimestamp();
            await call();
            perCall.Add(Ms(start, Stopwatch.GetTimestamp()));
        }
        var seconds = total.Elapsed.TotalSeconds;
        return (perCall, string.Create(CultureInfo.InvariantCulture, $"{perCall.Count / seconds:0.00} calls/s ({perCall.Count} calls in {seconds:0.0} s)"));
    }

    // ----- helpers -----

    private static double Ms(long from, long to) => (to - from) * 1000.0 / Stopwatch.Frequency;

    private static bool SpinUntil(Func<bool> condition, int timeoutMs)
    {
        var sw = Stopwatch.StartNew();
        while (!condition())
        {
            if (sw.ElapsedMilliseconds > timeoutMs) return false;
            Thread.SpinWait(50);
        }
        return true;
    }

    private List<JsonNode> AuditRecords() => _f.AuditRecords(_f.FunctionalAudit);

    private static (double Median, double P90) Stats(List<double> values)
    {
        var sorted = values.OrderBy(v => v).ToList();
        double At(double q) => sorted[Math.Min(sorted.Count - 1, (int)Math.Ceiling(q * sorted.Count) - 1)];
        return (sorted.Count % 2 == 1 ? sorted[sorted.Count / 2] : (sorted[sorted.Count / 2 - 1] + sorted[sorted.Count / 2]) / 2, At(0.9));
    }

    private static string Markdown(params (string Title, Mode A, Mode B)[] tables)
    {
        static string Format(double value, string unit) => unit is "bytes" or "frames"
            ? value.ToString("N0", CultureInfo.InvariantCulture)
            : value.ToString("0.0", CultureInfo.InvariantCulture);

        static string Cells(Series row)
        {
            if (row.Values.Count == 0) return $"{row.Missing} | | 0";
            var (median, p90) = Stats(row.Values);
            return $"{Format(median, row.Unit)} | {Format(p90, row.Unit)} | {row.Values.Count}";
        }

        var sb = new StringBuilder();
        var monitors = string.Join("; ", Monitors.All().Select(m => $"monitor {m.Id}{(m.Primary ? " (primary)" : "")} {m.Bounds.Width}x{m.Bounds.Height} at {m.Dpi} dpi"));
        sb.AppendLine($"Displays: {monitors}.");
        foreach (var (title, a, b) in tables)
        {
            sb.AppendLine();
            sb.AppendLine($"{title}:");
            foreach (var mode in new[] { a, b })
            {
                sb.AppendLine($"- {mode.Label}: client {mode.Notes["client"]}, capture {mode.Notes["method"]}, {mode.Notes["image"]}; loop in-process {mode.Notes["loop in-process"]}; " +
                    $"loop stdio {mode.Notes["loop stdio"]}; state loop in-process {mode.Notes["state loop in-process"]}; state loop stdio {mode.Notes["state loop stdio"]}.");
            }
            sb.AppendLine();
            sb.AppendLine($"| Measurement | {a.Label} median | p90 | n | {b.Label} median | p90 | n |");
            sb.AppendLine("|---|---:|---:|---:|---:|---:|---:|");
            for (var i = 0; i < a.Rows.Count; i++)
            {
                var (row, other) = (a.Rows[i], b.Rows[i]);
                var name = row.Unit == "ms" ? $"{row.Name} (ms)" : row.Name;
                sb.AppendLine($"| {name} | {Cells(row)} | {Cells(other)} |");
            }
        }
        return sb.ToString();
    }
}
