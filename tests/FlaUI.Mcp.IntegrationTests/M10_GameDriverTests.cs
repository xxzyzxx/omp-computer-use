using System.Diagnostics;
using System.Runtime.InteropServices;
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
    private readonly TestAppFixture _fixture;

    public M10_GameDriverTests(TestAppFixture fixture, ITestOutputHelper output)
    {
        _fixture = fixture;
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
            // The two slow tiers have sessions and requests of their own; the tests that count the policy's switch them off.
            if (!gameDriver.ContainsKey("worldModelOn")) gameDriver["worldModelOn"] = false;
            if (!gameDriver.ContainsKey("orientationOn")) gameDriver["orientationOn"] = false;
            if (!gameDriver.ContainsKey("personaOn")) gameDriver["personaOn"] = false;
            // So do the montage (a picture in every orientation pass) and the load governor (a status request on a connection
            // of its own): the test of the whole loop switches everything on.
            if (!gameDriver.ContainsKey("montageOn")) gameDriver["montageOn"] = false;
            if (!gameDriver.ContainsKey("governorOn")) gameDriver["governorOn"] = false;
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

        /// <summary>The step records of run.jsonl (the event records have no outcome; a tier's line names its tier).</summary>
        public List<JsonObject> Steps() => Lines("run.jsonl").Where(line => line.ContainsKey("outcome") && !line.ContainsKey("tier")).ToList();

        /// <summary>The lines a slow tier wrote into run.jsonl, one per turn.</summary>
        public List<JsonObject> Tier(string tier) => Lines("run.jsonl").Where(line => line["tier"]?.GetValue<string>() == tier).ToList();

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
            // A test host that ends without disposing this (aborted, killed) takes the driver along.
            TestChildren.Own(Process);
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

    private static Task<GameTestAppProcess> GameAsync(params string[] args) => GameAsync(5000, args);

    private static async Task<GameTestAppProcess> GameAsync(int drawingWithinMs, string[] args)
    {
        // Not brought forward here: the driver does that itself, once, at the start of a run (S2).
        var game = await GameTestAppProcess.StartAsync(args);
        try
        {
            var (drawing, _) = await game.State.WaitAsync(s => s.FrameCounter > 5, drawingWithinMs);
            Assert.True(drawing, "The game drew no frames.");
            return game;
        }
        catch
        {
            // The caller never gets the game to dispose: a game that fails this check must not stay on the desktop.
            game.Dispose();
            throw;
        }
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
        Assert.Equal(new[] { "game_goal", "game_say", "game_start", "game_status", "game_stop" }, tools);

        var idle = await driver.ToolAsync("game_status", new { });
        Assert.Equal("idle", idle["state"]!.GetValue<string>());
        Assert.Contains("GameTestApp", idle.ToJsonString());
        // Nobody to speak to before a run.
        var unheard = await driver.ToolAsync("game_say", new { text = "hello?" });
        Assert.Equal((false, "no_run"), (unheard["ok"]!.GetValue<bool>(), unheard["code"]!.GetValue<string>()));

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

        // This run has no persona (the scratch configuration switches it off): game_say says so, and a line without text is refused.
        var nobody = await driver.ToolAsync("game_say", new { text = "hello?" });
        Assert.Equal((false, "persona_off"), (nobody["ok"]!.GetValue<bool>(), nobody["code"]!.GetValue<string>()));
        var wordless = await driver.ToolAsync("game_say", new { });
        Assert.Equal((false, "bad_request"), (wordless["ok"]!.GetValue<bool>(), wordless["code"]!.GetValue<string>()));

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
    public async Task TheWorldModelAndTheOrientationTier_RunBesideThePolicy_EachInItsOwnSession_AndTheEpisodeHoldsAllThree()
    {
        static string World(int n) => JsonSerializer.Serialize(new
        {
            state = $"a room, view {n}",
            events = new[] { new { kind = "discovery", text = $"thing {n}", salient = n == 2 } },
            predict = new[] { "the view keeps turning" },
            check = new { verdict = n == 1 ? "unclear" : "confirmed", text = "" }
        });
        using var engine = new ScriptedEngine();
        int worldTurns = 0, passes = 0;
        var told = false;
        var worldReplies = new System.Collections.Concurrent.ConcurrentQueue<string>();
        engine.OnTurn = turn =>
        {
            switch (turn.Schema)
            {
                case "world_state":
                    var state = World(Interlocked.Increment(ref worldTurns));
                    worldReplies.Enqueue(state);
                    return new ScriptedReply(state, DelayMs: 60);
                case "orientation":
                    // The second pass moves the goal on; the policy script ends the run when it is told.
                    return Interlocked.Increment(ref passes) == 1
                        ? new ScriptedReply("""{"summary_update": "Looked around the room.", "goal_status": "on_track"}""", DelayMs: 60)
                        : new ScriptedReply("""{"summary_update": "Looked around; the door is the way on.", "goal_status": "done", "new_long_goal": "open the door", "plan_note": "it is on the left"}""", DelayMs: 60);
                default:
                    if (!turn.HasImage) return new ScriptedReply("ok");
                    if (turn.Text != null && turn.Text.Contains("new goal: open the door")) Volatile.Write(ref told, true);
                    return new ScriptedReply(Volatile.Read(ref told) ? "done the door" : "w +2 +0", DelayMs: 40);
            }
        };
        // The default capture rate and world cadence (a turn every 2 ticks); a minimum interval longer than the run, so that the
        // cadence alone starts the world's turns; the orientation pass every 2 s. --detail: a picture that changes every frame.
        using var scratch = new Scratch(engine.Url, new
        {
            frameIntervalMs = 500, recordEpisode = true, lookMs = 30, worldModelOn = true, worldModelMinIntervalMs = 60000, orientationOn = true, orientationIntervalS = 2
        });
        using var game = await GameAsync("--detail");
        using var driver = new Driver(Run(scratch, game, "--max-seconds 40"));
        var (code, output) = await driver.ExitAsync(60000);
        _output.WriteLine(output);
        Assert.True(code == 0, $"exit {code}: {output} {driver.Err}");

        var folder = scratch.RunFolder();
        var steps = scratch.Steps();
        Assert.Equal("done", steps[^1]["outcome"]!.GetValue<string>());
        // The policy kept its rate beside the tiers: consecutive steps answer consecutive frames, 500 ms apart.
        var gaps = steps.Zip(steps.Skip(1), (a, b) => (Tick(b) - Tick(a)).TotalMilliseconds).ToList();
        _output.WriteLine("capture ticks of consecutive policy steps, ms apart: " + string.Join(" ", gaps.Select(g => g.ToString("0"))));
        Assert.All(gaps, gap => Assert.InRange(gap, 450, 550));

        // Three sessions, each on a connection of its own, all deleted at the end.
        var sessions = new[] { (string?)null, "world_state", "orientation" }.ToDictionary(schema => schema ?? "policy", schema => Assert.Single(engine.SessionsOf(schema)));
        var connections = sessions.Values.Select(id => engine.Requests.Where(r => r.Path.Contains(id)).Select(r => r.Connection).Distinct().ToArray()).ToArray();
        Assert.All(connections, c => Assert.Single(c));
        Assert.Equal(3, connections.Select(c => c[0]).Distinct().Count());
        Assert.Empty(engine.OpenSessions);

        // The world tier: a turn every 2 capture ticks, each showing the frames since the one before, none twice.
        var world = scratch.Tier("world");
        Assert.True(world.Count >= 4, $"{world.Count} world turns");
        Assert.All(world, w => Assert.Equal("published", w["outcome"]!.GetValue<string>()));
        var shown = world.Select(w => w["frames"]!.AsArray().Select(f => f!.GetValue<long>()).ToArray()).ToList();
        Assert.Equal(new long[] { 1 }, shown[0]);
        for (var i = 1; i < shown.Count; i++) Assert.Equal(new[] { shown[i - 1][^1] + 1, shown[i - 1][^1] + 2 }, shown[i]);
        var episode = scratch.Lines("episode.jsonl");
        var frameAt = episode.Where(r => r["kind"]!.GetValue<string>() == "frame").ToDictionary(f => f["n"]!.GetValue<long>(), f => f["t_ms"]!.GetValue<double>());
        var worldGaps = shown.Zip(shown.Skip(1), (a, b) => frameAt[b[^1]] - frameAt[a[^1]]).ToList();
        _output.WriteLine("newest frames of consecutive world turns, ms apart: " + string.Join(" ", worldGaps.Select(g => g.ToString("0"))));
        Assert.All(worldGaps, gap => Assert.InRange(gap, 900, 1100));
        _output.WriteLine("world turns, ms (total): " + string.Join(" ", world.Select(w => w["ms"]!["total"]!.GetValue<double>().ToString("0"))));

        // The orientation tier: its passes on the interval, 2 s apart; the second one's goal reached the policy as a new goal.
        var orientation = scratch.Tier("orientation");
        Assert.True(orientation.Count >= 2, $"{orientation.Count} orientation passes");
        Assert.All(orientation, o => Assert.Equal(("interval", "published"), (o["trigger"]!.GetValue<string>(), o["outcome"]!.GetValue<string>())));
        var passGaps = orientation.Zip(orientation.Skip(1), (a, b) => b["at_ms"]!.GetValue<double>() - a["at_ms"]!.GetValue<double>()).ToList();
        _output.WriteLine("orientation passes, ms apart: " + string.Join(" ", passGaps.Select(g => g.ToString("0"))));
        Assert.All(passGaps, gap => Assert.InRange(gap, 1900, 2400));
        Assert.Equal(("done", "open the door"), (orientation[1]["goal_status"]!.GetValue<string>(), orientation[1]["new_goal"]!.GetValue<string>()));
        var goal = Assert.Single(scratch.Lines("run.jsonl"), l => l["event"]?.GetValue<string>() == "game_run_goal");
        Assert.Equal(("orientation", "open the door", "test goal"), (goal["details"]!["by"]!.GetValue<string>(), goal["details"]!["goal"]!.GetValue<string>(), goal["details"]!["was"]!.GetValue<string>()));
        Assert.True(Volatile.Read(ref told));

        // What they keep in the run folder: the last world state, and the summary with the goal as it now is.
        Assert.Contains(File.ReadAllText(Path.Combine(folder, "world-state.json")), worldReplies);
        var summary = JsonNode.Parse(File.ReadAllText(Path.Combine(folder, "long-term-summary.json")))!;
        Assert.Equal(("Looked around; the door is the way on.", "done", "open the door"), (summary["summary"]!.GetValue<string>(), summary["goal_status"]!.GetValue<string>(), summary["goal"]!.GetValue<string>()));

        // The episode: every record of the three tiers, each request rebuilding to the bytes its session received, in order.
        Assert.All(episode.Skip(1), r => Assert.Contains(r["kind"]!.GetValue<string>(), new[] { "frame", "policy", "world", "orientation" }));
        foreach (var (tier, session) in sessions.Select(s => (s.Key == "world_state" ? "world" : s.Key, s.Value)))
        {
            var mine = episode.Where(r => r["kind"]!.GetValue<string>() == tier).ToList();
            Assert.All(mine, r => Assert.Equal((tier, session), (r["tier"]!.GetValue<string>(), r["session"]!.GetValue<string>())));
            Assert.Equal(("create", "delete"), (mine[0]["op"]!.GetValue<string>(), mine[^1]["op"]!.GetValue<string>()));
            var logged = mine.Where(r => r.ContainsKey("request")).Select(r => r["request"]!).ToList();
            var rebuilt = logged.Select(request => RebuildBody(folder, request)).ToList();
            for (var i = 0; i < logged.Count; i++)
            {
                Assert.Equal((logged[i]["bytes"]!.GetValue<int>(), logged[i]["sha256"]!.GetValue<string>()), (rebuilt[i].Length, Sha256(rebuilt[i])));
            }
            var wire = engine.Requests.Where(r => r.Method != "GET" && r.Path.Contains(session)).Select(r => (r.Method, r.Path, r.BodySha256)).ToArray();
            Assert.Equal(wire, logged.Skip(1).Select((request, i) => (request["method"]!.GetValue<string>(), request["path"]!.GetValue<string>(), Sha256(rebuilt[i + 1]))));
            Assert.Contains(engine.Requests, r => r.Path == "/v1/sessions" && r.BodySha256 == Sha256(rebuilt[0]));
        }
        var worldRecords = episode.Where(r => r["kind"]!.GetValue<string>() == "world" && r["op"]!.GetValue<string>() == "turn").ToList();
        Assert.Equal(shown.Select(f => string.Join(",", f)), worldRecords.Select(r => string.Join(",", r["frames"]!.AsArray().Select(f => f!.GetValue<long>()))));
        Assert.Equal(worldReplies.Take(worldRecords.Count), worldRecords.Select(r => r["reply"]!.ToJsonString(Relaxed)));
        Assert.All(worldRecords, r => Assert.True(r["ms"]!["first_token"]!.GetValue<double>() >= 60 && r["usage"]!["prompt"]!.GetValue<int>() > 0));
        var passRecords = episode.Where(r => r["kind"]!.GetValue<string>() == "orientation" && r["op"]!.GetValue<string>() == "turn").ToList();
        Assert.Equal(orientation.Count, passRecords.Count);
        Assert.Equal(("interval", "goal: open the door"), (passRecords[1]["trigger"]!.GetValue<string>(), passRecords[1]["applied"]!.GetValue<string>()));
        var passText = Encoding.UTF8.GetString(RebuildBody(folder, passRecords[1]["request"]!));
        Assert.Contains("goal: test goal\\nsummary so far: Looked around the room.\\nrunning for ", passText);
        Assert.Matches(@"events since the last pass: \d+\\n- at \d+ s discovery( \(salient\))?: thing \d+\\n", passText);

        // The policy was told the world's state in its turns, with its age, as the world tier had published it.
        var policyTexts = episode.Where(r => r["kind"]!.GetValue<string>() == "policy" && r["op"]!.GetValue<string>() == "turn")
            .Select(r => Encoding.UTF8.GetString(RebuildBody(folder, r["request"]!))).ToList();
        var lines = policyTexts.Select(t => System.Text.RegularExpressions.Regex.Match(t, @"world-state \(age (\d+\.\d) s\): (\{.*?\})(\\n|"")")).Where(m => m.Success).ToList();
        Assert.True(lines.Count >= 3, $"{lines.Count} policy turns were told a world state");
        _output.WriteLine("age of the world state in the policy turns that were told one, s: " + string.Join(" ", lines.Select(m => m.Groups[1].Value)));
        Assert.All(lines, m => Assert.InRange(double.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture), 0, 1.5));
        Assert.All(lines, m => Assert.Contains(JsonNode.Parse("\"" + m.Groups[2].Value + "\"")!.GetValue<string>(), worldReplies));
        Assert.Contains(policyTexts, t => t.Contains("new goal: open the door"));
        // Tier turns are run-log lines, never audit lines (S12).
        Assert.DoesNotContain("\"tier\"", scratch.AuditText());

        // M10_KEEP_TIERS_EPISODE=<folder> keeps this run's folder for the replay harness.
        if (Environment.GetEnvironmentVariable("M10_KEEP_TIERS_EPISODE") is { Length: > 0 } keep)
        {
            Directory.CreateDirectory(keep);
            foreach (var file in Directory.GetFiles(folder)) File.Copy(file, Path.Combine(keep, Path.GetFileName(file)), overwrite: true);
            _output.WriteLine($"episode kept in {keep}");
        }
    }

    private static readonly JsonSerializerOptions Relaxed = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private static string PersonaReply(string speech, string kind, string durability = "momentary", string? newGoal = null, string? target = null)
    {
        var impulse = new JsonObject { ["kind"] = kind, ["durability"] = durability };
        if (newGoal != null) impulse["new_goal"] = newGoal;
        if (target != null) impulse["target"] = target;
        return new JsonObject { ["speech"] = speech, ["impulse"] = impulse }.ToJsonString(Relaxed);
    }

    [Fact]
    public async Task SayOnTheCommandLine_ReachesThePersona_WhoseImpulseTheRunApplies_AndTheEpisodeHoldsTheTurn()
    {
        using var engine = new ScriptedEngine();
        var told = false;
        var policyTurns = 0;
        string? heard = null;
        engine.OnTurn = turn =>
        {
            if (turn.Schema == "persona")
            {
                Volatile.Write(ref heard, turn.Text);
                return new ScriptedReply(PersonaReply("On it. The door, then.", "goal_change", "persistent", newGoal: "open the door"), DelayMs: 60);
            }
            if (!turn.HasImage) return new ScriptedReply("ok");
            Interlocked.Increment(ref policyTurns);
            if (turn.Text != null && turn.Text.Contains("new goal: open the door")) Volatile.Write(ref told, true);
            // The policy walks until it is told the persona's goal, then says it is done.
            return new ScriptedReply(Volatile.Read(ref told) ? "done the door" : "w +2 +0", DelayMs: 40);
        };
        // The persona is the only slow tier here; the picture changes every frame (--detail) and is answered every 100 ms.
        using var scratch = new Scratch(engine.Url, new { frameIntervalMs = 100, recordEpisode = true, lookMs = 30, personaOn = true });
        using var game = await GameAsync("--detail");
        using var driver = new Driver(Run(scratch, game, "--max-seconds 40"));

        // The run is under way; then the player speaks, on the command line's standard input.
        using (var starting = new CancellationTokenSource(20000))
        {
            string? line;
            do
            {
                line = await driver.Process.StandardOutput.ReadLineAsync(starting.Token);
                Assert.True(line != null, "The driver closed its output before the run started. " + driver.Err);
            }
            while (!line!.StartsWith("run started", StringComparison.Ordinal));
        }
        var waitUntil = Environment.TickCount64 + 10000;
        while (Volatile.Read(ref policyTurns) < 3)
        {
            Assert.True(Environment.TickCount64 < waitUntil, "The policy never took its first turns. " + driver.Err);
            await Task.Delay(20);
        }
        Assert.Empty(engine.SessionsOf("persona"));
        await driver.Process.StandardInput.WriteLineAsync("say Open the door, please.");
        await driver.Process.StandardInput.FlushAsync();
        var (code, output) = await driver.ExitAsync(60000);
        _output.WriteLine(output);
        Assert.True(code == 0, $"exit {code}: {output} {driver.Err}");

        // The command line printed the persona's reply and what the run did with it.
        Assert.Contains("say: \"On it. The door, then.\" impulse=goal_change durability=persistent applied=\"goal: open the door (persistent)\"", output);
        // The persona was asked once, with the goal and the player's line, in a session and on a connection of its own.
        Assert.StartsWith("goal: test goal\nthe player says: Open the door, please.\nrunning for ", Volatile.Read(ref heard));
        var session = Assert.Single(engine.SessionsOf("persona"));
        var policySession = Assert.Single(engine.SessionsOf(null));
        Assert.Empty(engine.Requests.Where(r => r.Path.Contains(session)).Select(r => r.Connection)
            .Intersect(engine.Requests.Where(r => r.Path.Contains(policySession)).Select(r => r.Connection)));
        Assert.Empty(engine.OpenSessions);
        // The impulse reached the policy as a new goal, and the run ended by it.
        Assert.True(Volatile.Read(ref told));
        var steps = scratch.Steps();
        Assert.Equal("done", steps[^1]["outcome"]!.GetValue<string>());

        // run.jsonl: the persona's turn, the goal event by the persona, and no pause: text is not a person's key.
        var run = scratch.Lines("run.jsonl");
        var turn = Assert.Single(scratch.Tier("persona"));
        Assert.Equal(("say", 1, 0, "published", "goal_change", "persistent", "goal: open the door (persistent)"), (turn["stimulus"]!.GetValue<string>(), turn["says"]!.GetValue<int>(),
            turn["events"]!.GetValue<int>(), turn["outcome"]!.GetValue<string>(), turn["impulse"]!.GetValue<string>(), turn["durability"]!.GetValue<string>(),
            turn["applied"]!.GetValue<string>()));
        _output.WriteLine($"persona turn, ms: total {turn["ms"]!["total"]}, first token {turn["ms"]!["first_token"]}");
        var goal = Assert.Single(run, l => l["event"]?.GetValue<string>() == "game_run_goal");
        Assert.Equal(("persona", "goal_change", "persistent", "open the door", "test goal"), (goal["details"]!["by"]!.GetValue<string>(), goal["details"]!["kind"]!.GetValue<string>(),
            goal["details"]!["durability"]!.GetValue<string>(), goal["details"]!["goal"]!.GetValue<string>(), goal["details"]!["was"]!.GetValue<string>()));
        Assert.DoesNotContain(run, l => l["event"]?.GetValue<string>() == "game_run_pause" && l["details"]!["reason"]!.GetValue<string>() == "user_input");
        Assert.True(run.Single(l => l["event"]?.GetValue<string>() == "game_run_start")["details"]!["persona"]!.GetValue<bool>());

        // The run folder: the conversation memory beside the logs.
        var folder = scratch.RunFolder();
        var memory = JsonNode.Parse(File.ReadAllText(Path.Combine(folder, "persona-memory.json")))!["exchanges"]!.AsArray();
        Assert.Equal(("On it. The door, then.", Volatile.Read(ref heard)), (Assert.Single(memory)!["reply"]!["speech"]!.GetValue<string>(), memory[0]!["input"]!.GetValue<string>()));

        // The episode: the persona's session as sent, its turn with the stimulus and what was done, and the player's line.
        var episode = scratch.Lines("episode.jsonl");
        Assert.All(episode.Skip(1), r => Assert.Contains(r["kind"]!.GetValue<string>(), new[] { "frame", "policy", "impulse", "say" }));
        var persona = episode.Where(r => r["kind"]!.GetValue<string>() == "impulse").ToList();
        Assert.All(persona, r => Assert.Equal(("persona", session), (r["tier"]!.GetValue<string>(), r["session"]!.GetValue<string>())));
        Assert.Equal(new[] { "create", "turn", "delete" }, persona.Select(r => r["op"]!.GetValue<string>()));
        Assert.Equal(("say", "goal: open the door (persistent)", "published", "On it. The door, then.", "open the door", 3), (persona[1]["stimulus"]!.GetValue<string>(),
            persona[1]["applied"]!.GetValue<string>(), persona[1]["result"]!.GetValue<string>(), persona[1]["reply"]!["speech"]!.GetValue<string>(),
            persona[1]["reply"]!["impulse"]!["new_goal"]!.GetValue<string>(), persona[1]["messages"]!.GetValue<int>()));
        Assert.True(persona[1]["ms"]!["first_token"]!.GetValue<double>() >= 60);
        var logged = persona.Select(r => r["request"]!).ToList();
        var rebuilt = logged.Select(request => RebuildBody(folder, request)).ToList();
        for (var i = 0; i < logged.Count; i++)
        {
            Assert.Equal((logged[i]["bytes"]!.GetValue<int>(), logged[i]["sha256"]!.GetValue<string>()), (rebuilt[i].Length, Sha256(rebuilt[i])));
        }
        var wire = engine.Requests.Where(r => r.Method != "GET" && r.Path.Contains(session)).Select(r => (r.Method, r.Path, r.BodySha256)).ToArray();
        Assert.Equal(wire, logged.Skip(1).Select((request, i) => (request["method"]!.GetValue<string>(), request["path"]!.GetValue<string>(), Sha256(rebuilt[i + 1]))));
        Assert.Contains(engine.Requests, r => r.Path == "/v1/sessions" && r.BodySha256 == Sha256(rebuilt[0]));
        var created = JsonNode.Parse(rebuilt[0])!;
        Assert.Equal(("persona", 0.7, "none"), (created["response_format"]!["json_schema"]!["name"]!.GetValue<string>(), created["temperature"]!.GetValue<double>(),
            created["reasoning_effort"]!.GetValue<string>()));
        Assert.Contains("Moss", created["messages"]![0]!["content"]!.GetValue<string>());
        var said = Assert.Single(episode, r => r["kind"]!.GetValue<string>() == "say");
        Assert.Equal(("Open the door, please.", "cli", "On it. The door, then.", "goal_change"), (said["text"]!.GetValue<string>(), said["source"]!.GetValue<string>(),
            said["speech"]!.GetValue<string>(), said["impulse"]!["kind"]!.GetValue<string>()));
        Assert.Contains(episode.Where(r => r["kind"]!.GetValue<string>() == "policy" && r["op"]!.GetValue<string>() == "turn"),
            r => Encoding.UTF8.GetString(RebuildBody(folder, r["request"]!)).Contains("new goal: open the door"));
        Assert.DoesNotContain("\"tier\"", scratch.AuditText());

        // M10_KEEP_PERSONA_EPISODE=<folder> keeps this run's folder for the replay harness.
        if (Environment.GetEnvironmentVariable("M10_KEEP_PERSONA_EPISODE") is { Length: > 0 } keep)
        {
            Directory.CreateDirectory(keep);
            foreach (var file in Directory.GetFiles(folder)) File.Copy(file, Path.Combine(keep, Path.GetFileName(file)), overwrite: true);
            _output.WriteLine($"episode kept in {keep}");
        }
    }

    [Fact]
    public async Task OverMcp_GameSay_AnswersWithThePersonasSpeechAndImpulse_AndTheRunGoesOn()
    {
        using var engine = new ScriptedEngine();
        var texts = new List<string?>();
        engine.OnTurn = turn =>
        {
            if (turn.Schema == "persona")
            {
                return new ScriptedReply(turn.Text!.Contains("tower")
                    ? PersonaReply("I see it. Tall, that.", "attention", target: "the tower on the hill")
                    : PersonaReply("Moss. At your side, as ever.", "none"), DelayMs: 40);
            }
            if (!turn.HasImage) return new ScriptedReply("ok");
            lock (texts) texts.Add(turn.Text);
            return new ScriptedReply("w", DelayMs: 40);
        };
        using var scratch = new Scratch(engine.Url, new { personaOn = true, personaMinIntervalMs = 300 });
        using var game = await GameAsync();
        using var driver = new Driver($"--config \"{scratch.Config}\"");
        await driver.RpcAsync("initialize", new { protocolVersion = "2024-11-05", capabilities = new { }, clientInfo = new { name = "m10", version = "1" } });
        var started = await driver.ToolAsync("game_start", new { window = game.HwndArgument, goal = "walk forward", max_seconds = 30 });
        Assert.True(started["state"]!.GetValue<string>() is "running" or "paused", started.ToJsonString());
        var (down, _) = await game.State.WaitAsync(s => s.IsDown(SlotW), 10000);
        Assert.True(down, "W never went down. " + driver.Err);

        var hello = await driver.ToolAsync("game_say", new { text = "Who are you?" });
        Assert.Equal((true, "Moss. At your side, as ever.", "none", "walk forward"), (hello["ok"]!.GetValue<bool>(), hello["speech"]!.GetValue<string>(),
            hello["impulse"]!["kind"]!.GetValue<string>(), hello["goal"]!.GetValue<string>()));
        Assert.Null(hello["applied"]);
        var look = await driver.ToolAsync("game_say", new { text = "Look at that tower." });
        Assert.Equal(("I see it. Tall, that.", "attention", "the tower on the hill", "focus: the tower on the hill"), (look["speech"]!.GetValue<string>(),
            look["impulse"]!["kind"]!.GetValue<string>(), look["impulse"]!["target"]!.GetValue<string>(), look["applied"]!.GetValue<string>()));
        var end = Environment.TickCount64 + 5000;
        while (true)
        {
            lock (texts) if (texts.Contains("focus: the tower on the hill")) break;
            Assert.True(Environment.TickCount64 < end, "The focus never reached the policy.");
            await Task.Delay(20);
        }

        // The status shows what the character last said and wanted; the run was never paused by being spoken to, and W is still held.
        var status = await driver.ToolAsync("game_status", new { });
        Assert.Equal(("running", 2, "I see it. Tall, that.", "attention", "focus: the tower on the hill", "say"), (status["state"]!.GetValue<string>(),
            status["persona"]!["turns"]!.GetValue<int>(), status["persona"]!["speech"]!.GetValue<string>(), status["persona"]!["impulse"]!["kind"]!.GetValue<string>(),
            status["persona"]!["applied"]!.GetValue<string>(), status["persona"]!["stimulus"]!.GetValue<string>()));
        Assert.True(game.State.Read().IsDown(SlotW));
        var stopped = await driver.ToolAsync("game_stop", new { });
        Assert.Equal("stopped", stopped["state"]!.GetValue<string>());
        Assert.DoesNotContain(scratch.Lines("run.jsonl"), l => l["event"]?.GetValue<string>() == "game_run_pause" && l["details"]!["reason"]!.GetValue<string>() == "user_input");
        Assert.Equal(2, scratch.Tier("persona").Count);
        await Task.Delay(300);
        Assert.Empty(engine.OpenSessions);
    }

    [Fact]
    public async Task AllFourSessions_RunTogetherOnTheDefaultConfiguration_AndTheEpisodeHoldsEveryTiersRecords()
    {
        using var engine = new ScriptedEngine();
        int worldTurns = 0, passes = 0, personaTurns = 0, passPictures = 0;
        var told = false;
        var policyTexts = new System.Collections.Concurrent.ConcurrentQueue<string>();
        engine.OnTurn = turn =>
        {
            switch (turn.Schema)
            {
                case "world_state":
                    var n = Interlocked.Increment(ref worldTurns);
                    var events = new JsonArray();
                    // The third state reports a hit: the combat burst begins, and the persona has its stimulus.
                    if (n == 3) events.Add(new JsonObject { ["kind"] = "damage", ["text"] = "a zombie hits the player", ["salient"] = true });
                    // Answered faster than the policy's line: the world turn of the run's last frame is over when "done" ends
                    // the run (a turn the stop cuts short is in no log, and its session is deleted on a new connection).
                    return new ScriptedReply(new JsonObject
                    {
                        ["state"] = $"a room, view {n}",
                        ["events"] = events,
                        ["predict"] = new JsonArray("the view keeps turning"),
                        ["check"] = new JsonObject { ["verdict"] = n == 1 ? "unclear" : "confirmed", ["text"] = "" }
                    }.ToJsonString(Relaxed), DelayMs: 10);
                case "orientation":
                    Interlocked.Add(ref passPictures, turn.Images);
                    return new ScriptedReply($$"""{"summary_update": "Pass {{Interlocked.Increment(ref passes)}}: looked around the room.", "goal_status": "on_track"}""", DelayMs: 60);
                case "persona":
                    return Interlocked.Increment(ref personaTurns) == 1
                        ? new ScriptedReply(PersonaReply("Ow! That hurt.", "attention", target: "the zombie"), DelayMs: 60)
                        : new ScriptedReply(PersonaReply("The door, then.", "goal_change", "persistent", newGoal: "open the door"), DelayMs: 60);
                default:
                    if (!turn.HasImage) return new ScriptedReply("ok");
                    if (turn.Text != null) policyTexts.Enqueue(turn.Text);
                    if (turn.Text != null && turn.Text.Contains("new goal: open the door")) Volatile.Write(ref told, true);
                    // The policy walks until the persona's goal has reached it and the governor has asked the engine once.
                    return new ScriptedReply(Volatile.Read(ref told) && engine.StatusPolls >= 1 ? "done the door" : "w +2 +0", DelayMs: 40);
            }
        };
        // The configuration as it ships: every tier on, the montage, the burst and the governor, two frames a second. Only the
        // orientation interval is shortened (60 s by default), so that the run sees several passes: 3 s, so that none is in
        // flight when the run ends, right after the governor's first poll at 10 s. --detail: a picture that changes every frame.
        using var scratch = new Scratch(engine.Url, new
        {
            frameIntervalMs = 500, recordEpisode = true, worldModelOn = true, orientationOn = true, personaOn = true, montageOn = true, governorOn = true,
            orientationIntervalS = 3
        });
        using var game = await GameAsync("--detail");
        using var driver = new Driver(Run(scratch, game, "--max-seconds 60"));
        using (var starting = new CancellationTokenSource(20000))
        {
            string? line;
            do
            {
                line = await driver.Process.StandardOutput.ReadLineAsync(starting.Token);
                Assert.True(line != null, "The driver closed its output before the run started. " + driver.Err);
            }
            while (!line!.StartsWith("run started", StringComparison.Ordinal));
        }
        // The hit stimulates the persona; once it has answered, the player speaks.
        var waitUntil = Environment.TickCount64 + 20000;
        while (Volatile.Read(ref personaTurns) < 1)
        {
            Assert.True(Environment.TickCount64 < waitUntil, "The persona never answered the hit. " + driver.Err);
            await Task.Delay(20);
        }
        await driver.Process.StandardInput.WriteLineAsync("say Open the door instead.");
        await driver.Process.StandardInput.FlushAsync();
        var (code, output) = await driver.ExitAsync(90000);
        _output.WriteLine(output);
        Assert.True(code == 0, $"exit {code}: {output} {driver.Err}");
        Assert.Contains("stopped(done)", output);
        Assert.Contains("say: \"The door, then.\" impulse=goal_change durability=persistent applied=\"goal: open the door (persistent)\"", output);

        // Four sessions, each on a connection of its own, all deleted at the end; the governor's polls on connections of their own.
        var tiers = new[] { ("policy", (string?)null), ("world", "world_state"), ("orientation", "orientation"), ("impulse", "persona") };
        var sessions = tiers.ToDictionary(t => t.Item1, t => Assert.Single(engine.SessionsOf(t.Item2)));
        var connections = sessions.Values.Select(id => engine.Requests.Where(r => r.Path.Contains(id)).Select(r => r.Connection).Distinct().ToArray()).ToArray();
        Assert.All(connections, c => Assert.Single(c));
        Assert.Equal(4, connections.Select(c => c[0]).Distinct().Count());
        Assert.Empty(engine.OpenSessions);
        var polled = engine.Requests.Where(r => r.Path == "/v1/status").ToArray();
        Assert.True(polled.Length >= 1 && polled.All(r => r.Method == "GET"));
        Assert.Empty(polled.Select(r => r.Connection).Intersect(connections.Select(c => c[0])));

        // The policy kept its capture cadence beside them: consecutive steps answer consecutive frames, 500 ms apart.
        var folder = scratch.RunFolder();
        var steps = scratch.Steps();
        Assert.Equal("done", steps[^1]["outcome"]!.GetValue<string>());
        Assert.True(steps.Count >= 18, $"{steps.Count} steps");
        for (var i = 1; i < steps.Count; i++) Assert.Equal(steps[i - 1]["frame"]!["n"]!.GetValue<long>() + 1, steps[i]["frame"]!["n"]!.GetValue<long>());
        var gaps = steps.Zip(steps.Skip(1), (a, b) => (Tick(b) - Tick(a)).TotalMilliseconds).ToList();
        _output.WriteLine("capture ticks of consecutive policy steps, ms apart: " + string.Join(" ", gaps.Select(g => g.ToString("0"))));
        Assert.All(gaps, gap => Assert.InRange(gap, 450, 550));

        // The episode holds every tier's records: each session from its creation to its deletion, every request rebuilding to
        // the bytes its session received, in the order it received them.
        var episode = scratch.Lines("episode.jsonl");
        Assert.All(episode.Skip(1), r => Assert.Contains(r["kind"]!.GetValue<string>(), new[] { "frame", "policy", "world", "orientation", "impulse", "say", "montage" }));
        var turnsOf = new Dictionary<string, List<JsonObject>>();
        foreach (var (kind, session) in sessions)
        {
            var mine = episode.Where(r => r["kind"]!.GetValue<string>() == kind).ToList();
            Assert.All(mine, r => Assert.Equal(session, r["session"]!.GetValue<string>()));
            Assert.Equal(("create", "delete"), (mine[0]["op"]!.GetValue<string>(), mine[^1]["op"]!.GetValue<string>()));
            turnsOf[kind] = mine.Where(r => r["op"]!.GetValue<string>() == "turn").ToList();
            var logged = mine.Where(r => r.ContainsKey("request")).Select(r => r["request"]!).ToList();
            var rebuilt = logged.Select(request => RebuildBody(folder, request)).ToList();
            for (var i = 0; i < logged.Count; i++)
            {
                Assert.Equal((logged[i]["bytes"]!.GetValue<int>(), logged[i]["sha256"]!.GetValue<string>()), (rebuilt[i].Length, Sha256(rebuilt[i])));
            }
            var wire = engine.Requests.Where(r => r.Method != "GET" && r.Path.Contains(session)).Select(r => (r.Method, r.Path, r.BodySha256)).ToArray();
            Assert.Equal(wire, logged.Skip(1).Select((request, i) => (request["method"]!.GetValue<string>(), request["path"]!.GetValue<string>(), Sha256(rebuilt[i + 1]))));
            Assert.Contains(engine.Requests, r => r.Path == "/v1/sessions" && r.BodySha256 == Sha256(rebuilt[0]));
        }
        _output.WriteLine("turns in the episode: " + string.Join(", ", turnsOf.Select(t => $"{t.Key} {t.Value.Count}")));

        // The world model: a turn for every changed frame, each with the verdict of its check and what the run made of it.
        var world = turnsOf["world"];
        Assert.True(world.Count >= 15, $"{world.Count} world turns");
        Assert.Equal(("unclear", false), (world[0]["check"]!.GetValue<string>(), world[0]["miss"]!.GetValue<bool>()));
        Assert.All(world.Skip(1), w => Assert.Equal(("published", "confirmed", false), (w["result"]!.GetValue<string>(), w["check"]!.GetValue<string>(), w["miss"]!.GetValue<bool>())));
        Assert.All(scratch.Tier("world"), w => Assert.Contains(w["check"]!.GetValue<string>(), new[] { "unclear", "confirmed" }));

        // The orientation tier: every pass with its montage, one picture of the frame's size, on disk as it was sent.
        var orientation = turnsOf["orientation"];
        Assert.Equal(3, orientation.Count);
        Assert.Equal(orientation.Count, Volatile.Read(ref passPictures));
        var montages = episode.Where(r => r["kind"]!.GetValue<string>() == "montage").ToList();
        Assert.Equal(orientation.Count, montages.Count);
        for (var i = 0; i < orientation.Count; i++)
        {
            var file = $"m-{i + 1:D6}.jpg";
            Assert.Equal((file, file), (orientation[i]["montage"]!.GetValue<string>(), montages[i]["file"]!.GetValue<string>()));
            var bytes = File.ReadAllBytes(Path.Combine(folder, file));
            Assert.Equal(montages[i]["bytes"]!.GetValue<int>(), bytes.Length);
            using var picture = new System.Drawing.Bitmap(new MemoryStream(bytes));
            Assert.Equal((448, 256), (picture.Width, picture.Height));
            var shown = montages[i]["frames"]!.AsArray().Select(f => f!.GetValue<long>()).ToArray();
            Assert.InRange(shown.Length, 2, 8);
            Assert.Equal(shown.OrderBy(f => f), shown);
            Assert.Contains("\\npictures: " + shown.Length + ", taken at ", Encoding.UTF8.GetString(RebuildBody(folder, orientation[i]["request"]!)));
        }
        _output.WriteLine("montages: " + string.Join("; ", montages.Select(m => $"{m["frames"]!.AsArray().Count} frames, {m["bytes"]} bytes, {m["compose_ms"]} ms")));

        // The persona: stimulated by the hit, then by the player; the run applied both impulses.
        var persona = turnsOf["impulse"];
        Assert.Equal(new[] { ("salient_event", "focus: the zombie"), ("say", "goal: open the door (persistent)") },
            persona.Select(p => (p["stimulus"]!.GetValue<string>(), p["applied"]!.GetValue<string>())));
        var said = Assert.Single(episode, r => r["kind"]!.GetValue<string>() == "say");
        Assert.Equal(("Open the door instead.", "cli", "The door, then."), (said["text"]!.GetValue<string>(), said["source"]!.GetValue<string>(), said["speech"]!.GetValue<string>()));

        // The policy was told each of these once: the hit that began the burst, what to look at, and the new goal.
        var lines = policyTexts.SelectMany(text => text.Split('\n')).ToList();
        Assert.Single(lines, line => line == "alert: damage: a zombie hits the player");
        Assert.Single(lines, line => line == "focus: the zombie");
        Assert.Single(lines, line => line == "new goal: open the door");
        Assert.Contains(lines, line => line.StartsWith("world-state (age ", StringComparison.Ordinal));

        // run.jsonl: the burst, and the governor's polls, which found nobody else on the engine.
        var burst = Assert.Single(scratch.Tier("burst"));
        Assert.Equal((10, "damage: a zombie hits the player"), (burst["ticks"]!.GetValue<int>(), burst["events"]!.GetValue<string>()));
        var polls = scratch.Tier("governor");
        Assert.True(polls.Count >= 1);
        Assert.All(polls, p => Assert.Equal(("ok", 0, false), (p["outcome"]!.GetValue<string>(), p["others"]!.GetValue<int>(), p["slowed"]!.GetValue<bool>())));
        _output.WriteLine("governor polls (running/own/others): " + string.Join(" ", polls.Select(p => $"{p["running"]}/{p["own"]}/{p["others"]}")));
        var run = scratch.Lines("run.jsonl");
        var started = run.Single(l => l["event"]?.GetValue<string>() == "game_run_start")["details"]!;
        Assert.Equal((true, true, true, true, 10, true), (started["world_model"]!.GetValue<bool>(), started["orientation"]!.GetValue<bool>(), started["persona"]!.GetValue<bool>(),
            started["montage"]!.GetValue<bool>(), started["burst_ticks"]!.GetValue<int>(), started["governor"]!.GetValue<bool>()));
        Assert.DoesNotContain(run, l => l["event"]?.GetValue<string>() == "game_run_governor");
        // The final status: the run at its own rate, one burst, no prediction miss.
        var summary = JsonNode.Parse(File.ReadAllText(Path.Combine(folder, "summary.json")))!;
        Assert.Equal((500, 1, 0, false), (summary["frame_interval_ms"]!.GetValue<int>(), summary["bursts"]!.GetValue<int>(), summary["world"]!["prediction_misses"]!.GetValue<int>(),
            summary["governor"]!["slowed"]!.GetValue<bool>()));
        Assert.DoesNotContain("\"tier\"", scratch.AuditText());

        // M10_KEEP_ALL_EPISODE=<folder> keeps this run's folder for the replay harness.
        if (Environment.GetEnvironmentVariable("M10_KEEP_ALL_EPISODE") is { Length: > 0 } keep)
        {
            Directory.CreateDirectory(keep);
            foreach (var file in Directory.GetFiles(folder)) File.Copy(file, Path.Combine(keep, Path.GetFileName(file)), overwrite: true);
            _output.WriteLine($"episode kept in {keep}");
        }
    }

    [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr hwnd);

    [Fact]
    public async Task WhatATestStarts_EndsWithTheTest_AlsoWhenItFailsOrTheTestHostDies()
    {
        using var engine = new ScriptedEngine();
        using var scratch = new Scratch(engine.Url);
        int[] Games() => Process.GetProcessesByName("GameTestApp").Select(p => { using (p) return p.Id; }).ToArray();
        var before = Games();

        // A game that fails the check after its start is ended there: the test that asked for it never holds it.
        var failed = await Assert.ThrowsAnyAsync<Xunit.Sdk.XunitException>(() => GameAsync(400, new[] { "--freeze-after", "4" }));
        Assert.Contains("The game drew no frames.", failed.Message);
        Assert.Empty(Games().Except(before));

        // A game and a driver the tests start are in the test host's job: when the host ends, however it ends, Windows ends them.
        using var game = await GameAsync();
        using var driver = new Driver($"--config \"{scratch.Config}\"");
        await driver.RpcAsync("initialize", new { protocolVersion = "2024-11-05", capabilities = new { }, clientInfo = new { name = "m10", version = "1" } });
        Assert.True(TestChildren.Owns(game.Process), "the game is not in the test host's job");
        Assert.True(TestChildren.Owns(driver.Process), "the driver is not in the test host's job");
        // So are the two test apps the collection's fixture starts for every run of these tests.
        Assert.True(_fixture.OwnsItsTestApps, "the fixture's test apps are not in the test host's job");

        // What the end of the test host does to them, shown on a job of the same limits that this test may close: the game
        // and the driver are gone, and so is the game's window. (The job nests in the test host's.)
        using var extra = await GameAsync();
        using var second = new Driver($"--config \"{scratch.Config}\"");
        await second.RpcAsync("initialize", new { protocolVersion = "2024-11-05", capabilities = new { }, clientInfo = new { name = "m10", version = "1" } });
        var window = extra.Hwnd;
        Assert.True(IsWindow(window));
        using (var job = new TestJobObject(TestChildren.Limits))
        {
            job.Assign(extra.Process);
            job.Assign(second.Process);
            job.Close();
        }
        Assert.True(extra.Process.WaitForExit(5000), "the game outlived its job");
        Assert.True(second.Process.WaitForExit(5000), "the driver outlived its job");
        Assert.False(IsWindow(window), "the game's window outlived its job");
        // The first two are untouched by that, and end with this test's own disposal.
        Assert.False(game.Process.HasExited || driver.Process.HasExited);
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
