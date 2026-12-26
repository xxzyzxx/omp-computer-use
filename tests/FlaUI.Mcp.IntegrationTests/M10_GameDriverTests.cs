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
/// exit codes, MCP over stdio with its four tools). What the game received is read from its side channel.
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
        public readonly string Folder = Path.Combine(Path.GetTempPath(), "m10-" + Guid.NewGuid().ToString("N")[..8]);
        public readonly string Config;

        public Scratch(string engineUrl, object? driver = null)
        {
            Directory.CreateDirectory(Folder);
            Config = Path.Combine(Folder, "config.json");
            var gameDriver = JsonSerializer.SerializeToNode(driver ?? new { })!.AsObject();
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

        private static string ReadShared(string path)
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

    private static async Task<GameTestAppProcess> GameAsync()
    {
        // Not brought forward here: the driver does that itself, once, at the start of a run (S2).
        var game = await GameTestAppProcess.StartAsync();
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
            12 => new ScriptedReply("click 224 128"),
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
        Assert.DoesNotContain("\"step\":", audit);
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
