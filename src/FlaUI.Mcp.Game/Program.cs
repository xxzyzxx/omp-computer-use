using PlaywrightWindows.Mcp;
using PlaywrightWindows.Mcp.Core;
using PlaywrightWindows.Mcp.Game;

// The held-input watchdog is this executable too, exactly as in the server: it branches off before any setup.
if (args is [InputWatchdog.Argument])
{
    Environment.ExitCode = InputWatchdogProcess.Run();
    return;
}
if (args is ["--version"])
{
    Console.WriteLine($"FlaUI.Mcp.Game {DriverHost.Version}");
    return;
}
if (args is ["run", ..])
{
    Environment.ExitCode = await CommandLine.RunAsync(args[1..]);
    return;
}

// No arguments (or only --config): an MCP server on stdio with the four game_* tools.
await using var host = DriverHost.Create(args);
foreach (var note in host.Notes) Console.Error.WriteLine($"[config] {note}");
var server = new McpServer(new DriverTools(host), DriverInstructions.Build, new McpServerInfo { Name = "windows-game", Version = DriverHost.Version });
host.Notify = server.NotifyAsync;
host.Audit.Event("driver_start", new
{
    configPath = host.ConfigPath,
    hotkey = host.Config.KillSwitchHotkey,
    hotkeyRegistered = host.KillSwitch.Registered,
    killChordHook = host.Monitor.KillChordStatus,
    engine = host.Driver.Engine.Url,
    notes = host.Notes
});
Console.Error.WriteLine($"windows-game ready: hotkey={host.Config.KillSwitchHotkey} (registered={host.KillSwitch.Registered}, hook={host.Monitor.KillChordStatus}) engine={host.Driver.Engine.Url}");

using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    cts.Cancel();
};
await server.RunAsync(cts.Token);
