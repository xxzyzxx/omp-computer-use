using System.Drawing;
using PlaywrightWindows.Mcp.Core;

namespace PlaywrightWindows.Mcp.Game;

/// <summary>What a run is told at its start.</summary>
public sealed class RunSettings
{
    public required string Goal { get; init; }
    public required GameDriverConfig Driver { get; init; }

    /// <summary>The rules without the frame size, which the loop fills in per frame.</summary>
    public required ActionRules Rules { get; init; }

    public required string SystemPrompt { get; init; }

    /// <summary>The profile's description of the game, for the slow tiers' prompts (the policy's is in <see cref="SystemPrompt"/>).</summary>
    public string? Brief { get; init; }

    /// <summary>The least time between an orientation pass and a pass that stillness (an idle policy, a pause) asks for.</summary>
    public int OrientationTriggerGapMs { get; init; } = 10_000;

    public string WindowHandle { get; init; } = "";
    public string Profile { get; init; } = "";
    public int MaxSeconds { get; init; }
    public int MaxSteps { get; init; }

    /// <summary>A request after this long without one keeps the connection open (the server closes it after 30 s).</summary>
    public int KeepAliveMs { get; init; } = 15_000;

    /// <summary>An unreachable engine stops the run after this long.</summary>
    public int EngineGiveUpMs { get; init; } = 30_000;

    /// <summary>How often the pause conditions are checked while a step is in flight.</summary>
    public int MonitorMs { get; init; } = 25;

    /// <summary>How often a paused run looks at its conditions again.</summary>
    public int PausePollMs { get; init; } = 50;

    /// <summary>How often the load governor asks the engine what it is serving.</summary>
    public int GovernorPollMs { get; init; } = 10_000;

    /// <summary>The JPEG quality of an orientation pass's montage (the frames' own quality).</summary>
    public int MontageQuality { get; init; } = 80;
}

/// <summary>The run's collaborators, each behind an interface so the loop runs on fakes in the unit tests.</summary>
public sealed class RunParts
{
    public required IEngine Engine { get; init; }
    public required IGameWindow Window { get; init; }
    public required IFrameGrabber Frames { get; init; }
    public required IDriverInput Input { get; init; }
    public required IUserActivity User { get; init; }
    public required IRunRecorder Recorder { get; init; }

    /// <summary>The episode log (<c>recordEpisode</c>); null records none.</summary>
    public EpisodeLog? Episode { get; init; }

    /// <summary>The world-model tier's own client (<c>worldModelOn</c>); null runs without the tier.</summary>
    public IEngine? WorldEngine { get; init; }

    /// <summary>The orientation tier's own client (<c>orientationOn</c>); null runs without the tier.</summary>
    public IEngine? OrientationEngine { get; init; }

    /// <summary>The persona tier's own client (<c>personaOn</c>); null runs without the tier.</summary>
    public IEngine? PersonaEngine { get; init; }

    /// <summary>The engine's status for the load governor (<c>governorOn</c>); null runs without the governor.</summary>
    public IEngineStatus? Load { get; init; }

    public TimeProvider Time { get; init; } = TimeProvider.System;
}

/// <summary>
/// One run of the look-and-act loop on one game window. A capture timer puts a frame of the game into the run's
/// <see cref="FrameRing"/> every <c>frameIntervalMs</c>; a step takes the newest frame taken after the action before it, sends
/// it as a turn of the engine session, parses the one action line, applies it as a state and records the step, so the loop
/// runs at the capture rate and never sleeps on its own. While the model's last line was <c>.</c> or <c>wait</c>, nothing is
/// held and the picture does not change, a step is an idle step: it sends no turn (the default loop idles). States: running,
/// paused (with a reason), stopped (with a reason and a message). Entering a pause or a stop releases all game input through
/// the input's one release path, at once (also while a turn is in flight: a monitor timer checks the pause conditions every
/// <see cref="RunSettings.MonitorMs"/>), and an action that arrives after that is not applied; frames are taken only while the
/// run is running. The safety rules this class enforces are listed in DESIGN.md, "Run states and safety rules".
/// The run is also the supervisor of the slow tiers (<see cref="WorldModelTier"/>, <see cref="OrientationTier"/>,
/// <see cref="PersonaTier"/>): each runs on a task and a client of its own, a policy step reads what they last published
/// and never waits for them, and only the policy's client pauses or stops the run for the engine. The goal has two
/// levels: the standing goal (from game_start and game_goal, a new long goal of the orientation tier, a persistent impulse
/// of the persona) and the goal the policy pursues, which is the standing goal unless a momentary goal of the persona is in
/// flight; the next orientation pass ends that. What a tier says about the goal is applied by the run, and only while the
/// goal is still the one the tier read when its turn began. Three more things are the supervisor's: the combat burst (a
/// salient damage or death event of the world model makes the policy answer every frame for <c>burstTicks</c> capture
/// ticks and puts the event's text into its next turn), the montage an orientation pass is shown (eight frames of the ring
/// in one picture), and the load governor's slow-down (the capture timer at twice its period, no world turns, while others
/// use the engine).
/// </summary>
public sealed class GameRun
{
    private readonly RunSettings _s;
    private readonly RunParts _p;
    private readonly TimeProvider _time;
    private readonly GameDriverConfig _c;
    private readonly object _lock = new();
    private readonly SemaphoreSlim _wake = new(0);
    private readonly StepStats _stats = new();
    private readonly RunMemory _memory = new();
    private readonly CancellationTokenSource _shutdown = new();
    private readonly FrameRing _ring;
    private readonly CancellationTokenSource _tierStop;
    private FrameProducer? _producer;
    private WorldModelTier? _world;
    private OrientationTier? _orientation;
    private PersonaTier? _persona;
    private LoadGovernor? _governor;
    private Task _loop = Task.CompletedTask;
    private ITimer? _monitor;

    // The capture timer's thread only.
    private Size _captureClient;
    private FrameGeometry _captureGeometry;

    // Shared state, under _lock.
    private RunState _state = RunState.Idle;
    private string? _pauseReason, _stopReason, _message;
    /// <summary>
    /// The goal the policy pursues, the standing goal, and whether the first is a momentary goal of the persona that the
    /// next orientation pass ends (otherwise the two are the same). Under <see cref="_lock"/>.
    /// </summary>
    private string _goal, _standingGoal;
    private bool _momentary;

    /// <summary>
    /// How often the goal the policy pursues was set, and the count of the setting the policy was last told. Counts, not a
    /// flag: a goal set while the turn that tells the goal before it is in flight must not be marked as told by that turn's
    /// answer. Under <see cref="_lock"/>.
    /// </summary>
    private int _goalVersion, _goalTold;

    /// <summary>What the persona wants looked at: a <c>focus:</c> line of the next policy turn. Under <see cref="_lock"/>.</summary>
    private string? _focus;

    /// <summary>
    /// The combat burst: frames up to this number are answered one by one, also an unchanged picture after <c>.</c> or
    /// <c>wait</c> (0: no burst yet). Written under <see cref="_lock"/>, read by the loop without it.
    /// </summary>
    private long _burstUntil;

    /// <summary>The text of the event that began the burst: an <c>alert:</c> line of the next policy turn. Under <see cref="_lock"/>.</summary>
    private string? _alert;
    private int _bursts;

    /// <summary>Montages composed so far (the orientation tier's task only).</summary>
    private int _montages;
    private bool _userPaused;
    private long _userBaseline = long.MinValue, _lastUserInput = long.MinValue;
    private string? _enginePause;
    private long _engineFailedAt, _engineRetryAt;
    private int _backoffMs;
    private int _version;
    private TaskCompletionSource _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private CancellationTokenSource _interrupt = new();
    private long _startedAt, _pausedAt;
    private bool _doneOrFail;

    // Loop state (the loop's thread only, read by the status under _lock where noted).
    private EngineSession? _session;
    private int _messages;

    /// <summary>
    /// The messages a segment start keeps: the system prompt plus the opening exchange (E9: the engine resumes its cache only
    /// where an earlier prompt or reply ended, so truncating to the system prompt alone re-reads it; a kept opening turn is reused).
    /// </summary>
    private int _keep = 1;
    private string? _model;
    private bool _segmentPending = true;
    private string _segmentWhy = "start";
    private int _segments, _segmentTokens;
    private FrameGeometry _geometry;
    private Size _client;
    private bool _haveFrame;
    private DesiredState? _lastState;
    private bool _lastPointer, _lastHeldNothing, _lastIdle;
    private string? _pendingNote;
    private int _steps, _idleSteps, _rejectedInRow, _rejected, _timeoutsInRow, _timeouts, _refusals;
    private string? _sessionDeleted;

    /// <summary>The newest ring frame the loop has looked at; a step only takes a newer one.</summary>
    private long _seenSeq;

    /// <summary>A step's frame was taken after this: the last applied action, or the end of the last pause.</summary>
    private long _freshAfter;

    /// <summary>When the last action was applied, the capture tick of the frame last answered or skipped, and that frame's keyframe.</summary>
    private long _appliedAt, _answeredAt, _sentKeyframe;

    /// <summary>The turn number of the world state the policy was last told; a newer one goes into its next turn.</summary>
    private int _worldTold;

    /// <summary>The policy is in a stretch of idle steps (its first one asked the orientation tier for a pass).</summary>
    private bool _idling;

    public GameRun(RunSettings settings, RunParts parts)
    {
        _s = settings;
        _p = parts;
        _c = settings.Driver;
        _time = parts.Time;
        _goal = _standingGoal = settings.Goal;
        _ring = new FrameRing(_c.RingFrames, _c.ChangeThreshold);
        _tierStop = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token);
    }

    /// <summary>The world-model tier of this run; null when it runs without one.</summary>
    public WorldModelTier? World => _world;

    /// <summary>The orientation tier of this run; null when it runs without one.</summary>
    public OrientationTier? Orientation => _orientation;

    /// <summary>The persona tier of this run; null when it runs without one.</summary>
    public PersonaTier? Persona => _persona;

    /// <summary>The run's frame memory: the newest <c>ringFrames</c> frames the capture timer took.</summary>
    public FrameRing Frames => _ring;

    public RunState State
    {
        get
        {
            lock (_lock) return _state;
        }
    }

    /// <summary>The loop; completes after the stop, once the session is deleted.</summary>
    public Task Completion => _loop;

    /// <summary>Changes whenever the state, the pause reason or the stop changes.</summary>
    public int Version
    {
        get
        {
            lock (_lock) return _version;
        }
    }

    public string? StopReason
    {
        get
        {
            lock (_lock) return _stopReason;
        }
    }

    public void Start()
    {
        lock (_lock)
        {
            if (_state != RunState.Idle) throw new InvalidOperationException("A run starts once.");
            _state = RunState.Running;
            _startedAt = _time.GetTimestamp();
            _userBaseline = _p.User.LastInputTick;
            _p.Input.QuietMouseMoves(1000);
            Changed();
        }
        _p.Recorder.Event("game_run_start", new
        {
            window = _s.WindowHandle,
            profile = _s.Profile,
            goal = _goal,
            max_seconds = _s.MaxSeconds,
            max_steps = _s.MaxSteps,
            frame_width = _c.FrameWidth,
            dead_man_ms = _c.DeadManMs,
            context_budget = _c.ContextBudgetTokens,
            run_dir = _p.Recorder.Folder,
            frame_interval_ms = _c.FrameIntervalMs,
            ring_frames = _c.RingFrames,
            change_threshold = _c.ChangeThreshold,
            episode = _p.Episode != null,
            world_model = _p.WorldEngine != null,
            orientation = _p.OrientationEngine != null,
            persona = _p.PersonaEngine != null,
            montage = _p.OrientationEngine != null && _c.MontageOn,
            burst_ticks = _c.BurstTicks,
            governor = _p.Load != null
        });
        _p.Episode?.Start(new
        {
            driver = DriverHost.Version,
            goal = _goal,
            window = _s.WindowHandle,
            profile = _s.Profile,
            frame_width = _c.FrameWidth,
            frame_format = _c.FrameFormat,
            frame_interval_ms = _c.FrameIntervalMs,
            ring_frames = _c.RingFrames,
            change_threshold = _c.ChangeThreshold,
            idle_recheck_ms = _c.IdleRecheckMs,
            pointer_settle_ms = _c.PointerSettleMs
        });
        _monitor = _time.CreateTimer(_ => Monitor(), null, TimeSpan.FromMilliseconds(_s.MonitorMs), TimeSpan.FromMilliseconds(_s.MonitorMs));
        _producer = new FrameProducer(_ring, _p.Frames, _time, _c.FrameIntervalMs, CaptureGeometry, _p.Episode == null ? null : _p.Episode.Frame, CaptureFailed);
        _producer.Start();
        if (_p.Load != null)
        {
            _governor = new LoadGovernor(_p.Load, OwnTurns, Governed, _p.Recorder, _time, RunMs, _s.GovernorPollMs);
        }
        if (_p.WorldEngine != null)
        {
            // While the governor has slowed the run for the load of others, the world model takes no turns.
            _world = new WorldModelTier(_c, _s.Brief, _p.WorldEngine, _ring, _p.Episode, _p.Recorder, _time, RunMs, _s.KeepAliveMs,
                _governor == null ? null : () => _governor.Slowed);
        }
        if (_p.PersonaEngine != null)
        {
            _persona = new PersonaTier(_c, _s.Brief, _p.PersonaEngine, _world, _p.Episode, _p.Recorder, _time, RunMs, CurrentGoal, ApplyImpulse, _s.KeepAliveMs);
            _persona.Start(_tierStop.Token);
        }
        if (_world != null)
        {
            // A salient event of the world model begins the combat burst when it is damage or death, and is the persona's
            // stimulus (without a world model only game_say is).
            _world.SalientPublished = Salient;
            _world.Start(_tierStop.Token);
        }
        if (_p.OrientationEngine != null)
        {
            _orientation = new OrientationTier(_c, _s.Brief, _p.OrientationEngine, _world, _p.Episode, _p.Recorder, _time, RunMs, CurrentGoal, SettleGoal,
                () => State == RunState.Running, _s.KeepAliveMs, _s.OrientationTriggerGapMs, _persona, _c.MontageOn ? ComposeMontage : null);
            _orientation.Start(_tierStop.Token);
        }
        _governor?.Start(_tierStop.Token);
        _loop = Task.Run(LoopAsync);
    }

    /// <summary>The salient events of a world reply, on the world tier's task: the burst first, then the persona's stimulus.</summary>
    private void Salient(IReadOnlyList<WorldEvent> events)
    {
        Burst(events);
        _persona?.Salient(events);
    }

    /// <summary>The line of the run log that says a burst began.</summary>
    public const string BurstLog = "burst";

    /// <summary>
    /// The combat burst. A salient damage or death event means the next seconds decide: for the next <c>burstTicks</c>
    /// capture ticks the policy answers every frame (no idle step, no wait for an unchanged picture's recheck time), and
    /// the event's text is an <c>alert:</c> line of its next turn. A further such event while a burst runs starts the count
    /// again. The burst takes hold with the next captured frame.
    /// </summary>
    private void Burst(IReadOnlyList<WorldEvent> events)
    {
        if (_c.BurstTicks <= 0) return;
        var hits = events.Where(e => e.Salient && e.Kind is "damage" or "death").ToList();
        if (hits.Count == 0) return;
        var text = string.Join("; ", hits.Select(e => $"{e.Kind}: {PersonaTier.Line(e.Text, WorldModelPrompt.EventChars)}"));
        long from, until;
        int number;
        lock (_lock)
        {
            from = _ring.LastSeq;
            until = from + _c.BurstTicks;
            Volatile.Write(ref _burstUntil, until);
            _alert = "alert: " + text;
            number = ++_bursts;
        }
        _p.Recorder.Tier(BurstLog, new { burst = number, at_ms = Math.Round(RunMs(), 1), events = text, ticks = _c.BurstTicks, after_frame = from, until_frame = until });
    }

    /// <summary>The run's own turns the engine may be counting: in flight now, or ended at or after <paramref name="since"/>.</summary>
    private int OwnTurns(long since)
    {
        var own = 0;
        foreach (var engine in new[] { _p.Engine, _p.WorldEngine, _p.OrientationEngine, _p.PersonaEngine })
        {
            if (engine != null && (engine.TurnInFlight || engine.LastTurnEnd >= since)) own++;
        }
        return own;
    }

    /// <summary>The load governor's word: the capture timer at twice its period while others use the engine, at its own again after.</summary>
    private void Governed(bool slowed)
    {
        if (_producer is { } producer) producer.IntervalMs = slowed ? _c.FrameIntervalMs * 2 : _c.FrameIntervalMs;
    }

    /// <summary>
    /// The montage of an orientation pass (on that tier's task): eight frames sampled evenly from the ring, in one picture
    /// of the newest frame's size, each with its time in the run. Null when the ring is empty or none of its frames can be
    /// drawn; the pass is then text only. With an episode log the picture is written beside the frames.
    /// </summary>
    private MontagePicture? ComposeMontage()
    {
        var start = _time.GetTimestamp();
        var sample = Montage.Sample(_ring.Snapshot());
        if (sample.Count == 0) return null;
        var newest = sample[^1];
        var times = sample.Select(f => Math.Max(0, Ms(_startedAt, f.Timestamp) / 1000)).ToArray();
        byte[]? bytes;
        try
        {
            bytes = Montage.Compose(sample, times.Select(Montage.Caption).ToArray(), newest.Width, newest.Height, _s.MontageQuality);
        }
        catch (Exception ex) when (ex is ArgumentException or System.Runtime.InteropServices.ExternalException or InvalidOperationException or OutOfMemoryException)
        {
            Console.Error.WriteLine($"montage not composed: {ex.GetType().Name}: {ex.Message}");
            bytes = null;
        }
        if (bytes == null) return null;
        var number = ++_montages;
        var montage = new MontagePicture(new FrameEntry
        {
            Seq = number,
            Timestamp = _time.GetTimestamp(),
            Utc = _time.GetUtcNow().UtcDateTime,
            Encoded = bytes,
            MimeType = "image/jpeg",
            Width = newest.Width,
            Height = newest.Height,
            Method = "montage",
            File = EpisodeLog.MontageFile(number)
        }, sample.Select(f => f.Seq).ToArray(), times, _time.GetElapsedTime(start).TotalMilliseconds);
        _p.Episode?.Montage(montage);
        return montage;
    }

    private double RunMs() => _time.GetElapsedTime(_startedAt).TotalMilliseconds;

    private GoalView CurrentGoal()
    {
        lock (_lock) return View();
    }

    /// <summary>The goal as a tier reads it; under <see cref="_lock"/>.</summary>
    private GoalView View() => new(_goal, _standingGoal, _momentary);

    /// <summary>
    /// The capture timer's question before every tick: the geometry of the frame to take, or null while none is taken (the run
    /// is paused or stopped, the window is gone or minimized). Frames of a game that is not in front are never taken: without
    /// Windows.Graphics.Capture such a frame would show whatever covers it.
    /// </summary>
    private FrameGeometry? CaptureGeometry()
    {
        lock (_lock)
        {
            if (_state != RunState.Running) return null;
        }
        var probe = _p.Window.Probe();
        if (!probe.Exists || probe.Minimized || probe.ClientWidth <= 0 || probe.ClientHeight <= 0) return null;
        var client = new Size(probe.ClientWidth, probe.ClientHeight);
        if (client != _captureClient)
        {
            _captureClient = client;
            _captureGeometry = FrameGeometry.For(client, _c.FrameWidth, _c.FrameGrid);
        }
        return _captureGeometry;
    }

    /// <summary>Ten captures in a row failed (they are tried again every <see cref="FrameProducer.RetryMs"/>): the run cannot see the game.</summary>
    private void CaptureFailed(int inRow, string message)
    {
        if (inRow >= 10) Stop(StopReasons.Error, $"no frame could be taken ({message})");
    }

    /// <summary>
    /// game_start on a paused run: a pause by user input or by the engine ends now; a window that is not in front or minimized
    /// keeps the run paused until a person brings it back (the driver never takes the foreground back, S2).
    /// </summary>
    public void Resume()
    {
        lock (_lock)
        {
            if (_state != RunState.Paused) return;
            _userPaused = false;
            _userBaseline = _p.User.LastInputTick;
            if (_enginePause != null)
            {
                _enginePause = null;
                _engineRetryAt = 0;
            }
            Wake();
        }
        Evaluate(_p.Window.Probe(), "game_start");
    }

    /// <summary>game_goal: a new standing goal, which also ends a momentary goal of the persona.</summary>
    public void SetGoal(string goal)
    {
        lock (_lock)
        {
            _standingGoal = goal;
            _momentary = false;
            AssignGoal(goal);
        }
    }

    /// <summary>
    /// An orientation pass's word on the goal, applied only while the goal still is what the pass read
    /// (<paramref name="seen"/>): a goal set while the pass was in flight is not replaced by its answer. A new long goal
    /// becomes the standing goal and the goal the policy pursues (naming the persona's momentary goal makes that one the
    /// standing goal). Without one, a momentary goal in flight ends and the standing goal counts again. The policy is told
    /// through the same path as after game_goal.
    /// </summary>
    internal GoalSettled SettleGoal(GoalView seen, string? newLongGoal)
    {
        lock (_lock)
        {
            if (View() != seen)
            {
                var hadWord = seen.Momentary || (newLongGoal != null && !string.Equals(newLongGoal, seen.Standing, StringComparison.Ordinal));
                return new GoalSettled(hadWord ? "goal kept: it was replaced during the pass" : null, _goal, null, null);
            }
            if (newLongGoal != null && !string.Equals(newLongGoal, _standingGoal, StringComparison.Ordinal))
            {
                var same = string.Equals(_goal, newLongGoal, StringComparison.Ordinal);
                var was = same ? _standingGoal : _goal;
                _standingGoal = newLongGoal;
                _momentary = false;
                if (same) Changed();
                else AssignGoal(newLongGoal);
                return new GoalSettled("goal: " + newLongGoal, newLongGoal, was, null);
            }
            if (_momentary)
            {
                var was = _goal;
                _momentary = false;
                AssignGoal(_standingGoal);
                return new GoalSettled("goal: " + _standingGoal + " (the standing goal again)", _standingGoal, was, "momentary_over");
            }
            return new GoalSettled(null, _goal, null, null);
        }
    }

    /// <summary>
    /// The supervisor's part of a persona turn: what the run does with the impulse, and the text of that for the turn's
    /// record (null: nothing). A goal goes through the same path as after game_goal, and only while the goal still is what
    /// the turn read (<paramref name="seen"/>); a persistent one becomes the standing goal, a momentary one counts until
    /// the next orientation pass. An attention impulse becomes a <c>focus:</c> line of the next policy turn; a note joins
    /// the run's notes, where the policy's own <c># note</c> goes. A goal impulse that names its goal as <c>target</c>
    /// is a goal all the same: the format has both fields for every kind, and the live model was seen to pick that one.
    /// </summary>
    internal string? ApplyImpulse(PersonaImpulse impulse, GoalView seen)
    {
        switch (impulse.Kind)
        {
            case PersonaPrompt.GoalChange or PersonaPrompt.GoalAdjust:
                if ((impulse.NewGoal ?? impulse.Target) is not { } goal) return "nothing: the impulse names no new_goal";
                var persistent = impulse.Durability == PersonaPrompt.Persistent;
                string was;
                lock (_lock)
                {
                    if (View() != seen) return "goal kept: it was replaced during the turn";
                    var same = string.Equals(_goal, goal, StringComparison.Ordinal);
                    // Already the goal, and nothing to make of it: a momentary goal stays momentary, a standing one standing.
                    if (same && !(persistent && _momentary)) return "goal unchanged";
                    was = same ? _standingGoal : _goal;
                    if (persistent) _standingGoal = goal;
                    // A momentary goal that is the standing goal is no override: the standing goal simply counts again.
                    _momentary = !persistent && !string.Equals(goal, _standingGoal, StringComparison.Ordinal);
                    if (same) Changed();
                    else AssignGoal(goal);
                }
                _p.Recorder.Event(OrientationTier.GoalEvent, new { by = EpisodeTiers.Persona, kind = impulse.Kind, durability = impulse.Durability, goal, was });
                return $"goal: {goal} ({impulse.Durability})";
            case PersonaPrompt.Attention:
                if (impulse.Target is not { } target) return "nothing: the impulse names no target";
                lock (_lock)
                {
                    _focus = PersonaTier.Line(target, PersonaPrompt.TargetChars);
                    Changed();
                }
                return "focus: " + target;
            case PersonaPrompt.Note:
                if (impulse.Target is not { } note) return "nothing: the impulse names no target";
                lock (_lock)
                {
                    _memory.AddNote(PersonaTier.Line(note, PersonaPrompt.TargetChars));
                    Changed();
                }
                return "note: " + note;
            default:
                return null;
        }
    }

    /// <summary>
    /// game_say: a line of the player for the persona. Answers with the persona's reply, or as queued when the reply does not
    /// come within <paramref name="wait"/> (it then shows in the status, and its turn is an <c>impulse</c> record of the
    /// episode). Null when the run has no persona tier. Text is not input: nothing here touches the game or the pause states.
    /// </summary>
    public async Task<PersonaSayResult?> SayAsync(string text, string source, TimeSpan wait)
    {
        if (_persona is not { } persona) return null;
        var say = persona.Say(text, source);
        PersonaSayResult result;
        try
        {
            var outcome = await say.Answer.WaitAsync(wait, _time);
            result = new PersonaSayResult(false, outcome.Answer, outcome.Error);
        }
        catch (TimeoutException)
        {
            result = new PersonaSayResult(true, null, null);
        }
        _p.Episode?.Say(new EpisodeSay
        {
            Text = say.Text,
            Source = source,
            Speech = result.Answer?.Speech,
            Impulse = result.Answer?.Impulse.ToJson(),
            Queued = result.Queued
        });
        return result;
    }

    private void AssignGoal(string goal)
    {
        _goal = goal;
        _goalVersion++;
        Changed();
    }

    /// <summary>Stops the run (once): input is released at once; the loop ends after its turn in flight and deletes the session.</summary>
    public void Stop(string reason, string? message)
    {
        lock (_lock)
        {
            if (_state == RunState.Stopped) return;
            _state = RunState.Stopped;
            _stopReason = reason;
            _message = message;
            _doneOrFail = reason is StopReasons.Done or StopReasons.Failed;
            _p.Input.ReleaseAll();
            Changed();
            _interrupt.Cancel();
        }
    }

    /// <summary>Stops and waits for the loop (bounded); the run's status afterwards.</summary>
    public async Task StopAsync(string reason, string? message, TimeSpan wait)
    {
        Stop(reason, message);
        try
        {
            await _loop.WaitAsync(wait);
        }
        catch (TimeoutException)
        {
            // The turn in flight is still running; its result will not be applied.
        }
    }

    /// <summary>Waits until <see cref="Version"/> moves past <paramref name="seen"/> or the time runs out.</summary>
    public async Task WaitForChangeAsync(int seen, TimeSpan timeout, CancellationToken cancel)
    {
        Task changed;
        lock (_lock)
        {
            if (_version != seen) return;
            changed = _changed.Task;
        }
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        var delay = Task.Delay(timeout, _time, cts.Token);
        await Task.WhenAny(changed, delay);
        cts.Cancel();
        cancel.ThrowIfCancellationRequested();
    }

    /// <summary>Hard shutdown: the turn in flight is abandoned too.</summary>
    public void Abort() => _shutdown.Cancel();

    // ----- state transitions -----

    private void Changed()
    {
        _version++;
        var old = _changed;
        _changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        old.TrySetResult();
        Wake();
    }

    private void Wake()
    {
        if (_wake.CurrentCount == 0) _wake.Release();
    }

    /// <summary>
    /// Decides from the window and the person's input whether the run should stop (window gone or no longer a game, S1), pause
    /// (minimized, not in front, user input, engine) or run, and moves it there. Called by the loop before every step and by
    /// the monitor timer while a step is in flight.
    /// </summary>
    private void Evaluate(WindowProbe probe, string by)
    {
        if (!probe.Exists)
        {
            Stop(StopReasons.WindowGone, "the game window is gone");
            return;
        }
        if (!probe.IsGame)
        {
            Stop(StopReasons.WindowGone, "the window no longer matches a game profile");
            return;
        }
        string? pause;
        string? resumedFrom = null;
        long pausedMs = 0;
        var leftRunning = false;
        lock (_lock)
        {
            if (_state is RunState.Stopped or RunState.Idle) return;
            var now = _p.User.NowTick;
            var last = _p.User.LastInputTick;
            if (last != long.MinValue && last > _userBaseline && last != _lastUserInput)
            {
                _lastUserInput = last;
                _userPaused = true;
            }
            if (_userPaused && _c.ResumeAfterIdleMs > 0 && now - _lastUserInput >= _c.ResumeAfterIdleMs)
            {
                _userPaused = false;
                _userBaseline = _lastUserInput;
            }
            pause = probe.Minimized ? PauseReasons.Minimized
                : !probe.Foreground ? PauseReasons.NotForeground
                : _userPaused ? PauseReasons.UserInput
                : _enginePause;
            if (pause != null)
            {
                if (_state == RunState.Running)
                {
                    _state = RunState.Paused;
                    _pauseReason = pause;
                    _pausedAt = _time.GetTimestamp();
                    _p.Input.ReleaseAll();
                    Changed();
                    _interrupt.Cancel();
                    leftRunning = true;
                }
                else if (_pauseReason != pause)
                {
                    _pauseReason = pause;
                    Changed();
                }
                else
                {
                    return;
                }
            }
            else if (_state == RunState.Paused)
            {
                resumedFrom = _pauseReason;
                pausedMs = (long)_time.GetElapsedTime(_pausedAt).TotalMilliseconds;
                _state = RunState.Running;
                _pauseReason = null;
                _interrupt.Dispose();
                _interrupt = new CancellationTokenSource();
                Changed();
            }
            else
            {
                return;
            }
        }
        if (pause != null)
        {
            _p.Recorder.Event("game_run_pause", new { reason = pause, step = Volatile.Read(ref _steps), by });
            // The loop falls still: time for the long view to consolidate (not when the engine is why it fell still).
            if (leftRunning && pause is not (PauseReasons.EngineUnavailable or PauseReasons.EngineSlow)) _orientation?.Trigger(OrientationTier.PauseTrigger);
        }
        else
        {
            _p.Recorder.Event("game_run_resume", new { after = resumedFrom, paused_ms = pausedMs, step = Volatile.Read(ref _steps), by });
        }
    }

    /// <summary>The monitor timer: pause conditions while a step is in flight, and mouse moves kept from counting as the person.</summary>
    private void Monitor()
    {
        try
        {
            RunState state;
            lock (_lock) state = _state;
            if (state == RunState.Stopped)
            {
                _monitor?.Dispose();
                return;
            }
            _p.Input.QuietMouseMoves(1000);
            if (state == RunState.Running) Evaluate(_p.Window.Probe(), "monitor");
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"game run monitor failed: {ex.Message}");
        }
    }

    /// <summary>
    /// Pauses for the engine (unreachable, or three slow turns in a row) with a growing backoff before the next try. The time of
    /// the first failure is kept until a turn succeeds, so an engine that answers probes but fails every turn still stops the
    /// run after <see cref="RunSettings.EngineGiveUpMs"/>.
    /// </summary>
    private void EnginePause(string reason)
    {
        lock (_lock)
        {
            var now = _time.GetTimestamp();
            if (_engineFailedAt == 0)
            {
                _engineFailedAt = now;
                _backoffMs = reason == PauseReasons.EngineSlow ? 2000 : 250;
            }
            else
            {
                _backoffMs = Math.Min(Math.Max(_backoffMs, 250) * 2, reason == PauseReasons.EngineSlow ? 15_000 : 4000);
            }
            _enginePause = reason;
            _engineRetryAt = now + _backoffMs * _time.TimestampFrequency / 1000;
        }
        Evaluate(_p.Window.Probe(), "engine");
    }

    /// <summary>The engine answered a probe: the pause ends; the first failure's time stays until a turn succeeds.</summary>
    private void ClearEnginePause()
    {
        lock (_lock) _enginePause = null;
    }

    /// <summary>A turn or a session creation succeeded.</summary>
    private void EngineHealthy()
    {
        lock (_lock)
        {
            _enginePause = null;
            _engineFailedAt = 0;
        }
    }

    /// <summary>True when the engine has been failing for longer than <see cref="RunSettings.EngineGiveUpMs"/>.</summary>
    private bool EngineGivenUp()
    {
        lock (_lock) return _engineFailedAt != 0 && _time.GetElapsedTime(_engineFailedAt).TotalMilliseconds >= _s.EngineGiveUpMs;
    }

    // ----- the loop -----

    private async Task LoopAsync()
    {
        try
        {
            while (true)
            {
                RunState state;
                lock (_lock) state = _state;
                if (state == RunState.Stopped) break;
                if (CheckCaps()) continue;
                var probe = _p.Window.Probe();
                Evaluate(probe, "step");
                lock (_lock) state = _state;
                if (state == RunState.Stopped) break;
                if (state == RunState.Paused)
                {
                    await PausedAsync();
                    // What the ring took before the pause is not the picture the run comes back to.
                    _freshAfter = _time.GetTimestamp();
                    continue;
                }
                if (!await EnsureSessionAsync()) continue;
                await StepAsync(probe);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !_shutdown.IsCancellationRequested)
        {
            Stop(StopReasons.Error, $"{ex.GetType().Name}: {ex.Message}");
        }
        catch (OperationCanceledException)
        {
            Stop(StopReasons.Stopped, "shut down");
        }
        finally
        {
            _monitor?.Dispose();
            _p.Input.ReleaseAll();
            _tierStop.Cancel();
            if (_governor != null) await _governor.StopAsync();
            if (_world != null) await _world.StopAsync();
            if (_persona != null) await _persona.StopAsync();
            if (_orientation != null) await _orientation.StopAsync();
            if (_producer != null) await _producer.DisposeAsync();
            await DeleteSessionAsync();
            string? reason, message;
            lock (_lock)
            {
                reason = _stopReason;
                message = _message;
            }
            _p.Recorder.Event("game_run_stop", new
            {
                reason,
                message,
                steps = _steps,
                segments = _segments,
                unreadable = _rejected,
                timeouts = _timeouts,
                refusals = _refusals,
                connections = _p.Engine.ConnectionsOpened,
                elapsed_s = Math.Round(_time.GetElapsedTime(_startedAt).TotalSeconds, 1),
                session_deleted = _sessionDeleted,
                idle_steps = _idleSteps,
                frames = _ring.LastSeq,
                world_turns = _world?.Turns,
                orientation_passes = _orientation?.Passes,
                persona_turns = _persona?.Turns,
                prediction_misses = _world?.PredictionMisses,
                bursts = Volatile.Read(ref _bursts),
                governor_polls = _governor?.Polls,
                governor_slowdowns = _governor?.Slowdowns
            });
        }
    }

    /// <summary>S8: the run's time and step caps.</summary>
    private bool CheckCaps()
    {
        if (_s.MaxSeconds > 0 && _time.GetElapsedTime(_startedAt).TotalSeconds >= _s.MaxSeconds)
        {
            Stop(StopReasons.MaxSeconds, $"ran {_s.MaxSeconds} s");
            return true;
        }
        if (_s.MaxSteps > 0 && _steps >= _s.MaxSteps)
        {
            Stop(StopReasons.MaxSteps, $"ran {_s.MaxSteps} steps");
            return true;
        }
        return false;
    }

    private async Task PausedAsync()
    {
        string? enginePause;
        long retryAt;
        lock (_lock)
        {
            enginePause = _enginePause;
            retryAt = _engineRetryAt;
        }
        var now = _time.GetTimestamp();
        if (enginePause != null && now >= retryAt)
        {
            if (enginePause == PauseReasons.EngineSlow)
            {
                // Try again: the next step's turn is the probe; another timeout pauses again with a longer backoff.
                ClearEnginePause();
            }
            else
            {
                try
                {
                    if (_session != null) await _p.Engine.GetSessionAsync(_session.Id, _shutdown.Token);
                    else await _p.Engine.ResolveModelAsync(_shutdown.Token);
                    ClearEnginePause();
                }
                catch (EngineException ex) when (ex.Failure is EngineFailure.SessionGone or EngineFailure.ModelGone)
                {
                    LoseSession(ex.Failure == EngineFailure.ModelGone);
                    ClearEnginePause();
                }
                catch (EngineException ex) when (ex.Failure == EngineFailure.Unauthorized)
                {
                    Stop(StopReasons.EngineUnauthorized, ex.Message);
                    return;
                }
                catch (EngineException ex)
                {
                    if (EngineGivenUp())
                    {
                        Stop(StopReasons.EngineUnavailable, $"the engine did not answer for {_s.EngineGiveUpMs / 1000} s ({ex.Message})");
                        return;
                    }
                    EnginePause(PauseReasons.EngineUnavailable);
                }
            }
        }
        else if (_session != null && enginePause == null && _time.GetElapsedTime(_p.Engine.LastRequestTimestamp).TotalMilliseconds >= _s.KeepAliveMs)
        {
            await KeepAliveAsync();
        }
        await WaitAsync(_s.PausePollMs);
    }

    /// <summary>A GET of the session while nothing else goes out: keeps the connection open and notices a session that is gone.</summary>
    private async Task KeepAliveAsync()
    {
        try
        {
            await _p.Engine.GetSessionAsync(_session!.Id, _shutdown.Token);
        }
        catch (EngineException ex) when (ex.Failure is EngineFailure.SessionGone or EngineFailure.ModelGone)
        {
            LoseSession(ex.Failure == EngineFailure.ModelGone);
        }
        catch (EngineException ex) when (ex.Failure is EngineFailure.Unavailable or EngineFailure.ServerError)
        {
            EnginePause(PauseReasons.EngineUnavailable);
        }
        catch (EngineException ex) when (ex.Failure == EngineFailure.Unauthorized)
        {
            Stop(StopReasons.EngineUnauthorized, ex.Message);
        }
    }

    private async Task WaitAsync(int ms)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token);
        var wake = _wake.WaitAsync(cts.Token);
        var delay = Task.Delay(TimeSpan.FromMilliseconds(ms), _time, cts.Token);
        await Task.WhenAny(wake, delay);
        cts.Cancel();
        try
        {
            await wake;
        }
        catch (OperationCanceledException)
        {
            // the delay ended first
        }
        _shutdown.Token.ThrowIfCancellationRequested();
    }

    /// <summary>The user text of the opening exchange; its reply is whatever the model answers and is never applied.</summary>
    internal const string OpeningText = "Ready? Answer with one line: ok";

    /// <summary>The outcome of a step that sent no turn.</summary>
    internal const string IdleOutcome = "idle";

    private void LoseSession(bool modelGone)
    {
        _session = null;
        if (modelGone && _c.Engine.Model == null) _model = null;
        _segmentPending = true;
        _segmentWhy = modelGone ? "model_gone" : "session_gone";
    }

    private async Task<bool> EnsureSessionAsync()
    {
        if (_session != null) return true;
        try
        {
            _model ??= _c.Engine.Model ?? await _p.Engine.ResolveModelAsync(_shutdown.Token);
            _session = await _p.Engine.CreateSessionAsync(new SessionSpec(_model, _s.SystemPrompt, _c.MaxTokens, _c.Temperature), _shutdown.Token);
            _messages = _session.Messages;
            _keep = _messages;
            _segmentPending = true;
            _p.Episode?.Exchange(new EpisodeExchange
            {
                Kind = EpisodeKinds.Policy,
                Tier = EpisodeTiers.Policy,
                Op = EpisodeOps.Create,
                Session = _session.Id,
                Request = _p.Engine.LastSent,
                Reply = new { id = _session.Id, messages = _session.Messages, model = _session.Model }
            });
            try
            {
                // The opening exchange: one text-only turn whose end is the cache point every later segment starts from.
                var opening = await _p.Engine.TurnAsync(_session.Id, new TurnRequest(default, "", OpeningText, _c.FirstTokenTimeoutMs * 4, _c.TurnTimeoutMs * 4),
                    _shutdown.Token);
                _messages = opening.SessionMessages ?? _messages + 2;
                _keep = _messages;
                _p.Episode?.Exchange(PolicyTurn(_session.Id, _p.Engine.LastSent, null, opening, null) with { Step = 0, Result = "opening" });
            }
            catch (EngineException ex) when (ex.Failure is EngineFailure.FirstTokenTimeout or EngineFailure.TurnTimeout or EngineFailure.Malformed)
            {
                // Without it a segment start only costs a re-read of the system prompt.
                _p.Episode?.Exchange(PolicyTurn(_session.Id, _p.Engine.LastSent, null, null, "engine:" + Name(ex.Failure)) with { Step = 0, Result = "opening" });
            }
            EngineHealthy();
            return true;
        }
        catch (EngineException ex)
        {
            HandleEngineFailure(ex);
            return false;
        }
    }

    private void HandleEngineFailure(EngineException ex)
    {
        switch (ex.Failure)
        {
            case EngineFailure.Unauthorized:
                Stop(StopReasons.EngineUnauthorized, ex.Message);
                break;
            case EngineFailure.Unavailable or EngineFailure.ServerError:
                if (EngineGivenUp())
                {
                    Stop(StopReasons.EngineUnavailable, $"the engine did not answer for {_s.EngineGiveUpMs / 1000} s ({ex.Message})");
                }
                else
                {
                    EnginePause(PauseReasons.EngineUnavailable);
                }
                break;
            case EngineFailure.SessionGone or EngineFailure.ModelGone:
                if (ex.Failure == EngineFailure.ModelGone && _c.Engine.Model != null && _session == null)
                {
                    Stop(StopReasons.EngineUnavailable, $"the model {_c.Engine.Model} is gone ({ex.Message})");
                    break;
                }
                LoseSession(ex.Failure == EngineFailure.ModelGone);
                break;
            default:
                Stop(StopReasons.Error, ex.Message);
                break;
        }
    }

    private CancellationToken InterruptToken()
    {
        lock (_lock) return _interrupt.Token;
    }

    /// <summary>
    /// The frame a step answers: the newest frame of the ring that the loop has not looked at yet, of the step's geometry and
    /// taken after the action before it was applied (the model must see what its line did). The step's two waits are kept on
    /// the ring. After a pointer action a frame that shows no change from the frame last sent is passed over unless it was
    /// taken at least <c>pointerSettleMs</c> after the action. After a line that held nothing, a frame that shows no change is
    /// held back until <c>idleRecheckMs</c> after the frame last answered or skipped, and is then returned with
    /// <c>WaitedOut</c> (the caller skips the turn or sends the unchanged picture once more); a frame that shows a change
    /// returns at once. "No change" is the change detector's verdict: the frame has the keyframe of the frame last sent.
    /// A null frame: the client area changed under the step, and the loop looks at the window again.
    /// </summary>
    private async Task<(FrameEntry? Frame, bool WaitedOut)> NextFrameAsync(long stepStart, CancellationToken cancel)
    {
        var settle = _haveFrame && _lastPointer;
        var recheck = _haveFrame && !_lastPointer && _lastHeldNothing;
        var settledFrom = _appliedAt + Ticks(_c.PointerSettleMs);
        var recheckAt = _answeredAt + Ticks(_c.IdleRecheckMs);
        FrameEntry? held = null;
        while (true)
        {
            var timeout = Timeout.InfiniteTimeSpan;
            if (held != null)
            {
                var now = _time.GetTimestamp();
                if (now >= recheckAt) return (held, true);
                timeout = _time.GetElapsedTime(now, recheckAt);
            }
            var entry = await _ring.NextAsync(_seenSeq, timeout, _time, cancel);
            if (entry == null) return (held, true);
            _seenSeq = entry.Seq;
            if (entry.Timestamp < _freshAfter) continue;
            if (entry.Geometry != _geometry)
            {
                if (entry.Timestamp >= stepStart) return (null, false);
                continue;
            }
            // In a combat burst every frame is answered: an unchanged picture is not held back for its recheck time.
            if (!settle && (!recheck || entry.Seq <= Volatile.Read(ref _burstUntil))) return (entry, false);
            if (entry.Keyframe != _sentKeyframe) return (entry, false);
            if (settle)
            {
                if (entry.Timestamp >= settledFrom) return (entry, false);
                continue;
            }
            held = entry;
        }
    }

    private long Ticks(int ms) => ms * _time.TimestampFrequency / 1000;

    private async Task StepAsync(WindowProbe probe)
    {
        var stepStart = _time.GetTimestamp();
        var client = new Size(probe.ClientWidth, probe.ClientHeight);
        if (client != _client)
        {
            var first = _client.IsEmpty;
            _client = client;
            _geometry = FrameGeometry.For(client, _c.FrameWidth, _c.FrameGrid);
            _haveFrame = false;
            if (!first)
            {
                _segmentPending = true;
                _segmentWhy = "frame_size";
            }
        }
        var sessionId = _session!.Id;
        double truncateMs = 0;
        if (_segmentPending && _messages > _keep)
        {
            var t0 = _time.GetTimestamp();
            try
            {
                _messages = await TruncateAsync(sessionId, _keep, _segmentWhy);
            }
            catch (EngineException ex)
            {
                HandleEngineFailure(ex);
                return;
            }
            truncateMs = _time.GetElapsedTime(t0).TotalMilliseconds;
        }

        // The frame, from the ring: after a pointer action one that shows the change (or was taken once the picture had time to
        // settle); after a line that held nothing, a changed one, or an unchanged one once the recheck time has run out (a
        // static menu must not fill the context).
        var waitStart = _time.GetTimestamp();
        FrameEntry? picked;
        bool waitedOut;
        try
        {
            (picked, waitedOut) = await NextFrameAsync(stepStart, InterruptToken());
        }
        catch (OperationCanceledException) when (!_shutdown.IsCancellationRequested)
        {
            return; // paused or stopped during the wait
        }
        if (picked is not { } frame) return;
        var frameWaitMs = _time.GetElapsedTime(waitStart).TotalMilliseconds;

        bool news;
        lock (_lock)
        {
            news = _goalVersion != _goalTold || _focus != null;
        }
        // A world state the policy has not been told that carries a salient event is news too: the watcher saw what the
        // change gate did not (the gate looks at the whole picture; a heart less is a few pixels).
        if (_world?.Latest is { Salient: true } salient && salient.Turn != _worldTold) news = true;
        // In a combat burst there are no idle steps: the policy answers every frame until the burst's ticks are over.
        var burst = frame.Seq <= Volatile.Read(ref _burstUntil);
        if (waitedOut && _lastIdle && !news && !burst && _pendingNote == null)
        {
            // The default loop idles: the model's last line was "." or "wait", nothing is held, the picture has not changed for
            // the recheck time and there is nothing new to tell, so its answer would be the same line. No turn is sent.
            _answeredAt = frame.Timestamp;
            _idleSteps++;
            if (!_idling)
            {
                _idling = true;
                _orientation?.Trigger(OrientationTier.IdleTrigger);
            }
            var idleCapture = new StepCapture(frame.Seq, frame.Utc, Ms(frame.Timestamp, _time.GetTimestamp()), frame.Changed, frame.Diff);
            Record(stepStart, frame, idleCapture, frameWaitMs, null, null, IdleOutcome, 0, "");
            _p.Episode?.Exchange(new EpisodeExchange { Kind = EpisodeKinds.Policy, Tier = EpisodeTiers.Policy, Op = EpisodeOps.Idle, Session = sessionId, Frame = frame });
            // No request goes out while the run idles: keep the connection (the server closes an idle one after 30 s).
            if (_time.GetElapsedTime(_p.Engine.LastRequestTimestamp).TotalMilliseconds >= _s.KeepAliveMs) await KeepAliveAsync();
            return;
        }

        _idling = false;
        var segmentStart = _segmentPending;
        string text;
        int goalSent;
        int worldSent;
        string? focusSent, alertSent;
        lock (_lock)
        {
            text = ComposeText(segmentStart, out goalSent, out worldSent, out focusSent, out alertSent);
        }
        var countBefore = _messages;
        var capture = new StepCapture(frame.Seq, frame.Utc, Ms(frame.Timestamp, _time.GetTimestamp()), frame.Changed, frame.Diff);
        TurnResult turn;
        try
        {
            turn = await _p.Engine.TurnAsync(sessionId, new TurnRequest(frame.Encoded, frame.MimeType, text.Length == 0 ? null : text,
                _c.FirstTokenTimeoutMs, _c.TurnTimeoutMs), _shutdown.Token);
        }
        catch (EngineException ex)
        {
            var failure = "engine:" + Name(ex.Failure);
            _p.Episode?.Exchange(PolicyTurn(sessionId, _p.Engine.LastSent, frame, null, failure) with { Step = _steps + 1, Segment = _segments });
            await TurnFailedAsync(ex, sessionId, countBefore);
            Record(stepStart, frame, capture, frameWaitMs, null, null, failure, 0, text);
            return;
        }
        var sent = _p.Engine.LastSent;
        EngineHealthy();
        _timeoutsInRow = 0;
        _steps++;
        _messages = turn.SessionMessages ?? countBefore + 2;
        _pendingNote = null;
        _worldTold = worldSent;
        lock (_lock)
        {
            // What this turn told, and no more: a goal set, a focus named or a burst begun while it was in flight is told by
            // the next one.
            if (goalSent > _goalTold) _goalTold = goalSent;
            if (focusSent != null && ReferenceEquals(_focus, focusSent)) _focus = null;
            if (alertSent != null && ReferenceEquals(_alert, alertSent)) _alert = null;
        }
        if (segmentStart)
        {
            _segmentPending = false;
            _segments++;
            _p.Recorder.Event("game_segment_start", new
            {
                segment = _segments,
                why = _segmentWhy,
                step = _steps,
                previous_tokens = _segmentTokens,
                prompt_tokens = turn.Usage?.PromptTokens,
                cached_tokens = turn.Usage?.CachedTokens,
                truncate_ms = Math.Round(truncateMs, 1),
                first_token_ms = Math.Round(Ms(turn.RequestStart, turn.FirstToken), 1)
            });
            _segmentWhy = "budget";
        }
        if (turn.Usage is { } usage)
        {
            _segmentTokens = usage.PromptTokens + usage.CompletionTokens;
            if (_segmentTokens >= _c.ContextBudgetTokens)
            {
                _segmentPending = true;
                _segmentWhy = "budget";
            }
        }

        var rules = _s.Rules with { FrameWidth = frame.Width, FrameHeight = frame.Height };
        var parsed = ActionParser.Parse(turn.Text, rules);
        string outcome;
        double applyMs = 0;
        EpisodeExchange? truncated = null;
        if (!parsed.Ok)
        {
            _rejected++;
            _rejectedInRow++;
            _pendingNote = $"not used: {parsed.Error} ({parsed.Reason})";
            outcome = "rejected:" + parsed.Error;
            try
            {
                // The model's history keeps only valid actions: the turn goes again.
                _messages = await _p.Engine.TruncateAsync(sessionId, countBefore, _shutdown.Token);
                truncated = Truncated(sessionId, _messages, "rejected");
            }
            catch (EngineException ex)
            {
                HandleEngineFailure(ex);
            }
            if (_rejectedInRow >= 5)
            {
                Stop(StopReasons.Failed, $"unreadable replies: 5 in a row, the last \"{Quote(turn.Text)}\" ({parsed.Error}: {parsed.Reason})");
            }
        }
        else
        {
            _rejectedInRow = 0;
            var applyStart = _time.GetTimestamp();
            outcome = await ApplyAsync(parsed.Action!, frame, turn.Text);
            _appliedAt = _time.GetTimestamp();
            _freshAfter = _appliedAt;
            applyMs = _time.GetElapsedTime(applyStart).TotalMilliseconds;
        }
        _haveFrame = true;
        _sentKeyframe = frame.Keyframe;
        _answeredAt = frame.Timestamp;
        var stages = Record(stepStart, frame, capture, frameWaitMs, turn, turn.Text, outcome, applyMs, text);
        if (_p.Episode is { } episode)
        {
            // The turn's record is written once its stage times are known; a rejected line's truncate follows it, as it happened.
            episode.Exchange(PolicyTurn(sessionId, sent, frame, turn, null) with
            {
                Step = _steps,
                Segment = _segments,
                Action = parsed.Action is { } action ? EpisodeLog.ActionNode(action) : null,
                Result = outcome,
                Reason = parsed.Ok ? null : parsed.Reason,
                Ms = StageTimes(stages)
            });
            if (truncated != null) episode.Exchange(truncated);
        }
    }

    /// <summary>A truncate of the policy session, with its episode record.</summary>
    private async Task<int> TruncateAsync(string sessionId, int keep, string why)
    {
        var count = await _p.Engine.TruncateAsync(sessionId, keep, _shutdown.Token);
        if (_p.Episode is { } episode) episode.Exchange(Truncated(sessionId, count, why));
        return count;
    }

    /// <summary>The episode record of the truncate just sent.</summary>
    private EpisodeExchange Truncated(string sessionId, int count, string why) => new()
    {
        Kind = EpisodeKinds.Policy,
        Tier = EpisodeTiers.Policy,
        Op = EpisodeOps.Truncate,
        Session = sessionId,
        Request = _p.Engine.LastSent,
        Reply = new { messages = count },
        Why = why
    };

    /// <summary>The episode record of a policy turn: the request as sent, the frame it showed, and the reply or the failure.</summary>
    private static EpisodeExchange PolicyTurn(string sessionId, SentRequest sent, FrameEntry? frame, TurnResult? turn, string? error) => new()
    {
        Kind = EpisodeKinds.Policy,
        Tier = EpisodeTiers.Policy,
        Op = EpisodeOps.Turn,
        Session = sessionId,
        Request = sent,
        Frame = frame,
        Reply = turn == null ? null : new
        {
            line = turn.Text,
            finish = turn.FinishReason,
            messages = turn.SessionMessages,
            usage = turn.Usage is { } u ? new { prompt = u.PromptTokens, cached = u.CachedTokens, completion = u.CompletionTokens } : null,
            engine = turn.Timings is { } t ? new { prompt_ms = t.PromptMs, predicted_ms = t.PredictedMs, prompt_n = t.PromptN, cache_n = t.CacheN } : null
        },
        Error = error
    };

    /// <summary>A step's stage times as the run log and the episode log write them.</summary>
    internal static object StageTimes(StepStages stages) => new
    {
        total = Math.Round(stages.Total, 2),
        frame_wait = Math.Round(stages.FrameWait, 2),
        capture = Math.Round(stages.Capture, 2),
        encode = Math.Round(stages.Encode, 2),
        first_token = Math.Round(stages.FirstToken, 2),
        decode = Math.Round(stages.Decode, 2),
        apply = Math.Round(stages.Apply, 2),
        rest = Math.Round(stages.Rest, 2)
    };

    /// <summary>
    /// The user message's text: the carry-over at a segment start, a new goal, the world model's state when the policy has not
    /// been told this one yet (always at a segment start, where the context forgot it), and what became of the last line;
    /// empty when there is none of these. The state's line shows its age, the seconds since it was published: the policy
    /// reads what the world tier last said and never waits for it.
    /// </summary>
    private string ComposeText(bool segmentStart, out int goalSent, out int worldSent, out string? focusSent, out string? alertSent)
    {
        alertSent = _alert;
        // The goal's count this text tells: the carry-over of a segment start names the goal as it is, as a new goal does.
        var goalNew = _goalVersion != _goalTold;
        goalSent = segmentStart || goalNew ? _goalVersion : _goalTold;
        worldSent = _worldTold;
        focusSent = _focus;
        var parts = new List<string>(6);
        if (segmentStart) parts.Add(_memory.CarryOver(_goal, _time.GetElapsedTime(_startedAt).TotalSeconds, _steps));
        else if (goalNew) parts.Add("new goal: " + _goal);
        // The damage or death that began a combat burst, told once.
        if (_alert != null) parts.Add(_alert);
        // What the persona wants looked at, told once.
        if (_focus != null) parts.Add("focus: " + _focus);
        if (_world?.Latest is { } world && (segmentStart || world.Turn != _worldTold))
        {
            parts.Add(world.Line(_time));
            worldSent = world.Turn;
        }
        if (_pendingNote != null) parts.Add(_pendingNote);
        return parts.Count == 0 ? "" : string.Join('\n', parts);
    }

    private async Task TurnFailedAsync(EngineException ex, string sessionId, int countBefore)
    {
        switch (ex.Failure)
        {
            case EngineFailure.FirstTokenTimeout or EngineFailure.TurnTimeout or EngineFailure.Busy:
                _timeouts++;
                // An engine that is down can look slow (a refused connect takes longer than the first-token timeout): no turn
                // since the first pause for the give-up time ends the run the same way.
                if (EngineGivenUp()) Stop(StopReasons.EngineUnavailable, $"no turn was answered for {_s.EngineGiveUpMs / 1000} s ({ex.Message})");
                else if (++_timeoutsInRow >= 3) EnginePause(PauseReasons.EngineSlow);
                else if (ex.Failure == EngineFailure.Busy) await WaitAsync(50);
                break;
            case EngineFailure.TooLarge:
                _segmentPending = true;
                _segmentWhy = "too_large";
                try
                {
                    _messages = await TruncateAsync(sessionId, _keep, "too_large");
                }
                catch (EngineException inner)
                {
                    HandleEngineFailure(inner);
                }
                break;
            case EngineFailure.Malformed:
                _rejected++;
                _pendingNote = "not used: the reply could not be read";
                try
                {
                    _messages = await TruncateAsync(sessionId, countBefore, "malformed");
                }
                catch (EngineException inner)
                {
                    HandleEngineFailure(inner);
                }
                if (++_rejectedInRow >= 5) Stop(StopReasons.Failed, $"unreadable replies: 5 in a row ({ex.Message})");
                break;
            default:
                HandleEngineFailure(ex);
                break;
        }
    }

    /// <summary>
    /// Applies a parsed line, unless the run left the running state meanwhile (then nothing is applied). A pause or stop that
    /// comes while the action is being applied releases input again right after it.
    /// </summary>
    private async Task<string> ApplyAsync(ParsedAction action, FrameEntry frame, string line)
    {
        lock (_lock)
        {
            if (_state != RunState.Running)
            {
                if (_state == RunState.Paused) _pendingNote = "paused: your last line was not applied";
                return "not_applied";
            }
        }
        try
        {
            switch (action.Kind)
            {
                case ActionKind.Done:
                    Stop(StopReasons.Done, action.Text);
                    return "done";
                case ActionKind.Fail:
                    Stop(StopReasons.Failed, string.IsNullOrEmpty(action.Text) ? "the model gave up" : action.Text);
                    return "fail";
                case ActionKind.Keep:
                    var previous = _lastState ?? new DesiredState();
                    var kept = new DesiredState { Keys = previous.Keys, Buttons = previous.Buttons, TtlMs = _c.DeadManMs };
                    _p.Input.Apply(kept);
                    Remember(kept, pointer: false, idle: true);
                    break;
                case ActionKind.Wait:
                case ActionKind.State:
                    var state = action.ToState(_c.LookMs, _c.DeadManMs);
                    _p.Input.Apply(state);
                    Remember(state, pointer: false, idle: action.Kind == ActionKind.Wait);
                    break;
                case ActionKind.Pointer:
                    await _p.Input.PointerAsync(action.Pointer, frame.Frame, action.X, action.Y, _shutdown.Token);
                    Remember(new DesiredState(), pointer: true, idle: false);
                    break;
                case ActionKind.Type:
                    await _p.Input.TypeAsync(action.Text!, _shutdown.Token);
                    Remember(new DesiredState(), pointer: false, idle: false);
                    break;
            }
            // Under the lock: the persona's notes come in from its own task.
            lock (_lock)
            {
                _memory.AddAction(line.Trim());
                _memory.AddNote(action.Note);
            }
            return "applied";
        }
        catch (ToolException ex)
        {
            _refusals++;
            _pendingNote = $"refused: {ex.Code}";
            return "refused:" + ex.Code;
        }
        finally
        {
            lock (_lock)
            {
                if (_state != RunState.Running) _p.Input.ReleaseAll();
            }
        }
    }

    /// <summary>
    /// What the last applied line left: its state, whether it was a pointer action, whether it holds nothing, and whether it was
    /// <c>.</c> or <c>wait</c> (the lines after which an unchanged picture needs no new answer).
    /// </summary>
    private void Remember(DesiredState state, bool pointer, bool idle)
    {
        _lastState = state;
        _lastPointer = pointer;
        _lastHeldNothing = state.Keys.Count + state.Buttons.Count == 0;
        _lastIdle = idle;
    }

    private StepStages Record(long stepStart, FrameEntry frame, StepCapture capture, double frameWaitMs, TurnResult? turn, string? line, string outcome,
        double applyMs, string text)
    {
        var end = _time.GetTimestamp();
        var total = Ms(stepStart, end);
        var firstToken = turn == null ? 0 : Ms(turn.RequestStart, turn.FirstToken == 0 ? turn.Finished : turn.FirstToken);
        var decode = turn == null || turn.FirstToken == 0 ? 0 : Ms(turn.FirstToken, turn.ActionComplete);
        // Capture and encode ran on the capture timer, inside the wait for the frame: they are reported, not subtracted.
        var rest = Math.Max(0, total - frameWaitMs - firstToken - decode - applyMs);
        var stages = new StepStages(frameWaitMs, frame.CaptureMs, frame.EncodeMs, firstToken, decode, applyMs, rest, total);
        if (turn != null)
        {
            lock (_lock) _stats.Add(stages, end);
        }
        _p.Recorder.Step(new StepRecord(_steps, _segments, Ms(_startedAt, end), stages, line, outcome, turn?.Usage, turn?.Timings,
            frame.Width, frame.Height, text.Length == 0 ? null : text) { Capture = capture }, frame);
        return stages;
    }

    private double Ms(long from, long to) => from == 0 || to == 0 ? 0 : (to - from) * 1000.0 / _time.TimestampFrequency;

    private static string Quote(string text) => text.Length <= 80 ? text : text[..80] + "…";

    internal static string Name(EngineFailure failure) => failure switch
    {
        EngineFailure.FirstTokenTimeout => "first_token_timeout",
        EngineFailure.TurnTimeout => "turn_timeout",
        EngineFailure.SessionGone => "session_not_found",
        EngineFailure.ModelGone => "session_model_gone",
        EngineFailure.Busy => "session_busy",
        EngineFailure.TooLarge => "session_too_large",
        _ => failure.ToString().ToLowerInvariant()
    };

    private async Task DeleteSessionAsync()
    {
        if (_session == null)
        {
            _sessionDeleted = "none";
            return;
        }
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await _p.Engine.DeleteSessionAsync(_session.Id, cts.Token);
            _sessionDeleted = "yes";
        }
        catch (EngineException ex) when (ex.Failure is EngineFailure.SessionGone or EngineFailure.ModelGone)
        {
            _sessionDeleted = "already gone";
        }
        catch (Exception ex)
        {
            _sessionDeleted = $"failed: {ex.Message}";
        }
        _p.Episode?.Exchange(new EpisodeExchange
        {
            Kind = EpisodeKinds.Policy,
            Tier = EpisodeTiers.Policy,
            Op = EpisodeOps.Delete,
            Session = _session.Id,
            Request = _p.Engine.LastSent,
            Reply = new { deleted = _sessionDeleted }
        });
        _session = null;
    }

    // ----- status -----

    /// <summary>The run's status as game_status reports it.</summary>
    public RunStatus Status()
    {
        lock (_lock)
        {
            var now = _time.GetTimestamp();
            var age = _startedAt == 0 ? 0 : _time.GetElapsedTime(_startedAt).TotalMilliseconds;
            return new RunStatus
            {
                State = _state,
                Reason = _state == RunState.Paused ? _pauseReason : _state == RunState.Stopped ? _stopReason : null,
                Message = _state == RunState.Stopped ? _message : null,
                Goal = _goal,
                StandingGoal = _momentary ? _standingGoal : null,
                Window = _s.WindowHandle,
                Profile = _s.Profile,
                Steps = _steps,
                IdleSteps = _idleSteps,
                FramesCaptured = _ring.LastSeq,
                World = _world?.Status(),
                Orientation = _orientation?.Status(),
                Persona = _persona?.Status(),
                Governor = _governor?.Status(),
                FrameIntervalMs = _producer?.IntervalMs ?? _c.FrameIntervalMs,
                Bursts = _bursts,
                BurstTicksLeft = (int)Math.Clamp(_burstUntil - _ring.LastSeq, 0, int.MaxValue),
                StepsPerSecond = Math.Round(_stats.StepsPerSecond(now, _time.TimestampFrequency, 10_000, age), 2),
                StepTimes = _stats.Summary(),
                LastActions = _memory.Recent.ToList(),
                Notes = _memory.Notes,
                SegmentTokens = _segmentTokens,
                Budget = _c.ContextBudgetTokens,
                Segments = _segments,
                Unreadable = _rejected,
                Timeouts = _timeouts,
                Refusals = _refusals,
                Connections = _p.Engine.ConnectionsOpened,
                RunDir = _p.Recorder.Folder,
                ElapsedSeconds = Math.Round(age / 1000, 1),
                Model = _model,
                FrameWidth = _geometry.Width,
                FrameHeight = _geometry.Height,
                MaxSeconds = _s.MaxSeconds,
                MaxSteps = _s.MaxSteps,
                Version = _version,
                Finished = _doneOrFail
            };
        }
    }
}

/// <summary>A run's status: the state, why, and the numbers that explain how it is going.</summary>
public sealed record RunStatus
{
    public RunState State { get; init; }
    public string? Reason { get; init; }
    public string? Message { get; init; }
    public string Goal { get; init; } = "";
    public string Window { get; init; } = "";
    public string Profile { get; init; } = "";
    public int Steps { get; init; }

    /// <summary>Steps that sent no turn because the model was waiting and the picture had not changed.</summary>
    public int IdleSteps { get; init; }

    /// <summary>Frames the capture timer has put into the ring.</summary>
    public long FramesCaptured { get; init; }

    /// <summary>The world-model tier: its turns, its failures and the state it last published with its age; null without the tier.</summary>
    public object? World { get; init; }

    /// <summary>The orientation tier: its passes, the goal's status, its note and its summary; null without the tier.</summary>
    public object? Orientation { get; init; }

    /// <summary>The persona tier: its turns, and what it last said and wanted with what the run did about it; null without the tier.</summary>
    public object? Persona { get; init; }

    /// <summary>The load governor: whether the run is slowed for the load of others, its polls and what the last one read; null without it.</summary>
    public object? Governor { get; init; }

    /// <summary>The capture timer's period now: <c>frameIntervalMs</c>, or twice that while the governor has slowed the run.</summary>
    public int FrameIntervalMs { get; init; }

    /// <summary>Combat bursts so far, and the capture ticks the running one has left (0: none runs).</summary>
    public int Bursts { get; init; }

    public int BurstTicksLeft { get; init; }

    /// <summary>
    /// While <see cref="Goal"/> is a momentary goal of the persona: the standing goal, which counts again after the next
    /// orientation pass. Null otherwise (the goal is the standing goal).
    /// </summary>
    public string? StandingGoal { get; init; }

    public double StepsPerSecond { get; init; }
    public object? StepTimes { get; init; }
    public IReadOnlyList<string> LastActions { get; init; } = Array.Empty<string>();
    public string Notes { get; init; } = "";
    public int SegmentTokens { get; init; }
    public int Budget { get; init; }
    public int Segments { get; init; }
    public int Unreadable { get; init; }
    public int Timeouts { get; init; }
    public int Refusals { get; init; }
    public int Connections { get; init; }
    public string? RunDir { get; init; }
    public double ElapsedSeconds { get; init; }
    public string? Model { get; init; }
    public int FrameWidth { get; init; }
    public int FrameHeight { get; init; }
    public int MaxSeconds { get; init; }
    public int MaxSteps { get; init; }
    public int Version { get; init; }

    /// <summary>The model reported done or fail.</summary>
    public bool Finished { get; init; }

    public string StateName => State.ToString().ToLowerInvariant();

    /// <summary>The JSON shape of game_status.</summary>
    public object ToJson() => new
    {
        state = StateName,
        reason = Reason,
        message = Message,
        goal = Goal,
        window = Window,
        profile = Profile,
        steps = Steps,
        steps_per_s = StepsPerSecond,
        step_ms = StepTimes,
        last_actions = LastActions,
        notes = Notes.Length == 0 ? null : Notes,
        tokens = new { segment = SegmentTokens, budget = Budget },
        segments = Segments,
        unreadable = Unreadable,
        timeouts = Timeouts,
        refusals = Refusals,
        connections = Connections,
        run_dir = RunDir,
        elapsed_s = ElapsedSeconds,
        model = Model,
        frame = FrameWidth > 0 ? new { width = FrameWidth, height = FrameHeight } : null,
        max_seconds = MaxSeconds,
        max_steps = MaxSteps,
        idle_steps = IdleSteps,
        frames_captured = FramesCaptured,
        world = World,
        orientation = Orientation,
        persona = Persona,
        standing_goal = StandingGoal,
        frame_interval_ms = FrameIntervalMs,
        bursts = Bursts,
        burst_ticks_left = BurstTicksLeft,
        governor = Governor
    };
}
