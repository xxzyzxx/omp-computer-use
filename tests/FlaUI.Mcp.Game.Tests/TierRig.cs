using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using PlaywrightWindows.Mcp.Game;

namespace FlaUI.Mcp.Game.Tests;

/// <summary>The rig's game window: there, visible, and in front until a test says otherwise.</summary>
internal sealed class RigWindow : IGameWindow
{
    public volatile bool Foreground = true;
    public string Handle => "w1";
    public WindowProbe Probe() => new(true, true, Foreground, false, TierRig.Client.Width, TierRig.Client.Height);
}

/// <summary>
/// Frames that are real pictures: a JPEG of one gray level at the frame's size, so a montage can be drawn from them.
/// <see cref="Step"/> is added to the level after every frame (a picture that changes by itself); the thumbnail is the level.
/// </summary>
internal sealed class JpegFrames : IFrameGrabber
{
    private readonly byte[] _thumbnail = new byte[ChangeDetector.Cells];
    public volatile int Level = 40;
    public volatile int Step;
    public int Grabs;

    public Task<GrabbedFrame> GrabAsync(FrameGeometry geometry, CancellationToken cancel)
    {
        Interlocked.Increment(ref Grabs);
        var level = (byte)Level;
        if (Step != 0) Level = level + Step;
        using var bitmap = new System.Drawing.Bitmap(geometry.Width, geometry.Height, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
        using (var graphics = System.Drawing.Graphics.FromImage(bitmap)) graphics.Clear(System.Drawing.Color.FromArgb(level, level, level));
        Array.Fill(_thumbnail, level);
        return Task.FromResult(new GrabbedFrame
        {
            Encoded = PlaywrightWindows.Mcp.Core.ImageOps.Encode(bitmap, PlaywrightWindows.Mcp.Core.ImageOps.Jpeg, 90),
            Thumbnail = _thumbnail,
            Width = geometry.Width,
            Height = geometry.Height,
            Method = "jpeg"
        });
    }

    public void Dispose() { }
}

/// <summary>A recorder with a run folder (the tiers persist into it) that keeps the steps, the events and the tier lines.</summary>
internal sealed class RigLog : IRunRecorder
{
    private readonly List<StepRecord> _steps = new();
    private readonly List<(string Kind, JsonObject Details)> _events = new();
    private readonly List<JsonObject> _tiers = new();

    public string? Folder { get; } = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "tiers-" + Guid.NewGuid().ToString("N")[..8])).FullName;
    public void Event(string kind, object details) { lock (_events) _events.Add((kind, JsonSerializer.SerializeToNode(details)!.AsObject())); }
    public void Step(StepRecord step, FrameEntry? frame) { lock (_steps) _steps.Add(step); }
    public void Tier(string tier, object record)
    {
        var line = JsonSerializer.SerializeToNode(record)!.AsObject();
        line["tier"] = tier;
        lock (_tiers) _tiers.Add(line);
    }
    public void Dispose() { }
    public StepRecord[] Steps() { lock (_steps) return _steps.ToArray(); }
    public (string Kind, JsonObject Details)[] Events() { lock (_events) return _events.ToArray(); }
    public JsonObject[] Tiers(string tier) { lock (_tiers) return _tiers.Where(t => t["tier"]!.GetValue<string>() == tier).ToArray(); }
}

/// <summary>
/// A run with its slow tiers on plain objects and the scripted engine, which answers each session by its response format:
/// the world model, the orientation tier and the persona each get the reply their script gives, the policy its line. The
/// rig keeps what the engine was asked, per session kind, and what the run recorded.
/// </summary>
internal sealed class TierRig : IAsyncDisposable
{
    public static readonly System.Drawing.Size Client = new(1280, 720);

    public static string WorldJson(string state, params (string Kind, string Text, bool Salient)[] events) => JsonSerializer.Serialize(new
    {
        state,
        events = events.Select(e => new { kind = e.Kind, text = e.Text, salient = e.Salient }),
        predict = new[] { "nothing moves" },
        check = new { verdict = "unclear", text = "" }
    });

    /// <summary>A world reply whose check of its last predictions has that verdict.</summary>
    public static string WorldChecked(string state, string verdict, params (string Kind, string Text, bool Salient)[] events) => JsonSerializer.Serialize(new
    {
        state,
        events = events.Select(e => new { kind = e.Kind, text = e.Text, salient = e.Salient }),
        predict = new[] { "nothing moves" },
        check = new { verdict, text = "" }
    });

    public static string OrientationJson(string summary, string status, string? newGoal = null, string? note = null)
    {
        var reply = new JsonObject { ["summary_update"] = summary, ["goal_status"] = status };
        if (newGoal != null) reply["new_long_goal"] = newGoal;
        if (note != null) reply["plan_note"] = note;
        return reply.ToJsonString();
    }

    public static string PersonaJson(string speech, string kind = "none", string durability = "momentary", string? newGoal = null, string? target = null)
    {
        var impulse = new JsonObject { ["kind"] = kind, ["durability"] = durability };
        if (newGoal != null) impulse["new_goal"] = newGoal;
        if (target != null) impulse["target"] = target;
        return new JsonObject { ["speech"] = speech, ["impulse"] = impulse }.ToJsonString();
    }

    public readonly ScriptedEngine Engine = new();
    public readonly VisionLoopTests.PictureFrames Frames = new();
    public readonly VisionLoopTests.Input Input = new();
    public readonly RigWindow Window = new();
    public readonly RigLog Log = new();
    private readonly List<ScriptedTurn> _world = new(), _orientation = new(), _persona = new(), _policy = new();
    private readonly List<(string Session, string Reply)> _worldReplies = new();
    private readonly List<IAsyncDisposable> _clients = new();
    public Func<ScriptedTurn, int, ScriptedReply> World = (_, n) => new ScriptedReply(WorldJson($"state {n}"));
    public Func<ScriptedTurn, int, ScriptedReply> Orientation = (_, n) => new ScriptedReply(OrientationJson($"summary {n}", "on_track"));
    public Func<ScriptedTurn, int, ScriptedReply> Persona = (_, n) => new ScriptedReply(PersonaJson($"speech {n}"));
    public Func<ScriptedTurn, string> Policy = _ => "w";

    /// <summary>How long a policy turn is in flight at the engine before its line comes.</summary>
    public volatile int PolicyDelayMs = 5;

    /// <summary>The run's frames when they are to be something else than <see cref="Frames"/> (real pictures for a montage); set before <see cref="Start"/>.</summary>
    public IFrameGrabber? Grabber;

    /// <summary>The run's load governor polls the scripted engine's status this often; 0 runs without a governor. Set before <see cref="Start"/>.</summary>
    public int GovernorPollMs;
    public EpisodeLog? Episode;
    public GameRun? Run;

    public TierRig()
    {
        Engine.OnTurn = Answer;
        Current.Value = this;
    }

    /// <summary>What the rig has seen so far, for the message of a wait that timed out.</summary>
    public string Describe()
    {
        string Lines(string tier) => string.Join(" ", Log.Tiers(tier).Select(l => $"{l["outcome"]!.GetValue<string>()}@{l["at_ms"]!.GetValue<double>():0}"));
        var status = Run?.Status();
        return $"state {status?.State} {status?.Reason} goal '{status?.Goal}' steps {status?.Steps} idle {status?.IdleSteps} frames {status?.FramesCaptured}; policy turns {PolicyTurns().Length}; "
            + $"world [{Lines("world")}]; orientation [{Lines("orientation")}]; persona [{Lines("persona")}]; "
            + $"engine requests {Engine.Requests.Count} on {Engine.Requests.Select(r => r.Connection).Distinct().Count()} connections, sessions created {Engine.SessionsCreated}";
    }

    private ScriptedReply Answer(ScriptedTurn turn)
    {
        switch (turn.Schema)
        {
            case WorldModelPrompt.SchemaName:
                lock (_world)
                {
                    _world.Add(turn);
                    var reply = World(turn, _world.Count);
                    _worldReplies.Add((turn.Session, reply.Text));
                    return reply;
                }
            case OrientationPrompt.SchemaName:
                lock (_orientation)
                {
                    _orientation.Add(turn);
                    return Orientation(turn, _orientation.Count);
                }
            case PersonaPrompt.SchemaName:
                lock (_persona)
                {
                    _persona.Add(turn);
                    return Persona(turn, _persona.Count);
                }
            default:
                if (!turn.HasImage) return new ScriptedReply("ok");
                lock (_policy) _policy.Add(turn);
                return new ScriptedReply(Policy(turn), DelayMs: PolicyDelayMs);
        }
    }

    public ScriptedTurn[] WorldTurns() { lock (_world) return _world.ToArray(); }
    public (string Session, string Reply)[] WorldReplies() { lock (_world) return _worldReplies.ToArray(); }
    public ScriptedTurn[] OrientationTurns() { lock (_orientation) return _orientation.ToArray(); }
    public ScriptedTurn[] PersonaTurns() { lock (_persona) return _persona.ToArray(); }
    public ScriptedTurn[] PolicyTurns() { lock (_policy) return _policy.ToArray(); }

    /// <summary>The lines of the policy turns' texts, turn by turn.</summary>
    public string[][] PolicyLines() => PolicyTurns().Select(t => (t.Text ?? "").Split('\n')).ToArray();

    /// <summary>The world-state lines the policy was told, as (age in seconds, JSON), in order.</summary>
    public (double Age, string Json)[] Told() => PolicyTurns().Select(t => t.Text ?? "").SelectMany(text => text.Split('\n'))
        .Select(line => Regex.Match(line, @"^world-state \(age (\d+\.\d) s\): (\{.*\})$")).Where(m => m.Success)
        .Select(m => (double.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture), m.Groups[2].Value)).ToArray();

    public GameRun Start(Action<GameDriverConfig>? configure = null, bool world = true, bool orientation = false, bool episode = false, int triggerGapMs = 0,
        bool persona = false)
    {
        // No montage unless a test asks for one: the rig's default frames are bytes, not pictures.
        var config = new GameDriverConfig
        {
            FirstTokenTimeoutMs = 2000, TurnTimeoutMs = 4000, FrameIntervalMs = 50, IdleRecheckMs = 50, WorldModelMinIntervalMs = 100,
            OrientationIntervalS = 3600, PersonaMinIntervalMs = 100, MontageOn = false
        };
        config.Engine.Url = Engine.Url;
        config.Engine.Model = "scripted-model";
        configure?.Invoke(config);
        config.Normalize(new List<string>());
        if (episode) Episode = new EpisodeLog(Log.Folder!);
        var rules = new ActionRules { LookUnit = config.LookUnit, MaxLook = config.MaxLook, PointerSpace = config.PointerSpace };
        SessionEngine NewClient()
        {
            var client = new SessionEngine(Engine.Url, null);
            _clients.Add(client);
            return client;
        }
        EngineStatusClient? load = null;
        if (GovernorPollMs > 0) _clients.Add(load = new EngineStatusClient(Engine.Url, null));
        Run = new GameRun(new RunSettings
        {
            Goal = "reach the exit",
            Driver = config,
            Rules = rules,
            SystemPrompt = SystemPrompt.Build(rules, "a test game", worldState: world),
            Brief = "a test game",
            MaxSeconds = 60,
            KeepAliveMs = 200,
            MonitorMs = 10,
            PausePollMs = 10,
            OrientationTriggerGapMs = triggerGapMs,
            GovernorPollMs = Math.Max(1, GovernorPollMs)
        }, new RunParts
        {
            Engine = NewClient(), Window = Window, Frames = Grabber ?? Frames, Input = Input, User = new VisionLoopTests.Nobody(), Recorder = Log, Episode = Episode,
            WorldEngine = world ? NewClient() : null, OrientationEngine = orientation ? NewClient() : null, PersonaEngine = persona ? NewClient() : null,
            Load = load
        });
        Run.Start();
        return Run;
    }

    public async Task StopAsync()
    {
        await Run!.StopAsync(StopReasons.Stopped, "test end", TimeSpan.FromSeconds(8));
        await Run.Completion.WaitAsync(TimeSpan.FromSeconds(8));
    }

    public async ValueTask DisposeAsync()
    {
        if (Run != null)
        {
            await Run.StopAsync(StopReasons.Stopped, "test end", TimeSpan.FromSeconds(8));
            Run.Abort();
        }
        Episode?.Dispose();
        foreach (var client in _clients) await client.DisposeAsync();
        Engine.Dispose();
        try { Directory.Delete(Log.Folder!, true); } catch (IOException) { /* left to the temp cleaner */ }
    }

    /// <summary>The rig of the test that is running, so that a wait that times out can say what the rig saw.</summary>
    public static readonly AsyncLocal<TierRig?> Current = new();

    /// <summary>
    /// Waits for the rig to get somewhere. The time is generous on purpose: on the development machine a new loopback
    /// connection now and then stalls for seconds, a turn caught by it fails, and the tier tries again after its pause.
    /// </summary>
    public static async Task Until(Func<bool> condition, int timeoutMs = 15000, string what = "condition")
    {
        var end = Environment.TickCount64 + timeoutMs;
        while (!condition())
        {
            if (Environment.TickCount64 >= end) Assert.Fail($"Timed out waiting for: {what} ({Current.Value?.Describe()})");
            await Task.Delay(5);
        }
    }

    public static string Sha(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    /// <summary>TIER_KEEP_EPISODES=&lt;folder&gt; keeps the episodes of the tier tests for the replay harness, each under its name.</summary>
    public static void Keep(string folder, string name)
    {
        if (Environment.GetEnvironmentVariable("TIER_KEEP_EPISODES") is not { Length: > 0 } keep) return;
        var target = Directory.CreateDirectory(Path.Combine(keep, name)).FullName;
        foreach (var file in Directory.GetFiles(folder)) File.Copy(file, Path.Combine(target, Path.GetFileName(file)), overwrite: true);
    }
}
