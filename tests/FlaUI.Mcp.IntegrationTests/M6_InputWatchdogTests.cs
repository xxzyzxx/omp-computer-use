using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using GameTestApp;
using PlaywrightWindows.Mcp.Core;
using Xunit.Abstractions;

namespace FlaUI.Mcp.IntegrationTests;

/// <summary>
/// M6 — The held-input watchdog, out of process: the built server executable runs over stdio with a temporary
/// YOLO config, holds a key or a mouse button in the WinForms test app and is killed by its PID. The watchdog
/// it started must release the input within 2 s and exit. A clean shutdown with nothing held releases nothing.
/// The K cases hold F in the game test target and end the server the ways a harness does (K1 TerminateProcess
/// of the server alone, K2 taskkill /F /T of the server, K3 taskkill /F /T of the process that started it, K5 a
/// job that allows breakaway closed): the game must see F come up within 2.5 s of the kill, and no process of the
/// test may be left. K4, a job without breakaway closed, is the documented limit: the watchdog ends with the job
/// and F stays down. Every process a test starts, and the watchdog the server started, is killed by PID in finally.
/// </summary>
[Collection("TestApps")]
public class M6_InputWatchdogTests
{
    private const int VkF15 = 0x7E, VkLButton = 0x01, VkRButton = 0x02, SmSwapButton = 23, VkF = 0x46;
    private const int ReleaseBudgetMs = 2500;

    /// <summary>Start-and-stop cycles of <see cref="W3_CleanStartAndStopCycles_LeaveNoWatchdog"/>; the suite runs 10.</summary>
    public const string CyclesVariable = "M6_WATCHDOG_CYCLES";

    private static readonly int SlotF = GameStateBlock.KeySlot(0x21, false);

    private readonly TestAppFixture _f;
    private readonly ITestOutputHelper _output;

    public M6_InputWatchdogTests(TestAppFixture fixture, ITestOutputHelper output)
    {
        _f = fixture;
        _output = output;
    }

    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int vKey);
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);

    private static bool IsDown(int vk) => (GetAsyncKeyState(vk) & 0x8000) != 0;

    /// <summary>The physical button a logical left press sends (GetAsyncKeyState reports physical buttons).</summary>
    private static int LeftButtonKey => GetSystemMetrics(SmSwapButton) != 0 ? VkRButton : VkLButton;

    private string WinFormsHwnd => _f.FunctionalSession.HwndForHandle(_f.WinFormsHandle)!.Value.ToInt64().ToString();

    /// <summary>A tool call for an assertion message: its result, its failure, or that it is still running.</summary>
    private static string Describe(Task<JsonNode> call) => call.IsCompletedSuccessfully
        ? call.Result.ToJsonString()
        : call.IsFaulted ? call.Exception!.GetBaseException().Message : "(still running)";

    private static async Task<bool> WaitUntilAsync(Func<bool> condition, int timeoutMs)
    {
        var sw = Stopwatch.StartNew();
        while (!condition())
        {
            if (sw.ElapsedMilliseconds > timeoutMs) return false;
            await Task.Delay(10);
        }
        return true;
    }

    [Fact]
    public async Task ServerKilledWhileHoldingAKey_WatchdogReleasesIt_AndExits()
    {
        await using var server = await McpServerProcess.StartAsync();
        Process? watchdog = null;
        try
        {
            Assert.Equal("not_started", await server.WatchdogStatusAsync());
            Assert.False((await _f.Call("windows_focus", new { window = _f.WinFormsHandle })).IsError);

            // A five-second F15 hold in the test app; the response never comes, the server is killed first.
            var hold = server.CallToolAsync("windows_key", new { window = WinFormsHwnd, keys = "f15", hold_ms = 5000 });
            Assert.True(await WaitUntilAsync(() => IsDown(VkF15) || hold.IsCompleted, 5000),
                $"F15 never went down. {Describe(hold)} {server.Stderr}");
            Assert.True(IsDown(VkF15), $"F15 is not held: {Describe(hold)}");
            watchdog = server.Watchdog();
            Assert.NotNull(watchdog);

            server.Kill();
            Assert.True(await WaitUntilAsync(() => !IsDown(VkF15) && watchdog.HasExited, 2000),
                $"After 2 s: F15 down={IsDown(VkF15)}, watchdog exited={watchdog.HasExited}");
            Assert.Equal(1, McpServerProcess.ExitCodeOf(watchdog)); // it released exactly one item
        }
        finally
        {
            McpServerProcess.KillById(watchdog);
        }
    }

    [Fact]
    public async Task ServerKilledInTheMiddleOfADrag_WatchdogReleasesTheButton_AndExits()
    {
        await using var server = await McpServerProcess.StartAsync();
        Process? watchdog = null;
        try
        {
            Assert.False((await _f.Call("windows_focus", new { window = _f.WinFormsHandle })).IsError);
            var snapshot = await server.CallToolAsync("windows_snapshot", new { window = WinFormsHwnd });
            var tree = string.Join("\n", snapshot["content"]!.AsArray().Select(c => c?["text"]?.ToString()));
            var from = TestAppFixture.FindRef(tree, "Click count", "text");
            var to = TestAppFixture.FindRef(tree, "Delete count", "text");
            Assert.True(from != null && to != null, $"No count labels in: {tree}");

            // Mouse-down on one label, then a two-second hold before the move starts: the button is down for
            // that whole time, which makes the moment of the kill deterministic.
            var drag = server.CallToolAsync("windows_drag", new { from = new { @ref = from }, to = new { @ref = to }, hold_ms = 2000, steps = 100 });
            Assert.True(await WaitUntilAsync(() => IsDown(LeftButtonKey) || drag.IsCompleted, 5000),
                $"The button never went down. {Describe(drag)} {server.Stderr}");
            Assert.True(IsDown(LeftButtonKey), $"The button is not held: {Describe(drag)}");
            watchdog = server.Watchdog();
            Assert.NotNull(watchdog);

            server.Kill();
            Assert.True(await WaitUntilAsync(() => !IsDown(LeftButtonKey) && watchdog.HasExited, 2000),
                $"After 2 s: button down={IsDown(LeftButtonKey)}, watchdog exited={watchdog.HasExited}");
            Assert.Equal(1, McpServerProcess.ExitCodeOf(watchdog));
        }
        finally
        {
            McpServerProcess.KillById(watchdog);
        }
    }

    [Fact]
    public Task K1_ServerTerminatedAlone_ReleasesTheKeyWithin2500Ms()
        => ExpectReleaseAsync("K1 TerminateProcess of the server", throughLauncher: false, jobLimits: null, (server, _) => server.Kill());

    [Fact]
    public Task K2_TaskkillTreeOfTheServer_ReleasesTheKeyWithin2500Ms()
        => ExpectReleaseAsync("K2 taskkill /F /T of the server", throughLauncher: false, jobLimits: null,
            (server, _) => TaskKillTree(server.Server.Id));

    [Fact]
    public Task K3_TaskkillTreeOfTheServersLauncher_ReleasesTheKeyWithin2500Ms()
        => ExpectReleaseAsync("K3 taskkill /F /T of the launcher", throughLauncher: true, jobLimits: null,
            (server, _) => TaskKillTree(server.Launcher!.Id));

    [Theory]
    [InlineData(TestJobObject.BreakawayOk)]
    [InlineData(TestJobObject.SilentBreakawayOk)]
    public Task K5_JobThatAllowsBreakawayClosed_ReleasesTheKeyWithin2500Ms(uint breakaway)
        => ExpectReleaseAsync($"K5 job with {(breakaway == TestJobObject.BreakawayOk ? "BREAKAWAY_OK" : "SILENT_BREAKAWAY_OK")} closed",
            throughLauncher: false, jobLimits: TestJobObject.KillOnJobClose | breakaway, (_, job) => job!.Close());

    /// <summary>
    /// K4, the documented limit: in a job with KILL_ON_JOB_CLOSE and no breakaway permission Windows refuses
    /// CREATE_BREAKAWAY_FROM_JOB (ERROR_ACCESS_DENIED), so the starter and the watchdog start inside the job, and
    /// closing it ends them with the server: F stays down. The test then lets go of F itself.
    /// </summary>
    [Fact]
    public async Task K4_JobWithoutBreakawayClosed_EndsTheWatchdogToo_AndTheKeyStaysDown()
    {
        var since = DateTime.Now;
        var (game, _) = await GameTesting.StartAsync(_f);
        using (game)
        {
            await using var server = await McpServerProcess.StartAsync(TestAppFixture.GameProfile());
            using var job = new TestJobObject(TestJobObject.KillOnJobClose);
            job.Assign(server.Server);
            Process? watchdog = null;
            try
            {
                var (before, found) = await HoldFAsync(server, game);
                watchdog = found;
                Assert.True(job.Contains(watchdog), "The watchdog left a job that allows no breakaway.");

                job.Close();
                Assert.True(await WaitUntilAsync(() => watchdog.HasExited && server.Server.HasExited, ReleaseBudgetMs),
                    $"Closing the job did not end everything in it: server exited={server.Server.HasExited}, watchdog exited={watchdog.HasExited}");
                await Task.Delay(ReleaseBudgetMs);
                var after = game.State.Read();
                Assert.True(after.IsDown(SlotF) && after.Ups(SlotF) == before.Ups(SlotF) && IsDown(VkF),
                    $"F was released ({after.Ups(SlotF) - before.Ups(SlotF)} up events): the documented K4 limit no longer holds.");
                _output.WriteLine($"K4 job without breakaway closed: the watchdog ended with the job; F still down {ReleaseBudgetMs} ms later");
                await AssertNothingLeftAsync(server, since);
            }
            finally
            {
                McpServerProcess.KillById(watchdog);
                GameInput.KeyUp(ScanCodes.Require("f")); // the limit left F down; the test lets go of it
            }
            Assert.True((await game.State.WaitAsync(s => !s.IsDown(SlotF), 1000)).Met, "The game did not see the test let go of F.");
        }
    }

    /// <summary>
    /// W3: a server that held and released a key, then shut down cleanly (stdin closed), takes its watchdog with
    /// it within 2 s, every time; afterwards no process of the server's executable is left. The suite runs 10
    /// cycles; <see cref="CyclesVariable"/> sets another count (50 for the by-hand run).
    /// </summary>
    [Fact]
    public async Task W3_CleanStartAndStopCycles_LeaveNoWatchdog()
    {
        var cycles = int.TryParse(Environment.GetEnvironmentVariable(CyclesVariable), out var count) && count > 0 ? count : 10;
        var since = DateTime.Now;
        var exitsMs = new List<double>();
        var servers = new List<int>();
        var (game, _) = await GameTesting.StartAsync(_f);
        using (game)
        {
            for (var cycle = 1; cycle <= cycles; cycle++)
            {
                await using var server = await McpServerProcess.StartAsync(TestAppFixture.GameProfile());
                servers.Add(server.Server.Id);
                Process? watchdog = null;
                try
                {
                    (_, watchdog) = await HoldFAsync(server, game);
                    var release = await server.CallToolAsync("windows_game_input", new { window = game.HwndArgument, state = new { keys = Array.Empty<string>() } })
                        .WaitAsync(TimeSpan.FromSeconds(20));
                    Assert.True(release["isError"]?.GetValue<bool>() != true, release.ToJsonString());
                    Assert.True((await game.State.WaitAsync(s => !s.IsDown(SlotF), 1000)).Met, $"Cycle {cycle}: the game did not see F go up.");

                    server.CloseInput();
                    Assert.True(await WaitUntilAsync(() => server.HasExited, 10000), $"Cycle {cycle}: the server did not exit. {server.Stderr}");
                    Assert.True(await WaitUntilAsync(() => watchdog.HasExited, 2000), $"Cycle {cycle}: the watchdog outlived the server by 2 s.");
                    // HasExited turns true with the exit code, before the last thread is gone and the exit time is set.
                    Assert.True(server.Server.WaitForExit(5000) && watchdog.WaitForExit(5000), $"Cycle {cycle}: no exit time.");
                    // Negative: the watchdog was gone first (the server closes its pipe before it finishes exiting).
                    var afterServerMs = (watchdog.ExitTime - server.Server.ExitTime).TotalMilliseconds;
                    Assert.True(afterServerMs <= 2000, $"Cycle {cycle}: the watchdog exited {afterServerMs:F0} ms after the server.");
                    exitsMs.Add(afterServerMs);
                    Assert.Equal(0, server.ExitCode);
                    Assert.Equal(0, McpServerProcess.ExitCodeOf(watchdog)); // released nothing: the server had
                }
                finally
                {
                    McpServerProcess.KillById(watchdog);
                }
            }
        }
        exitsMs.Sort();
        _output.WriteLine($"W3: {cycles} cycles; watchdog exit minus server exit: median {exitsMs[exitsMs.Count / 2]:F1} ms, " +
            $"min {exitsMs[0]:F1} ms, max {exitsMs[^1]:F1} ms");
        var left = new List<string>();
        Assert.True(await WaitUntilAsync(() => (left = McpServerProcess.LeftOver(since, servers)).Count == 0, 2000),
            "Left running: " + string.Join(", ", left));
    }

    /// <summary>
    /// K1–K3, K5: the server (started directly or through a launcher, optionally put in a job) holds F in the game
    /// through a state with a 10 s limit, is ended by <paramref name="kill"/>, and the game must see F come up within
    /// 2.5 s of the kill, released once by the watchdog, which then exits; afterwards no process of the test is left.
    /// </summary>
    private async Task ExpectReleaseAsync(string name, bool throughLauncher, uint? jobLimits, Action<McpServerProcess, TestJobObject?> kill)
    {
        var since = DateTime.Now;
        var (game, _) = await GameTesting.StartAsync(_f);
        using (game)
        {
            await using var server = throughLauncher
                ? await McpServerProcess.StartThroughLauncherAsync(TestAppFixture.GameProfile())
                : await McpServerProcess.StartAsync(TestAppFixture.GameProfile());
            using var job = jobLimits is { } limits ? new TestJobObject(limits) : null;
            job?.Assign(server.Server);
            Process? watchdog = null;
            try
            {
                var (before, found) = await HoldFAsync(server, game);
                watchdog = found;
                if (job != null)
                {
                    Assert.True(job.Contains(server.Server), "The server is not in the job.");
                    Assert.False(job.Contains(watchdog), "The watchdog is in the server's job.");
                }

                var killedAt = Stopwatch.GetTimestamp();
                kill(server, job);
                var (up, after) = await game.State.WaitAsync(s => s.Ups(SlotF) > before.Ups(SlotF), ReleaseBudgetMs + 1000);
                Assert.True(up, $"{name}: the game did not see F go up. watchdog exited={watchdog.HasExited} {server.Stderr}");
                var releaseMs = after.QpcToMs(after.UpQpc(SlotF) - killedAt);
                _output.WriteLine($"{name}: the game saw F go up {releaseMs:F1} ms after the kill");
                Assert.True(releaseMs <= ReleaseBudgetMs, $"{name}: F went up {releaseMs:F0} ms after the kill.");
                Assert.Equal(before.Ups(SlotF) + 1, after.Ups(SlotF));
                Assert.False(IsDown(VkF));
                Assert.True(await WaitUntilAsync(() => watchdog.HasExited, ReleaseBudgetMs), $"{name}: the watchdog did not exit.");
                Assert.Equal(1, McpServerProcess.ExitCodeOf(watchdog)); // it released exactly one item
                await AssertNothingLeftAsync(server, since);
            }
            finally
            {
                McpServerProcess.KillById(watchdog);
            }
        }
    }

    /// <summary>The server holds F in the game through a state (10 s limit); returns the game's state with F down and the watchdog.</summary>
    private static async Task<(GameStateBlock Before, Process Watchdog)> HoldFAsync(McpServerProcess server, GameTestAppProcess game)
    {
        var hold = await server.CallToolAsync("windows_game_input", new
        {
            window = game.HwndArgument,
            state = new { keys = new[] { "f" }, ttl_ms = 10000 }
        }).WaitAsync(TimeSpan.FromSeconds(20));
        Assert.True(hold["isError"]?.GetValue<bool>() != true, hold.ToJsonString());
        var (down, before) = await game.State.WaitAsync(s => s.IsDown(SlotF), 1000);
        Assert.True(down, $"The game did not see F go down: {hold.ToJsonString()} {server.Stderr}");
        var watchdog = server.Watchdog();
        Assert.NotNull(watchdog);
        return (before, watchdog);
    }

    /// <summary>taskkill /F /T /PID: the process and every process its tree walk finds by parent id.</summary>
    private void TaskKillTree(int pid)
    {
        var psi = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "taskkill.exe"))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var argument in new[] { "/F", "/T", "/PID", pid.ToString() }) psi.ArgumentList.Add(argument);
        using var taskkill = Process.Start(psi)!;
        var output = taskkill.StandardOutput.ReadToEndAsync();
        var error = taskkill.StandardError.ReadToEndAsync();
        Assert.True(taskkill.WaitForExit(10000), "taskkill did not finish.");
        _output.WriteLine($"taskkill /F /T /PID {pid}: exit {taskkill.ExitCode}; {output.Result.Trim()} {error.Result.Trim()}".TrimEnd());
    }

    /// <summary>Nothing of the test runs any more: the server, its launcher, their children, any copy of the server's executable.</summary>
    private static async Task AssertNothingLeftAsync(McpServerProcess server, DateTime since)
    {
        var pids = new List<int> { server.Server.Id };
        if (server.Launcher != null) pids.Add(server.Launcher.Id);
        var left = new List<string>();
        Assert.True(await WaitUntilAsync(() => (left = McpServerProcess.LeftOver(since, pids)).Count == 0, 2000),
            "Left running: " + string.Join(", ", left));
    }

    [Fact]
    public async Task CleanShutdownWithNothingHeld_WatchdogExits_AndSendsNothing()
    {
        await using var server = await McpServerProcess.StartAsync();
        Process? watchdog = null;
        try
        {
            Assert.False((await _f.Call("windows_focus", new { window = _f.WinFormsHandle })).IsError);
            // A short hold that completes starts the watchdog; afterwards nothing is held.
            var hold = await server.CallToolAsync("windows_key", new { window = WinFormsHwnd, keys = "f15", hold_ms = 50 });
            Assert.True(hold["isError"]?.GetValue<bool>() != true, hold.ToJsonString());
            Assert.Equal("running", await server.WatchdogStatusAsync());
            watchdog = server.Watchdog();
            Assert.NotNull(watchdog);

            server.CloseInput();
            Assert.True(await WaitUntilAsync(() => server.HasExited && watchdog.HasExited, 10000),
                $"server exited={server.HasExited}, watchdog exited={watchdog.HasExited}. {server.Stderr}");
            Assert.Equal(0, server.ExitCode);
            Assert.Equal(0, McpServerProcess.ExitCodeOf(watchdog)); // released nothing
            Assert.False(IsDown(VkF15));
        }
        finally
        {
            McpServerProcess.KillById(watchdog);
        }
    }
}

/// <summary>
/// The built server executable on stdio (newline-delimited JSON-RPC), started with a temporary YOLO config
/// selected through <c>--config</c>, optionally with game profiles, directly or through a launcher (cmd.exe, whose
/// standard streams the server inherits). Disposal kills it and the launcher by PID if they are still running and
/// deletes the config.
/// </summary>
internal sealed class McpServerProcess : IAsyncDisposable
{
    /// <summary>The process whose standard streams carry the protocol: the server, or its launcher.</summary>
    private readonly Process _process;
    private readonly string _dir;
    private readonly Dictionary<int, TaskCompletionSource<JsonNode>> _pending = new();
    private readonly System.Text.StringBuilder _stderr = new();
    private readonly Task _reader;
    private int _nextId;

    private McpServerProcess(Process process, string dir)
    {
        _process = process;
        _dir = dir;
        _process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data == null) return;
            lock (_stderr) _stderr.AppendLine(e.Data);
        };
        _process.BeginErrorReadLine();
        _reader = Task.Run(ReadLoopAsync);
    }

    public bool HasExited => _process.HasExited;

    public int ExitCode => _process.ExitCode;

    /// <summary>The server process itself (the launcher's child when started through one).</summary>
    public Process Server { get; private set; } = null!;

    /// <summary>The process that started the server, when started through a launcher.</summary>
    public Process? Launcher => Server == _process ? null : _process;

    /// <summary>The built server executable every instance runs, or null when it has not been built.</summary>
    public static string? Executable { get; } = FindServerExe();

    public string Stderr
    {
        get
        {
            lock (_stderr) return "stderr: " + _stderr;
        }
    }

    public static Task<McpServerProcess> StartAsync(params PlaywrightWindows.Mcp.Core.GameProfile[] gameProfiles)
        => StartAsync(throughLauncher: false, gameProfiles);

    /// <summary>Started by <c>cmd.exe /d /c</c>, which waits for it: the server's parent is a launcher the test can kill.</summary>
    public static Task<McpServerProcess> StartThroughLauncherAsync(params PlaywrightWindows.Mcp.Core.GameProfile[] gameProfiles)
        => StartAsync(throughLauncher: true, gameProfiles);

    private static async Task<McpServerProcess> StartAsync(bool throughLauncher, PlaywrightWindows.Mcp.Core.GameProfile[] gameProfiles)
    {
        var exe = Executable ?? throw new Exception("FlaUI.Mcp.exe not found; build src/FlaUI.Mcp first.");
        var dir = Path.Combine(Path.GetTempPath(), "flaui-mcp-watchdog-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var config = Path.Combine(dir, "config.json");
        File.WriteAllText(config, JsonSerializer.Serialize(new
        {
            yolo = true,
            overlay = false,
            prompts = "deny",
            auditDir = "",
            grantsPath = Path.Combine(dir, "grants.json"),
            blockHarnessTerminal = false,
            inputWatchdog = true,
            gameProfiles
        }));
        var psi = new ProcessStartInfo(throughLauncher ? Path.Combine(Environment.SystemDirectory, "cmd.exe") : exe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        if (throughLauncher)
        {
            psi.Arguments = $"/d /c \"\"{exe}\" --config \"{config}\"\"";
        }
        else
        {
            psi.ArgumentList.Add("--config");
            psi.ArgumentList.Add(config);
        }
        foreach (var name in new[] { "WINDOWS_MCP_CONFIG", "WINDOWS_MCP_YOLO", "WINDOWS_MCP_PROMPTS", "WINDOWS_MCP_NO_OVERLAY" })
        {
            psi.Environment.Remove(name);
        }
        var server = new McpServerProcess(Process.Start(psi) ?? throw new Exception($"Could not start {exe}"), dir);
        try
        {
            await server.CallAsync("initialize", new
            {
                protocolVersion = "2024-11-05",
                capabilities = new { },
                clientInfo = new { name = "watchdog-test", version = "1" }
            }).WaitAsync(TimeSpan.FromSeconds(20));
            server.Send(new { jsonrpc = "2.0", method = "notifications/initialized" });
            server.Server = throughLauncher
                ? ProcessesOf(exe, server._process.StartTime).SingleOrDefault(p => ProcessTree.Children(server._process.Id).Contains(p.Id))
                  ?? throw new Exception("The launcher's server process was not found.")
                : server._process;
            return server;
        }
        catch
        {
            await server.DisposeAsync();
            throw;
        }
    }

    public Task<JsonNode> CallToolAsync(string name, object arguments)
        => CallAsync("tools/call", new { name, arguments });

    /// <summary>windows_status → server.inputWatchdog.</summary>
    public async Task<string?> WatchdogStatusAsync()
    {
        var result = await CallToolAsync("windows_status", new { }).WaitAsync(TimeSpan.FromSeconds(20));
        var text = result["content"]![0]!["text"]!.ToString();
        return JsonNode.Parse(text)?["server"]?["inputWatchdog"]?.ToString();
    }

    /// <summary>
    /// The watchdog this server started, with its handle open so its exit code stays readable: the newest running
    /// copy of the server's executable started after the server, other than the server. It is not the server's
    /// child: the starter in between has exited by the time the first held item goes down.
    /// </summary>
    public Process? Watchdog()
        => ProcessesOf(Executable!, Server.StartTime).Where(p => p.Id != Server.Id).MaxBy(p => p.StartTime);

    /// <summary>TerminateProcess on the server alone: its children are not part of the kill.</summary>
    public void Kill()
    {
        Server.Kill(entireProcessTree: false);
        Server.WaitForExit(5000);
    }

    /// <summary>
    /// Running copies of <paramref name="exe"/> started at or after <paramref name="since"/>, each with a handle
    /// open (so its exit code stays readable after it exits).
    /// </summary>
    public static List<Process> ProcessesOf(string exe, DateTime since)
    {
        var found = new List<Process>();
        foreach (var process in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(exe)))
        {
            try
            {
                if (!process.HasExited && process.StartTime >= since
                    && string.Equals(process.MainModule?.FileName, exe, StringComparison.OrdinalIgnoreCase))
                {
                    _ = process.SafeHandle;
                    found.Add(process);
                    continue;
                }
            }
            catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                // exited between the listing and the check, or not readable: not one of ours
            }
            process.Dispose();
        }
        return found;
    }

    /// <summary>
    /// What still runs of a test: the processes in <paramref name="pids"/>, their children (a console host, say) and
    /// every copy of the server's executable started since <paramref name="since"/> (servers, starters, watchdogs).
    /// </summary>
    public static List<string> LeftOver(DateTime since, IEnumerable<int> pids)
    {
        var left = new List<string>();
        foreach (var pid in pids.SelectMany(pid => ProcessTree.Children(pid).Prepend(pid)).Distinct())
        {
            try
            {
                using var process = Process.GetProcessById(pid);
                if (!process.HasExited && process.StartTime >= since) left.Add($"{process.ProcessName} ({pid})");
            }
            catch (Exception e) when (e is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                // gone
            }
        }
        foreach (var process in ProcessesOf(Executable!, since))
        {
            if (!left.Contains($"{process.ProcessName} ({process.Id})")) left.Add($"{process.ProcessName} ({process.Id})");
            process.Dispose();
        }
        return left;
    }

    public void CloseInput() => _process.StandardInput.Close();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetExitCodeProcess(Microsoft.Win32.SafeHandles.SafeProcessHandle process, out uint exitCode);

    /// <summary>Exit code of a process this test did not start (Process.ExitCode only works for processes it started).</summary>
    public static int ExitCodeOf(Process process)
        => GetExitCodeProcess(process.SafeHandle, out var code) ? (int)code : throw new System.ComponentModel.Win32Exception();

    /// <summary>Kills the process by PID, with its tree when <paramref name="tree"/> (a launcher and the server it started).</summary>
    public static void KillById(Process? process, bool tree = false)
    {
        try
        {
            if (process is { HasExited: false })
            {
                process.Kill(entireProcessTree: tree);
                process.WaitForExit(5000);
            }
        }
        catch (InvalidOperationException)
        {
            // already gone
        }
    }

    public async ValueTask DisposeAsync()
    {
        KillById(_process, tree: Server != _process);
        try { await _reader.WaitAsync(TimeSpan.FromSeconds(5)); } catch (TimeoutException) { /* abandoned */ }
        _process.Dispose();
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { /* best effort */ }
    }

    private Task<JsonNode> CallAsync(string method, object parameters)
    {
        var id = Interlocked.Increment(ref _nextId);
        var tcs = new TaskCompletionSource<JsonNode>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_pending) _pending[id] = tcs;
        Send(new { jsonrpc = "2.0", id, method, @params = parameters });
        return tcs.Task;
    }

    private void Send(object message)
    {
        _process.StandardInput.WriteLine(JsonSerializer.Serialize(message));
        _process.StandardInput.Flush();
    }

    private async Task ReadLoopAsync()
    {
        try
        {
            while (await _process.StandardOutput.ReadLineAsync() is { } line)
            {
                var node = JsonNode.Parse(line);
                if (node?["id"] is not JsonValue idValue || !idValue.TryGetValue<int>(out var id)) continue;
                TaskCompletionSource<JsonNode>? tcs;
                lock (_pending)
                {
                    if (!_pending.Remove(id, out tcs)) continue;
                }
                if (node["error"] is { } error) tcs.SetException(new Exception(error.ToJsonString()));
                else tcs.SetResult(node["result"]!);
            }
        }
        finally
        {
            lock (_pending)
            {
                foreach (var tcs in _pending.Values) tcs.TrySetException(new EndOfStreamException("The server closed its stdout."));
                _pending.Clear();
            }
        }
    }

    private static string? FindServerExe()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !Directory.Exists(Path.Combine(dir.FullName, "src"))) dir = dir.Parent;
        if (dir == null) return null;
        var configuration = AppContext.BaseDirectory.Contains($"{Path.DirectorySeparatorChar}Release{Path.DirectorySeparatorChar}") ? "Release" : "Debug";
        // The server and this project share one target framework, so its output folder has this one's name.
        var framework = Path.GetFileName(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar));
        var exe = Path.Combine(dir.FullName, "src", "FlaUI.Mcp", "bin", configuration, framework, "FlaUI.Mcp.exe");
        return File.Exists(exe) && File.Exists(Path.ChangeExtension(exe, ".dll")) ? exe : null;
    }
}

/// <summary>Child processes by parent PID (Toolhelp snapshot): the parent PID stays recorded after the parent dies.</summary>
internal static class ProcessTree
{
    private const uint Th32csSnapProcess = 0x2;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct PROCESSENTRY32W
    {
        public uint dwSize;
        public uint cntUsage;
        public uint th32ProcessID;
        public IntPtr th32DefaultHeapID;
        public uint th32ModuleID;
        public uint cntThreads;
        public uint th32ParentProcessID;
        public int pcPriClassBase;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szExeFile;
    }

    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint processId);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern bool Process32FirstW(IntPtr snapshot, ref PROCESSENTRY32W entry);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern bool Process32NextW(IntPtr snapshot, ref PROCESSENTRY32W entry);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr handle);

    public static List<int> Children(int parentPid)
    {
        var result = new List<int>();
        var snapshot = CreateToolhelp32Snapshot(Th32csSnapProcess, 0);
        if (snapshot == new IntPtr(-1)) return result;
        try
        {
            var entry = new PROCESSENTRY32W { dwSize = (uint)Marshal.SizeOf<PROCESSENTRY32W>() };
            for (var ok = Process32FirstW(snapshot, ref entry); ok; ok = Process32NextW(snapshot, ref entry))
            {
                if (entry.th32ParentProcessID == parentPid) result.Add((int)entry.th32ProcessID);
            }
        }
        finally
        {
            CloseHandle(snapshot);
        }
        return result;
    }
}
