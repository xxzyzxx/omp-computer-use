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
    public TimeProvider Time { get; init; } = TimeProvider.System;
}

/// <summary>
/// One run of the look-and-act loop on one game window: capture a frame, send it as a turn of the engine session, parse the
/// one action line, apply it as a state, record the step, repeat; no fixed sleeps between steps. States: running, paused
/// (with a reason), stopped (with a reason and a message). Entering a pause or a stop releases all game input through the
/// input's one release path, at once (also while a turn is in flight: a monitor timer checks the pause conditions every
/// <see cref="RunSettings.MonitorMs"/>), and an action that arrives after that is not applied. The safety rules this class
/// enforces are listed in DESIGN.md, "Run states and safety rules".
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
    private Task _loop = Task.CompletedTask;
    private ITimer? _monitor;

    // Shared state, under _lock.
    private RunState _state = RunState.Idle;
    private string? _pauseReason, _stopReason, _message;
    private string _goal;
    private bool _goalChanged;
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
    private ImageFrame? _lastFrame;
    private bool _haveFrame;
    private DesiredState? _lastState;
    private bool _lastPointer, _lastHeldNothing;
    private string? _pendingNote;
    private int _steps, _rejectedInRow, _rejected, _timeoutsInRow, _timeouts, _refusals, _frameErrors;
    private string? _sessionDeleted;

    public GameRun(RunSettings settings, RunParts parts)
    {
        _s = settings;
        _p = parts;
        _c = settings.Driver;
        _time = parts.Time;
        _goal = settings.Goal;
    }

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
            run_dir = _p.Recorder.Folder
        });
        _monitor = _time.CreateTimer(_ => Monitor(), null, TimeSpan.FromMilliseconds(_s.MonitorMs), TimeSpan.FromMilliseconds(_s.MonitorMs));
        _loop = Task.Run(LoopAsync);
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

    public void SetGoal(string goal)
    {
        lock (_lock)
        {
            _goal = goal;
            _goalChanged = true;
            Changed();
        }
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
                session_deleted = _sessionDeleted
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
            try
            {
                // The opening exchange: one text-only turn whose end is the cache point every later segment starts from.
                var opening = await _p.Engine.TurnAsync(_session.Id, new TurnRequest(default, "", OpeningText, _c.FirstTokenTimeoutMs * 4, _c.TurnTimeoutMs * 4),
                    _shutdown.Token);
                _messages = opening.SessionMessages ?? _messages + 2;
                _keep = _messages;
            }
            catch (EngineException ex) when (ex.Failure is EngineFailure.FirstTokenTimeout or EngineFailure.TurnTimeout or EngineFailure.Malformed)
            {
                // Without it a segment start only costs a re-read of the system prompt.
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

    private async Task StepAsync(WindowProbe probe)
    {
        var stepStart = _time.GetTimestamp();
        var client = new Size(probe.ClientWidth, probe.ClientHeight);
        if (client != _client)
        {
            var first = _client.IsEmpty;
            _client = client;
            _geometry = FrameGeometry.For(client, _c.FrameWidth, _c.FrameGrid);
            _lastFrame = null;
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
                _messages = await _p.Engine.TruncateAsync(sessionId, _keep, _shutdown.Token);
            }
            catch (EngineException ex)
            {
                HandleEngineFailure(ex);
                return;
            }
            truncateMs = _time.GetElapsedTime(t0).TotalMilliseconds;
        }

        // The frame: after a pointer action, first wait for the picture to change; after a line that held nothing, wait for a
        // change before sending an unchanged picture again (a static menu must not fill the context).
        var ask = !_haveFrame ? FrameAsk.Newest
            : _lastPointer ? new FrameAsk(true, _c.PointerSettleMs, _lastFrame)
            : _lastHeldNothing ? new FrameAsk(true, _c.IdleRecheckMs, _lastFrame)
            : FrameAsk.Newest;
        GrabbedFrame frame;
        try
        {
            frame = await _p.Frames.GrabAsync(ask, _geometry, InterruptToken());
            _frameErrors = 0;
        }
        catch (OperationCanceledException) when (!_shutdown.IsCancellationRequested)
        {
            return; // paused or stopped during the wait
        }
        catch (Exception ex) when (ex is ToolException or FrameSourceException or System.ComponentModel.Win32Exception or InvalidOperationException or ArgumentException)
        {
            if (++_frameErrors >= 10) Stop(StopReasons.Error, $"no frame could be taken ({ex.Message})");
            else await WaitAsync(50);
            return;
        }

        var segmentStart = _segmentPending;
        string text;
        bool goalSent;
        lock (_lock)
        {
            text = ComposeText(segmentStart, out goalSent);
        }
        var countBefore = _messages;
        TurnResult turn;
        try
        {
            turn = await _p.Engine.TurnAsync(sessionId, new TurnRequest(frame.Encoded, frame.MimeType, text.Length == 0 ? null : text,
                _c.FirstTokenTimeoutMs, _c.TurnTimeoutMs), _shutdown.Token);
        }
        catch (EngineException ex)
        {
            await TurnFailedAsync(ex, sessionId, countBefore);
            Record(stepStart, frame, null, null, "engine:" + Name(ex.Failure), 0, text);
            return;
        }
        EngineHealthy();
        _timeoutsInRow = 0;
        _steps++;
        _messages = turn.SessionMessages ?? countBefore + 2;
        _pendingNote = null;
        if (goalSent)
        {
            lock (_lock) _goalChanged = false;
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
            applyMs = _time.GetElapsedTime(applyStart).TotalMilliseconds;
        }
        _lastFrame = frame.Frame;
        _haveFrame = true;
        Record(stepStart, frame, turn, turn.Text, outcome, applyMs, text);
    }

    /// <summary>The user message's text: the carry-over at a segment start, a new goal, and what became of the last line; empty normally.</summary>
    private string ComposeText(bool segmentStart, out bool goalSent)
    {
        goalSent = segmentStart || _goalChanged;
        var parts = new List<string>(3);
        if (segmentStart) parts.Add(_memory.CarryOver(_goal, _time.GetElapsedTime(_startedAt).TotalSeconds, _steps));
        else if (_goalChanged) parts.Add("new goal: " + _goal);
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
                    _messages = await _p.Engine.TruncateAsync(sessionId, _keep, _shutdown.Token);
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
                    _messages = await _p.Engine.TruncateAsync(sessionId, countBefore, _shutdown.Token);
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
    private async Task<string> ApplyAsync(ParsedAction action, GrabbedFrame frame, string line)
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
                    Remember(kept, pointer: false);
                    break;
                case ActionKind.Wait:
                case ActionKind.State:
                    var state = action.ToState(_c.LookMs, _c.DeadManMs);
                    _p.Input.Apply(state);
                    Remember(state, pointer: false);
                    break;
                case ActionKind.Pointer:
                    await _p.Input.PointerAsync(action.Pointer, frame.Frame, action.X, action.Y, _shutdown.Token);
                    Remember(new DesiredState(), pointer: true);
                    break;
                case ActionKind.Type:
                    await _p.Input.TypeAsync(action.Text!, _shutdown.Token);
                    Remember(new DesiredState(), pointer: false);
                    break;
            }
            _memory.AddAction(line.Trim());
            _memory.AddNote(action.Note);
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

    private void Remember(DesiredState state, bool pointer)
    {
        _lastState = state;
        _lastPointer = pointer;
        _lastHeldNothing = state.Keys.Count + state.Buttons.Count == 0;
    }

    private void Record(long stepStart, GrabbedFrame frame, TurnResult? turn, string? line, string outcome, double applyMs, string text)
    {
        var end = _time.GetTimestamp();
        var total = Ms(stepStart, end);
        var firstToken = turn == null ? 0 : Ms(turn.RequestStart, turn.FirstToken == 0 ? turn.Finished : turn.FirstToken);
        var decode = turn == null || turn.FirstToken == 0 ? 0 : Ms(turn.FirstToken, turn.ActionComplete);
        var rest = Math.Max(0, total - frame.WaitMs - frame.CaptureMs - frame.EncodeMs - firstToken - decode - applyMs);
        var stages = new StepStages(frame.WaitMs, frame.CaptureMs, frame.EncodeMs, firstToken, decode, applyMs, rest, total);
        if (turn != null)
        {
            lock (_lock) _stats.Add(stages, end);
        }
        _p.Recorder.Step(new StepRecord(_steps, _segments, Ms(_startedAt, end), stages, line, outcome, turn?.Usage, turn?.Timings,
            frame.Width, frame.Height, text.Length == 0 ? null : text), frame);
    }

    private double Ms(long from, long to) => from == 0 || to == 0 ? 0 : (to - from) * 1000.0 / _time.TimestampFrequency;

    private static string Quote(string text) => text.Length <= 80 ? text : text[..80] + "…";

    private static string Name(EngineFailure failure) => failure switch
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
                Window = _s.WindowHandle,
                Profile = _s.Profile,
                Steps = _steps,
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
        max_steps = MaxSteps
    };
}
