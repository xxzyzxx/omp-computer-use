using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using FlaUI.Mcp.Game.Tests;
using GameTestApp;
using Xunit.Abstractions;

namespace FlaUI.Mcp.IntegrationTests;

/// <summary>
/// M10 — the game driver executable against the game test target, with the scripted engine in place of the model: what a
/// scripted line makes the game receive (keys held, look counts, a click at the bound point), the dead-man limit when the
/// engine stalls, the release when the driver's process tree is killed, and the two ways to run it (command line with its
/// exit codes, MCP over stdio with its four tools). What the game received is read from its side channel. And the loop on its
/// capture timer at the default rate: one step per captured frame, 500 ms apart, no turn while the model waits on a still
/// picture, and the episode log from which every request rebuilds to the bytes the engine received.
/// </summary>
[Collection("TestApps")]
public class M10_GameDriverTests
{
    private static readonly int SlotW = GameStateBlock.KeySlot(0x11, false), SlotF = GameStateBlock.KeySlot(0x21, false), SlotG = GameStateBlock.KeySlot(0x22, false);

    private readonly ITestOutputHelper _output;

    public M10_GameDriverTests(TestAppFixture fixture, ITestOutputHelper output)
    {
        _ = fixture;
        _output = output;
    }

    private static string DriverExe()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !Directory.Exists(Path.Combine(dir.FullName, "src"))) dir = dir.Parent;
        var configuration = AppContext.BaseDirectory.Contains($"{Path.DirectorySeparatorChar}Release{Path.DirectorySeparatorChar}") ? "Release" : "Debug";
        var framework = Path.GetFileName(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar));
        var exe = Path.Combine(dir!.FullName, "src", "FlaUI.Mcp.Game", "bin", configuration, framework, "FlaUI.Mcp.Game.exe");
        Assert.True(File.Exists(exe), $"The driver is not built: {exe}");
        return exe;
    }

    /// <summary>A scratch folder with a config for the test target: its own kill chord (never the harness's), runs and audit inside it.</summary>
    private sealed class Scratch : IDisposable
    {
        /// <summary>
        /// The capture timer of the tests that script a loop as fast as the engine answers (a step takes the first frame after
        /// its action, so the timer's period is the least a step takes). The tests of the default loop pass the default, 500.
        /// </summary>
        public const int FastFrameMs = 20;

        public readonly string Folder = Path.Combine(Path.GetTempPath(), "m10-" + Guid.NewGuid().ToString("N")[..8]);
        public readonly string Config;

        public Scratch(string engineUrl, object? driver = null)
        {
            Directory.CreateDirectory(Folder);
            Config = Path.Combine(Folder, "config.json");
            var gameDriver = JsonSerializer.SerializeToNode(driver ?? new { })!.AsObject();
            if (!gameDriver.ContainsKey("frameIntervalMs")) gameDriver["frameIntervalMs"] = FastFrameMs;
            gameDriver["engine"] = new JsonObject { ["url"] = engineUrl, ["model"] = "scripted-model", ["apiKeyEnv"] = "M10_NO_SUCH_VARIABLE" };
            gameDriver["runRoot"] = Path.Combine(Folder, "runs");
            var root = new JsonObject
            {
                ["killSwitchHotkey"] = "ctrl+alt+shift+f22",
                ["overlay"] = false,
                ["auditDir"] = Path.Combine(Folder, "audit"),
                ["gameProfiles"] = new JsonArray(new JsonObject { ["name"] = "testgame", ["process"] = "GameTestApp.exe" }),
                ["gameDriver"] = gameDriver
            };
            File.WriteAllText(Config, root.ToJsonString());
        }

        public string AuditText() => Directory.Exists(Path.Combine(Folder, "audit"))
            ? string.Concat(Directory.GetFiles(Path.Combine(Folder, "audit")).Select(ReadShared)) : "";

        /// <summary>The folder of the one run this scratch has seen.</summary>
        public string RunFolder() => Assert.Single(Directory.GetDirectories(Path.Combine(Folder, "runs"), "run-*"));

        /// <summary>The JSON lines of a file in the run folder (run.jsonl, episode.jsonl).</summary>
        public List<JsonObject> Lines(string file) => ReadShared(Path.Combine(RunFolder(), file))
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(line => JsonNode.Parse(line)!.AsObject()).ToList();

        /// <summary>The step records of run.jsonl (the event records have no outcome).</summary>
        public List<JsonObject> Steps() => Lines("run.jsonl").Where(line => line.ContainsKey("outcome")).ToList();

        public static string ReadShared(string path)
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd();
        }

        public void Dispose()
        {
            try { Directory.Delete(Folder, true); } catch (Exception) { /* a log still open: leave it to the temp cleaner */ }
        }
    }

    private sealed class Driver : IDisposable
    {
        private readonly StringBuilder _out = new(), _err = new();
        public readonly Process Process;

        public Driver(string arguments, bool throughLauncher = false)
        {
            var exe = DriverExe();
            var info = throughLauncher
                ? new ProcessStartInfo("cmd.exe", $"/d /c \"\"{exe}\" {arguments}\"")
                : new ProcessStartInfo(exe, arguments);
            info.UseShellExecute = false;
            info.CreateNoWindow = true;
            info.RedirectStandardInput = true;
            info.RedirectStandardOutput = true;
            info.RedirectStandardError = true;
            Process = Process.Start(info)!;
            Process.ErrorDataReceived += (_, e) => { if (e.Data != null) lock (_err) _err.AppendLine(e.Data); };
            Process.BeginErrorReadLine();
        }

        public string Err { get { lock (_err) return _err.ToString(); } }

        /// <summary>The command line's output to its end (for a <c>run</c>).</summary>
        public async Task<(int Code, string Output)> ExitAsync(int timeoutMs)
        {
            var reading = Process.StandardOutput.ReadToEndAsync();
            using var cts = new CancellationTokenSource(timeoutMs);
            try
            {
                await Process.WaitForExitAsync(cts.Token);
            }
            catch (OperationCanceledException)
            {
                Process.Kill(true);
                Assert.Fail($"The driver did not exit within {timeoutMs} ms. {Err}");
            }
            return (Process.ExitCode, await reading);
        }

        private int _id;

        /// <summary>One MCP request over stdio; returns the result object.</summary>
        public async Task<JsonNode> RpcAsync(string method, object? parameters, int timeoutMs = 40000)
        {
            var id = ++_id;
            await Process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(new { jsonrpc = "2.0", id, method, @params = parameters ?? new { } }));
            await Process.StandardInput.FlushAsync();
            using var cts = new CancellationTokenSource(timeoutMs);
            while (true)
            {
                var line = await Process.StandardOutput.ReadLineAsync(cts.Token) ?? throw new Exception("The driver closed its output. " + Err);
                var message = JsonNode.Parse(line)!;
                if (message["id"]?.GetValue<int>() == id) return message["result"] ?? throw new Exception("error: " + line);
            }
        }

        /// <summary>A tool call; returns the JSON the tool answered with.</summary>
        public async Task<JsonNode> ToolAsync(string name, object arguments)
        {
            var result = await RpcAsync("tools/call", new { name, arguments });
            return JsonNode.Parse(result["content"]![0]!["text"]!.GetValue<string>())!;
        }

        public void Dispose()
        {
            try
            {
                if (!Process.HasExited) Process.Kill(true);
            }
            catch (Exception)
            {
                // gone already
            }
            Process.Dispose();
        }
    }

    private static async Task<GameTestAppProcess> GameAsync(params string[] args)
    {
        // Not brought forward here: the driver does that itself, once, at the start of a run (S2).
        var game = await GameTestAppProcess.StartAsync(args);
        var (drawing, _) = await game.State.WaitAsync(s => s.FrameCounter > 5, 5000);
        Assert.True(drawing, "The game drew no frames.");
        return game;
    }

    private static string Run(Scratch scratch, GameTestAppProcess game, string extra = "--max-seconds 20")
        => $"run --config \"{scratch.Config}\" --window {game.HwndArgument} --goal \"test goal\" {extra}";

    [Fact]
    public async Task ScriptedLines_ReachTheGame_AsHeldKeysExactLookCountsAndABoundClick_AndDoneEndsTheRun()
    {
        using var engine = new ScriptedEngine();
        engine.OnTurn = turn => !turn.HasImage ? new ScriptedReply("ok") : turn.Index switch
        {
            <= 11 => new ScriptedReply("w +5 -2", DelayMs: 40),
            // The click line takes its 40 ms too: a step answers a frame of the capture timer, so a line answered at once
            // arrives while the look before it is being spread and stops it partway; this test counts whole looks.
            12 => new ScriptedReply("click 224 128", DelayMs: 40),
            _ => new ScriptedReply("done finished")
        };
        // A look is spread over lookMs and a new line stops what is left of it: 30 ms fits inside the scripted 40 ms steps.
        using var scratch = new Scratch(engine.Url, new { lookMs = 30 });
        using var game = await GameAsync();
        var before = game.State.Read();
        using var driver = new Driver(Run(scratch, game));
        var (code, output) = await driver.ExitAsync(30000);
        _output.WriteLine(output);
        Assert.True(code == 0, $"exit {code}: {output} {driver.Err}");
        Assert.Contains("stopped(done)", output);

        var (released, after) = await game.State.WaitAsync(s => !s.IsDown(SlotW), 1500);
        Assert.True(released, "W was still down after the run ended.");
        Assert.Equal(1, after.Downs(SlotW) - before.Downs(SlotW));
        // Ten "w +5 -2" lines, 40 ms or more apart, renewed without a gap: one hold of at least 350 ms.
        Assert.InRange(after.LastHoldMs(SlotW), 350, 5000);
        // Looks of +5 -2 units at 10 counts a unit, each sent whole; the click line may stop the last one before it starts.
        var dx = after.InjectedDx - before.InjectedDx;
        var dy = after.InjectedDy - before.InjectedDy;
        _output.WriteLine($"look total {dx},{dy}; W held {after.LastHoldMs(SlotW):0} ms");
        Assert.Contains(dx, new long[] { 450, 500 });
        Assert.Equal(dx * -2, dy * 5);

        // The click at frame pixel (224,128) of a 448x256 frame is the middle of the client area.
        Assert.Equal(1, after.ClickCount - before.ClickCount);
        var click = after.Click(after.ClickCount);
        _output.WriteLine($"click at {click.X},{click.Y} of a {after.ClientWidth}x{after.ClientHeight} client area");
        Assert.InRange(click.X, after.ClientWidth / 2 - 6, after.ClientWidth / 2 + 6);
        Assert.InRange(click.Y, after.ClientHeight / 2 - 6, after.ClientHeight / 2 + 6);

        // One session, deleted at the end; every session request on one connection.
        Assert.Equal(1, engine.SessionsCreated);
        Assert.Empty(engine.OpenSessions);
        Assert.Single(engine.Requests.Select(r => r.Connection).Distinct());
        var audit = scratch.AuditText();
        Assert.Contains("game_run_start", audit);
        Assert.Contains("game_run_stop", audit);
        // S12: run events belong in the audit, step records do not. A step record line starts {"step":
        // (StepRecord's first property); the step cursor inside game_segment_start/game_run_pause/
        // game_run_resume events is not a step record.
        Assert.DoesNotContain("{\"step\":", audit);
    }

    [Fact]
    public async Task AStalledEngine_ReleasesTheHeldKeyAtTheDeadManLimit_WhileTheRunGoesOn()
    {
        using var engine = new ScriptedEngine();
        engine.OnTurn = turn => !turn.HasImage ? new ScriptedReply("ok") : turn.Index == 2 ? new ScriptedReply("f") : new ScriptedReply(Stall: true);
        using var scratch = new Scratch(engine.Url, new { deadManMs = 500, firstTokenTimeoutMs = 4000, turnTimeoutMs = 4000 });
        using var game = await GameAsync();
        var before = game.State.Read();
        using var driver = new Driver(Run(scratch, game, "--max-seconds 3"));
        var (down, _) = await game.State.WaitAsync(s => s.Downs(SlotF) > before.Downs(SlotF), 10000);
        Assert.True(down, "F never went down. " + driver.Err);
        var (up, state) = await game.State.WaitAsync(s => s.Ups(SlotF) > before.Ups(SlotF), 2000);
        Assert.True(up, "F was not released by the dead-man limit.");
        Assert.False(driver.Process.HasExited, "The run had ended; the release was not the dead-man limit's.");
        _output.WriteLine($"F held {state.LastHoldMs(SlotF):0} ms under a 500 ms limit");
        Assert.InRange(state.LastHoldMs(SlotF), 450, 800);
        var (code, _) = await driver.ExitAsync(15000);
        Assert.Equal(6, code); // max_seconds
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task KillingTheDriversProcessTree_ReleasesWhatItHeld(bool killTheLauncher)
    {
        using var engine = new ScriptedEngine();
        engine.OnTurn = turn => new ScriptedReply(turn.HasImage ? "g" : "ok", DelayMs: 30);
        // A long dead-man limit, so the release within 2.5 s is the watchdog's, not the limit's.
        using var scratch = new Scratch(engine.Url, new { deadManMs = 10000 });
        using var game = await GameAsync();
        var before = game.State.Read();
        using var driver = new Driver(Run(scratch, game, "--max-seconds 60"), throughLauncher: killTheLauncher);
        var (down, _) = await game.State.WaitAsync(s => s.IsDown(SlotG), 10000);
        Assert.True(down, "G never went down. " + driver.Err);
        await Task.Delay(300);

        var sw = Stopwatch.StartNew();
        using (var kill = Process.Start(new ProcessStartInfo("taskkill.exe", $"/F /T /PID {driver.Process.Id}") { UseShellExecute = false, CreateNoWindow = true })!)
        {
            await kill.WaitForExitAsync();
        }
        var (up, state) = await game.State.WaitAsync(s => !s.IsDown(SlotG), 2500);
        _output.WriteLine($"key up {sw.Elapsed.TotalMilliseconds:0} ms after taskkill /T of the {(killTheLauncher ? "launcher" : "driver")}");
        Assert.True(up, "G stayed down after the tree kill.");
        Assert.Equal(1, state.Ups(SlotG) - before.Ups(SlotG));
        await Task.Delay(500);
        Assert.DoesNotContain(Process.GetProcessesByName("FlaUI.Mcp.Game"), p => p.StartTime >= driver.Process.StartTime.AddSeconds(-1));
    }

    [Fact]
    public async Task OverMcp_StartStatusGoalStop_AndASecondDriverIsBusy()
    {
        using var engine = new ScriptedEngine();
        var texts = new List<string?>();
        engine.OnTurn = turn =>
        {
            if (!turn.HasImage) return new ScriptedReply("ok");
            lock (texts) texts.Add(turn.Text);
            return new ScriptedReply("w # scripted note", DelayMs: 40);
        };
        using var scratch = new Scratch(engine.Url);
        using var game = await GameAsync();
        var before = game.State.Read();
        using var driver = new Driver($"--config \"{scratch.Config}\"");

        var init = await driver.RpcAsync("initialize", new { protocolVersion = "2024-11-05", capabilities = new { }, clientInfo = new { name = "m10", version = "1" } });
        Assert.Equal("windows-game", init["serverInfo"]!["name"]!.GetValue<string>());
        Assert.InRange(init["instructions"]!.GetValue<string>().Length, 200, 4000);
        var tools = (await driver.RpcAsync("tools/list", null))["tools"]!.AsArray().Select(t => t!["name"]!.GetValue<string>()).OrderBy(n => n).ToArray();
        Assert.Equal(new[] { "game_goal", "game_start", "game_status", "game_stop" }, tools);

        var idle = await driver.ToolAsync("game_status", new { });
        Assert.Equal("idle", idle["state"]!.GetValue<string>());
        Assert.Contains("GameTestApp", idle.ToJsonString());

        var notAGame = await driver.ToolAsync("game_start", new { window = "explorer.exe", goal = "x" });
        Assert.False(notAGame["ok"]?.GetValue<bool>() ?? true, notAGame.ToJsonString());

        var started = await driver.ToolAsync("game_start", new { window = game.HwndArgument, goal = "walk forward", max_seconds = 30 });
        Assert.True(started["state"]!.GetValue<string>() is "running" or "paused", started.ToJsonString());
        var (down, _) = await game.State.WaitAsync(s => s.IsDown(SlotW), 10000);
        Assert.True(down, "W never went down. " + driver.Err);

        // A second driver anywhere on the machine is refused while this one runs.
        using (var second = new Driver(Run(scratch, game, "--max-seconds 5")))
        {
            var (code, output) = await second.ExitAsync(15000);
            Assert.True(code == 11, $"exit {code}: {output}");
        }

        var goal = await driver.ToolAsync("game_goal", new { goal = "open the chest" });
        Assert.Equal("open the chest", goal["goal"]!.GetValue<string>());
        var end = Environment.TickCount64 + 5000;
        while (true)
        {
            lock (texts) if (texts.Contains("new goal: open the chest")) break;
            Assert.True(Environment.TickCount64 < end, "The new goal never reached the engine.");
            await Task.Delay(20);
        }

        var status = await driver.ToolAsync("game_status", new { image = true });
        Assert.Equal("running", status["state"]!.GetValue<string>());
        Assert.True(status["steps"]!.GetValue<int>() >= 3);
        Assert.Equal("scripted note", status["notes"]!.GetValue<string>());
        Assert.Equal(448, status["frame"]!["width"]!.GetValue<int>());

        // A wait returns early when the state changes: the stop comes from another call meanwhile.
        var waiting = driver.RpcAsync("tools/call", new { name = "game_status", arguments = new { wait_ms = 20000 } });
        var sw = Stopwatch.StartNew();
        var stopping = Task.Run(async () =>
        {
            await Task.Delay(300);
            using var stopper = new CancellationTokenSource(10000);
            await driver.Process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(new { jsonrpc = "2.0", id = 9001, method = "tools/call", @params = new { name = "game_stop", arguments = new { } } }));
            await driver.Process.StandardInput.FlushAsync();
        });
        var waited = JsonNode.Parse((await waiting)["content"]![0]!["text"]!.GetValue<string>())!;
        await stopping;
        Assert.InRange(sw.ElapsedMilliseconds, 200, 8000);
        Assert.Equal("stopped", waited["state"]!.GetValue<string>());
        Assert.Equal("stopped", waited["reason"]!.GetValue<string>());

        var (up, after) = await game.State.WaitAsync(s => !s.IsDown(SlotW), 1500);
        Assert.True(up, "W stayed down after game_stop.");
        Assert.True(after.Downs(SlotW) > before.Downs(SlotW));
        await Task.Delay(300);
        Assert.Empty(engine.OpenSessions);
    }

    private static DateTime Tick(JsonObject step) => DateTime.Parse(step["frame"]!["tick"]!.GetValue<string>(), null, System.Globalization.DateTimeStyles.RoundtripKind);

    /// <summary>The body an episode record's request stands for: its text parts as written and the base64 of each frame file it names.</summary>
    private static byte[] RebuildBody(string folder, JsonNode request)
    {
        using var body = new MemoryStream();
        foreach (var part in request["parts"]!.AsArray())
        {
            body.Write(part is JsonObject frame
                ? Encoding.ASCII.GetBytes(Convert.ToBase64String(File.ReadAllBytes(Path.Combine(folder, frame["frame"]!.GetValue<string>()))))
                : Encoding.UTF8.GetBytes(part!.GetValue<string>()));
        }
        return body.ToArray();
    }

    private static string Sha256(byte[] bytes) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)).ToLowerInvariant();

    [Fact]
    public async Task TheDefaultLoop_AnswersOneFrameEvery500Ms_AndItsEpisodeRebuildsEveryRequestTheEngineReceived()
    {
        var script = new[] { "w +5 -2", "w +5 -2", "jump over it", "w tap space # scripted note", "click 224 128", "a", "done finished" };
        using var engine = new ScriptedEngine();
        var next = 0;
        engine.OnTurn = turn => !turn.HasImage ? new ScriptedReply("ok")
            : new ScriptedReply(script[Math.Min(Interlocked.Increment(ref next) - 1, script.Length - 1)], DelayMs: 40);
        // The default capture rate, and the episode log on. --detail: a picture that changes everywhere every frame.
        using var scratch = new Scratch(engine.Url, new { frameIntervalMs = 500, recordEpisode = true, lookMs = 30 });
        using var game = await GameAsync("--detail");
        var before = game.State.Read();
        using var driver = new Driver(Run(scratch, game, "--max-seconds 40"));
        var (code, output) = await driver.ExitAsync(60000);
        _output.WriteLine(output);
        Assert.True(code == 0, $"exit {code}: {output} {driver.Err}");
        var after = game.State.Read();
        Assert.Equal(1, after.ClickCount - before.ClickCount);

        // run.jsonl: every step says which ring frame it answered; consecutive steps answer consecutive frames, 500 ms apart.
        var steps = scratch.Steps();
        Assert.Equal(script, steps.Select(s => s["line"]!.GetValue<string>()));
        Assert.Equal(new[] { "applied", "applied", "rejected:unknown_word", "applied", "applied", "applied", "done" }, steps.Select(s => s["outcome"]!.GetValue<string>()));
        var gaps = new List<double>();
        for (var i = 0; i < steps.Count; i++)
        {
            var frame = steps[i]["frame"]!;
            Assert.Equal((448, 256), (frame["width"]!.GetValue<int>(), frame["height"]!.GetValue<int>()));
            Assert.True(frame["changed"]!.GetValue<bool>(), $"step {i + 1}: the detailed scene did not count as changed");
            // The first step takes the newest frame there is when the session is ready; every later one waits for its frame.
            Assert.InRange(frame["age_ms"]!.GetValue<double>(), 0, i == 0 ? 1000 : 100);
            if (i == 0) continue;
            Assert.True(frame["diff"]!.GetValue<double>() >= 2.0, $"step {i + 1}: diff {frame["diff"]}");
            Assert.Equal(steps[i - 1]["frame"]!["n"]!.GetValue<long>() + 1, frame["n"]!.GetValue<long>());
            gaps.Add((Tick(steps[i]) - Tick(steps[i - 1])).TotalMilliseconds);
        }
        _output.WriteLine("capture ticks of consecutive steps, ms apart: " + string.Join(" ", gaps.Select(g => g.ToString("0"))));
        Assert.All(gaps, gap => Assert.InRange(gap, 450, 550));

        // The episode directory: the header, every ring frame as a JPEG of the frame size, and the policy tier's timeline.
        var folder = scratch.RunFolder();
        var episode = scratch.Lines("episode.jsonl");
        Assert.Equal(("episode", 1, 500), (episode[0]["kind"]!.GetValue<string>(), episode[0]["version"]!.GetValue<int>(), episode[0]["frame_interval_ms"]!.GetValue<int>()));
        var frames = episode.Where(r => r["kind"]!.GetValue<string>() == "frame").ToList();
        Assert.Equal(Enumerable.Range(1, frames.Count).Select(n => (long)n), frames.Select(f => f["n"]!.GetValue<long>()));
        Assert.True(frames.Count >= steps.Count);
        foreach (var frame in frames)
        {
            var file = frame["file"]!.GetValue<string>();
            Assert.Equal($"f-{frame["n"]!.GetValue<long>():D6}.jpg", file);
            var bytes = File.ReadAllBytes(Path.Combine(folder, file));
            Assert.Equal(frame["bytes"]!.GetValue<int>(), bytes.Length);
            using var picture = new System.Drawing.Bitmap(new MemoryStream(bytes));
            Assert.Equal((448, 256), (picture.Width, picture.Height));
            Assert.Equal("wgc", frame["method"]!.GetValue<string>());
        }
        var frameGaps = frames.Zip(frames.Skip(1), (a, b) => b["t_ms"]!.GetValue<double>() - a["t_ms"]!.GetValue<double>()).ToList();
        _output.WriteLine("capture ticks of the ring's frames, ms apart: " + string.Join(" ", frameGaps.Select(g => g.ToString("0"))));
        Assert.All(frameGaps, gap => Assert.InRange(gap, 450, 550));

        var policy = episode.Where(r => r["kind"]!.GetValue<string>() == "policy").ToList();
        Assert.Equal(episode.Count, 1 + frames.Count + policy.Count);
        Assert.Equal(new[]
        {
            "create", "turn:opening", "turn:applied", "turn:applied", "turn:rejected:unknown_word", "truncate", "turn:applied", "turn:applied", "turn:applied",
            "turn:done", "delete"
        }, policy.Select(p => p["op"]!.GetValue<string>() + (p["result"] is { } result ? ":" + result.GetValue<string>() : "")));
        var turns = policy.Where(p => p["op"]!.GetValue<string>() == "turn").Skip(1).ToList();
        Assert.Equal(script, turns.Select(t => t["reply"]!["line"]!.GetValue<string>()));
        // The episode's turns and the run log's steps are the same steps, of the same frames.
        Assert.Equal(steps.Select(s => s["frame"]!["n"]!.GetValue<long>()), turns.Select(t => t["frame"]!.GetValue<long>()));
        Assert.Equal(new[] { "w" }, turns[0]["action"]!["keys"]!.AsArray().Select(k => k!.GetValue<string>()));
        Assert.Equal(new[] { 50, -20 }, turns[0]["action"]!["look"]!.AsArray().Select(v => v!.GetValue<int>()));
        Assert.Equal(("pointer", 224.0, 128.0), (turns[4]["action"]!["kind"]!.GetValue<string>(), turns[4]["action"]!["x"]!.GetValue<double>(), turns[4]["action"]!["y"]!.GetValue<double>()));
        Assert.All(turns, t => Assert.True(t["ms"]!["first_token"]!.GetValue<double>() >= 40));

        // Exactly as sent: every request of the log rebuilds to the bytes the engine received, in the order it received them.
        var logged = policy.Where(p => p.ContainsKey("request")).Select(p => p["request"]!).ToList();
        var rebuilt = logged.Select(request => RebuildBody(folder, request)).ToList();
        for (var i = 0; i < logged.Count; i++)
        {
            Assert.Equal((logged[i]["bytes"]!.GetValue<int>(), logged[i]["sha256"]!.GetValue<string>()), (rebuilt[i].Length, Sha256(rebuilt[i])));
        }
        var wire = engine.Requests.Where(r => r.Method != "GET").Select(r => (r.Method, r.Path, r.BodySha256)).ToArray();
        Assert.Equal(wire, logged.Select((request, i) => (request["method"]!.GetValue<string>(), request["path"]!.GetValue<string>(), Sha256(rebuilt[i]))));
        Assert.Equal(11, wire.Length);
        Assert.DoesNotContain("Bearer", string.Join('\n', episode.Select(r => r.ToJsonString())));

        // M10_KEEP_EPISODE=<folder> keeps this run's folder for the replay harness.
        if (Environment.GetEnvironmentVariable("M10_KEEP_EPISODE") is { Length: > 0 } keep)
        {
            Directory.CreateDirectory(keep);
            foreach (var file in Directory.GetFiles(folder)) File.Copy(file, Path.Combine(keep, Path.GetFileName(file)), overwrite: true);
            _output.WriteLine($"episode kept in {keep}");
        }
    }

    [Fact]
    public async Task OnAStillPicture_AfterWait_TheLoopSendsNoTurn_UntilTheGoalChanges()
    {
        using var engine = new ScriptedEngine();
        var texts = new List<string?>();
        engine.OnTurn = turn =>
        {
            if (!turn.HasImage) return new ScriptedReply("ok");
            lock (texts) texts.Add(turn.Text);
            return new ScriptedReply(turn.Text == "new goal: open the chest" ? "done the chest is open" : "wait");
        };
        using var scratch = new Scratch(engine.Url, new { frameIntervalMs = 500 });
        // The game stops drawing after its 20th frame: a still picture.
        using var game = await GameAsync("--freeze-after", "20");
        using var driver = new Driver($"--config \"{scratch.Config}\"");
        await driver.RpcAsync("initialize", new { protocolVersion = "2024-11-05", capabilities = new { }, clientInfo = new { name = "m10", version = "1" } });
        var started = await driver.ToolAsync("game_start", new { window = game.HwndArgument, goal = "stand still", max_seconds = 60 });
        Assert.True(started["state"]!.GetValue<string>() is "running" or "paused", started.ToJsonString());

        JsonNode status;
        var end = Environment.TickCount64 + 15000;
        while (true)
        {
            status = await driver.ToolAsync("game_status", new { });
            if (status["idle_steps"]!.GetValue<int>() >= 3) break;
            Assert.True(Environment.TickCount64 < end, "The run never idled: " + status.ToJsonString() + driver.Err);
            await Task.Delay(100);
        }
        Assert.Equal("running", status["state"]!.GetValue<string>());
        var turnsWhenIdle = engine.Turns;
        var steps = status["steps"]!.GetValue<int>();
        await Task.Delay(2000);
        var later = await driver.ToolAsync("game_status", new { });
        // Two seconds on: frames were taken and looked at, no turn was sent.
        Assert.Equal(turnsWhenIdle, engine.Turns);
        Assert.Equal(steps, later["steps"]!.GetValue<int>());
        Assert.InRange(later["idle_steps"]!.GetValue<int>() - status["idle_steps"]!.GetValue<int>(), 3, 5);
        Assert.InRange(later["frames_captured"]!.GetValue<long>() - status["frames_captured"]!.GetValue<long>(), 3, 5);
        Assert.Equal("running", later["state"]!.GetValue<string>());

        // A new goal is something to tell: the next step sends a turn with the unchanged picture.
        await driver.ToolAsync("game_goal", new { goal = "open the chest" });
        var stopped = await driver.ToolAsync("game_status", new { wait_ms = 10000 });
        Assert.Equal(("stopped", "done", "the chest is open"), (stopped["state"]!.GetValue<string>(), stopped["reason"]!.GetValue<string>(), stopped["message"]!.GetValue<string>()));
        Assert.Equal(turnsWhenIdle + 1, engine.Turns);
        lock (texts) Assert.Equal("new goal: open the chest", texts[^1]);
        await Task.Delay(300);
        Assert.Empty(engine.OpenSessions);

        // run.jsonl: the idle steps have no line and no tokens, their frames did not change, and they are 500 ms apart.
        var log = scratch.Steps();
        var idle = log.Where(s => s["outcome"]!.GetValue<string>() == "idle").ToList();
        Assert.True(idle.Count >= 6, $"idle steps in run.jsonl: {idle.Count}");
        Assert.All(idle, s =>
        {
            Assert.False(s.ContainsKey("line"));
            Assert.False(s.ContainsKey("tokens"));
            Assert.False(s["frame"]!["changed"]!.GetValue<bool>());
            Assert.InRange(s["frame"]!["diff"]!.GetValue<double>(), 0, 1.99);
        });
        var gaps = idle.Zip(idle.Skip(1), (a, b) => (Tick(b) - Tick(a)).TotalMilliseconds).ToList();
        _output.WriteLine("capture ticks of consecutive idle steps, ms apart: " + string.Join(" ", gaps.Select(g => g.ToString("0"))));
        Assert.All(gaps, gap => Assert.InRange(gap, 450, 550));
        Assert.Equal(new[] { "applied", "done" }, log.Where(s => s.ContainsKey("line")).Select(s => s["outcome"]!.GetValue<string>()));
        // S11 as before: without recordEpisode and saveFrames the run folder holds no picture and no episode.
        Assert.Equal(new[] { "run.jsonl", "summary.json" }, Directory.GetFiles(scratch.RunFolder()).Select(Path.GetFileName).OrderBy(n => n));
    }

    [Fact]
    public async Task TheCommandLine_RefusesWhatItCannotRun()
    {
        using var engine = new ScriptedEngine();
        using var scratch = new Scratch(engine.Url);
        using (var noGoal = new Driver($"run --config \"{scratch.Config}\" --window nothing"))
        {
            Assert.Equal(2, (await noGoal.ExitAsync(15000)).Code);
        }
        using (var noWindow = new Driver($"run --config \"{scratch.Config}\" --window 1 --goal x"))
        {
            var (code, output) = await noWindow.ExitAsync(15000);
            Assert.True(code == 2, $"exit {code}: {output}");
        }
        using var game = await GameAsync();
        using (var remote = new Driver(Run(scratch, game, "--engine http://192.0.2.1:8080 --max-seconds 5")))
        {
            var (code, output) = await remote.ExitAsync(15000);
            Assert.True(code == 12, $"exit {code}: {output}");
            Assert.Equal(0, engine.SessionsCreated);
        }
        using (var version = new Driver("--version"))
        {
            var (code, output) = await version.ExitAsync(15000);
            Assert.Equal(0, code);
            Assert.StartsWith("FlaUI.Mcp.Game ", output);
        }
    }
}
