using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace FlaUI.Mcp.IntegrationTests;

/// <summary>
/// M6 — The held-input watchdog, out of process: the built server executable runs over stdio with a temporary
/// YOLO config, holds a key or a mouse button in the WinForms test app and is killed by its PID. The watchdog
/// it started must release the input within 2 s and exit. A clean shutdown with nothing held releases nothing.
/// Every process a test starts, and the watchdog the server started, is killed by PID in finally.
/// </summary>
[Collection("TestApps")]
public class M6_InputWatchdogTests
{
    private const int VkF15 = 0x7E, VkLButton = 0x01, VkRButton = 0x02, SmSwapButton = 23;

    private readonly TestAppFixture _f;

    public M6_InputWatchdogTests(TestAppFixture fixture) => _f = fixture;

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
/// selected through <c>--config</c>, optionally with game profiles. Disposal kills it by PID if it is still
/// running and deletes the config.
/// </summary>
internal sealed class McpServerProcess : IAsyncDisposable
{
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

    public string Stderr
    {
        get
        {
            lock (_stderr) return "stderr: " + _stderr;
        }
    }

    public static async Task<McpServerProcess> StartAsync(params PlaywrightWindows.Mcp.Core.GameProfile[] gameProfiles)
    {
        var exe = FindServerExe() ?? throw new Exception("FlaUI.Mcp.exe not found; build src/FlaUI.Mcp first.");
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
        var psi = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        psi.ArgumentList.Add("--config");
        psi.ArgumentList.Add(config);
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

    /// <summary>The watchdog this server started (a child running the same executable), with its handle open so its exit code stays readable.</summary>
    public Process? Watchdog()
    {
        foreach (var pid in ProcessTree.Children(_process.Id))
        {
            try
            {
                var child = Process.GetProcessById(pid);
                if (!string.Equals(child.ProcessName, _process.ProcessName, StringComparison.OrdinalIgnoreCase)) continue;
                _ = child.SafeHandle; // opens and keeps a handle, so the exit code stays readable after it exits
                return child;
            }
            catch (ArgumentException)
            {
                // exited between the snapshot and the lookup
            }
        }
        return null;
    }

    /// <summary>TerminateProcess on the server alone: its children are not part of the kill.</summary>
    public void Kill()
    {
        _process.Kill(entireProcessTree: false);
        _process.WaitForExit(5000);
    }

    public void CloseInput() => _process.StandardInput.Close();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetExitCodeProcess(Microsoft.Win32.SafeHandles.SafeProcessHandle process, out uint exitCode);

    /// <summary>Exit code of a process this test did not start (Process.ExitCode only works for processes it started).</summary>
    public static int ExitCodeOf(Process process)
        => GetExitCodeProcess(process.SafeHandle, out var code) ? (int)code : throw new System.ComponentModel.Win32Exception();

    public static void KillById(Process? process)
    {
        try
        {
            if (process is { HasExited: false })
            {
                process.Kill(entireProcessTree: false);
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
        KillById(_process);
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
