using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using PlaywrightWindows.Mcp.Core;
using PlaywrightWindows.Mcp.Game;

namespace FlaUI.Mcp.Game.Tests;

/// <summary>
/// The loop on the frame ring, against the scripted engine and a picture the test controls: which frame a step answers, when
/// a step sends no turn (the default loop idles), what the run log says about the frame, and the episode log with the
/// requests exactly as they went to the engine.
/// </summary>
public class VisionLoopTests
{
    private sealed class Window : IGameWindow
    {
        public string Handle => "w1";
        public WindowProbe Probe() => new(true, true, true, false, 1280, 720);
    }

    /// <summary>
    /// A picture of one gray level, in buffers reused for every frame as the real grabber's are. Changing <see cref="Picture"/>
    /// by n changes the next frame by a difference of n; every frame's bytes differ, as a JPEG's would.
    /// </summary>
    internal sealed class PictureFrames : IFrameGrabber
    {
        private readonly byte[] _encoded = new byte[1500];
        private readonly byte[] _thumbnail = new byte[ChangeDetector.Cells];
        private readonly GrabbedFrame _frame = new() { Method = "picture" };
        public volatile int Picture = 100;

        /// <summary>Added to <see cref="Picture"/> after every frame: a picture that changes by itself.</summary>
        public volatile int Drift;

        /// <summary>
        /// Every other frame is one level brighter: a picture that never stands still thumbnail for thumbnail and never
        /// passes a change gate of 2 (a blinking cursor, a few pixels of a heart).
        /// </summary>
        public volatile bool Flutter;
        public int Grabs;

        public Task<GrabbedFrame> GrabAsync(FrameGeometry geometry, CancellationToken cancel)
        {
            var n = Interlocked.Increment(ref Grabs);
            var level = (byte)(Picture + (Flutter && (n & 1) == 1 ? 1 : 0));
            if (Drift != 0) Picture = level + Drift;
            Array.Fill(_thumbnail, level);
            Array.Fill(_encoded, level);
            (_encoded[0], _encoded[1]) = (0xFF, 0xD8);
            BitConverter.TryWriteBytes(_encoded.AsSpan(2), n);
            _frame.Encoded = _encoded;
            _frame.Thumbnail = _thumbnail;
            _frame.Width = geometry.Width;
            _frame.Height = geometry.Height;
            return Task.FromResult(_frame);
        }

        public void Dispose() { }
    }

    internal sealed class Input : IDriverInput
    {
        private readonly object _lock = new();
        private readonly List<(DesiredState State, DateTime At)> _states = new();
        private readonly List<DateTime> _clicks = new();
        public Action<int>? OnPointer;

        public void Apply(DesiredState state) { lock (_lock) _states.Add((state, DateTime.UtcNow)); }
        public Task PointerAsync(PointerKind kind, ImageFrame? frame, double x, double y, CancellationToken cancel)
        {
            int n;
            lock (_lock)
            {
                _clicks.Add(DateTime.UtcNow);
                n = _clicks.Count;
            }
            OnPointer?.Invoke(n);
            return Task.CompletedTask;
        }
        public Task TypeAsync(string text, CancellationToken cancel) => Task.CompletedTask;
        public void ReleaseAll() { }
        public void QuietMouseMoves(int ms) { }
        public (DesiredState State, DateTime At)[] States() { lock (_lock) return _states.ToArray(); }
        public DateTime[] Clicks() { lock (_lock) return _clicks.ToArray(); }
    }

    internal sealed class Nobody : IUserActivity
    {
        public long LastInputTick => long.MinValue;
        public long NowTick => Environment.TickCount64;
    }

    private sealed class Log : IRunRecorder
    {
        private readonly List<StepRecord> _steps = new();
        public string? Folder => null;
        public void Event(string kind, object details) { }
        public void Step(StepRecord step, FrameEntry? frame) { lock (_steps) _steps.Add(step); }
        public void Dispose() { }
        public StepRecord[] Steps() { lock (_steps) return _steps.ToArray(); }
        public StepRecord[] Sent() => Steps().Where(s => s.Line != null).ToArray();
        public StepRecord[] Idle() => Steps().Where(s => s.Outcome == "idle").ToArray();
    }

    private sealed class Rig : IAsyncDisposable
    {
        public readonly ScriptedEngine Engine = new();
        public readonly PictureFrames Frames = new();
        public readonly Input Input = new();
        public readonly Log Log = new();
        public readonly List<string?> Texts = new();
        public string? EpisodeFolder;
        public EpisodeLog? Episode;
        public SessionEngine? Client;
        public GameRun? Run;

        /// <summary>The script answers the frame turns in order, the last line for every later one; the opening exchange gets "ok".</summary>
        public void Script(params string[] lines)
        {
            var next = 0;
            Engine.OnTurn = turn =>
            {
                if (!turn.HasImage) return new ScriptedReply("ok");
                lock (Texts) Texts.Add(turn.Text);
                var line = lines[Math.Min(Interlocked.Increment(ref next) - 1, lines.Length - 1)];
                return new ScriptedReply(line, DelayMs: 5);
            };
        }

        public GameRun Start(Action<GameDriverConfig>? configure = null, bool episode = false)
        {
            var config = new GameDriverConfig { FirstTokenTimeoutMs = 2000, TurnTimeoutMs = 4000, FrameIntervalMs = 20, IdleRecheckMs = 40 };
            config.Engine.Url = Engine.Url;
            config.Engine.Model = "scripted-model";
            configure?.Invoke(config);
            config.Normalize(new List<string>());
            if (episode)
            {
                EpisodeFolder = Path.Combine(Path.GetTempPath(), "vision-loop-" + Guid.NewGuid().ToString("N")[..8]);
                Episode = new EpisodeLog(EpisodeFolder);
            }
            var rules = new ActionRules { LookUnit = config.LookUnit, MaxLook = config.MaxLook, PointerSpace = config.PointerSpace };
            Client = new SessionEngine(Engine.Url, null);
            Run = new GameRun(new RunSettings
            {
                Goal = "reach the exit",
                Driver = config,
                Rules = rules,
                SystemPrompt = SystemPrompt.Build(rules, "a test game with \"quotes\", a back\\slash and an é"),
                MaxSeconds = 30,
                KeepAliveMs = 200,
                MonitorMs = 10,
                PausePollMs = 10
            }, new RunParts { Engine = Client, Window = new Window(), Frames = Frames, Input = Input, User = new Nobody(), Recorder = Log, Episode = Episode });
            Run.Start();
            return Run;
        }

        public int FrameTurns => Engine.Turns - 1;

        public async ValueTask DisposeAsync()
        {
            if (Run != null)
            {
                await Run.StopAsync(StopReasons.Stopped, "test end", TimeSpan.FromSeconds(5));
                Run.Abort();
            }
            Episode?.Dispose();
            if (Client != null) await Client.DisposeAsync();
            Engine.Dispose();
            if (EpisodeFolder != null)
            {
                try { Directory.Delete(EpisodeFolder, true); } catch (IOException) { /* left to the temp cleaner */ }
            }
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

    // ---- the default loop idles ----

    [Fact]
    public async Task Run_AfterWait_AStillPictureSendsNoTurn_AndAChangedPictureIsAnsweredAtOnce()
    {
        await using var rig = new Rig();
        rig.Script("wait");
        var run = rig.Start();
        await Until(() => run.Status().IdleSteps >= 5, what: "five idle steps");

        // One frame was answered; since then the picture has not changed and no turn went out.
        Assert.Equal(1, rig.FrameTurns);
        var idleBefore = run.Status().IdleSteps;
        await Task.Delay(300);
        Assert.Equal(1, rig.FrameTurns);
        Assert.True(run.Status().IdleSteps > idleBefore, "The run stopped looking at the picture.");
        Assert.Equal(1, run.Status().Steps);
        Assert.Equal(RunState.Running, run.State);
        var idle = rig.Log.Idle();
        Assert.All(idle, step =>
        {
            Assert.Null(step.Line);
            Assert.Null(step.Usage);
            Assert.Equal(1, step.Step);
            Assert.False(step.Capture!.Value.Changed);
            Assert.Equal(0.0, step.Capture.Value.Diff);
        });
        // Every idle step looked at a newer frame than the one before it.
        Assert.Equal(idle.Select(s => s.Capture!.Value.Frame).OrderBy(n => n).Distinct(), idle.Select(s => s.Capture!.Value.Frame));
        // "wait" was applied once; an idle step applies nothing.
        Assert.Single(rig.Input.States());

        rig.Frames.Picture = 140;
        await Until(() => rig.Log.Sent().Length == 2, 2000, "the turn for the changed picture");
        var answered = rig.Log.Sent()[^1];
        Assert.True(answered.Capture!.Value.Changed);
        Assert.Equal(40.0, answered.Capture.Value.Diff);
        Assert.Equal(2, answered.Step);

        // The model said "wait" again and the picture is still again: the run idles again.
        var idleAfter = run.Status().IdleSteps;
        await Until(() => run.Status().IdleSteps >= idleAfter + 3, what: "idle steps after the change");
        Assert.Equal(2, rig.FrameTurns);
    }

    [Fact]
    public async Task Run_ADotThatHoldsKeysIsAlwaysAnswered_AndADotThatHoldsNothingIdles()
    {
        await using (var holding = new Rig())
        {
            holding.Script("w", ".");
            var run = holding.Start();
            await Until(() => holding.FrameTurns >= 8, what: "turns while w is held on a still picture");
            Assert.Equal(0, run.Status().IdleSteps);
            // Every "." renewed the held key under the dead-man limit.
            Assert.All(holding.Input.States(), s => Assert.Equal(new[] { "w" }, s.State.Keys.Select(k => k.Name)));
        }

        await using var rig = new Rig();
        rig.Script("wait", ".");
        var second = rig.Start();
        await Until(() => second.Status().IdleSteps >= 2, what: "idling after wait");
        rig.Frames.Picture = 160;
        await Until(() => rig.FrameTurns == 2, 2000, "the turn answered with a dot");
        var idle = second.Status().IdleSteps;
        await Until(() => second.Status().IdleSteps >= idle + 3, what: "idling after a dot that holds nothing");
        Assert.Equal(2, rig.FrameTurns);
    }

    [Fact]
    public async Task Run_ANewGoalEndsTheIdling_AndIsToldWithTheUnchangedPicture()
    {
        await using var rig = new Rig();
        rig.Script("wait");
        var run = rig.Start();
        await Until(() => run.Status().IdleSteps >= 3, what: "idling");
        Assert.Equal(1, rig.FrameTurns);

        run.SetGoal("open the chest");
        await Until(() => rig.Log.Sent().Length == 2, 2000, "the turn that tells the new goal");
        lock (rig.Texts) Assert.Equal("new goal: open the chest", rig.Texts[^1]);
        Assert.False(rig.Log.Sent()[^1].Capture!.Value.Changed);
        var idle = run.Status().IdleSteps;
        await Until(() => run.Status().IdleSteps >= idle + 2, what: "idling again");
        Assert.Equal(2, rig.FrameTurns);
    }

    [Fact]
    public async Task Run_AfterALineThatHoldsNothingButIsNoWait_TheStillPictureIsSentOnceMoreAfterTheRecheckTime()
    {
        await using var rig = new Rig();
        rig.Script("tap e", "wait");
        var run = rig.Start(c => c.IdleRecheckMs = 300);
        await Until(() => rig.Log.Sent().Length == 2, 3000, "the recheck turn");
        var sent = rig.Log.Sent();
        // Not before the recheck time, counted from the frame the tap answered; the frame sent is one the ring took in between.
        var gap = (sent[1].Capture!.Value.Tick - sent[0].Capture!.Value.Tick).TotalMilliseconds + sent[1].Capture!.Value.AgeMs;
        Assert.InRange(gap, 290, 1500);
        Assert.False(sent[1].Capture!.Value.Changed);
        // It was sent, not skipped: no idle step came before it.
        Assert.Equal(new[] { "applied", "applied" }, rig.Log.Steps().Take(2).Select(s => s.Outcome));
        // The answer to the recheck was "wait": from here the still picture is not sent again.
        await Until(() => run.Status().IdleSteps >= 2, 3000, "idling after the recheck");
        Assert.Equal(2, rig.FrameTurns);
    }

    [Fact]
    public async Task Run_WhileItIdles_ItKeepsItsConnectionOpen()
    {
        await using var rig = new Rig();
        rig.Engine.IdleCloseMs = 600;
        rig.Script("wait");
        var run = rig.Start();
        await Until(() => run.Status().IdleSteps >= 1, what: "idling");
        // KeepAliveMs is 200 in the rig: over 1.5 s of idling the session is asked for several times and the 600 ms idle close never fires.
        await Task.Delay(1500);
        Assert.Equal(RunState.Running, run.State);
        Assert.True(rig.Engine.Requests.Count(r => r.Method == "GET") >= 3, "No keep-open requests were sent while idling.");
        rig.Frames.Picture = 30;
        await Until(() => rig.FrameTurns == 2, 2000, "a turn after the idling");
        Assert.Equal(1, rig.Client!.ConnectionsOpened);
    }

    // ---- which frame a step answers ----

    [Fact]
    public async Task Run_AfterAPointerAction_AFrameWithoutAChangeWaitsForTheSettleTime_AndAChangedOneIsAnsweredAtOnce()
    {
        await using var rig = new Rig();
        rig.Script("click 10 10", "click 20 20", "w");
        // The second click changes the picture; the first changes nothing.
        rig.Input.OnPointer = n => { if (n == 2) rig.Frames.Picture = 180; };
        rig.Start(c => c.PointerSettleMs = 400);
        await Until(() => rig.Log.Sent().Length >= 3, 5000, "the turns after the two clicks");
        var sent = rig.Log.Sent();
        var clicks = rig.Input.Clicks();

        // After the first click nothing changed: the next frame answered was taken once the picture had its settle time.
        var afterFirst = (sent[1].Capture!.Value.Tick - clicks[0]).TotalMilliseconds;
        Assert.InRange(afterFirst, 390, 2000);
        Assert.False(sent[1].Capture!.Value.Changed);

        // After the second click the picture changed: the first frame that shows it is answered, long before the settle time.
        var afterSecond = (sent[2].Capture!.Value.Tick - clicks[1]).TotalMilliseconds;
        Assert.InRange(afterSecond, 0, 250);
        Assert.True(sent[2].Capture!.Value.Changed);
        Assert.Equal(80.0, sent[2].Capture!.Value.Diff);
    }

    [Fact]
    public async Task Run_EveryStepAnswersANewerFrame_TakenAfterTheActionBeforeIt_AtTheCaptureRate()
    {
        await using var rig = new Rig();
        rig.Script("w");
        var run = rig.Start(c => c.FrameIntervalMs = 100);
        await Until(() => rig.Log.Sent().Length >= 9, 8000, "nine steps");
        await run.StopAsync(StopReasons.Stopped, "enough", TimeSpan.FromSeconds(5));
        var sent = rig.Log.Sent();
        var applied = rig.Input.States();
        Assert.True(sent.Length >= 9);

        for (var i = 1; i < sent.Length; i++)
        {
            var (now, before) = (sent[i].Capture!.Value, sent[i - 1].Capture!.Value);
            Assert.True(now.Frame > before.Frame, $"step {i + 1} answered frame {now.Frame} after frame {before.Frame}");
            // The frame shows the game after the line before it was applied.
            Assert.True(now.Tick >= applied[i - 1].At.AddMilliseconds(-1), $"step {i + 1}'s frame is older than the action before it");
            Assert.InRange(now.AgeMs, 0, 100);
        }
        // One step per capture tick: the ticks of consecutive steps are one interval apart.
        var gaps = sent.Zip(sent.Skip(1), (a, b) => (b.Capture!.Value.Tick - a.Capture!.Value.Tick).TotalMilliseconds).OrderBy(g => g).ToArray();
        Assert.InRange(gaps[gaps.Length / 2], 80, 130);
        Assert.Equal(0, run.Status().IdleSteps);
        Assert.True(run.Status().FramesCaptured >= sent.Length);
        Assert.True(run.Frames.Count >= sent.Length);
    }

    // ---- the episode log ----

    private static string Sha(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    [Fact]
    public async Task Client_LastSent_IsTheBodyOnTheWire_AndSaysWhereItsImageIs()
    {
        using var engine = new ScriptedEngine();
        await using var client = new SessionEngine(engine.Url, null);
        var session = await client.CreateSessionAsync(new SessionSpec("scripted-model", "system \"prompt\"", 24, 0), default);
        Assert.Equal(("POST", "v1/sessions", 0), (client.LastSent.Method, client.LastSent.Path, client.LastSent.Images.Count));
        Assert.Equal(engine.Requests[^1].BodySha256, Sha(client.LastSent.Body.ToArray()));

        var image = Enumerable.Range(0, 3001).Select(i => (byte)(i * 7)).ToArray();
        await client.TurnAsync(session.Id, new TurnRequest(image, "image/jpeg", "goal: \"x\"\nnotes: é", 2000, 4000), default);
        var sent = client.LastSent;
        Assert.Equal($"v1/sessions/{session.Id}/turns", sent.Path);
        Assert.Equal(engine.Requests[^1].BodySha256, Sha(sent.Body.ToArray()));
        var span = Assert.Single(sent.Images);
        Assert.Equal(image, Convert.FromBase64String(Encoding.ASCII.GetString(sent.Body.Span.Slice(span.Offset, span.Length))));

        await client.TurnAsync(session.Id, new TurnRequest(default, "", "text only", 2000, 4000), default);
        Assert.Empty(client.LastSent.Images);
        Assert.Equal(engine.Requests[^1].BodySha256, Sha(client.LastSent.Body.ToArray()));

        await client.TruncateAsync(session.Id, 1, default);
        Assert.Equal("{\"messages\":1}", Encoding.UTF8.GetString(client.LastSent.Body.Span));
        await client.DeleteSessionAsync(session.Id, default);
        Assert.Equal(("DELETE", 0), (client.LastSent.Method, client.LastSent.Body.Length));
    }

    [Fact]
    public void EpisodeLog_WritesEveryKind_AndARequestRebuildsToTheBytesThatWereSent()
    {
        var folder = Path.Combine(Path.GetTempPath(), "episode-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            var jpeg = new byte[4097];
            new Random(7).NextBytes(jpeg);
            (jpeg[0], jpeg[1]) = (0xFF, 0xD8);
            var ring = new FrameRing(4, 2.0);
            var tick = new DateTime(2026, 12, 26, 12, 0, 0, 123, DateTimeKind.Utc);
            var entry = ring.Add(new GrabbedFrame { Encoded = jpeg, Width = 448, Height = 256, Method = "wgc", CaptureMs = 2.25, EncodeMs = 0.31 },
                FrameGeometry.For(new System.Drawing.Size(1280, 720), 448, 32), TimeProvider.System.GetTimestamp(), tick);

            // A turn body as the client writes it, and a session body with every kind of character a prompt can carry.
            var head = "{\"messages\":[{\"role\":\"user\",\"content\":[{\"type\":\"image_url\",\"image_url\":{\"url\":\"data:image/jpeg;base64,";
            var tail = "\"}},{\"type\":\"text\",\"text\":\"goal: reach the \\\"exit\\\"\\nnotes: é 漢 😀\"}]}],\"stream\":true}";
            var base64 = Convert.ToBase64String(jpeg);
            var turnBody = Encoding.UTF8.GetBytes(head + base64 + tail);
            var prompt = "line one\nline \"two\" \\ back, tab\t, é 漢 😀 </script> & + \u0001 end";
            var createBody = JsonSerializer.SerializeToUtf8Bytes(new { model = "m", messages = new[] { new { role = "system", content = prompt } }, stop = new[] { "\n" } });
            var parsed = ActionParser.Parse("w shift tap space lmb +5 -2 # door on the left", new ActionRules()).Action!;
            var worldReply = JsonNode.Parse("""{"state":"a quiet room","events":[{"kind":"discovery","text":"a chest","salient":true}],"predict":["nothing moves"],"check":{"verdict":"unclear","text":""}}""");

            // Where the picture's base64 lies in the turn body, as the client reports it; the text-only bodies have none.
            var picture = new[] { new ImageSpan(head.Length, base64.Length) };
            var none = Array.Empty<ImageSpan>();
            using (var log = new EpisodeLog(folder))
            {
                log.Start(new { goal = "reach the exit", frame_interval_ms = 500 });
                log.Frame(entry);
                log.Exchange(new EpisodeExchange
                {
                    Kind = EpisodeKinds.Policy, Tier = EpisodeTiers.Policy, Op = EpisodeOps.Create, Session = "sess_1",
                    Request = new SentRequest("POST", "v1/sessions", createBody, none), Reply = new { id = "sess_1", messages = 1, model = "m" }
                });
                log.Exchange(new EpisodeExchange
                {
                    Kind = EpisodeKinds.Policy, Tier = EpisodeTiers.Policy, Op = EpisodeOps.Turn, Session = "sess_1", Step = 1, Segment = 1, Frame = entry,
                    Request = new SentRequest("POST", "v1/sessions/sess_1/turns", turnBody, picture),
                    Reply = new { line = "w shift tap space lmb +5 -2 # door on the left", finish = "stop", messages = 5 },
                    Action = EpisodeLog.ActionNode(parsed), Result = "applied",
                    Ms = GameRun.StageTimes(new StepStages(1.5, 2.25, 0.31, 90.4, 12.4, 0.05, 0.2, 104.55))
                });
                log.Exchange(new EpisodeExchange { Kind = EpisodeKinds.Policy, Tier = EpisodeTiers.Policy, Op = EpisodeOps.Idle, Session = "sess_1", Frame = entry });
                log.Exchange(new EpisodeExchange
                {
                    Kind = EpisodeKinds.World, Tier = EpisodeTiers.World, Op = EpisodeOps.Turn, Session = "sess_2", Frame = entry,
                    Request = new SentRequest("POST", "v1/sessions/sess_2/turns", turnBody, picture), Reply = worldReply,
                    Ms = new { total = 310.2, first_token = 95.0, decode = 215.2 }
                });
                log.Exchange(new EpisodeExchange
                {
                    Kind = EpisodeKinds.Orientation, Tier = EpisodeTiers.Orientation, Op = EpisodeOps.Turn, Session = "sess_3", Trigger = "interval",
                    Request = new SentRequest("POST", "v1/sessions/sess_3/turns", Encoding.UTF8.GetBytes("{\"messages\":[]}"), none),
                    Reply = new { summary_update = "found a chest", goal_status = "on_track" }, Ms = new { total = 400.0 }
                });
                log.Exchange(new EpisodeExchange
                {
                    Kind = EpisodeKinds.Impulse, Tier = EpisodeTiers.Persona, Op = EpisodeOps.Turn, Session = "sess_4", Stimulus = "say", Applied = "goal_change",
                    Request = new SentRequest("POST", "v1/sessions/sess_4/turns", Encoding.UTF8.GetBytes("{\"messages\":[]}"), none),
                    Reply = new { speech = "On my way.", impulse = new { kind = "goal_change", durability = "momentary", new_goal = "open the chest" } },
                    Error = null
                });
                log.Exchange(new EpisodeExchange
                {
                    Kind = EpisodeKinds.Policy, Tier = EpisodeTiers.Policy, Op = EpisodeOps.Turn, Session = "sess_1", Step = 2, Frame = entry,
                    Request = new SentRequest("POST", "v1/sessions/sess_1/turns", turnBody, picture), Error = "engine:first_token_timeout"
                });
                log.Say(new EpisodeSay { Text = "open the chest", Source = "mcp", Speech = "On my way.", Impulse = new { kind = "goal_change", durability = "momentary" } });
                log.Say(new EpisodeSay { Text = "and then?", Source = "cli", Queued = true });
            }

            var records = EpisodeLog.Read(folder);
            Assert.Equal(new[] { "episode", "frame", "policy", "policy", "policy", "world", "orientation", "impulse", "policy", "say", "say" },
                records.Select(r => r["kind"]!.GetValue<string>()));
            Assert.All(records, r => Assert.True(r["ts"] != null && r["t_ms"] != null));

            Assert.Equal(EpisodeLog.Version, records[0]["version"]!.GetValue<int>());
            Assert.Equal("reach the exit", records[0]["goal"]!.GetValue<string>());

            var frame = records[1];
            Assert.Equal((1L, "f-000001.jpg", true, 1L), (frame["n"]!.GetValue<long>(), frame["file"]!.GetValue<string>(), frame["changed"]!.GetValue<bool>(), frame["keyframe"]!.GetValue<long>()));
            Assert.True(frame.ContainsKey("diff") && frame["diff"] == null, "A frame with nothing to compare writes diff: null.");
            Assert.Equal(tick, DateTime.Parse(frame["ts"]!.GetValue<string>(), null, System.Globalization.DateTimeStyles.RoundtripKind));
            Assert.Equal((448, 256, jpeg.Length, "wgc"), (frame["width"]!.GetValue<int>(), frame["height"]!.GetValue<int>(), frame["bytes"]!.GetValue<int>(), frame["method"]!.GetValue<string>()));
            Assert.Equal(jpeg, File.ReadAllBytes(Path.Combine(folder, "f-000001.jpg")));

            var create = records[2];
            Assert.Equal(("policy", "create", "sess_1"), (create["tier"]!.GetValue<string>(), create["op"]!.GetValue<string>(), create["session"]!.GetValue<string>()));
            Assert.Equal(("POST", "/v1/sessions"), (create["request"]!["method"]!.GetValue<string>(), create["request"]!["path"]!.GetValue<string>()));
            Assert.Equal(createBody, EpisodeLog.RebuildBody(folder, create["request"]!.AsObject()));
            Assert.True(EpisodeLog.BodyMatches(folder, create["request"]!.AsObject()));
            Assert.Equal(1, create["reply"]!["messages"]!.GetValue<int>());

            var turn = records[3];
            var request = turn["request"]!.AsObject();
            var parts = request["parts"]!.AsArray();
            Assert.Equal(3, parts.Count);
            Assert.Equal(head, parts[0]!.GetValue<string>());
            Assert.Equal("f-000001.jpg", parts[1]!["frame"]!.GetValue<string>());
            Assert.Equal(tail, parts[2]!.GetValue<string>());
            Assert.Equal((turnBody.Length, Sha(turnBody)), (request["bytes"]!.GetValue<int>(), request["sha256"]!.GetValue<string>()));
            Assert.Equal(turnBody, EpisodeLog.RebuildBody(folder, request));
            Assert.True(EpisodeLog.BodyMatches(folder, request));
            Assert.Equal((1, 1, 1L, "applied"), (turn["step"]!.GetValue<int>(), turn["segment"]!.GetValue<int>(), turn["frame"]!.GetValue<long>(), turn["result"]!.GetValue<string>()));
            Assert.Equal("w shift tap space lmb +5 -2 # door on the left", turn["reply"]!["line"]!.GetValue<string>());
            var action = turn["action"]!;
            Assert.Equal("state", action["kind"]!.GetValue<string>());
            Assert.Equal(new[] { "w", "shift" }, action["keys"]!.AsArray().Select(k => k!.GetValue<string>()));
            Assert.Equal(new[] { "lmb" }, action["buttons"]!.AsArray().Select(k => k!.GetValue<string>()));
            Assert.Equal(new[] { "space" }, action["tap_keys"]!.AsArray().Select(k => k!.GetValue<string>()));
            Assert.Equal(new[] { 50, -20 }, action["look"]!.AsArray().Select(k => k!.GetValue<int>()));
            Assert.Equal("door on the left", action["note"]!.GetValue<string>());
            Assert.Equal((104.55, 90.4), (turn["ms"]!["total"]!.GetValue<double>(), turn["ms"]!["first_token"]!.GetValue<double>()));

            Assert.Equal(("idle", false), (records[4]["op"]!.GetValue<string>(), records[4].ContainsKey("request")));
            Assert.Equal(("world", "turn", "unclear"), (records[5]["tier"]!.GetValue<string>(), records[5]["op"]!.GetValue<string>(), records[5]["reply"]!["check"]!["verdict"]!.GetValue<string>()));
            Assert.True(records[5]["reply"]!["events"]![0]!["salient"]!.GetValue<bool>());
            Assert.Equal(310.2, records[5]["ms"]!["total"]!.GetValue<double>());
            Assert.Equal(("orientation", "interval", "on_track"), (records[6]["tier"]!.GetValue<string>(), records[6]["trigger"]!.GetValue<string>(), records[6]["reply"]!["goal_status"]!.GetValue<string>()));
            Assert.Equal(("persona", "say", "goal_change", "open the chest"), (records[7]["tier"]!.GetValue<string>(), records[7]["stimulus"]!.GetValue<string>(),
                records[7]["applied"]!.GetValue<string>(), records[7]["reply"]!["impulse"]!["new_goal"]!.GetValue<string>()));
            Assert.Equal(("engine:first_token_timeout", false), (records[8]["error"]!.GetValue<string>(), records[8].ContainsKey("reply")));
            Assert.Equal(("open the chest", "mcp", "On my way.", "momentary"), (records[9]["text"]!.GetValue<string>(), records[9]["source"]!.GetValue<string>(),
                records[9]["speech"]!.GetValue<string>(), records[9]["impulse"]!["durability"]!.GetValue<string>()));
            Assert.Equal(("and then?", true), (records[10]["text"]!.GetValue<string>(), records[10]["queued"]!.GetValue<bool>()));

            // A frame file that is not the frame that was sent is noticed.
            jpeg[100] ^= 0xFF;
            File.WriteAllBytes(Path.Combine(folder, "f-000001.jpg"), jpeg);
            Assert.False(EpisodeLog.BodyMatches(folder, request));
        }
        finally
        {
            try { Directory.Delete(folder, true); } catch (IOException) { /* left to the temp cleaner */ }
        }
    }

    [Fact]
    public async Task Run_WithAnEpisodeLog_KeepsEveryFrameAndEveryRequestExactlyAsSent_InTheOrderItWasSent()
    {
        await using var rig = new Rig();
        rig.Script("w +5 -3 # mind the gap", "jump over it", "click 20 20", "wait", "done finished");
        var run = rig.Start(episode: true);
        // The run idles after "wait"; a changed picture gets the last line.
        await Until(() => run.Status().IdleSteps >= 2, 8000, "idling after wait");
        rig.Frames.Picture = 150;
        await Until(() => run.State == RunState.Stopped, 5000, "the run to stop");
        await run.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(StopReasons.Done, run.Status().Reason);
        rig.Episode!.Dispose();

        var folder = rig.EpisodeFolder!;
        var records = EpisodeLog.Read(folder);
        Assert.Equal("episode", records[0]["kind"]!.GetValue<string>());
        Assert.Equal((EpisodeLog.Version, "reach the exit", 20), (records[0]["version"]!.GetValue<int>(), records[0]["goal"]!.GetValue<string>(), records[0]["frame_interval_ms"]!.GetValue<int>()));
        Assert.All(records.Skip(1), r => Assert.Contains(r["kind"]!.GetValue<string>(), new[] { "frame", "policy" }));

        // Every frame the ring took is there, numbered without a gap, as the bytes the ring kept.
        var frames = records.Where(r => r["kind"]!.GetValue<string>() == "frame").ToList();
        Assert.Equal(Enumerable.Range(1, frames.Count).Select(n => (long)n), frames.Select(f => f["n"]!.GetValue<long>()));
        Assert.Equal(run.Status().FramesCaptured, frames.Count);
        foreach (var frame in frames)
        {
            var bytes = File.ReadAllBytes(Path.Combine(folder, frame["file"]!.GetValue<string>()));
            Assert.Equal(frame["bytes"]!.GetValue<int>(), bytes.Length);
            Assert.Equal((0xFF, 0xD8), (bytes[0], bytes[1]));
            // The grabber reuses its buffer: a frame's bytes are its own only if the ring copied them.
            Assert.Equal((int)frame["n"]!.GetValue<long>(), BitConverter.ToInt32(bytes, 2));
        }
        Assert.Equal(frames.Count + 1 + records.Count(r => r["kind"]!.GetValue<string>() == "policy"), records.Count);

        // The policy tier's timeline: what was done with the session, in order.
        var policy = records.Where(r => r["kind"]!.GetValue<string>() == "policy").ToList();
        Assert.All(policy, p => Assert.Equal("policy", p["tier"]!.GetValue<string>()));
        var ops = policy.Where(p => p["op"]!.GetValue<string>() != "idle").Select(p => p["op"]!.GetValue<string>() + (p["result"] is { } r ? ":" + r.GetValue<string>() : "")).ToArray();
        Assert.Equal(new[]
        {
            "create", "turn:opening", "turn:applied", "turn:rejected:unknown_word", "truncate", "turn:applied", "turn:applied", "turn:done", "delete"
        }, ops);
        Assert.True(policy.Count(p => p["op"]!.GetValue<string>() == "idle") >= 2);
        var turns = policy.Where(p => p["op"]!.GetValue<string>() == "turn").ToList();
        Assert.Equal(new[] { "ok", "w +5 -3 # mind the gap", "jump over it", "click 20 20", "wait", "done finished" }, turns.Select(t => t["reply"]!["line"]!.GetValue<string>()));
        Assert.Equal(new[] { 0, 1, 2, 3, 4, 5 }, turns.Select(t => t["step"]!.GetValue<int>()));
        Assert.Equal(new[] { 50, -30 }, turns[1]["action"]!["look"]!.AsArray().Select(v => v!.GetValue<int>()));
        Assert.Equal("mind the gap", turns[1]["action"]!["note"]!.GetValue<string>());
        Assert.False(turns[2].ContainsKey("action"));
        Assert.Contains("jump", turns[2]["reason"]!.GetValue<string>());
        Assert.Equal(("pointer", "click", 20.0), (turns[3]["action"]!["kind"]!.GetValue<string>(), turns[3]["action"]!["pointer"]!.GetValue<string>(), turns[3]["action"]!["x"]!.GetValue<double>()));
        Assert.Equal("rejected", policy.Single(p => p["op"]!.GetValue<string>() == "truncate")["why"]!.GetValue<string>());
        Assert.Equal("yes", policy[^1]["reply"]!["deleted"]!.GetValue<string>());
        foreach (var turn in turns.Skip(1))
        {
            // A frame turn names the frame it showed, its image is that frame's file, and its stage times are there.
            var n = turn["frame"]!.GetValue<long>();
            Assert.Equal(EpisodeLog.FrameFile(n, "image/jpeg"), turn["request"]!["parts"]![1]!["frame"]!.GetValue<string>());
            Assert.Contains(frames, f => f["n"]!.GetValue<long>() == n);
            Assert.True(turn["ms"]!["total"]!.GetValue<double>() > 0);
        }
        Assert.Single(turns[0]["request"]!["parts"]!.AsArray());

        // Exactly as sent: every request the engine received is in the log with the same method, path and bytes, in the same order.
        var logged = policy.Where(p => p.ContainsKey("request")).Select(p => p["request"]!.AsObject()).ToList();
        Assert.All(logged, request => Assert.True(EpisodeLog.BodyMatches(folder, request), $"{request["path"]} does not rebuild to the body that was sent"));
        var wire = rig.Engine.Requests.Where(r => r.Method != "GET").Select(r => (r.Method, r.Path, r.BodyBytes, r.BodySha256)).ToArray();
        Assert.Equal(wire, logged.Select(r => (r["method"]!.GetValue<string>(), r["path"]!.GetValue<string>(), r["bytes"]!.GetValue<int>(), r["sha256"]!.GetValue<string>())));
        Assert.Equal(9, wire.Length);
    }

    // ---- configuration ----

    [Fact]
    public void Config_TheCaptureDefaults_AndTheirClamps()
    {
        var defaults = new GameDriverConfig();
        Assert.Equal((500, 120, 2.0, false, 500), (defaults.FrameIntervalMs, defaults.RingFrames, defaults.ChangeThreshold, defaults.RecordEpisode, defaults.IdleRecheckMs));

        var notes = new List<string>();
        var config = GameDriverConfig.Parse("""{ "gameDriver": { "frameIntervalMs": 1, "ringFrames": 0, "changeThreshold": -1, "recordEpisode": true } }""");
        config.Normalize(notes);
        Assert.Equal((10, 2, 2.0, true), (config.FrameIntervalMs, config.RingFrames, config.ChangeThreshold, config.RecordEpisode));
        Assert.Equal(3, notes.Count);

        notes.Clear();
        var set = GameDriverConfig.Parse("""{ "gameDriver": { "frameIntervalMs": 250, "ringFrames": 240, "changeThreshold": 3.5 } }""");
        set.Normalize(notes);
        Assert.Equal((250, 240, 3.5), (set.FrameIntervalMs, set.RingFrames, set.ChangeThreshold));
        Assert.Empty(notes);
    }
}
