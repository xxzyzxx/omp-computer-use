using System.Reflection;
using PlaywrightWindows.Mcp.Core;
using PlaywrightWindows.Mcp.Safety;

namespace PlaywrightWindows.Mcp.Game;

/// <summary>What the command line may change for one run (the configuration file stays as it is).</summary>
public sealed record RunOverrides(string? EngineUrl = null, int? FrameWidth = null, string? RunDir = null);

/// <summary>
/// The process side of the driver, the same in MCP mode and on the command line: configuration, the audit log, the UI thread,
/// the kill switch with its hook (S3; every instance registers it, as the server does), the input monitor (S4), the held-input
/// watchdog (S6), the game frame source and the window lookup, and the <see cref="RunController"/>.
/// </summary>
public sealed class DriverHost : IAsyncDisposable
{
    public static string Version { get; } = (typeof(DriverHost).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0.0.0").Split('+')[0];

    private DriverHost(ConfigLoader.StartupOptions startup, GameDriverConfig driver, List<string> notes)
    {
        ConfigPath = startup.ConfigPath;
        Config = startup.Config;
        Driver = driver;
        Notes = notes;
        // Attached here as in the server's Program.cs: the in-process test graphs never start one.
        Watchdog = Config.InputWatchdog && Environment.ProcessPath is { } executable ? new InputWatchdog(executable) : null;
        InputWatchdog.Current = Watchdog;
        Audit = new AuditLog(Config.AuditDir, McpProtocol.JsonOptions);
        Ui = new UiThread();
        Safety = new SafetyState(Config);
        Frames = OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041) ? new WgcFrameSource() : null;
        Windows = new WindowDirectory();
        Runs = new RunController(this);
        KillSwitch = new KillSwitch(Ui, Config.KillSwitchHotkey, () => OnKillSwitch($"hotkey {Config.KillSwitchHotkey}"));
        Monitor = new InputMonitor(Ui, Safety, Config, KillSwitch);
    }

    public string ConfigPath { get; }
    public ServerConfig Config { get; }
    public GameDriverConfig Driver { get; }
    public IReadOnlyList<string> Notes { get; }
    public InputWatchdog? Watchdog { get; }
    public AuditLog Audit { get; }
    public UiThread Ui { get; }
    public SafetyState Safety { get; }
    public IGameFrameSource? Frames { get; }
    public WindowDirectory Windows { get; }
    public RunController Runs { get; }
    public KillSwitch KillSwitch { get; }
    public InputMonitor Monitor { get; }

    /// <summary>The MCP notification sink in MCP mode (the kill switch's notification); null on the command line.</summary>
    public Func<string, object?, Task>? Notify { get; set; }

    /// <summary>Raised after the kill switch stopped the run and released input.</summary>
    public event Action<string>? KillSwitchEngaged;

    /// <summary>Loads the configuration the server reads (the same file, found the same way) and its <c>gameDriver</c> section.</summary>
    public static DriverHost Create(string[] configArgs)
    {
        var startup = ConfigLoader.Load(configArgs);
        var notes = new List<string>(startup.Notes);
        var driver = GameDriverConfig.Load(startup.ConfigPath, notes);
        return new DriverHost(startup, driver, notes);
    }

    /// <summary>
    /// S3: the kill switch stops the run, releases all input, stops the capture sessions and, in MCP mode, sends the server's
    /// notification (<c>notifications/windows/kill_switch</c>) so the harness aborts the supervising turn.
    /// </summary>
    public void OnKillSwitch(string reason)
    {
        Runs.Kill(reason);
        try
        {
            HeldInput.ReleaseAll();
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"held input release failed: {ex.Message}");
        }
        try
        {
            Frames?.StopAll();
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"capture stop failed: {ex.Message}");
        }
        Audit.Event("kill_switch", new { reason });
        var payload = new { reason, revokedGrants = 0, at = DateTime.UtcNow, message = "Kill switch engaged: agent turn must stop." };
        if (Notify is { } notify)
        {
            _ = Task.Run(async () =>
            {
                try { await notify("notifications/windows/kill_switch", payload); }
                catch (Exception ex) { Console.Error.WriteLine($"kill switch notification failed: {ex.Message}"); }
            });
        }
        Console.Error.WriteLine($"KILL SWITCH: {reason}; the game run was stopped and input released");
        KillSwitchEngaged?.Invoke(reason);
    }

    public async ValueTask DisposeAsync()
    {
        await Runs.DisposeAsync();
        Monitor.Dispose();
        KillSwitch.Dispose();
        HeldInput.ReleaseAll();
        Frames?.Dispose();
        // Held input is released, so the watchdog's last line is empty and it exits without sending anything.
        Watchdog?.Dispose();
        Audit.Event("driver_stop", null);
        Audit.Dispose();
        Ui.Dispose();
    }
}

/// <summary>
/// The one run of this process (at most one at a time, and one per machine through <see cref="RunLock"/>, S9): starts it on a
/// game window (S1, bringing the window forward once, S2), resumes it, changes its goal, stops it, and reports it. The MCP tools
/// and the command line both go through here.
/// </summary>
public sealed class RunController : IAsyncDisposable
{
    private readonly DriverHost _host;
    private readonly object _lock = new();
    private GameRun? _run;
    private RunRecorder? _recorder;
    private EpisodeLog? _episode;
    private RunLock? _runLock;
    private IAsyncDisposable[]? _engines;
    private IDisposable? _grabber;
    private WindowInfo? _window;
    private GameProfile? _profile;

    public RunController(DriverHost host) => _host = host;

    public GameRun? Current
    {
        get
        {
            lock (_lock) return _run;
        }
    }

    public WindowInfo? Window
    {
        get
        {
            lock (_lock) return _window;
        }
    }

    public GameProfile? Profile
    {
        get
        {
            lock (_lock) return _profile;
        }
    }

    /// <summary>
    /// game_start: resumes a paused run (a window spec must name its window), or starts a new one. Refusals: already_running,
    /// bad_request (no goal), engine_not_local (S10), the core's game-window refusals (S1), driver_busy (S9).
    /// </summary>
    public RunStatus Start(string? windowSpec, string? goal, int? maxSeconds, int? maxSteps, RunOverrides? overrides = null)
    {
        lock (_lock)
        {
            if (_run is { } current && current.State != RunState.Stopped)
            {
                if (current.State == RunState.Paused)
                {
                    if (!string.IsNullOrWhiteSpace(windowSpec) && _host.Windows.ResolveWindow(windowSpec).Hwnd != _window!.Hwnd)
                    {
                        throw new ToolException("already_running", "A run is paused on another window.", "Call game_stop first, or game_start without window to resume it.");
                    }
                    if (!string.IsNullOrWhiteSpace(goal)) current.SetGoal(goal.Trim());
                    current.Resume();
                    return current.Status();
                }
                throw new ToolException("already_running", "A run is already running.", "Watch it with game_status, change its goal with game_goal, or game_stop it.");
            }
            if (string.IsNullOrWhiteSpace(goal))
            {
                throw new ToolException("bad_request", "game_start needs a goal.", "Pass goal: one or two sentences of what the game should reach.");
            }

            var driver = _host.Driver;
            var engineUrl = overrides?.EngineUrl ?? driver.Engine.Url;
            if (!driver.Engine.AllowRemote && !EngineKey.IsLoopback(engineUrl))
            {
                throw new ToolException("engine_not_local", $"The engine URL {engineUrl} is not a loopback address, so frames of the screen would leave this machine.",
                    "Use an engine on 127.0.0.1, or set gameDriver.engine.allowRemote to true in config.json if that is intended.");
            }
            var (window, profile) = GameWindows.Resolve(_host.Config, _host.Windows, windowSpec);
            var runLock = RunLock.TryAcquire() ?? throw new ToolException("driver_busy", "Another game driver run is active on this machine.",
                "Wait for it to end (or stop it where it was started), then try again.");
            try
            {
                if (!WindowActivation.IsForeground(window)) WindowActivation.BringToForeground(window);
                var config = Clone(driver, engineUrl, overrides?.FrameWidth);
                var runId = Guid.NewGuid().ToString("N")[..8];
                var folder = overrides?.RunDir is { } dir ? Path.GetFullPath(dir)
                    : RunRecorder.NewFolder(driver.RunRoot ?? Path.Combine(Path.GetDirectoryName(_host.ConfigPath) ?? ConfigLoader.DefaultRoot, "game-runs"), runId, driver.KeepRuns);
                var recorder = new RunRecorder(_host.Audit, folder, runId, config.SaveFrames);
                var episode = config.RecordEpisode ? new EpisodeLog(folder) : null;
                var (allowed, unknown) = ActionRules.Allowed(profile.AllowKeys);
                if (unknown.Count > 0) Console.Error.WriteLine($"[config] gameProfiles '{profile.DisplayName}' allowKeys: unknown names ignored: {string.Join(", ", unknown)}");
                var rules = new ActionRules
                {
                    PointerSpace = config.PointerSpace,
                    LookUnit = config.LookUnit,
                    MaxLook = config.MaxLook,
                    AllowText = profile.AllowText,
                    AllowKeys = allowed,
                    VirtualKeyOf = GameInput.VirtualKeyOf,
                    IsKillChord = _host.Config.IsKillChord
                };
                // One client, and so one kept-open connection, per session: the policy's, and one for each slow tier that is on.
                var key = EngineKey.Resolve(config.Engine);
                var engine = new SessionEngine(engineUrl, key);
                var worldEngine = config.WorldModelOn ? new SessionEngine(engineUrl, key) : null;
                var orientationEngine = config.OrientationOn ? new SessionEngine(engineUrl, key) : null;
                // The persona's client opens no connection before its first stimulus.
                var personaEngine = config.PersonaOn ? new SessionEngine(engineUrl, key) : null;
                // The load governor reads the engine's status on a client of its own, at the run's URL and with its key.
                var load = config.GovernorOn ? new EngineStatusClient(engineUrl, key) : null;
                var quality = config.FrameQuality ?? _host.Config.JpegQuality;
                var grabber = new WindowFrameGrabber(profile, _host.Frames, window, config.FrameFormat, quality);
                var run = new GameRun(new RunSettings
                {
                    Goal = goal.Trim(),
                    Driver = config,
                    Rules = rules,
                    SystemPrompt = SystemPrompt.Build(rules, profile.Brief, worldState: worldEngine != null),
                    Brief = profile.Brief,
                    WindowHandle = window.Handle,
                    Profile = profile.DisplayName,
                    MaxSeconds = GameDriverConfig.Cap(driver.MaxSeconds, maxSeconds),
                    MaxSteps = GameDriverConfig.Cap(driver.MaxSteps, maxSteps),
                    MontageQuality = quality
                }, new RunParts
                {
                    Engine = engine,
                    Window = new WindowTarget(window, _host.Config),
                    Frames = grabber,
                    Input = new CoreInput(window, GameFrameBinder.For(profile, _host.Frames, window, CancellationToken.None)),
                    User = new MonitorActivity(_host.Safety),
                    Recorder = recorder,
                    Episode = episode,
                    WorldEngine = worldEngine,
                    OrientationEngine = orientationEngine,
                    PersonaEngine = personaEngine,
                    Load = load
                });
                var engines = new IAsyncDisposable?[] { engine, worldEngine, orientationEngine, personaEngine, load }.Where(e => e != null).Select(e => e!).ToArray();
                (_run, _recorder, _episode, _runLock, _engines, _grabber, _window, _profile) = (run, recorder, episode, runLock, engines, grabber, window, profile);
                run.Start();
                _ = run.Completion.ContinueWith(_ => Finished(run), TaskScheduler.Default);
                return run.Status();
            }
            catch
            {
                runLock.Dispose();
                throw;
            }
        }
    }

    /// <summary>A copy of the configuration with the run's overrides.</summary>
    private static GameDriverConfig Clone(GameDriverConfig driver, string engineUrl, int? frameWidth)
    {
        var json = System.Text.Json.JsonSerializer.Serialize(driver);
        var copy = System.Text.Json.JsonSerializer.Deserialize<GameDriverConfig>(json)!;
        copy.Engine.Url = engineUrl;
        if (frameWidth is { } width) copy.FrameWidth = width;
        copy.Normalize(new List<string>());
        return copy;
    }

    /// <summary>The run ended: its summary is written, its connection and capture buffers go, and the machine-wide lock is free.</summary>
    private void Finished(GameRun run)
    {
        RunRecorder? recorder;
        EpisodeLog? episode;
        RunLock? runLock;
        IAsyncDisposable[]? engines;
        IDisposable? grabber;
        lock (_lock)
        {
            if (_run != run) return;
            (recorder, episode, runLock, engines, grabber) = (_recorder, _episode, _runLock, _engines, _grabber);
            (_recorder, _episode, _runLock, _engines, _grabber) = (null, null, null, null, null);
        }
        try
        {
            recorder?.Summary(run.Status().ToJson());
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"run summary not written: {ex.Message}");
        }
        recorder?.Dispose();
        episode?.Dispose();
        grabber?.Dispose();
        foreach (var engine in engines ?? Array.Empty<IAsyncDisposable>()) engine.DisposeAsync().AsTask().Wait(2000);
        runLock?.Dispose();
    }

    public RunStatus Goal(string? goal)
    {
        if (string.IsNullOrWhiteSpace(goal)) throw new ToolException("bad_request", "game_goal needs a goal.", "Pass goal: what the game should reach now.");
        var run = Current;
        if (run == null || run.State == RunState.Stopped)
        {
            throw new ToolException("no_run", "No run is going.", "Start one with game_start.");
        }
        run.SetGoal(goal.Trim());
        return run.Status();
    }

    /// <summary>
    /// game_say (and <c>say</c> on the command line): a line of the player for the run's persona. Waits for the persona's
    /// reply for the time a held stimulus and one whole turn may take; a reply that takes longer is answered as queued.
    /// Refusals: bad_request (no text), no_run, persona_off, persona_failed (the turn that carried the line failed).
    /// </summary>
    public async Task<PersonaSayResult> SayAsync(string? text, string source)
    {
        if (string.IsNullOrWhiteSpace(text)) throw new ToolException("bad_request", "game_say needs text.", "Pass text: what the player says to the character.");
        var run = Current;
        if (run == null || run.State == RunState.Stopped)
        {
            throw new ToolException("no_run", "No run is going.", "Start one with game_start.");
        }
        var driver = _host.Driver;
        var result = await run.SayAsync(text, source, TimeSpan.FromMilliseconds(driver.PersonaMinIntervalMs + driver.TurnTimeoutMs))
            ?? throw new ToolException("persona_off", "This run has no persona tier.", "Set gameDriver.personaOn to true in config.json and start the run again.");
        if (result.Error != null)
        {
            throw new ToolException("persona_failed", $"The persona's turn failed ({result.Error}).", "Call game_status for the run's state, then say it again.");
        }
        return result;
    }

    /// <summary>game_stop: stops the run and waits for its end (the turn in flight, then the session's deletion), bounded.</summary>
    public async Task<RunStatus?> StopAsync(string reason = StopReasons.Stopped, string? message = "stopped on request")
    {
        var run = Current;
        if (run == null) return null;
        await run.StopAsync(reason, message, TimeSpan.FromMilliseconds(_host.Driver.TurnTimeoutMs + 3000));
        try
        {
            await run.Completion.ContinueWith(_ => { }, TaskScheduler.Default).WaitAsync(TimeSpan.FromSeconds(1));
        }
        catch (TimeoutException)
        {
            // still finishing
        }
        return run.Status();
    }

    /// <summary>The kill switch: the run stops at once; nothing waits.</summary>
    public void Kill(string reason) => Current?.Stop(StopReasons.KillSwitch, reason);

    public async ValueTask DisposeAsync()
    {
        var run = Current;
        if (run == null) return;
        await StopAsync(StopReasons.Stopped, "the driver is shutting down");
        try
        {
            await run.Completion.WaitAsync(TimeSpan.FromSeconds(3));
        }
        catch (Exception)
        {
            run.Abort();
        }
        Finished(run);
    }
}
