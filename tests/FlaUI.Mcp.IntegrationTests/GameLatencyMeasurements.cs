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
/// <c>dotnet test</c> does not spend two minutes measuring. run-acceptance.ps1 never selects it either.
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
/// primary monitor, measured through the in-process tool registry (the fixture's YOLO graph), the core input
/// API and, for the loop rate, the built server executable over stdio. Writes one Markdown table. Every figure
/// is a median and a 90th percentile over at least <see cref="Samples"/> samples.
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
        var windowed = await MeasureAsync("default window", Array.Empty<string>());
        var fullscreen = await MeasureAsync("borderless full screen, primary monitor", new[] { "--fullscreen", "1" });
        File.WriteAllText(Environment.GetEnvironmentVariable(OutputVariable)!, Markdown(windowed, fullscreen), Encoding.UTF8);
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
        rows.AddRange(await InProcessLoopAsync(window.Handle, notes));
        rows.AddRange(await StdioLoopAsync(game, notes));
        return new Mode(label, rows, notes);
    }

    // ----- one game screenshot: stages (from the audit log), tool-call time, frame age -----

    private async Task<IEnumerable<Series>> ScreenshotsAsync(GameTestAppProcess game, string handle, Dictionary<string, string> notes)
    {
        var args = JsonSerializer.SerializeToElement(new { window = handle });
        for (var i = 0; i < 3; i++) await _f.FunctionalRegistry.ExecuteToolAsync("windows_screenshot", args); // warm-up
        var auditMark = AuditRecords().Count;
        var total = new List<double>();
        var age = new List<double>();
        var behind = new List<double>();
        for (var i = 0; i < Samples; i++)
        {
            var start = Stopwatch.GetTimestamp();
            var result = await _f.FunctionalRegistry.ExecuteToolAsync("windows_screenshot", args);
            var returned = Stopwatch.GetTimestamp();
            var drawn = game.State.Read().FrameCounter;
            Assert.True(result.IsError != true, $"windows_screenshot failed: {result.Content[0].Text}");
            total.Add(Ms(start, returned));
            var png = Convert.FromBase64String(result.Content.First(c => c.Type == "image").Data!);
            var decoded = StripDecoder.Decode(png) ?? throw new Exception("A game screenshot's strip did not decode.");
            age.Add(FrameLayout.StampMs(returned, Stopwatch.Frequency) - decoded.TimeMs);
            behind.Add(drawn - decoded.Frame);
            await Task.Delay(20);
        }
        var timings = AuditRecords().Skip(auditMark).Where(r => (string?)r["tool"] == "windows_screenshot")
            .Select(r => r["timing"]!).ToList();
        Assert.Equal(Samples, timings.Count);
        notes["method"] = (string)timings[0]["method"]!;
        notes["image"] = $"{(int)timings[0]["image_bytes"]! / 1024} KiB PNG";
        return new[]
        {
            new Series("screenshot: capture", timings.Select(t => (double)t["capture_ms"]!).ToList()),
            new Series("screenshot: scale", timings.Select(t => (double)t["scale_ms"]!).ToList()),
            new Series("screenshot: PNG encode", timings.Select(t => (double)t["encode_ms"]!).ToList()),
            new Series("screenshot: image bytes", timings.Select(t => (double)(int)t["image_bytes"]!).ToList(), "bytes"),
            new Series("screenshot: whole tool call, in-process", total),
            new Series("frame age at return (strip QPC stamp to call return)", age),
            new Series("frames behind the game at return", behind, "frames")
        };
    }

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
        var probe = new Point((int)(sx + size / 2), (int)(sy + size / 2));
        Color Probe()
        {
            var captured = GameCapture.TryClientArea(_f.FunctionalConfig, window) ?? throw new Exception("The game is not capturable (not in front?).");
            using (captured.Bitmap)
            {
                return captured.Bitmap.GetPixel(probe.X, probe.Y);
            }
        }
        bool ShowsDown()
        {
            var pixel = Probe();
            return pixel.G > 150 && pixel.R < 100;
        }

        const string name = "input to pixel (key_down sent to a client-area capture showing it)";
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
                // The game drew the change but the screen copy never showed it: the capture is frozen.
                return new Series(name, new List<double>(), Missing: "never: the game drew the change, no capture showed it within 2 s (frozen capture)");
            }
            Assert.True(seen, $"No capture showed the reaction square change: pixel {Probe()} at client {probe}, game drew it {drawn}, foreground {game.State.Read().Foreground}.");
        }
        return new Series(name, values);
    }

    // ----- loop rate: one key tap + screenshot per call, back to back -----

    private static object LoopArguments(string window) => new
    {
        window,
        events = new object[] { new { @do = "key", key = "x" } },
        screenshot = true
    };

    private async Task<IEnumerable<Series>> InProcessLoopAsync(string handle, Dictionary<string, string> notes)
    {
        var args = JsonSerializer.SerializeToElement(LoopArguments(handle));
        await _f.FunctionalRegistry.ExecuteToolAsync("windows_game_input", args); // warm-up
        var auditMark = AuditRecords().Count;
        var (perCall, rate) = await LoopAsync(async () =>
        {
            var result = await _f.FunctionalRegistry.ExecuteToolAsync("windows_game_input", args);
            Assert.True(result.IsError != true && result.Content.Any(c => c.Type == "image"), $"windows_game_input failed: {result.Content[0].Text}");
        });
        notes["loop in-process"] = rate;
        var inject = AuditRecords().Skip(auditMark).Where(r => (string?)r["tool"] == "windows_game_input")
            .Select(r => (double)r["timing"]!["inject_ms"]!).ToList();
        return new[]
        {
            new Series("loop in-process: ms per call", perCall),
            new Series("loop in-process: inject_ms of the sequence (one 50 ms tap)", inject)
        };
    }

    private static async Task<IEnumerable<Series>> StdioLoopAsync(GameTestAppProcess game, Dictionary<string, string> notes)
    {
        await using var server = await McpServerProcess.StartAsync(TestAppFixture.GameProfile());
        var args = LoopArguments(game.HwndArgument);
        async Task Call()
        {
            var result = await server.CallToolAsync("windows_game_input", args).WaitAsync(TimeSpan.FromSeconds(30));
            Assert.True(result["isError"]?.GetValue<bool>() != true && result["content"]!.AsArray().Any(c => (string?)c!["type"] == "image"),
                $"windows_game_input over stdio failed: {result.ToJsonString()[..Math.Min(400, result.ToJsonString().Length)]} {server.Stderr}");
        }
        await Call(); // warm-up
        var (perCall, rate) = await LoopAsync(Call);
        notes["loop stdio"] = rate;
        return new[] { new Series("loop stdio (server exe, JSON + base64): ms per call", perCall) };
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

    /// <summary>The functional graph's audit records so far (the file stays open for appending, hence the sharing mode).</summary>
    private List<JsonNode> AuditRecords()
    {
        var records = new List<JsonNode>();
        foreach (var file in Directory.GetFiles(_f.AuditDirectory, "audit-*.jsonl").OrderBy(f => f))
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(stream);
            while (reader.ReadLine() is { } line)
            {
                var record = JsonNode.Parse(line)!;
                if ((string?)record["session"] == _f.FunctionalAudit.SessionId) records.Add(record);
            }
        }
        return records;
    }

    private static (double Median, double P90) Stats(List<double> values)
    {
        var sorted = values.OrderBy(v => v).ToList();
        double At(double q) => sorted[Math.Min(sorted.Count - 1, (int)Math.Ceiling(q * sorted.Count) - 1)];
        return (sorted.Count % 2 == 1 ? sorted[sorted.Count / 2] : (sorted[sorted.Count / 2 - 1] + sorted[sorted.Count / 2]) / 2, At(0.9));
    }

    private static string Markdown(Mode a, Mode b)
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
        foreach (var mode in new[] { a, b })
        {
            sb.AppendLine($"- {mode.Label}: client {mode.Notes["client"]}, capture {mode.Notes["method"]}, {mode.Notes["image"]}; loop in-process {mode.Notes["loop in-process"]}; loop stdio {mode.Notes["loop stdio"]}.");
        }
        sb.AppendLine();
        sb.AppendLine($"| Measurement | {a.Notes["client"]} median | p90 | n | {b.Notes["client"]} median | p90 | n |");
        sb.AppendLine("|---|---:|---:|---:|---:|---:|---:|");
        for (var i = 0; i < a.Rows.Count; i++)
        {
            var (row, other) = (a.Rows[i], b.Rows[i]);
            var name = row.Unit == "ms" ? $"{row.Name} (ms)" : row.Name;
            sb.AppendLine($"| {name} | {Cells(row)} | {Cells(other)} |");
        }
        return sb.ToString();
    }
}
