using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using PlaywrightWindows.Mcp.Game;

namespace FlaUI.Mcp.Game.Tests;

/// <summary>
/// The two slow tiers against the scripted engine, which answers each session by its response format: the session they
/// share the mechanics of (creation, the budget and the exchanges sent again, a lost session, an unusable reply, the
/// episode records), the world model (its cadence, which frames it is shown, what the policy is told and when) and the
/// orientation tier (when it passes, what it reads, what it does with a new goal).
/// </summary>
public class TierTests
{
    private static readonly System.Drawing.Size Client = new(1280, 720);

    private sealed class Window : IGameWindow
    {
        public volatile bool Foreground = true;
        public string Handle => "w1";
        public WindowProbe Probe() => new(true, true, Foreground, false, Client.Width, Client.Height);
    }

    /// <summary>A recorder with a run folder (the tiers persist into it) that keeps the steps, the events and the tier lines.</summary>
    private sealed class Log : IRunRecorder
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

    private static string WorldJson(string state, params (string Kind, string Text, bool Salient)[] events) => JsonSerializer.Serialize(new
    {
        state,
        events = events.Select(e => new { kind = e.Kind, text = e.Text, salient = e.Salient }),
        predict = new[] { "nothing moves" },
        check = new { verdict = "unclear", text = "" }
    });

    private static string OrientationJson(string summary, string status, string? newGoal = null, string? note = null)
    {
        var reply = new JsonObject { ["summary_update"] = summary, ["goal_status"] = status };
        if (newGoal != null) reply["new_long_goal"] = newGoal;
        if (note != null) reply["plan_note"] = note;
        return reply.ToJsonString();
    }

    private sealed class Rig : IAsyncDisposable
    {
        public readonly ScriptedEngine Engine = new();
        public readonly VisionLoopTests.PictureFrames Frames = new();
        public readonly VisionLoopTests.Input Input = new();
        public readonly Window Window = new();
        public readonly Log Log = new();
        private readonly List<ScriptedTurn> _world = new(), _orientation = new(), _policy = new();
        private readonly List<(string Session, string Reply)> _worldReplies = new();
        private readonly List<IAsyncDisposable> _clients = new();
        public Func<ScriptedTurn, int, ScriptedReply> World = (_, n) => new ScriptedReply(WorldJson($"state {n}"));
        public Func<ScriptedTurn, int, ScriptedReply> Orientation = (_, n) => new ScriptedReply(OrientationJson($"summary {n}", "on_track"));
        public Func<ScriptedTurn, string> Policy = _ => "w";
        public EpisodeLog? Episode;
        public GameRun? Run;

        public Rig()
        {
            Engine.OnTurn = Answer;
            Current.Value = this;
        }

        /// <summary>What the rig has seen so far, for the message of a wait that timed out.</summary>
        public string Describe()
        {
            string Lines(string tier) => string.Join(" ", Log.Tiers(tier).Select(l => $"{l["outcome"]!.GetValue<string>()}@{l["at_ms"]!.GetValue<double>():0}"));
            var status = Run?.Status();
            return $"state {status?.State} {status?.Reason} steps {status?.Steps} idle {status?.IdleSteps} frames {status?.FramesCaptured}; policy turns {PolicyTurns().Length}; "
                + $"world [{Lines("world")}]; orientation [{Lines("orientation")}]; engine requests {Engine.Requests.Count} on {Engine.Requests.Select(r => r.Connection).Distinct().Count()} connections, "
                + $"sessions created {Engine.SessionsCreated}";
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
                default:
                    if (!turn.HasImage) return new ScriptedReply("ok");
                    lock (_policy) _policy.Add(turn);
                    return new ScriptedReply(Policy(turn), DelayMs: 5);
            }
        }

        public ScriptedTurn[] WorldTurns() { lock (_world) return _world.ToArray(); }
        public (string Session, string Reply)[] WorldReplies() { lock (_world) return _worldReplies.ToArray(); }
        public ScriptedTurn[] OrientationTurns() { lock (_orientation) return _orientation.ToArray(); }
        public ScriptedTurn[] PolicyTurns() { lock (_policy) return _policy.ToArray(); }

        /// <summary>The world-state lines the policy was told, as (age in seconds, JSON), in order.</summary>
        public (double Age, string Json)[] Told() => PolicyTurns().Select(t => t.Text ?? "").SelectMany(text => text.Split('\n'))
            .Select(line => Regex.Match(line, @"^world-state \(age (\d+\.\d) s\): (\{.*\})$")).Where(m => m.Success)
            .Select(m => (double.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture), m.Groups[2].Value)).ToArray();

        public GameRun Start(Action<GameDriverConfig>? configure = null, bool world = true, bool orientation = false, bool episode = false, int triggerGapMs = 0)
        {
            var config = new GameDriverConfig
            {
                FirstTokenTimeoutMs = 2000, TurnTimeoutMs = 4000, FrameIntervalMs = 50, IdleRecheckMs = 50, WorldModelMinIntervalMs = 100,
                OrientationIntervalS = 3600
            };
            config.Engine.Url = Engine.Url;
            config.Engine.Model = "scripted-model";
            configure?.Invoke(config);
            config.Normalize(new List<string>());
            if (episode) Episode = new EpisodeLog(Log.Folder!);
            var rules = new ActionRules { LookUnit = config.LookUnit, MaxLook = config.MaxLook, PointerSpace = config.PointerSpace };
            SessionEngine Client()
            {
                var client = new SessionEngine(Engine.Url, null);
                _clients.Add(client);
                return client;
            }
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
                OrientationTriggerGapMs = triggerGapMs
            }, new RunParts
            {
                Engine = Client(), Window = Window, Frames = Frames, Input = Input, User = new VisionLoopTests.Nobody(), Recorder = Log, Episode = Episode,
                WorldEngine = world ? Client() : null, OrientationEngine = orientation ? Client() : null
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
    }

    /// <summary>The rig of the test that is running, so that a wait that times out can say what the rig saw.</summary>
    private static readonly AsyncLocal<Rig?> Current = new();

    /// <summary>
    /// Waits for the rig to get somewhere. The time is generous on purpose: on the development machine a new loopback
    /// connection now and then stalls for seconds, a turn caught by it fails, and the tier tries again after its pause.
    /// </summary>
    private static async Task Until(Func<bool> condition, int timeoutMs = 15000, string what = "condition")
    {
        var end = Environment.TickCount64 + timeoutMs;
        while (!condition())
        {
            if (Environment.TickCount64 >= end) Assert.Fail($"Timed out waiting for: {what} ({Current.Value?.Describe()})");
            await Task.Delay(5);
        }
    }

    private static string Sha(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    // ---- the session both tiers stand on ----

    private static FrameEntry[] SomeFrames(int count)
    {
        var ring = new FrameRing(count, 2.0);
        var geometry = FrameGeometry.For(Client, 448, 32);
        return Enumerable.Range(1, count).Select(n =>
        {
            var bytes = new byte[600 + n];
            Array.Fill(bytes, (byte)n);
            (bytes[0], bytes[1]) = (0xFF, 0xD8);
            return ring.Add(new GrabbedFrame { Encoded = bytes, Width = 448, Height = 256, Method = "test" }, geometry, TimeProvider.System.GetTimestamp(), DateTime.UtcNow);
        }).ToArray();
    }

    private static TierSettings Settings(int keepTurns = 2, int budget = 700, int firstTokenMs = 2000) => new()
    {
        Tier = EpisodeTiers.World, Kind = EpisodeKinds.World, SystemPrompt = "watch the game", ResponseFormat = WorldModelPrompt.ResponseFormat, MaxTokens = 220,
        Temperature = 0.2, KeepTurns = keepTurns, BudgetTokens = budget, Model = "scripted-model", FirstTokenTimeoutMs = firstTokenMs, TurnTimeoutMs = 2 * firstTokenMs
    };

    private static readonly Func<IReadOnlyList<TurnMessage>?> NoOpening = () => null;

    /// <summary>TIER_KEEP_EPISODES=&lt;folder&gt; keeps the episodes of the session tests for the replay harness, each under its name.</summary>
    private static void Keep(string folder, string name)
    {
        if (Environment.GetEnvironmentVariable("TIER_KEEP_EPISODES") is not { Length: > 0 } keep) return;
        var target = Directory.CreateDirectory(Path.Combine(keep, name)).FullName;
        foreach (var file in Directory.GetFiles(folder)) File.Copy(file, Path.Combine(target, Path.GetFileName(file)), overwrite: true);
    }

    [Fact]
    public async Task Session_IsCreatedWithItsFormat_CutBackAtItsBudget_AndSendsItsLastExchangesAgain_AllOfItInTheEpisodeAsSent()
    {
        var folder = Path.Combine(Path.GetTempPath(), "tier-session-" + Guid.NewGuid().ToString("N")[..8]);
        using var engine = new ScriptedEngine { TokensPerMessage = 100 };
        var seen = new List<ScriptedTurn>();
        engine.OnTurn = turn =>
        {
            lock (seen) seen.Add(turn);
            return new ScriptedReply($"{{\"n\": {turn.Index}}}");
        };
        try
        {
            var frames = SomeFrames(14);
            await using var client = new SessionEngine(engine.Url, null);
            using (var episode = new EpisodeLog(folder))
            {
                episode.Start(new { goal = "a tier session at its budget", frame_interval_ms = 500 });
                foreach (var frame in frames) episode.Frame(frame);
                // 100 tokens a message: the fourth turn's prompt (8 messages) and reply pass the budget of 700.
                var session = new TierSession(Settings(keepTurns: 2, budget: 700), client, episode, TimeProvider.System);
                for (var n = 1; n <= 7; n++)
                {
                    var turn = await session.TurnAsync(new[] { frames[2 * n - 2], frames[2 * n - 1] }, $"turn {n}", NoOpening, null, null, default);
                    Assert.Equal((TierTurn.Published, n), (turn.Outcome, turn.Reply!["n"]!.GetValue<int>()));
                    Assert.Equal($"{{\"n\": {n}}}", turn.Text);
                }
                Assert.Equal((1, 2), (session.Created, session.Rollovers));
                await session.DeleteAsync();
                Assert.Empty(engine.OpenSessions);
            }

            // The session body: the system message, the tier's defaults, its format, and no line stop.
            var created = Assert.Single(engine.Created).Body;
            Assert.Equal("watch the game", created["messages"]![0]!["content"]!.GetValue<string>());
            Assert.Equal(("none", 220, 0.2), (created["reasoning_effort"]!.GetValue<string>(), created["max_tokens"]!.GetValue<int>(), created["temperature"]!.GetValue<double>()));
            Assert.Equal((WorldModelPrompt.SchemaName, true), (created["response_format"]!["json_schema"]!["name"]!.GetValue<string>(),
                created["response_format"]!["json_schema"]!["strict"]!.GetValue<bool>()));
            Assert.False(created.ContainsKey("stop"));

            // Turns 1 to 4 carry their own message; turn 5 follows the truncate and carries turns 3 and 4 ahead of its own, with
            // their pictures; turn 6 is alone again; turn 7 is the next rollover (turns 5 and 6 again).
            lock (seen)
            {
                Assert.Equal(new[] { 1, 1, 1, 1, 5, 1, 5 }, seen.Select(t => t.Messages));
                Assert.Equal(new[] { 2, 2, 2, 2, 6, 2, 6 }, seen.Select(t => t.AllImages));
                Assert.All(seen, t => Assert.Equal((2, WorldModelPrompt.SchemaName), (t.Images, t.Schema)));
                Assert.Equal(Enumerable.Range(1, 7).Select(n => $"turn {n}"), seen.Select(t => t.Text));
            }
            var truncates = engine.Requests.Where(r => r.Path.EndsWith("/truncate")).ToArray();
            Assert.Equal(2, truncates.Length);
            Assert.All(truncates, t => Assert.Equal(Sha("{\"messages\":1}"u8.ToArray()), t.BodySha256));

            var records = EpisodeLog.Read(folder).Where(r => r["kind"]!.GetValue<string>() == "world").ToList();
            Assert.All(records, r => Assert.Equal("world", r["tier"]!.GetValue<string>()));
            Assert.Equal(new[] { "create", "turn", "turn", "turn", "turn", "truncate", "turn", "turn", "truncate", "turn", "delete" }, records.Select(r => r["op"]!.GetValue<string>()));
            var turns = records.Where(r => r["op"]!.GetValue<string>() == "turn").ToList();
            // What a turn showed for the first time, and the session's count after it: 1 + 2 per turn, and 1 + 5 + 1 after a rollover.
            Assert.Equal(Enumerable.Range(1, 7).Select(n => new long[] { 2 * n - 1, 2 * n }), turns.Select(t => t["frames"]!.AsArray().Select(f => f!.GetValue<long>()).ToArray()));
            Assert.Equal(new[] { 3, 5, 7, 9, 7, 9, 7 }, turns.Select(t => t["messages"]!.GetValue<int>()));
            Assert.All(turns, t => Assert.Equal(("published", "stop"), (t["result"]!.GetValue<string>(), t["finish"]!.GetValue<string>())));
            Assert.Equal(Enumerable.Range(1, 7), turns.Select(t => t["reply"]!["n"]!.GetValue<int>()));
            Assert.All(turns, t => Assert.True(t["usage"]!["prompt"]!.GetValue<int>() > 0 && t["ms"]!["total"]!.GetValue<double>() >= 0));
            // The rollover turn's body: the two kept exchanges (their pictures as frame files, their replies as assistant text),
            // then the new message.
            var parts = turns[4]["request"]!["parts"]!.AsArray();
            Assert.Equal(new[] { "f-000005.jpg", "f-000006.jpg", "f-000007.jpg", "f-000008.jpg", "f-000009.jpg", "f-000010.jpg" },
                parts.OfType<JsonObject>().Select(p => p["frame"]!.GetValue<string>()));
            var text = string.Concat(parts.Where(p => p is JsonValue).Select(p => p!.GetValue<string>()));
            Assert.Matches("\"text\":\"turn 3\".*\"role\":\"assistant\",\"content\":\"\\{\\\\\"n\\\\\": 3\\}\".*\"text\":\"turn 4\".*\"n\\\\\": 4.*\"text\":\"turn 5\"", text);
            Assert.Equal("budget", records[5]["why"]!.GetValue<string>());

            // Exactly as sent: every logged request rebuilds to the bytes the engine received, in the order it received them.
            var logged = records.Select(r => r["request"]!.AsObject()).ToList();
            Assert.All(logged, request => Assert.True(EpisodeLog.BodyMatches(folder, request), $"{request["path"]} does not rebuild to the body that was sent"));
            Assert.Equal(engine.Requests.Select(r => (r.Method, r.Path, r.BodySha256)),
                logged.Select(r => (r["method"]!.GetValue<string>(), r["path"]!.GetValue<string>(), r["sha256"]!.GetValue<string>())));
            Keep(folder, "tier-rollover");
        }
        finally
        {
            try { Directory.Delete(folder, true); } catch (IOException) { /* left to the temp cleaner */ }
        }
    }

    [Fact]
    public async Task Session_TheEngineLost_SaysSo_AndTheNextTurnCreatesItAgainWithTheOpeningTheTierGives()
    {
        using var engine = new ScriptedEngine();
        var seen = new List<ScriptedTurn>();
        engine.OnTurn = turn =>
        {
            lock (seen) seen.Add(turn);
            return new ScriptedReply("{\"ok\": true}");
        };
        var frames = SomeFrames(4);
        await using var client = new SessionEngine(engine.Url, null);
        var session = new TierSession(Settings(), client, null, TimeProvider.System);
        Assert.True((await session.TurnAsync(new[] { frames[0] }, "one", NoOpening, null, null, default)).Ok);
        Assert.True((await session.TurnAsync(new[] { frames[1] }, "two", NoOpening, null, null, default)).Ok);
        Assert.Equal(5, session.Messages);

        engine.ForgetSessions();
        var lost = await session.TurnAsync(new[] { frames[2] }, "three", NoOpening, null, null, default);
        Assert.Equal(("engine:session_not_found", true, false, false), (lost.Outcome, lost.Lost, lost.Ok, lost.Dead));
        Assert.Null(session.SessionId);

        var opening = new[] { new TurnMessage("user", "The state so far?"), new TurnMessage("assistant", "{\"state\":\"a cave\"}") };
        var again = await session.TurnAsync(new[] { frames[3] }, "four", () => opening, null, null, default);
        Assert.True(again.Ok);
        Assert.Equal((2, 5), (session.Created, session.Messages));
        var body = engine.Created[1].Body;
        Assert.Equal(new[] { "system", "user", "assistant" }, body["messages"]!.AsArray().Select(m => m!["role"]!.GetValue<string>()));
        Assert.Equal(new[] { "watch the game", "The state so far?", "{\"state\":\"a cave\"}" }, body["messages"]!.AsArray().Select(m => m!["content"]!.GetValue<string>()));
        // The new session starts from its opening: nothing of the lost one is sent again.
        lock (seen) Assert.Equal((1, 1, "four"), (seen[^1].Messages, seen[^1].AllImages, seen[^1].Text));

        // The same when a keep-open GET finds the session gone.
        engine.ForgetSessions();
        await session.KeepAliveAsync(0, default);
        Assert.Null(session.SessionId);
        Assert.True((await session.TurnAsync(new[] { frames[0] }, "five", NoOpening, null, null, default)).Ok);
        Assert.Equal(3, session.Created);
        var gets = engine.Requests.Count(r => r.Method == "GET");
        await session.KeepAliveAsync(60_000, default);
        Assert.Equal(gets, engine.Requests.Count(r => r.Method == "GET"));
        await session.KeepAliveAsync(0, default);
        Assert.Equal(gets + 1, engine.Requests.Count(r => r.Method == "GET"));
    }

    [Fact]
    public async Task Session_AReplyThatIsNotTheJsonAskedFor_IsTakenOutAgain_AndEngineFailuresAreNamed()
    {
        using var engine = new ScriptedEngine();
        var script = new Queue<ScriptedReply>(new[]
        {
            new ScriptedReply("{\"n\": 1}"), new ScriptedReply("{\"state\": \"cut off in the mid", Finish: "length"), new ScriptedReply("no json at all"),
            new ScriptedReply("[1, 2]"), new ScriptedReply(Stall: true), new ScriptedReply(Status: 500), new ScriptedReply("{\"n\": 7}")
        });
        engine.OnTurn = _ => script.Dequeue();
        var folder = Path.Combine(Path.GetTempPath(), "tier-rejected-" + Guid.NewGuid().ToString("N")[..8]);
        var frames = SomeFrames(2);
        await using var client = new SessionEngine(engine.Url, null);
        var applied = new List<int>();
        using var episode = new EpisodeLog(folder);
        episode.Start(new { goal = "a tier session and replies it cannot use", frame_interval_ms = 500 });
        foreach (var frame in frames) episode.Frame(frame);
        var session = new TierSession(Settings(firstTokenMs: 500), client, episode, TimeProvider.System);
        async Task<TierTurn> Turn() => await session.TurnAsync(new[] { frames[0] }, "look", NoOpening, null, reply =>
        {
            applied.Add(reply["n"]!.GetValue<int>());
            return null;
        }, default);

        Assert.True((await Turn()).Ok);
        var cut = await Turn();
        Assert.Equal(("rejected:length", false, "{\"state\": \"cut off in the mid"), (cut.Outcome, cut.Ok, cut.Text));
        Assert.Equal("rejected:invalid_json", (await Turn()).Outcome);
        Assert.Equal("rejected:invalid_json", (await Turn()).Outcome);
        // Each of the three was removed: the session holds the system message and the one good exchange.
        Assert.Equal(3, session.Messages);
        Assert.Equal(3, engine.Count("POST", "/truncate"));
        Assert.Equal("engine:first_token_timeout", (await Turn()).Outcome);
        Assert.Equal("engine:servererror", (await Turn()).Outcome);
        var good = await Turn();
        Assert.Equal((TierTurn.Published, 5), (good.Outcome, session.Messages));
        // Only a reply the tier can use reaches it.
        Assert.Equal(new[] { 1, 7 }, applied);
        await session.DeleteAsync();
        episode.Dispose();

        // The episode keeps what came back as it came: the reply's text when it was no JSON object, the failure's name when
        // there was no reply, and the truncate that took a rejected exchange out.
        try
        {
            var records = EpisodeLog.Read(folder).Where(r => r["kind"]!.GetValue<string>() == "world").ToList();
            Assert.Equal(new[]
            {
                "create", "turn:published", "turn:rejected:length", "truncate:rejected", "turn:rejected:invalid_json", "truncate:rejected",
                "turn:rejected:invalid_json", "truncate:rejected", "turn:engine:first_token_timeout", "turn:engine:servererror", "turn:published", "delete"
            }, records.Select(r => r["op"]!.GetValue<string>() + ((r["result"] ?? r["why"] ?? r["error"]) is { } tail ? ":" + tail.GetValue<string>() : "")));
            var rejected = records.Where(r => r["result"]?.GetValue<string>().StartsWith("rejected") == true).ToList();
            Assert.Equal(new[] { "{\"state\": \"cut off in the mid", "no json at all", "[1, 2]" }, rejected.Select(r => r["reply_text"]!.GetValue<string>()));
            Assert.Equal(new[] { "length", "stop", "stop" }, rejected.Select(r => r["finish"]!.GetValue<string>()));
            Assert.All(rejected, r => Assert.True(!r.ContainsKey("reply") && r["messages"]!.GetValue<int>() == 5));
            Assert.All(records.Where(r => r["op"]!.GetValue<string>() == "truncate"), r => Assert.Equal(3, r["reply"]!["messages"]!.GetValue<int>()));
            Assert.All(records.Where(r => r.ContainsKey("error")), r => Assert.True(!r.ContainsKey("reply") && !r.ContainsKey("reply_text") && r.ContainsKey("request")));
            Assert.All(records, r => Assert.True(EpisodeLog.BodyMatches(folder, r["request"]!.AsObject())));
            Keep(folder, "tier-rejected");
        }
        finally
        {
            try { Directory.Delete(folder, true); } catch (IOException) { /* left to the temp cleaner */ }
        }

        using var locked = new ScriptedEngine("the-key");
        await using var wrong = new SessionEngine(locked.Url, "another-key");
        var refused = await new TierSession(Settings(), wrong, null, TimeProvider.System).TurnAsync(frames, "look", NoOpening, null, null, default);
        Assert.Equal(("engine:unauthorized", true, false), (refused.Outcome, refused.Dead, refused.Lost));
    }

    // ---- the world model ----

    [Fact]
    public void WorldState_ItsLineShowsItsAgeInSeconds()
    {
        var state = new WorldState(3, "{\"state\":\"a cave\"}", "a cave", false, TimeProvider.System.GetTimestamp(), 12);
        Assert.Equal("world-state (age 0.0 s): {\"state\":\"a cave\"}", state.Line(0));
        Assert.Equal("world-state (age 1.3 s): {\"state\":\"a cave\"}", state.Line(1.26));
        Assert.Equal("world-state (age 75.0 s): {\"state\":\"a cave\"}", state.Line(75));
        var line = state.Line(TimeProvider.System);
        Assert.Matches(@"^world-state \(age 0\.[0-2] s\): \{", line);
    }

    [Fact]
    public void WorldPrompt_TheFormatIsTheSchemaOfTheContract_AndThePolicyPromptExplainsTheLineOnlyWithTheTier()
    {
        var format = JsonNode.Parse(WorldModelPrompt.ResponseFormat)!;
        Assert.Equal(("json_schema", "world_state", true), (format["type"]!.GetValue<string>(), format["json_schema"]!["name"]!.GetValue<string>(),
            format["json_schema"]!["strict"]!.GetValue<bool>()));
        var schema = format["json_schema"]!["schema"]!;
        Assert.Equal(new[] { "state", "events", "predict", "check" }, schema["required"]!.AsArray().Select(r => r!.GetValue<string>()));
        Assert.Equal(new[] { "damage", "death", "discovery", "mob", "chat", "block_change", "prediction_miss", "other" },
            schema["properties"]!["events"]!["items"]!["properties"]!["kind"]!["enum"]!.AsArray().Select(k => k!.GetValue<string>()));
        Assert.Equal("boolean", schema["properties"]!["events"]!["items"]!["properties"]!["salient"]!["type"]!.GetValue<string>());
        Assert.Equal(new[] { "confirmed", "refuted", "unclear" }, schema["properties"]!["check"]!["properties"]!["verdict"]!["enum"]!.AsArray().Select(k => k!.GetValue<string>()));
        Assert.Equal(("array", "string"), (schema["properties"]!["predict"]!["type"]!.GetValue<string>(), schema["properties"]!["predict"]!["items"]!["type"]!.GetValue<string>()));

        var orientation = JsonNode.Parse(OrientationPrompt.ResponseFormat)!["json_schema"]!;
        Assert.Equal("orientation", orientation["name"]!.GetValue<string>());
        Assert.Equal(new[] { "summary_update", "goal_status" }, orientation["schema"]!["required"]!.AsArray().Select(r => r!.GetValue<string>()));
        Assert.Equal(new[] { "on_track", "done", "blocked", "stalled" }, orientation["schema"]!["properties"]!["goal_status"]!["enum"]!.AsArray().Select(k => k!.GetValue<string>()));
        Assert.Equal(new[] { "summary_update", "goal_status", "new_long_goal", "plan_note" }, orientation["schema"]!["properties"]!.AsObject().Select(p => p.Key));

        var rules = new ActionRules();
        var plain = SystemPrompt.Build(rules, "a test game");
        Assert.DoesNotContain("world-state", plain);
        var withTier = SystemPrompt.Build(rules, "a test game", worldState: true);
        Assert.Contains("world-state (age N s)", withTier);
        Assert.Equal(plain, withTier.Replace(withTier.Split('\n').Single(l => l.Contains("world-state")) + "\n", ""));
        Assert.Contains("The game: a test game", WorldModelPrompt.System("a test game"));
        Assert.Contains("The game: a test game", OrientationPrompt.System("a test game"));
    }

    [Fact]
    public async Task World_TurnsAtItsCadence_ShowsEveryFrameOnce_AndThePolicyIsToldEachStateOnceWithItsAge()
    {
        await using var rig = new Rig();
        rig.Frames.Drift = 1; // a picture that changes a little with every frame
        // A minimum interval far longer than the test: after the first turn only the cadence starts one.
        var run = rig.Start(c => c.WorldModelMinIntervalMs = 60_000);
        await Until(() => run.World!.Published >= 5 && rig.Told().Length >= 3, what: "five world states, three of them told");
        await rig.StopAsync();

        var lines = rig.Log.Tiers("world");
        Assert.All(lines, l => Assert.Equal("published", l["outcome"]!.GetValue<string>()));
        Assert.Equal(Enumerable.Range(1, lines.Length), lines.Select(l => l["turn"]!.GetValue<int>()));
        var shown = lines.Select(l => l["frames"]!.AsArray().Select(f => f!.GetValue<long>()).ToArray()).ToArray();
        // New frames only: no frame goes to the session twice, and never more than a turn may carry.
        var all = shown.SelectMany(f => f).ToArray();
        Assert.Equal(all.OrderBy(n => n).Distinct(), all);
        Assert.All(shown, f => Assert.InRange(f.Length, 1, WorldModelTier.MaxFramesPerTurn));
        Assert.Equal(1L, shown[0][0]);
        // Every two capture ticks: the newest frame of a turn is at least two frames after the one before.
        for (var i = 1; i < shown.Length; i++) Assert.True(shown[i][^1] - shown[i - 1][^1] >= 2, $"turn {i + 1} came {shown[i][^1] - shown[i - 1][^1]} tick(s) after turn {i}");
        Assert.Contains(shown.Skip(1), f => f.Length == 2);

        var turns = rig.WorldTurns();
        Assert.Equal(shown.Select(f => f.Length), turns.Select(t => t.Images));
        Assert.All(turns, t => Assert.Matches(@"^(1 picture|[2-4] pictures), taken \d+\.\d(, \d+\.\d)* s ago\.$", t.Text));
        Assert.All(turns, t => Assert.Equal((1, WorldModelPrompt.SchemaName), (t.Messages, t.Schema)));

        // The policy was told states the world tier published, each once, with an age of well under the test's length.
        var told = rig.Told();
        var published = rig.WorldReplies().Select(r => r.Reply).ToArray();
        Assert.All(told, t => Assert.Contains(t.Json, published));
        Assert.Equal(told.Select(t => t.Json).Distinct(), told.Select(t => t.Json));
        Assert.All(told, t => Assert.InRange(t.Age, 0, 3));
        // The policy steps on every frame and the world turns on every second one: most steps carry no state.
        Assert.True(rig.PolicyTurns().Length > told.Length);

        // Every published state went to world-state.json; what is there at the end is the last one.
        Assert.Equal(run.World!.Latest!.Json, File.ReadAllText(Path.Combine(rig.Log.Folder!, WorldModelTier.StateFile)));
        Assert.Equal(published[^1], run.World.Latest.Json);
        Assert.Equal((1, 0), (run.World.Sessions, run.World.Failures));
        Assert.Single(rig.Engine.SessionsOf(WorldModelPrompt.SchemaName));
        Assert.Empty(rig.Engine.OpenSessions);
        // Its own client: the world session's requests never share a connection with the policy's.
        var worldSession = rig.Engine.SessionsOf(WorldModelPrompt.SchemaName)[0];
        var policySession = rig.Engine.SessionsOf(null)[0];
        Assert.Empty(rig.Engine.Requests.Where(r => r.Path.Contains(worldSession)).Select(r => r.Connection)
            .Intersect(rig.Engine.Requests.Where(r => r.Path.Contains(policySession)).Select(r => r.Connection)));
    }

    [Fact]
    public async Task World_AChangedFrameGetsATurnAtOnce_ButNoTwoTurnsStartCloserThanTheMinimumInterval()
    {
        await using var rig = new Rig();
        rig.Frames.Drift = 10; // every frame passes the change gate
        // A cadence far longer than the test: only changed frames start a turn.
        var run = rig.Start(c =>
        {
            c.FrameIntervalMs = 20;
            c.WorldModelCadenceTicks = 1000;
            c.WorldModelMinIntervalMs = 200;
        });
        await Until(() => run.World!.Published >= 5, what: "five world states");
        await rig.StopAsync();
        var session = rig.Engine.SessionsOf(WorldModelPrompt.SchemaName)[0];
        var starts = rig.Engine.Requests.Where(r => r.Path.EndsWith(session + "/turns")).Select(r => r.At).ToArray();
        var gaps = starts.Zip(starts.Skip(1), (a, b) => (b - a).TotalMilliseconds).ToArray();
        Assert.All(gaps, gap => Assert.True(gap >= 190, $"two world turns started {gap:0} ms apart"));
        // And not slower than the limit asks: a changed frame is waiting whenever the limit has passed.
        Assert.InRange(gaps.OrderBy(g => g).ElementAt(gaps.Length / 2), 190, 320);
    }

    [Fact]
    public async Task World_APictureThatDoesNotChangeAtAllGetsNoTurn()
    {
        await using var rig = new Rig();
        var run = rig.Start(c => c.WorldModelMinIntervalMs = 0);
        await Until(() => run.World!.Published >= 1, what: "the first world state");
        var frames = run.Status().FramesCaptured;
        await Until(() => run.Status().FramesCaptured >= frames + 8, what: "eight more frames");
        // The first frame was something to see; the same picture again is not, however many ticks pass.
        Assert.Equal(1, run.World!.Turns);
        rig.Frames.Picture = 101; // one level: far under the change gate, but not the same picture
        await Until(() => run.World.Published == 2, what: "a turn for the picture that changed a little");
    }

    [Fact]
    public async Task World_ASessionTheEngineLost_IsOpenedAgainWithItsLastState_AndShownTheNewestFrame()
    {
        await using var rig = new Rig();
        rig.Frames.Drift = 1;
        var run = rig.Start();
        await Until(() => run.World!.Published >= 2, what: "two world states");
        rig.Engine.ForgetSessions();
        await Until(() => rig.Engine.SessionsOf(WorldModelPrompt.SchemaName).Count == 2 && rig.WorldTurns().Any(t => t.Session == rig.Engine.SessionsOf(WorldModelPrompt.SchemaName)[1]),
            what: "the second world session and its first turn");
        await rig.StopAsync();

        var sessions = rig.Engine.SessionsOf(WorldModelPrompt.SchemaName);
        var lastOfFirst = rig.WorldReplies().Last(r => r.Session == sessions[0]).Reply;
        var body = rig.Engine.Created.Single(c => c.Id == sessions[1]).Body;
        // The opening: the system message, then the last state as an exchange, so the model goes on from it.
        var messages = body["messages"]!.AsArray();
        Assert.Equal(new[] { "system", "user", "assistant" }, messages.Select(m => m!["role"]!.GetValue<string>()));
        Assert.Equal((WorldModelPrompt.OpeningText, lastOfFirst), (messages[1]!["content"]!.GetValue<string>(), messages[2]!["content"]!.GetValue<string>()));
        Assert.Equal(WorldModelPrompt.System("a test game"), messages[0]!["content"]!.GetValue<string>());
        // Its first turn shows the newest frame alone, and the session counts from its three opening messages.
        var first = rig.WorldTurns().First(t => t.Session == sessions[1]);
        Assert.Equal((1, 1, 1), (first.Images, first.Messages, first.SessionTurn));
        var outcomes = rig.Log.Tiers("world").Select(l => l["outcome"]!.GetValue<string>()).ToArray();
        var lostAt = Array.IndexOf(outcomes, "engine:session_not_found");
        Assert.True(lostAt >= 2, string.Join(" ", outcomes));
        Assert.Equal("published", outcomes[lostAt + 1]);
        Assert.Equal(5, rig.Log.Tiers("world")[lostAt + 1]["messages"]!.GetValue<int>());
        Assert.Equal(2, run.World!.Sessions);
    }

    [Fact]
    public async Task World_OverItsShareOfTheContextBudget_CutsItsSessionBack_AndSendsItsLastTurnsAgain()
    {
        await using var rig = new Rig();
        rig.Engine.TokensPerMessage = 100;
        rig.Frames.Drift = 1;
        // The world tier's share is a quarter of the budget, 1000 tokens: the prompt of its fifth turn (10 messages) reaches it.
        var run = rig.Start(c =>
        {
            c.ContextBudgetTokens = 4000;
            c.WorldModelKeepTurns = 2;
        });
        await Until(() => rig.WorldTurns().Length >= 7, what: "seven world turns");
        await rig.StopAsync();

        var turns = rig.WorldTurns();
        // Turn 6 follows the truncate and carries turns 4 and 5 ahead of its own message, with their pictures; turn 7 is alone again.
        Assert.Equal(new[] { 1, 1, 1, 1, 1, 5, 1 }, turns.Take(7).Select(t => t.Messages));
        Assert.Equal(turns[3].Images + turns[4].Images + turns[5].Images, turns[5].AllImages);
        Assert.All(turns.Take(5), t => Assert.Equal(t.Images, t.AllImages));
        var session = Assert.Single(rig.Engine.SessionsOf(WorldModelPrompt.SchemaName));
        var truncates = rig.Engine.Requests.Where(r => r.Path.EndsWith(session + "/truncate")).ToArray();
        Assert.NotEmpty(truncates);
        Assert.All(truncates, t => Assert.Equal(Sha("{\"messages\":1}"u8.ToArray()), t.BodySha256));
        Assert.True(run.World!.Rollovers >= 1);
        // Nothing of it reached the policy as a failure: every turn was published.
        Assert.All(rig.Log.Tiers("world"), l => Assert.Equal("published", l["outcome"]!.GetValue<string>()));
        Assert.Equal(new[] { 3, 5, 7, 9, 11, 7, 9 }, rig.Log.Tiers("world").Take(7).Select(l => l["messages"]!.GetValue<int>()));
    }

    [Fact]
    public async Task World_NeverHoldsAPolicyStepUp()
    {
        await using var rig = new Rig();
        rig.Frames.Drift = 1;
        // A world turn takes half a second; a capture tick is 50 ms.
        rig.World = (_, n) => new ScriptedReply(WorldJson($"state {n}"), DelayMs: 500);
        var run = rig.Start();
        await Until(() => rig.Log.Steps().Count(s => s.Line != null) >= 24, what: "24 policy steps");
        await rig.StopAsync();
        var steps = rig.Log.Steps().Where(s => s.Line != null).ToArray();
        // The policy answered a frame on every tick while world turns were in flight for most of the time.
        var gaps = steps.Zip(steps.Skip(1), (a, b) => (b.Capture!.Value.Tick - a.Capture!.Value.Tick).TotalMilliseconds).OrderBy(g => g).ToArray();
        Assert.InRange(gaps[gaps.Length / 2], 40, 80);
        Assert.InRange(run.World!.Turns, 1, steps.Length / 4);
        // And it was told what the world tier had published by then, not what was still on its way.
        Assert.True(rig.Told().Length <= run.World.Published);
    }

    [Fact]
    public async Task World_ASalientEventEndsThePolicysIdling_AndAStateWithoutOneDoesNot()
    {
        await using var rig = new Rig();
        var salient = false;
        rig.Policy = _ => "wait";
        rig.World = (_, n) => new ScriptedReply(Volatile.Read(ref salient)
            ? WorldJson($"state {n}", ("damage", "a zombie hit the player", true))
            : WorldJson($"state {n}", ("other", "a leaf fell", false)));
        var run = rig.Start(c => c.WorldModelMinIntervalMs = 0);
        await Until(() => run.Status().IdleSteps >= 2 && run.World!.Published >= 1, what: "the policy idling on a still picture");
        var answered = rig.PolicyTurns().Length;

        // One level brighter: under the change gate, so the policy still idles, but the world tier is shown it.
        rig.Frames.Picture = 101;
        await Until(() => run.World!.Published >= 2, what: "the world state of the brighter picture");
        var idle = run.Status().IdleSteps;
        await Until(() => run.Status().IdleSteps >= idle + 4, what: "more idle steps");
        Assert.Equal(answered, rig.PolicyTurns().Length);

        Volatile.Write(ref salient, true);
        rig.Frames.Picture = 100;
        await Until(() => rig.PolicyTurns().Length == answered + 1, what: "the policy turn the salient event asks for");
        var told = rig.PolicyTurns()[^1].Text!;
        Assert.Matches(@"^world-state \(age \d+\.\d s\): \{.*a zombie hit the player.*""salient"":true", told);
        await Until(() => rig.Log.Steps().Count(s => s.Line != null) == answered + 1, what: "that step's record");
        Assert.False(rig.Log.Steps().Last(s => s.Line != null).Capture!.Value.Changed);
        // It answered "wait" again and was told that state: it idles again.
        idle = run.Status().IdleSteps;
        await Until(() => run.Status().IdleSteps >= idle + 3, what: "idling again");
        Assert.Equal(answered + 1, rig.PolicyTurns().Length);
    }

    // ---- the orientation tier ----

    [Fact]
    public void Orientation_APassReadsTheGoal_TheSummary_TheEvents_AndTheLatestState()
    {
        var events = new[] { new WorldEvent(12.4, "damage", "a zombie hit the player", true), new WorldEvent(14.9, "discovery", "a chest behind the door", false) };
        var latest = new WorldState(9, "{}", "a dark room with a chest", true, 0, 20);
        Assert.Equal(
            "goal: reach the exit\nsummary so far: (none yet)\nrunning for 15 s. events since the last pass: 2\n" +
            "- at 12 s damage (salient): a zombie hit the player\n- at 15 s discovery: a chest behind the door\n" +
            "latest state: a dark room with a chest\npersona candidates: (none)",
            OrientationTier.Input("reach the exit", "", events, latest, 15.2));
        Assert.Equal(
            "goal: open the chest\nsummary so far: Found a chest.\nrunning for 75 s. events since the last pass: (none)\nlatest state: (none)\npersona candidates: (none)",
            OrientationTier.Input("open the chest", "Found a chest.", Array.Empty<WorldEvent>(), null, 75));
        // A long gap: the newest events are listed, the rest counted.
        var many = Enumerable.Range(1, OrientationTier.DigestEvents + 5).Select(n => new WorldEvent(n, "other", $"event {n}", false)).ToArray();
        var text = OrientationTier.Input("g", "", many, null, 100);
        Assert.Contains($"events since the last pass: {many.Length}\n- (5 earlier ones left out)\n- at 6 s other: event 6\n", text);
        Assert.DoesNotContain("event 5\n", text);
    }

    [Fact]
    public async Task Orientation_PassesOnItsInterval_WithTheEventsSinceItsLastPass_AndKeepsItsSummary()
    {
        await using var rig = new Rig();
        rig.Frames.Drift = 1;
        rig.World = (_, n) => new ScriptedReply(WorldJson($"state {n}", ("mob", $"event {n}", n % 2 == 0)));
        var run = rig.Start(c => c.OrientationIntervalS = 1, orientation: true);
        await Until(() => run.Orientation!.Passes >= 2 && rig.Log.Tiers("orientation").Length >= 2, what: "two orientation passes");
        await rig.StopAsync();

        var turns = rig.OrientationTurns();
        Assert.All(turns, t => Assert.Equal((0, OrientationPrompt.SchemaName, 1), (t.AllImages, t.Schema, t.Messages)));
        var first = turns[0].Text!;
        Assert.StartsWith("goal: reach the exit\nsummary so far: (none yet)\nrunning for ", first);
        Assert.Matches(@"events since the last pass: \d+\n- at \d+ s mob( \(salient\))?: event \d+\n", first);
        Assert.Matches(@"\nlatest state: state \d+\npersona candidates: \(none\)$", first);
        // The second pass has the first one's summary and only the events that came after it.
        var second = turns[1].Text!;
        Assert.Contains("\nsummary so far: summary 1\n", second);
        int[] Events(string text) => Regex.Matches(text, @": event (\d+)\n").Select(m => int.Parse(m.Groups[1].Value)).ToArray();
        Assert.NotEmpty(Events(first));
        Assert.NotEmpty(Events(second));
        Assert.True(Events(second).Min() > Events(first).Max(), "The second pass was told an event of the first again.");
        Assert.Equal(Events(first).Concat(Events(second)), Enumerable.Range(Events(first)[0], Events(first).Length + Events(second).Length));

        var lines = rig.Log.Tiers("orientation");
        Assert.All(lines.Take(2), l => Assert.Equal(("interval", "published", "on_track"), (l["trigger"]!.GetValue<string>(), l["outcome"]!.GetValue<string>(), l["goal_status"]!.GetValue<string>())));
        Assert.InRange(lines[1]["at_ms"]!.GetValue<double>() - lines[0]["at_ms"]!.GetValue<double>(), 900, 1600);
        var summary = JsonNode.Parse(File.ReadAllText(Path.Combine(rig.Log.Folder!, OrientationTier.SummaryFile)))!;
        Assert.Equal(($"summary {turns.Length}", "on_track", "reach the exit"), (summary["summary"]!.GetValue<string>(), summary["goal_status"]!.GetValue<string>(), summary["goal"]!.GetValue<string>()));
        Assert.Equal($"summary {turns.Length}", run.Orientation!.Latest!.Summary);
        var created = rig.Engine.Created.Single(c => c.Id == rig.Engine.SessionsOf(OrientationPrompt.SchemaName)[0]).Body;
        Assert.Equal((OrientationPrompt.System("a test game"), OrientationPrompt.MaxTokens), (created["messages"]![0]!["content"]!.GetValue<string>(), created["max_tokens"]!.GetValue<int>()));
        Assert.Empty(rig.Engine.OpenSessions);
    }

    [Fact]
    public async Task Orientation_OverItsShareOfTheBudget_OrWithItsSessionLost_GoesOnFromWhatItKept()
    {
        await using var rig = new Rig();
        rig.Engine.TokensPerMessage = 100;
        rig.Frames.Drift = 1;
        // The orientation tier's share is an eighth of the budget, 300 tokens: the prompt of its second pass (4 messages) is over it.
        var run = rig.Start(c =>
        {
            c.OrientationIntervalS = 1;
            c.ContextBudgetTokens = 2400;
        }, orientation: true);
        await Until(() => run.Orientation!.Passes >= 3, what: "three passes");
        var first = Assert.Single(rig.Engine.SessionsOf(OrientationPrompt.SchemaName));
        // The third pass follows the truncate and carries the first two ahead of its own message.
        Assert.Equal(new[] { 1, 1, 5 }, rig.OrientationTurns().Take(3).Select(t => t.Messages));
        Assert.Equal(Sha("{\"messages\":1}"u8.ToArray()), Assert.Single(rig.Engine.Requests, r => r.Path.EndsWith(first + "/truncate")).BodySha256);

        rig.Engine.ForgetSessions();
        await Until(() => rig.Engine.SessionsOf(OrientationPrompt.SchemaName).Count == 2 && rig.OrientationTurns().Any(t => t.Session != first),
            what: "the second orientation session and its first pass");
        await rig.StopAsync();

        // The new session opens with the last pass as an exchange, and the pass in it has the summary that pass left.
        var second = rig.Engine.SessionsOf(OrientationPrompt.SchemaName)[1];
        var answered = rig.OrientationTurns().Count(t => t.Session == first);
        var messages = rig.Engine.Created.Single(c => c.Id == second).Body["messages"]!.AsArray();
        Assert.Equal(new[] { "system", "user", "assistant" }, messages.Select(m => m!["role"]!.GetValue<string>()));
        Assert.Equal((OrientationPrompt.OpeningText, OrientationJson($"summary {answered}", "on_track")), (messages[1]!["content"]!.GetValue<string>(), messages[2]!["content"]!.GetValue<string>()));
        var pass = rig.OrientationTurns().First(t => t.Session == second);
        Assert.Equal(1, pass.Messages);
        Assert.Contains($"\nsummary so far: summary {answered}\n", pass.Text);
        Assert.Equal(2, run.Orientation!.Sessions);
        var summary = JsonNode.Parse(File.ReadAllText(Path.Combine(rig.Log.Folder!, OrientationTier.SummaryFile)))!;
        Assert.Equal($"summary {rig.OrientationTurns().Length}", summary["summary"]!.GetValue<string>());
    }

    [Fact]
    public async Task Orientation_ANewLongGoal_GoesThroughTheRunsGoalPath_AndThePolicyIsToldOnItsNextStep()
    {
        await using var rig = new Rig();
        rig.Frames.Drift = 1;
        rig.Orientation = (_, n) => new ScriptedReply(OrientationJson($"summary {n}", n == 1 ? "done" : "on_track", newGoal: "open the chest", note: "look behind the door"));
        var run = rig.Start(c => c.OrientationIntervalS = 1, orientation: true);
        await Until(() => rig.PolicyTurns().Any(t => t.Text != null && t.Text.Contains("new goal: open the chest")), what: "the new goal in a policy turn");
        Assert.Equal("open the chest", run.Status().Goal);
        await Until(() => run.Orientation!.Passes >= 2, what: "a second pass");
        await rig.StopAsync();

        // Told once, as after game_goal; the second pass named the same goal, which is no new goal.
        Assert.Equal(1, rig.PolicyTurns().Count(t => t.Text != null && t.Text.Split('\n').Contains("new goal: open the chest")));
        Assert.StartsWith("goal: open the chest\n", rig.OrientationTurns()[1].Text);
        var changed = Assert.Single(rig.Log.Events(), e => e.Kind == "game_run_goal");
        Assert.Equal(("orientation", "open the chest", "reach the exit", "done"), (changed.Details["by"]!.GetValue<string>(), changed.Details["goal"]!.GetValue<string>(),
            changed.Details["was"]!.GetValue<string>(), changed.Details["goal_status"]!.GetValue<string>()));
        var lines = rig.Log.Tiers("orientation");
        Assert.Equal(("done", "open the chest"), (lines[0]["goal_status"]!.GetValue<string>(), lines[0]["new_goal"]!.GetValue<string>()));
        Assert.Null(lines[1]["new_goal"]);
        Assert.Equal("look behind the door", run.Orientation!.Latest!.PlanNote);
        var summary = JsonNode.Parse(File.ReadAllText(Path.Combine(rig.Log.Folder!, OrientationTier.SummaryFile)))!;
        Assert.Equal("open the chest", summary["goal"]!.GetValue<string>());
    }

    [Fact]
    public async Task Orientation_AGoalSetWhileItsPassIsInFlight_IsNotReplacedByThatPass()
    {
        await using var rig = new Rig();
        rig.Frames.Drift = 1;
        // The pass takes 400 ms and wants another goal than the one it was asked about.
        rig.Orientation = (_, n) => new ScriptedReply(OrientationJson($"summary {n}", "done", newGoal: "open the chest"), DelayMs: n == 1 ? 400 : 0);
        var run = rig.Start(c => c.OrientationIntervalS = 1, orientation: true);
        await Until(() => rig.OrientationTurns().Length == 1, what: "the first pass in flight");
        run.SetGoal("stand still");
        await Until(() => run.Orientation!.Passes == 1, what: "the first pass answered");
        // The supervisor's goal stands; the pass's summary is kept all the same.
        Assert.Equal("stand still", run.Status().Goal);
        Assert.DoesNotContain(rig.Log.Events(), e => e.Kind == "game_run_goal");
        Assert.Equal(("summary 1", null), (run.Orientation!.Latest!.Summary, run.Orientation.Latest.NewGoal));
        var summary = JsonNode.Parse(File.ReadAllText(Path.Combine(rig.Log.Folder!, OrientationTier.SummaryFile)))!;
        Assert.Equal("stand still", summary["goal"]!.GetValue<string>());
        // The next pass is asked about the goal that stands, and its answer replaces that one.
        await Until(() => run.Orientation.Passes >= 2, what: "the second pass");
        Assert.StartsWith("goal: stand still\n", rig.OrientationTurns()[1].Text);
        Assert.Equal("open the chest", run.Status().Goal);
        var replaced = Assert.Single(rig.Log.Events(), e => e.Kind == "game_run_goal");
        Assert.Equal(("open the chest", "stand still"), (replaced.Details["goal"]!.GetValue<string>(), replaced.Details["was"]!.GetValue<string>()));
        await Until(() => rig.PolicyTurns().Any(t => t.Text != null && t.Text.Split('\n').Contains("new goal: open the chest")), what: "the policy told the new goal");
        Assert.Contains(rig.PolicyTurns(), t => t.Text != null && t.Text.Split('\n').Contains("new goal: stand still"));
    }

    [Fact]
    public async Task Orientation_WhenThePolicyFallsIdle_OrTheRunIsPaused_APassFollows_IfTheWorldReportedAnything()
    {
        await using var rig = new Rig();
        var eventful = true;
        rig.Frames.Drift = 1;
        rig.World = (_, n) => new ScriptedReply(Volatile.Read(ref eventful) ? WorldJson($"state {n}", ("mob", $"event {n}", false)) : WorldJson($"state {n}"));
        // An interval far longer than the test: only stillness starts a pass.
        var run = rig.Start(orientation: true);
        await Until(() => run.World!.Published >= 2 && rig.PolicyTurns().Length >= 3, what: "a moving game with events");

        // The picture stops and the model waits: the policy falls idle, and the long view takes its pass.
        Volatile.Write(ref eventful, false);
        rig.Policy = _ => "wait";
        rig.Frames.Drift = 0;
        await Until(() => run.Status().IdleSteps >= 1 && run.Orientation!.Passes == 1, what: "the pass at the first idle step");
        Assert.Equal("idle", rig.Log.Tiers("orientation")[0]["trigger"]!.GetValue<string>());
        Assert.Contains("events since the last pass: ", rig.OrientationTurns()[0].Text);
        Assert.DoesNotContain("events since the last pass: (none)", rig.OrientationTurns()[0].Text);

        // It answers a new goal and falls idle a second time: nothing was reported in between, so there is nothing to consolidate.
        await Task.Delay(300);
        var idle = run.Status().IdleSteps;
        var answered = rig.PolicyTurns().Length;
        run.SetGoal("stand still");
        await Until(() => rig.PolicyTurns().Length == answered + 1 && run.Status().IdleSteps >= idle + 3, what: "idling again after the new goal");
        await Task.Delay(300);
        Assert.Equal(1, run.Orientation!.Passes);

        // The game moves again under a held key (no idling now), the world reports, and then the game leaves the front: the
        // run pauses, and a pass follows.
        var published = run.World!.Published;
        Volatile.Write(ref eventful, true);
        rig.Policy = _ => "w";
        run.SetGoal("walk on");
        await Until(() => rig.PolicyTurns().Length >= answered + 2, what: "the key held");
        rig.Frames.Drift = 1;
        await Until(() => run.World.Published >= published + 2, what: "new world states with events");
        rig.Window.Foreground = false;
        await Until(() => run.State == RunState.Paused && run.Orientation.Passes == 2, what: "the pass at the pause");
        Assert.Equal(new[] { "idle", "pause" }, rig.Log.Tiers("orientation").Select(l => l["trigger"]!.GetValue<string>()));
        Assert.StartsWith("goal: walk on\nsummary so far: summary 1\n", rig.OrientationTurns()[1].Text);
    }

    [Fact]
    public async Task Orientation_StillnessAsksForAPassOnlyWhenTheLastOneIsAWhileAgo()
    {
        await using var rig = new Rig();
        rig.Frames.Drift = 1;
        // The model waits while the picture keeps moving: the policy falls idle between every two changed frames.
        rig.Policy = _ => "wait";
        rig.World = (_, n) => new ScriptedReply(WorldJson($"state {n}", ("mob", $"event {n}", false)));
        var run = rig.Start(orientation: true, triggerGapMs: 60_000);
        await Until(() => run.Orientation!.Passes == 1, what: "the first pass");
        var idle = run.Status().IdleSteps;
        var published = run.World!.Published;
        await Until(() => run.Status().IdleSteps >= idle + 6 && run.World.Published >= published + 3, what: "six more idle steps and three more world states");
        Assert.Equal(1, run.Orientation!.Passes);
        Assert.Equal("idle", Assert.Single(rig.Log.Tiers("orientation"))["trigger"]!.GetValue<string>());
    }

    // ---- the three sessions of a run ----

    [Fact]
    public async Task Run_WithBothTiers_TheEpisodeHoldsEachSessionsRequestsAsSent_AndTheStatusShowsTheTiers()
    {
        await using var rig = new Rig();
        rig.Frames.Drift = 1;
        rig.World = (_, n) => new ScriptedReply(WorldJson($"state {n}", ("mob", $"event {n}", false)));
        var run = rig.Start(c => c.OrientationIntervalS = 1, orientation: true, episode: true);
        await Until(() => run.Orientation!.Passes >= 1 && run.World!.Published >= 4 && rig.Told().Length >= 2, what: "a pass, four world states, two told");
        var status = JsonSerializer.SerializeToNode(run.Status().ToJson())!;
        Assert.True(status["world"]!["turns"]!.GetValue<int>() >= 4 && status["world"]!["published"]!.GetValue<int>() >= 4);
        Assert.Matches(@"^state \d+$", status["world"]!["state"]!.GetValue<string>());
        Assert.InRange(status["world"]!["age_s"]!.GetValue<double>(), 0, 3);
        Assert.Equal((1, "on_track", "summary 1"), (status["orientation"]!["passes"]!.GetValue<int>(), status["orientation"]!["goal_status"]!.GetValue<string>(),
            status["orientation"]!["summary"]!.GetValue<string>()));
        await rig.StopAsync();
        rig.Episode!.Dispose();

        var folder = rig.Log.Folder!;
        var records = EpisodeLog.Read(folder);
        Assert.All(records.Skip(1), r => Assert.Contains(r["kind"]!.GetValue<string>(), new[] { "frame", "policy", "world", "orientation" }));
        foreach (var (tier, schema) in new[] { ("policy", (string?)null), ("world", WorldModelPrompt.SchemaName), ("orientation", OrientationPrompt.SchemaName) })
        {
            var session = Assert.Single(rig.Engine.SessionsOf(schema));
            var mine = records.Where(r => r["kind"]!.GetValue<string>() == tier).ToList();
            Assert.All(mine, r => Assert.Equal((tier, session), (r["tier"]!.GetValue<string>(), r["session"]!.GetValue<string>())));
            Assert.Equal(("create", "delete"), (mine[0]["op"]!.GetValue<string>(), mine[^1]["op"]!.GetValue<string>()));
            var logged = mine.Where(r => r.ContainsKey("request")).Select(r => r["request"]!.AsObject()).ToList();
            Assert.All(logged, request => Assert.True(EpisodeLog.BodyMatches(folder, request), $"{tier}: {request["path"]} does not rebuild to the body that was sent"));
            // The session's requests on the wire, in order; its creation is the POST of the collection with the same bytes.
            var wire = rig.Engine.Requests.Where(r => r.Method != "GET" && r.Path.Contains(session)).Select(r => (r.Method, r.Path, r.BodySha256)).ToArray();
            Assert.Equal(wire, logged.Skip(1).Select(r => (r["method"]!.GetValue<string>(), r["path"]!.GetValue<string>(), r["sha256"]!.GetValue<string>())));
            Assert.Contains(rig.Engine.Requests, r => r.Path == "/v1/sessions" && r.BodySha256 == logged[0]["sha256"]!.GetValue<string>());
        }

        var world = records.Where(r => r["kind"]!.GetValue<string>() == "world" && r["op"]!.GetValue<string>() == "turn").ToList();
        Assert.All(world, t =>
        {
            Assert.Equal(("published", "stop"), (t["result"]!.GetValue<string>(), t["finish"]!.GetValue<string>()));
            Assert.Matches(@"^state \d+$", t["reply"]!["state"]!.GetValue<string>());
            var shown = t["frames"]!.AsArray().Select(f => f!.GetValue<long>()).ToArray();
            Assert.Equal(shown.Select(n => EpisodeLog.FrameFile(n, "image/jpeg")), t["request"]!["parts"]!.AsArray().OfType<JsonObject>().Select(p => p["frame"]!.GetValue<string>()));
            Assert.True(t["messages"]!.GetValue<int>() >= 3 && t["usage"]!["completion"]!.GetValue<int>() > 0 && t["ms"]!["first_token"]!.GetValue<double>() >= 0);
        });
        Assert.Contains("\"name\":\"world_state\"", string.Concat(records.First(r => r["kind"]!.GetValue<string>() == "world")["request"]!["parts"]!.AsArray().Select(p => p!.GetValue<string>())));
        var passes = records.Where(r => r["kind"]!.GetValue<string>() == "orientation" && r["op"]!.GetValue<string>() == "turn").ToList();
        Assert.All(passes, p =>
        {
            Assert.Equal(("interval", "published", "on_track"), (p["trigger"]!.GetValue<string>(), p["result"]!.GetValue<string>(), p["reply"]!["goal_status"]!.GetValue<string>()));
            Assert.False(p.ContainsKey("frames"));
            Assert.Single(p["request"]!["parts"]!.AsArray());
        });
        // A policy turn that was told a state has the line in its body, as sent.
        var toldInLog = records.Where(r => r["kind"]!.GetValue<string>() == "policy" && r["op"]!.GetValue<string>() == "turn")
            .Count(r => string.Concat(r["request"]!["parts"]!.AsArray().Where(p => p is JsonValue).Select(p => p!.GetValue<string>())).Contains("world-state (age "));
        Assert.Equal(rig.Told().Length, toldInLog);
        // The tiers' lines in the run log, and none of it in the step records.
        Assert.Equal(run.World!.Turns, rig.Log.Tiers("world").Length);
        Assert.Equal(run.Orientation!.Passes, rig.Log.Tiers("orientation").Length);
    }

    [Fact]
    public void Config_TheTiersDefaults_AndTheirClamps()
    {
        var defaults = new GameDriverConfig();
        Assert.Equal((true, 2, 8, 500, true, 60), (defaults.WorldModelOn, defaults.WorldModelCadenceTicks, defaults.WorldModelKeepTurns, defaults.WorldModelMinIntervalMs,
            defaults.OrientationOn, defaults.OrientationIntervalS));

        var notes = new List<string>();
        var config = GameDriverConfig.Parse("""{ "gameDriver": { "worldModelOn": false, "worldModelCadenceTicks": 0, "worldModelKeepTurns": 100, "worldModelMinIntervalMs": -5, "orientationOn": false, "orientationIntervalS": 0 } }""");
        config.Normalize(notes);
        Assert.Equal((false, 1, 64, 0, false, 1), (config.WorldModelOn, config.WorldModelCadenceTicks, config.WorldModelKeepTurns, config.WorldModelMinIntervalMs,
            config.OrientationOn, config.OrientationIntervalS));
        Assert.Equal(4, notes.Count);
    }
}
