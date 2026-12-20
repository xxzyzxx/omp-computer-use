using PlaywrightWindows.Mcp;
using PlaywrightWindows.Mcp.Core;
using PlaywrightWindows.Mcp.Safety;
using PlaywrightWindows.Mcp.Tools;

// The held-input watchdog is this executable too; it must start fast, so it branches off before any setup.
if (args is [InputWatchdog.Argument])
{
    Environment.ExitCode = InputWatchdogProcess.Run();
    return;
}

var startup = ConfigLoader.Load(args);
var config = startup.Config;
foreach (var note in startup.Notes)
{
    Console.Error.WriteLine($"[config] {note}");
}

// Attached here and not by HeldInput, so the in-process test graphs (whose process is the test host) never start one.
var watchdog = config.InputWatchdog && Environment.ProcessPath is { } executable ? new InputWatchdog(executable) : null;
InputWatchdog.Current = watchdog;

using var audit = new AuditLog(config.AuditDir, McpProtocol.JsonOptions);
using var ui = new UiThread();
var state = new SafetyState(config);
var policy = new AccessPolicy(config);
IUserPrompter prompter = config.Prompts == "dialog" ? new DialogPrompter(ui, config) : new DenyPrompter();
using IOverlay overlay = config.Overlay ? new ControlOverlay(ui, config) : new NullOverlay();
ScreenCapture.CaptureScope = overlay.HideScope;
var gate = new SafetyGate(state, policy, prompter, overlay, config);
using var session = new SessionManager(config);
// Game frames from Windows.Graphics.Capture where it exists; its sessions stop on the kill switch and at exit.
using IGameFrameSource? gameFrames = OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041) ? new WgcFrameSource() : null;
if (gameFrames != null) gate.KillSwitchEngaged += gameFrames.StopAll;
var services = new Services(config, session, new ElementRegistry(), new FrameStore(), gate, ui, audit, gameFrames);

var tools = new ToolRegistry(gate, config, audit);
tools.RegisterTool(new StatusTool(services));
SnapshotTools.Register(tools, services);
ScreenshotTools.Register(tools, services);
ActionTools.Register(tools, services);
SafetyTools.Register(tools, services);

var server = new McpServer(tools, () => AgentInstructions.Build(config));
gate.Notify = server.NotifyAsync;

using var killSwitch = new KillSwitch(ui, config.KillSwitchHotkey, () => gate.KillSwitch($"hotkey {config.KillSwitchHotkey}"));
using var inputMonitor = new InputMonitor(ui, state, config, killSwitch);
gate.KillSwitchStatus = () => new KillSwitchStatus(
    config.KillSwitchHotkey, killSwitch.Registered, inputMonitor.KillChordStatus, inputMonitor.Reinstalls);

audit.Event("server_start", new
{
    configPath = startup.ConfigPath,
    yolo = config.Yolo,
    hotkey = config.KillSwitchHotkey,
    hotkeyRegistered = killSwitch.Registered,
    killChordHook = inputMonitor.KillChordStatus,
    inputHooks = inputMonitor.Active,
    prompts = config.Prompts,
    notes = startup.Notes
});
Console.Error.WriteLine(
    $"windows-computer-use ready: yolo={config.Yolo} hotkey={config.KillSwitchHotkey} (registered={killSwitch.Registered}, " +
    $"hook={inputMonitor.KillChordStatus}) inputHooks={inputMonitor.Active} prompts={config.Prompts} overlay={config.Overlay} " +
    $"audit={(audit.Enabled ? audit.Directory : "off")}");

using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    cts.Cancel();
};

try
{
    await server.RunAsync(cts.Token);
}
finally
{
    // Release held input here (a hold still running when stdin closed), then close the watchdog's pipe: its
    // last line is then empty and it exits without sending anything.
    HeldInput.ReleaseAll();
    watchdog?.Dispose();
    audit.Event("server_stop", null);
}
