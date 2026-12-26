using PlaywrightWindows.Mcp;
using PlaywrightWindows.Mcp.Core;
using PlaywrightWindows.Mcp.Game;

namespace FlaUI.Mcp.Game.Tests;

/// <summary>
/// The engine client and the run loop against the scripted engine, with a window, frames, input and user activity that
/// are plain objects: what the loop sends, what it applies, when it pauses, stops and releases.
/// </summary>
public class RunTests
{
    private sealed class FakeWindow : IGameWindow
    {
        public volatile bool Exists = true, IsGame = true, Foreground = true, Minimized;
        public string Handle => "w1";
        public WindowProbe Probe() => new(Exists, IsGame, Foreground, Minimized, 1280, 720);
    }

    private sealed class FakeFrames : IFrameGrabber
    {
        private readonly byte[] _bytes = Enumerable.Range(0, 2000).Select(i => (byte)i).ToArray();
        public int Grabs;
        public Task<GrabbedFrame> GrabAsync(FrameGeometry geometry, CancellationToken cancel)
        {
            Interlocked.Increment(ref Grabs);
            return Task.FromResult(new GrabbedFrame { Encoded = _bytes, Width = geometry.Width, Height = geometry.Height, Method = "fake" });
        }
        public void Dispose() { }
    }

    private sealed class FakeInput : IDriverInput
    {
        private readonly object _lock = new();
        public readonly List<DesiredState> States = new();
        public readonly List<(PointerKind Kind, double X, double Y)> Points = new();
        public readonly List<string> Typed = new();
        public int Releases;
        public long LastReleaseTick, LastApplyTick;
        public ToolException? Refuse;

        public void Apply(DesiredState state)
        {
            if (Refuse is { } refuse) throw refuse;
            lock (_lock) States.Add(state);
            LastApplyTick = Environment.TickCount64;
        }
        public Task PointerAsync(PointerKind kind, ImageFrame? frame, double x, double y, CancellationToken cancel)
        {
            lock (_lock) Points.Add((kind, x, y));
            return Task.CompletedTask;
        }
        public Task TypeAsync(string text, CancellationToken cancel)
        {
            lock (_lock) Typed.Add(text);
            return Task.CompletedTask;
        }
        public void ReleaseAll()
        {
            Interlocked.Increment(ref Releases);
            LastReleaseTick = Environment.TickCount64;
        }
        public void QuietMouseMoves(int ms) { }
        public DesiredState[] Snapshot() { lock (_lock) return States.ToArray(); }
    }

    private sealed class FakeUser : IUserActivity
    {
        private long _last = long.MinValue;
        public long LastInputTick => Volatile.Read(ref _last);
        public long NowTick => Environment.TickCount64;
        public void Press() => Volatile.Write(ref _last, Environment.TickCount64);
    }

    private sealed class Recorder : IRunRecorder
    {
        public readonly List<(string Kind, string Json)> Events = new();
        public readonly List<StepRecord> Steps = new();
        public string? Folder => null;
        public void Event(string kind, object details) { lock (Events) Events.Add((kind, System.Text.Json.JsonSerializer.Serialize(details))); }
        public void Step(StepRecord step, FrameEntry? frame) { lock (Steps) Steps.Add(step); }
        public void Dispose() { }
        public string[] Kinds() { lock (Events) return Events.Select(e => e.Kind).ToArray(); }
    }

    private sealed class Rig : IAsyncDisposable
    {
        public readonly ScriptedEngine Engine = new("test-key");
        public readonly FakeWindow Window = new();
        public readonly FakeFrames Frames = new();
        public readonly FakeInput Input = new();
        public readonly FakeUser User = new();
        public readonly Recorder Log = new();
        public SessionEngine? Client;
        public GameRun? Run;

        public GameRun Start(Action<GameDriverConfig>? configure = null, string goal = "reach the exit", int maxSteps = 0, int maxSeconds = 20, string key = "test-key")
        {
            // These tests script a loop that runs as fast as the engine answers: the capture timer is set to its fastest.
            var config = new GameDriverConfig { FirstTokenTimeoutMs = 400, TurnTimeoutMs = 800, ResumeAfterIdleMs = 300, DeadManMs = 500, FrameIntervalMs = 10 };
            config.Engine.Url = Engine.Url;
            config.Engine.Model = "scripted-model";
            configure?.Invoke(config);
            config.Normalize(new List<string>());
            var rules = new ActionRules { LookUnit = config.LookUnit, MaxLook = config.MaxLook, PointerSpace = config.PointerSpace };
            Client = new SessionEngine(Engine.Url, key);
            Run = new GameRun(new RunSettings
            {
                Goal = goal,
                Driver = config,
                Rules = rules,
                SystemPrompt = SystemPrompt.Build(rules, null),
                MaxSteps = maxSteps,
                MaxSeconds = maxSeconds,
                KeepAliveMs = 200,
                EngineGiveUpMs = 1500,
                MonitorMs = 10,
                PausePollMs = 10
            }, new RunParts { Engine = Client, Window = Window, Frames = Frames, Input = Input, User = User, Recorder = Log });
            Run.Start();
            return Run;
        }

        public async ValueTask DisposeAsync()
        {
            if (Run != null)
            {
                await Run.StopAsync(StopReasons.Stopped, "test end", TimeSpan.FromSeconds(5));
                Run.Abort();
            }
            if (Client != null) await Client.DisposeAsync();
            Engine.Dispose();
        }
    }

    private static async Task Until(Func<bool> condition, int timeoutMs = 5000, string what = "condition")
    {
        var end = Environment.TickCount64 + timeoutMs;
        while (!condition())
        {
            Assert.True(Environment.TickCount64 < end, $"Timed out waiting for: {what}");
            await Task.Delay(5);
        }
    }

    private static async Task<RunStatus> Finished(GameRun run, int timeoutMs = 8000)
    {
        await Until(() => run.State == RunState.Stopped, timeoutMs, "the run to stop");
        await run.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        return run.Status();
    }

    // ---- the client ----

    [Fact]
    public async Task Client_ManyTurnsOverOneConnection_WithUsageAndTheSessionCount()
    {
        using var engine = new ScriptedEngine("k");
        engine.OnTurn = turn => new ScriptedReply(turn.Index % 2 == 0 ? "w +5 -3 # note" : "wait");
        await using var client = new SessionEngine(engine.Url, "k");
        var session = await client.CreateSessionAsync(new SessionSpec("scripted-model", "system", 24, 0), default);
        Assert.Equal(1, session.Messages);
        for (var i = 1; i <= 40; i++)
        {
            var turn = await client.TurnAsync(session.Id, new TurnRequest(new byte[3000], "image/jpeg", i == 1 ? "goal: x" : null, 1000, 2000), default);
            Assert.Equal(i % 2 == 0 ? "w +5 -3 # note" : "wait", turn.Text);
            Assert.Equal("stop", turn.FinishReason);
            Assert.Equal(1 + 2 * i, turn.SessionMessages);
            Assert.True(turn.Usage!.Value.PromptTokens > turn.Usage.Value.CachedTokens);
            Assert.True(turn.FirstToken >= turn.RequestStart && turn.Finished >= turn.ActionComplete);
        }
        Assert.Equal(81, await client.GetSessionAsync(session.Id, default));
        Assert.Equal(3, await client.TruncateAsync(session.Id, 3, default));
        await client.DeleteSessionAsync(session.Id, default);
        Assert.Equal(1, client.ConnectionsOpened);
        Assert.Equal(1, engine.Connections);
        Assert.Empty(engine.OpenSessions);
        Assert.Equal("scripted-model", await client.ResolveModelAsync(default));
    }

    [Fact]
    public async Task Client_NamesEveryFailure()
    {
        using var engine = new ScriptedEngine("k");
        await using (var wrong = new SessionEngine(engine.Url, "other"))
        {
            var ex = await Assert.ThrowsAsync<EngineException>(() => wrong.CreateSessionAsync(new SessionSpec("m", "s", 8, 0), default));
            Assert.Equal(EngineFailure.Unauthorized, ex.Failure);
            Assert.DoesNotContain("other", ex.Message);
        }
        await using var client = new SessionEngine(engine.Url, "k");
        var gone = await Assert.ThrowsAsync<EngineException>(() => client.TurnAsync("sess_missing", new TurnRequest(new byte[10], "image/jpeg", null, 500, 500), default));
        Assert.Equal(EngineFailure.SessionGone, gone.Failure);

        var session = await client.CreateSessionAsync(new SessionSpec("m", "s", 8, 0), default);
        var script = new Queue<ScriptedReply>(new[]
        {
            new ScriptedReply(Status: 409, Code: "session_busy"), new ScriptedReply(Status: 413, Code: "session_too_large"),
            new ScriptedReply(Status: 404, Code: "session_model_gone"), new ScriptedReply(Status: 500), new ScriptedReply(Stall: true),
            new ScriptedReply(DelayMs: 600), new ScriptedReply(Drop: true), new ScriptedReply("w")
        });
        engine.OnTurn = _ => script.Dequeue();
        var expected = new[] { EngineFailure.Busy, EngineFailure.TooLarge, EngineFailure.ModelGone, EngineFailure.ServerError, EngineFailure.FirstTokenTimeout,
            EngineFailure.FirstTokenTimeout, EngineFailure.Unavailable };
        foreach (var failure in expected)
        {
            var ex = await Assert.ThrowsAsync<EngineException>(() => client.TurnAsync(session.Id, new TurnRequest(new byte[10], "image/jpeg", null, 250, 500), default));
            Assert.Equal(failure, ex.Failure);
        }
        // After every one of them the next turn works, and a failed turn appended nothing.
        var ok = await client.TurnAsync(session.Id, new TurnRequest(new byte[10], "image/jpeg", null, 1000, 1000), default);
        Assert.Equal("w", ok.Text);
        Assert.Equal(3, ok.SessionMessages);

        await using var nobody = new SessionEngine("http://127.0.0.1:9", null);
        var refused = await Assert.ThrowsAsync<EngineException>(() => nobody.CreateSessionAsync(new SessionSpec("m", "s", 8, 0), default));
        Assert.Equal(EngineFailure.Unavailable, refused.Failure);
    }

    [Fact]
    public async Task Client_ATurnAfterTheServersIdleClose_GoesThroughOnANewConnection()
    {
        using var engine = new ScriptedEngine { IdleCloseMs = 150 };
        await using var client = new SessionEngine(engine.Url, null);
        var session = await client.CreateSessionAsync(new SessionSpec("m", "s", 8, 0), default);
        await client.TurnAsync(session.Id, new TurnRequest(new byte[10], "image/jpeg", null, 1000, 1000), default);
        await Task.Delay(400);
        var turn = await client.TurnAsync(session.Id, new TurnRequest(new byte[10], "image/jpeg", null, 1000, 1000), default);
        Assert.Equal(5, turn.SessionMessages);
        Assert.Equal(2, client.ConnectionsOpened);
        Assert.Equal(2, engine.Turns);
    }

    // ---- the loop ----

    [Fact]
    public async Task Run_SendsFrames_AppliesStates_KeepsOneConnection_AndDeletesItsSession()
    {
        await using var rig = new Rig();
        rig.Engine.OnTurn = turn => !turn.HasImage ? new ScriptedReply("ok") : turn.Index switch
        {
            2 => new ScriptedReply("w shift +5 0 # door on the left"),
            3 => new ScriptedReply("."),
            4 => new ScriptedReply("a tap space"),
            5 => new ScriptedReply("click 224 128"),
            6 => new ScriptedReply("wait"),
            _ => new ScriptedReply("done reached the exit")
        };
        var run = rig.Start();
        var status = await Finished(run);

        Assert.Equal(StopReasons.Done, status.Reason);
        Assert.Equal("reached the exit", status.Message);
        Assert.Equal(6, status.Steps);
        var states = rig.Input.Snapshot();
        Assert.Equal(new[] { "w", "shift" }, states[0].Keys.Select(k => k.Name));
        Assert.Equal((50, 0), (states[0].Look!.Dx, states[0].Look!.Dy));
        Assert.Equal(500, states[0].TtlMs);
        // "." renews the same keys without a new look.
        Assert.Equal(new[] { "w", "shift" }, states[1].Keys.Select(k => k.Name));
        Assert.Null(states[1].Look);
        Assert.Equal(new[] { "a" }, states[2].Keys.Select(k => k.Name));
        Assert.Equal(new[] { "space" }, states[2].TapKeys.Select(k => k.Name));
        Assert.Equal((PointerKind.Click, 224d, 128d), Assert.Single(rig.Input.Points));
        Assert.True(rig.Input.Releases >= 1, "The stop released nothing.");
        Assert.Equal("door on the left", status.Notes);

        // The first frame's turn carries the goal; the next ones carry no text.
        Assert.Contains("reach the exit", rig.Log.Steps[0].Text);
        Assert.Null(rig.Log.Steps[1].Text);
        Assert.Equal(1, rig.Client!.ConnectionsOpened);
        Assert.Equal(1, rig.Engine.SessionsCreated);
        await Until(() => rig.Engine.OpenSessions.Count == 0, what: "the session to be deleted");
        Assert.Equal(new[] { "game_segment_start", "game_run_stop" }, rig.Log.Kinds().Where(k => k is "game_segment_start" or "game_run_stop"));
    }

    [Fact]
    public async Task Run_UnreadableRepliesAreTakenOutOfTheSession_AndFiveInARowFail()
    {
        await using var rig = new Rig();
        rig.Engine.OnTurn = turn => !turn.HasImage ? new ScriptedReply("ok")
            : turn.Index == 2 ? new ScriptedReply("jump over it")
            : turn.Index == 3 ? new ScriptedReply("w")
            : new ScriptedReply("I think the best move is forward");
        var run = rig.Start();
        var status = await Finished(run);

        Assert.Equal(StopReasons.Failed, status.Reason);
        Assert.Contains("unreadable", status.Message);
        Assert.Contains("I think the best move", status.Message);
        Assert.Equal(6, status.Unreadable);
        Assert.Equal(6, rig.Engine.Count("POST", "/truncate"));
        // The turn after a rejected line says why it was not used; only the one valid line was applied.
        Assert.Contains("not used: unknown_word", rig.Log.Steps[1].Text);
        Assert.Equal(new[] { "w" }, Assert.Single(rig.Input.Snapshot()).Keys.Select(k => k.Name));
    }

    [Fact]
    public async Task Run_ReachingTheBudgetStartsASegment_ThatKeepsTheOpeningAndCarriesGoalAndNotes()
    {
        await using var rig = new Rig();
        var texts = new List<string?>();
        rig.Engine.TokensPerMessage = 100;
        rig.Engine.OnTurn = turn =>
        {
            if (!turn.HasImage) return new ScriptedReply("ok");
            lock (texts) texts.Add(turn.Text);
            return new ScriptedReply(turn.Index == 2 ? "w # the key is in the chest" : "w");
        };
        // 1,000 tokens at 100 per message: the fifth frame's prompt reaches it.
        var run = rig.Start(c => c.ContextBudgetTokens = 1000, maxSteps: 9);
        var status = await Finished(run);

        Assert.Equal(StopReasons.MaxSteps, status.Reason);
        Assert.True(status.Segments >= 2, $"segments: {status.Segments}");
        var truncate = rig.Engine.Requests.First(r => r.Path.EndsWith("/truncate"));
        Assert.Equal(1, rig.Engine.SessionsCreated);
        string?[] sent;
        lock (texts) sent = texts.ToArray();
        var carried = sent.Skip(1).First(t => t != null)!;
        Assert.StartsWith("goal: reach the exit", carried);
        Assert.Contains("notes: the key is in the chest", carried);
        Assert.Contains("last actions: ", carried);
        // The segment kept system prompt, opening question and its reply: the next prompt is 4 messages long again.
        var segment = rig.Log.Events.Where(e => e.Kind == "game_segment_start").Skip(1).First().Json;
        Assert.Contains("\"why\":\"budget\"", segment);
        Assert.Contains("\"prompt_tokens\":400", segment);
        Assert.True(truncate.BodyBytes > 0);
    }

    [Fact]
    public async Task Run_APersonsInputPausesAndReleasesAtOnce_AndTheRunResumesAfterTheIdleTime()
    {
        await using var rig = new Rig();
        rig.Engine.OnTurn = turn => new ScriptedReply(turn.HasImage ? "w" : "ok", DelayMs: turn.HasImage ? 20 : 0);
        var run = rig.Start();
        await Until(() => rig.Input.Snapshot().Length >= 3, what: "three applied states");

        var releasesBefore = rig.Input.Releases;
        var pressedAt = Environment.TickCount64;
        rig.User.Press();
        await Until(() => run.State == RunState.Paused, 1000, "the pause");
        Assert.Equal(PauseReasons.UserInput, run.Status().Reason);
        Assert.True(rig.Input.Releases > releasesBefore, "The pause released nothing.");
        Assert.InRange(rig.Input.LastReleaseTick - pressedAt, 0, 150);
        await Task.Delay(60);
        Assert.True(rig.Input.LastApplyTick <= rig.Input.LastReleaseTick, "A state was applied after the pause released.");

        // ResumeAfterIdleMs is 300 in the rig.
        await Until(() => run.State == RunState.Running, 2000, "the resume");
        Assert.InRange(Environment.TickCount64 - pressedAt, 280, 1500);
        var applied = rig.Input.Snapshot().Length;
        await Until(() => rig.Input.Snapshot().Length > applied, what: "a state after the resume");
        Assert.Contains("game_run_pause", rig.Log.Kinds());
        Assert.Contains("game_run_resume", rig.Log.Kinds());
    }

    [Fact]
    public async Task Run_WithResumeOff_APauseByInputEndsOnlyWithResume()
    {
        await using var rig = new Rig();
        rig.Engine.OnTurn = turn => new ScriptedReply(turn.HasImage ? "w" : "ok", DelayMs: 10);
        var run = rig.Start(c => c.ResumeAfterIdleMs = 0);
        await Until(() => rig.Input.Snapshot().Length >= 1, what: "a state");
        rig.User.Press();
        await Until(() => run.State == RunState.Paused, 1000, "the pause");
        await Task.Delay(500);
        Assert.Equal(RunState.Paused, run.State);
        run.Resume();
        await Until(() => run.State == RunState.Running, 1000, "the resume");
    }

    [Fact]
    public async Task Run_NotInFrontOrMinimizedPauses_AndAWindowThatIsGoneOrNoGameStops()
    {
        await using var rig = new Rig();
        rig.Engine.OnTurn = turn => new ScriptedReply(turn.HasImage ? "w" : "ok", DelayMs: 10);
        var run = rig.Start();
        await Until(() => rig.Input.Snapshot().Length >= 2, what: "two states");

        rig.Window.Foreground = false;
        await Until(() => run.State == RunState.Paused, 1000, "the pause");
        Assert.Equal(PauseReasons.NotForeground, run.Status().Reason);
        var releases = rig.Input.Releases;
        Assert.True(releases >= 1);
        var turns = rig.Engine.Turns;
        await Task.Delay(300);
        Assert.InRange(rig.Engine.Turns - turns, 0, 1);
        rig.Window.Foreground = true;
        await Until(() => run.State == RunState.Running, 1000, "the resume");

        rig.Window.Minimized = true;
        await Until(() => run.State == RunState.Paused && run.Status().Reason == PauseReasons.Minimized, 1000, "the minimized pause");
        rig.Window.Minimized = false;
        await Until(() => run.State == RunState.Running, 1000, "the second resume");

        rig.Window.IsGame = false;
        var status = await Finished(run);
        Assert.Equal(StopReasons.WindowGone, status.Reason);
        Assert.True(rig.Input.Releases > releases);
    }

    [Fact]
    public async Task Run_AStalledEnginePausesAsSlow_AndAnUnreachableOneStopsTheRun()
    {
        await using var rig = new Rig();
        rig.Engine.OnTurn = turn => !turn.HasImage ? new ScriptedReply("ok") : turn.Index <= 3 ? new ScriptedReply("w") : new ScriptedReply(Stall: true);
        var run = rig.Start();
        await Until(() => run.State == RunState.Paused, 6000, "the engine_slow pause");
        var status = run.Status();
        Assert.Equal(PauseReasons.EngineSlow, status.Reason);
        Assert.Equal(3, status.Timeouts);
        Assert.True(rig.Input.Releases >= 1, "The pause released nothing.");

        // The engine goes away for good: the run gives up after EngineGiveUpMs (1.5 s in the rig).
        rig.Engine.Dispose();
        var stopped = await Finished(run, 20000);
        Assert.Equal(StopReasons.EngineUnavailable, stopped.Reason);
    }

    [Fact]
    public async Task Run_AWrongKeyStops_AndASessionTheEngineForgotIsCreatedAgainWithTheCarryOver()
    {
        await using (var wrong = new Rig())
        {
            var run = wrong.Start(key: "not-the-key");
            Assert.Equal(StopReasons.EngineUnauthorized, (await Finished(run)).Reason);
        }

        await using var rig = new Rig();
        var texts = new List<string?>();
        rig.Engine.OnTurn = turn =>
        {
            if (!turn.HasImage) return new ScriptedReply("ok");
            lock (texts) texts.Add(turn.Text);
            return new ScriptedReply("w", DelayMs: 10);
        };
        var second = rig.Start();
        await Until(() => rig.Engine.Turns >= 4, what: "a few turns");
        rig.Engine.ForgetSessions();
        await Until(() => rig.Engine.SessionsCreated == 2, what: "the second session");
        await Until(() => { lock (texts) return texts.Count(t => t != null && t.StartsWith("goal: ")) >= 2; }, what: "the carry-over in the new session");
        Assert.Equal(RunState.Running, second.State);
    }

    [Fact]
    public async Task Run_ANewGoalIsToldOnce_ARefusalIsToldToo_AndTheCapsEndTheRun()
    {
        await using var rig = new Rig();
        var texts = new List<string?>();
        rig.Engine.OnTurn = turn =>
        {
            if (!turn.HasImage) return new ScriptedReply("ok");
            lock (texts) texts.Add(turn.Text);
            return new ScriptedReply("lmb", DelayMs: 15);
        };
        var run = rig.Start(maxSeconds: 2);
        await Until(() => rig.Input.Snapshot().Length >= 2, what: "two states");
        run.SetGoal("open the chest");
        await Until(() => { lock (texts) return texts.Any(t => t == "new goal: open the chest"); }, what: "the new goal");
        rig.Input.Refuse = new ToolException("cursor_outside_game", "the cursor is not over the game");
        await Until(() => { lock (texts) return texts.Any(t => t != null && t.Contains("cursor_outside_game")); }, what: "the refusal in the next turn");
        rig.Input.Refuse = null;

        var status = await Finished(run);
        Assert.Equal(StopReasons.MaxSeconds, status.Reason);
        Assert.Equal("open the chest", status.Goal);
        Assert.True(status.Refusals >= 1);
        lock (texts) Assert.Equal(1, texts.Count(t => t == "new goal: open the chest"));
    }

    [Fact]
    public async Task Run_TextIsTypedOnlyWithThePermission()
    {
        await using var rig = new Rig();
        rig.Engine.OnTurn = turn => !turn.HasImage ? new ScriptedReply("ok") : turn.Index == 2 ? new ScriptedReply("type hello") : new ScriptedReply("done ok");
        var run = rig.Start();
        await Finished(run);
        Assert.Empty(rig.Input.Typed);
        Assert.Equal(1, run.Status().Unreadable);
    }

    [Fact]
    public async Task Run_KeepsItsConnectionOpenWhilePaused()
    {
        await using var rig = new Rig();
        rig.Engine.IdleCloseMs = 600;
        rig.Engine.OnTurn = turn => new ScriptedReply(turn.HasImage ? "w" : "ok", DelayMs: 10);
        var run = rig.Start(c => c.ResumeAfterIdleMs = 0);
        await Until(() => rig.Input.Snapshot().Length >= 1, what: "a state");
        rig.User.Press();
        await Until(() => run.State == RunState.Paused, 1000, "the pause");
        // KeepAliveMs is 200 in the rig: over 1.5 s the paused run asks for its session several times and the 600 ms idle close never fires.
        await Task.Delay(1500);
        Assert.True(rig.Engine.Requests.Count(r => r.Method == "GET") >= 3, "No keep-open requests were sent.");
        run.Resume();
        await Until(() => run.State == RunState.Running, 1000, "the resume");
        var turns = rig.Engine.Turns;
        await Until(() => rig.Engine.Turns > turns + 2, what: "turns after the resume");
        Assert.Equal(1, rig.Client!.ConnectionsOpened);
    }
}
