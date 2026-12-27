using System.Text.Json;
using System.Text.Json.Nodes;
using PlaywrightWindows.Mcp;
using PlaywrightWindows.Mcp.Game;
using static FlaUI.Mcp.Game.Tests.TierRig;
using Rig = FlaUI.Mcp.Game.Tests.TierRig;

namespace FlaUI.Mcp.Game.Tests;

/// <summary>
/// The persona tier against the scripted engine: that only a line of the player or a salient event makes it turn, that
/// stimuli close together are one turn, what the run does with each kind of impulse (a goal for now against the next
/// orientation pass, a goal for good, a focus line, a note), what game_say answers and when it is queued, and that a lost
/// session comes back with the conversation.
/// </summary>
public class PersonaTests
{
    private static readonly TimeSpan Patient = TimeSpan.FromSeconds(15);

    private readonly Xunit.Abstractions.ITestOutputHelper _output;

    public PersonaTests(Xunit.Abstractions.ITestOutputHelper output) => _output = output;

    private static bool Told(Rig rig, string line) => rig.PolicyLines().Any(lines => lines.Contains(line));

    private static int TimesTold(Rig rig, string line) => rig.PolicyLines().Count(lines => lines.Contains(line));

    [Fact]
    public void TheFormatIsTheContracts_ThePromptIsTheCharacter_AndTheConfigHasItsThreeKeys()
    {
        var format = JsonNode.Parse(PersonaPrompt.ResponseFormat)!;
        Assert.Equal(("json_schema", "persona", true), (format["type"]!.GetValue<string>(), format["json_schema"]!["name"]!.GetValue<string>(),
            format["json_schema"]!["strict"]!.GetValue<bool>()));
        var schema = format["json_schema"]!["schema"]!;
        Assert.Equal(new[] { "speech", "impulse" }, schema["required"]!.AsArray().Select(r => r!.GetValue<string>()));
        Assert.Equal("string", schema["properties"]!["speech"]!["type"]!.GetValue<string>());
        var impulse = schema["properties"]!["impulse"]!;
        Assert.Equal(new[] { "kind", "durability" }, impulse["required"]!.AsArray().Select(r => r!.GetValue<string>()));
        Assert.Equal(new[] { "kind", "durability", "new_goal", "target" }, impulse["properties"]!.AsObject().Select(p => p.Key));
        Assert.Equal(new[] { "none", "goal_change", "goal_adjust", "attention", "note" }, impulse["properties"]!["kind"]!["enum"]!.AsArray().Select(k => k!.GetValue<string>()));
        Assert.Equal(new[] { "momentary", "persistent" }, impulse["properties"]!["durability"]!["enum"]!.AsArray().Select(k => k!.GetValue<string>()));

        var prompt = PersonaPrompt.System("Your name is Ash. You are gruff.", "a test game");
        Assert.Contains("Your name is Ash. You are gruff.", prompt);
        Assert.EndsWith("\nThe game: a test game", prompt);
        Assert.All(PersonaPrompt.Kinds, kind => Assert.Contains(kind + ":", prompt));
        // The orientation tier is told what a momentary goal is only when there is a persona to make one.
        Assert.DoesNotContain("momentary", OrientationPrompt.System("a test game"));
        Assert.Contains("momentary goal by the persona", OrientationPrompt.System("a test game", persona: true));

        var defaults = new GameDriverConfig();
        Assert.Equal((true, PersonaPrompt.DefaultBrief, 2000), (defaults.PersonaOn, defaults.PersonaBrief, defaults.PersonaMinIntervalMs));
        Assert.Contains("Minecraft", PersonaPrompt.DefaultBrief);
        var notes = new List<string>();
        var config = GameDriverConfig.Parse("""{ "gameDriver": { "personaOn": false, "personaBrief": "  ", "personaMinIntervalMs": -1 } }""");
        config.Normalize(notes);
        Assert.Equal((false, PersonaPrompt.DefaultBrief, 0), (config.PersonaOn, config.PersonaBrief, config.PersonaMinIntervalMs));
        Assert.Single(notes);
        Assert.Equal("Your name is Ash.", GameDriverConfig.Parse("""{ "gameDriver": { "personaBrief": "Your name is Ash." } }""").PersonaBrief);
    }

    [Fact]
    public void ATurnsText_IsTheGoal_ThePlayersLines_TheSalientEvents_AndTheLatestState()
    {
        var events = new[] { new WorldEvent(12.4, "damage", "a zombie hit the player", true), new WorldEvent(13.1, "discovery", "a chest behind the door", true) };
        var latest = new WorldState(9, "{}", "a dark room with a chest", true, 0, 20);
        Assert.Equal(
            "goal: reach the exit\nthe player says: come here\nthe player says: and hurry\nrunning for 14 s. salient events since your last turn: 2\n" +
            "- at 12 s damage: a zombie hit the player\n- at 13 s discovery: a chest behind the door\nlatest state: a dark room with a chest",
            PersonaTier.Input(new GoalView("reach the exit", "reach the exit", false), new[] { "come here", "and hurry" }, events, latest, 14.2));
        // A momentary goal in flight is named beside the standing goal it stands in for.
        Assert.Equal(
            "goal: reach the exit\nmomentary goal in flight: fight the zombie\nrunning for 75 s. salient events since your last turn: (none)\nlatest state: (none)",
            PersonaTier.Input(new GoalView("fight the zombie", "reach the exit", true), Array.Empty<string>(), Array.Empty<WorldEvent>(), null, 75));
        // A burst: the newest events are listed, the rest counted.
        var many = Enumerable.Range(1, PersonaTier.DigestEvents + 3).Select(n => new WorldEvent(n, "mob", $"event {n}", true)).ToArray();
        var text = PersonaTier.Input(new GoalView("g", "g", false), Array.Empty<string>(), many, null, 100);
        Assert.Contains($"salient events since your last turn: {many.Length}\n- (3 earlier ones left out)\n- at 4 s mob: event 4\n", text);

        // What a player types is one line of bounded length; what a reply leaves out is no impulse.
        Assert.Equal("come here now", PersonaTier.Line("  come\n here\r\n  now ", 400));
        Assert.Equal(PersonaTier.SayChars, PersonaTier.Line(new string('x', 1000), PersonaTier.SayChars).Length);
        var (speech, impulse) = PersonaTier.Read(JsonNode.Parse("""{"speech": " Hm. ", "impulse": {"kind": "dance", "durability": "forever", "target": "  "}}""")!.AsObject());
        Assert.Equal(("Hm.", new PersonaImpulse("none", "momentary", null, null)), (speech, impulse));
        Assert.Equal(new PersonaImpulse("goal_change", "persistent", "open the chest", null),
            PersonaTier.Read(JsonNode.Parse(PersonaJson("ok", "goal_change", "persistent", newGoal: "open the chest"))!.AsObject()).Impulse);
    }

    [Fact]
    public void TheCommandLinesSay_AndWhatGameSayAnswers()
    {
        Assert.Equal(("come here, Moss", (string?)null), CommandLine.SayCommand("  say   come here, Moss  "));
        Assert.Equal(("stop that", (string?)null), CommandLine.SayCommand("SAY stop that"));
        Assert.Equal(((string?)null, (string?)null), CommandLine.SayCommand("   "));
        Assert.Null(CommandLine.SayCommand("say").Text);
        Assert.Contains("needs text", CommandLine.SayCommand("say").Error);
        Assert.Contains("unknown command", CommandLine.SayCommand("sayonara").Error);
        Assert.Contains("unknown command", CommandLine.SayCommand("goal open the door").Error);

        var answer = new PersonaAnswer(3, "say", "On my way.", new PersonaImpulse("goal_change", "persistent", "walk to the player", null), "goal: walk to the player (persistent)", 0);
        Assert.Equal("say: \"On my way.\" impulse=goal_change durability=persistent applied=\"goal: walk to the player (persistent)\"",
            CommandLine.SayLine(new PersonaSayResult(false, answer, null)));
        Assert.Equal("say: \"Hello.\" impulse=none",
            CommandLine.SayLine(new PersonaSayResult(false, answer with { Speech = "Hello.", Impulse = new PersonaImpulse("none", "momentary", null, null), Applied = null }, null)));
        Assert.StartsWith("say: queued", CommandLine.SayLine(new PersonaSayResult(true, null, null)));

        var payload = JsonSerializer.SerializeToNode(DriverTools.SayPayload(new PersonaSayResult(false, answer, null), "walk to the player"), McpProtocol.JsonOptions)!;
        Assert.Equal((true, "On my way.", "goal_change", "persistent", "walk to the player", "goal: walk to the player (persistent)", "walk to the player"),
            (payload["ok"]!.GetValue<bool>(), payload["speech"]!.GetValue<string>(), payload["impulse"]!["kind"]!.GetValue<string>(),
                payload["impulse"]!["durability"]!.GetValue<string>(), payload["impulse"]!["new_goal"]!.GetValue<string>(), payload["applied"]!.GetValue<string>(),
                payload["goal"]!.GetValue<string>()));
        Assert.Null(payload["impulse"]!["target"]);
        var queued = JsonSerializer.SerializeToNode(DriverTools.SayPayload(new PersonaSayResult(true, null, null), "g"), McpProtocol.JsonOptions)!;
        Assert.Equal((true, true), (queued["ok"]!.GetValue<bool>(), queued["queued"]!.GetValue<bool>()));
        Assert.Null(queued["speech"]);
    }

    [Fact]
    public async Task WithoutAStimulus_ThePersonaTakesNoTurn_AndHasNoSessionAndNoConnection()
    {
        await using var rig = new Rig();
        rig.Frames.Drift = 1;
        // The world reports events all the time, none of them salient.
        rig.World = (_, n) => new ScriptedReply(WorldJson($"state {n}", ("other", $"event {n}", false)));
        var run = rig.Start(persona: true);
        await Until(() => run.World!.Published >= 6 && rig.PolicyTurns().Length >= 6, what: "six world states and six policy turns");
        await rig.StopAsync();

        Assert.Equal((0, 0, 0), (run.Persona!.Turns, run.Persona.Sessions, run.Persona.Failures));
        Assert.Empty(rig.PersonaTurns());
        Assert.Empty(rig.Engine.SessionsOf(PersonaPrompt.SchemaName));
        // The policy's and the world model's connection, and no third one: the persona's client never spoke.
        Assert.Equal(2, rig.Engine.Requests.Select(r => r.Connection).Distinct().Count());
        Assert.Empty(rig.Log.Tiers("persona"));
        var status = JsonSerializer.SerializeToNode(run.Status().ToJson(), McpProtocol.JsonOptions)!;
        Assert.Equal(0, status["persona"]!["turns"]!.GetValue<int>());
        Assert.Null(status["persona"]!["speech"]);
        Assert.False(File.Exists(Path.Combine(rig.Log.Folder!, PersonaTier.MemoryFile)));
    }

    [Fact]
    public async Task ASalientEventOfTheWorldModel_IsAStimulus_AndAnEventThatIsNotSalientIsNot()
    {
        await using var rig = new Rig();
        rig.Frames.Drift = 1;
        // The third world state reports a hit; every other one something that needs no reaction.
        rig.World = (_, n) => new ScriptedReply(n == 3
            ? WorldJson($"state {n}", ("other", "a leaf fell", false), ("damage", "a zombie hit the player", true))
            : WorldJson($"state {n}", ("other", $"event {n}", false)));
        rig.Persona = (_, _) => new ScriptedReply(PersonaJson("Ouch. Behind you!"));
        var run = rig.Start(persona: true);
        await Until(() => run.Persona!.Turns == 1, what: "the persona's turn for the hit");
        var published = run.World!.Published;
        await Until(() => run.World.Published >= published + 4, what: "four more world states");
        await rig.StopAsync();

        var turn = Assert.Single(rig.PersonaTurns());
        Assert.StartsWith("goal: reach the exit\nrunning for ", turn.Text);
        Assert.Matches(@"salient events since your last turn: 1\n- at \d+ s damage: a zombie hit the player\nlatest state: state \d+$", turn.Text);
        Assert.DoesNotContain("a leaf fell", turn.Text);
        Assert.Equal((0, PersonaPrompt.SchemaName, 1), (turn.AllImages, turn.Schema, turn.Messages));
        var line = Assert.Single(rig.Log.Tiers("persona"));
        Assert.Equal(("salient_event", 0, 1, "published", "none"), (line["stimulus"]!.GetValue<string>(), line["says"]!.GetValue<int>(), line["events"]!.GetValue<int>(),
            line["outcome"]!.GetValue<string>(), line["impulse"]!.GetValue<string>()));
        Assert.Equal(("Ouch. Behind you!", "salient_event"), (run.Persona!.Latest!.Speech, run.Persona.Latest.Stimulus));
        // No impulse: nothing was told to the policy and the goal is what it was.
        Assert.Equal("reach the exit", run.Status().Goal);
        Assert.DoesNotContain(rig.Log.Events(), e => e.Kind == OrientationTier.GoalEvent);
        Assert.Empty(rig.Engine.OpenSessions);
    }

    [Fact]
    public async Task StimuliWithinTheMinimumInterval_AreAnsweredByOneTurn_ThatStartsWhenTheIntervalIsOver()
    {
        await using var rig = new Rig();
        rig.Persona = (_, n) => new ScriptedReply(PersonaJson($"speech {n}"), DelayMs: 100);
        var run = rig.Start(c => c.PersonaMinIntervalMs = 600, world: false, persona: true);
        // The first line gets its turn at once: nothing was said before it.
        var saying = run.SayAsync("one", "mcp", Patient);
        await Until(() => rig.PersonaTurns().Length == 1, what: "the first turn at the engine");
        var sent = DateTime.UtcNow;

        // Two more lines and a salient event while that turn is still in flight: all inside its interval.
        var second = run.SayAsync("two", "mcp", Patient);
        var third = run.SayAsync("three", "cli", Patient);
        run.Persona!.Salient(new[] { new WorldEvent(1.0, "damage", "a zombie hit the player", true) });
        var first = await saying;
        Assert.Equal((1, "speech 1", "say"), (first!.Answer!.Turn, first.Answer.Speech, first.Answer.Stimulus));
        var answers = await Task.WhenAll(second, third);
        await rig.StopAsync();

        // One turn carried all three, and both lines got its answer.
        Assert.Equal(2, rig.PersonaTurns().Length);
        Assert.All(answers, a => Assert.Equal((2, "speech 2", "say+salient_event"), (a!.Answer!.Turn, a.Answer.Speech, a.Answer.Stimulus)));
        var text = rig.PersonaTurns()[1].Text!;
        Assert.Contains("\nthe player says: two\nthe player says: three\n", text);
        Assert.Contains("salient events since your last turn: 1\n- at 1 s damage: a zombie hit the player\n", text);
        var line = rig.Log.Tiers("persona")[1];
        Assert.Equal(("say+salient_event", 2, 1), (line["stimulus"]!.GetValue<string>(), line["says"]!.GetValue<int>(), line["events"]!.GetValue<int>()));
        var session = Assert.Single(rig.Engine.SessionsOf(PersonaPrompt.SchemaName));
        var starts = rig.Engine.Requests.Where(r => r.Path.EndsWith(session + "/turns")).Select(r => r.At).ToArray();
        _output.WriteLine($"minimum interval 600 ms: three stimuli sent {(sent - starts[0]).TotalMilliseconds:0} ms after a turn's request were answered by one turn "
            + $"whose request went out {(starts[1] - starts[0]).TotalMilliseconds:0} ms after that request");
        Assert.True((starts[1] - starts[0]).TotalMilliseconds >= 590, $"the second turn started {(starts[1] - starts[0]).TotalMilliseconds:0} ms after the first");
    }

    [Fact]
    public async Task AConversation_EveryKindOfImpulseIsApplied_ShownInTheStatus_AndKeptInTheEpisodeAsSent()
    {
        await using var rig = new Rig();
        rig.Frames.Drift = 1;
        // The world reports a hit once, when the test says so; the persona answers each stimulus with another kind of impulse.
        var hit = 0;
        rig.World = (_, n) => new ScriptedReply(Interlocked.CompareExchange(ref hit, 2, 1) == 1
            ? WorldJson($"state {n}", ("damage", "a zombie hit the player", true))
            : WorldJson($"state {n}"));
        rig.Persona = (turn, _) => new ScriptedReply(turn.Text switch
        {
            var t when t!.Contains("who are you") => PersonaJson("Moss. We have met."),
            var t when t!.Contains("Follow me") => PersonaJson("Right behind you.", "goal_change", "persistent", newGoal: "follow the player to the village"),
            var t when t!.Contains("zombie hit") => PersonaJson("Zombie! Get back!", "goal_change", "momentary", newGoal: "fight the zombie"),
            var t when t!.Contains("Remember") => PersonaJson("Noted.", "note", "persistent", target: "our chest is behind the red door"),
            var t when t!.Contains("Look at") => PersonaJson("I see it.", "attention", "momentary", target: "the tower on the hill"),
            _ => PersonaJson("Hm?")
        });
        var run = rig.Start(persona: true, episode: true);

        var hello = await run.SayAsync("Hello, who are you?", "mcp", Patient);
        Assert.Equal((false, "Moss. We have met.", "none", null), (hello!.Queued, hello.Answer!.Speech, hello.Answer.Impulse.Kind, hello.Answer.Applied));
        // Text is not input: the run goes on, and nobody's key was pressed.
        Assert.Equal((RunState.Running, "reach the exit"), (run.State, run.Status().Goal));

        var follow = await run.SayAsync("Follow me to the village, and stay with me from now on.", "mcp", Patient);
        Assert.Equal(("goal_change", "persistent", "goal: follow the player to the village (persistent)"),
            (follow!.Answer!.Impulse.Kind, follow.Answer.Impulse.Durability, follow.Answer.Applied));
        Assert.Equal(("follow the player to the village", null), (run.Status().Goal, run.Status().StandingGoal));
        await Until(() => Told(rig, "new goal: follow the player to the village"), what: "the policy told the persistent goal");

        // The hit: the persona turns by itself and puts the fight first, for now.
        Volatile.Write(ref hit, 1);
        await Until(() => run.Persona!.Latest!.Stimulus == "salient_event", what: "the persona's turn for the hit");
        Assert.Equal(("fight the zombie", "follow the player to the village"), (run.Status().Goal, run.Status().StandingGoal));
        await Until(() => Told(rig, "new goal: fight the zombie"), what: "the policy told the momentary goal");

        var remember = await run.SayAsync("Remember that our chest is behind the red door.", "cli", Patient);
        Assert.Equal(("note", "note: our chest is behind the red door"), (remember!.Answer!.Impulse.Kind, remember.Answer.Applied));
        Assert.Contains("our chest is behind the red door", run.Status().Notes);

        var look = await run.SayAsync("Look at that tower on the hill.", "mcp", Patient);
        Assert.Equal(("attention", "focus: the tower on the hill"), (look!.Answer!.Impulse.Kind, look.Answer.Applied));
        await Until(() => Told(rig, "focus: the tower on the hill"), what: "the policy told where to look");

        var status = JsonSerializer.SerializeToNode(run.Status().ToJson(), McpProtocol.JsonOptions)!;
        Assert.Equal((5, 0, 1, "I see it.", "attention", "the tower on the hill", "focus: the tower on the hill", "say"),
            (status["persona"]!["turns"]!.GetValue<int>(), status["persona"]!["failures"]!.GetValue<int>(), status["persona"]!["sessions"]!.GetValue<int>(),
                status["persona"]!["speech"]!.GetValue<string>(), status["persona"]!["impulse"]!["kind"]!.GetValue<string>(),
                status["persona"]!["impulse"]!["target"]!.GetValue<string>(), status["persona"]!["applied"]!.GetValue<string>(), status["persona"]!["stimulus"]!.GetValue<string>()));
        Assert.Equal(("fight the zombie", "follow the player to the village"), (status["goal"]!.GetValue<string>(), status["standing_goal"]!.GetValue<string>()));
        await rig.StopAsync();
        rig.Episode!.Dispose();

        // Told once each; a goal is the run's event with who changed it and how.
        Assert.Equal((1, 1, 1), (TimesTold(rig, "new goal: follow the player to the village"), TimesTold(rig, "new goal: fight the zombie"), TimesTold(rig, "focus: the tower on the hill")));
        var goals = rig.Log.Events().Where(e => e.Kind == OrientationTier.GoalEvent).Select(e => e.Details).ToArray();
        Assert.Equal(new[] { ("persona", "goal_change", "persistent", "follow the player to the village", "reach the exit"), ("persona", "goal_change", "momentary", "fight the zombie", "follow the player to the village") },
            goals.Select(g => (g["by"]!.GetValue<string>(), g["kind"]!.GetValue<string>(), g["durability"]!.GetValue<string>(), g["goal"]!.GetValue<string>(), g["was"]!.GetValue<string>())));
        // The turns' texts: a momentary goal in flight is named to the persona from then on.
        var texts = rig.PersonaTurns().Select(t => t.Text!).ToArray();
        Assert.StartsWith("goal: reach the exit\nthe player says: Hello, who are you?\n", texts[0]);
        Assert.StartsWith("goal: follow the player to the village\nrunning for ", texts[2]);
        Assert.StartsWith("goal: follow the player to the village\nmomentary goal in flight: fight the zombie\nthe player says: Remember that our chest is behind the red door.\n", texts[3]);

        // The episode: the persona's session with every request as sent, each turn with its stimulus and what was done.
        var folder = rig.Log.Folder!;
        var records = EpisodeLog.Read(folder);
        var persona = records.Where(r => r["kind"]!.GetValue<string>() == "impulse").ToList();
        var session = Assert.Single(rig.Engine.SessionsOf(PersonaPrompt.SchemaName));
        Assert.All(persona, r => Assert.Equal(("persona", session), (r["tier"]!.GetValue<string>(), r["session"]!.GetValue<string>())));
        Assert.Equal(new[] { "create", "turn", "turn", "turn", "turn", "turn", "delete" }, persona.Select(r => r["op"]!.GetValue<string>()));
        var turns = persona.Where(r => r["op"]!.GetValue<string>() == "turn").ToList();
        Assert.Equal(new[] { "say", "say", "salient_event", "say", "say" }, turns.Select(t => t["stimulus"]!.GetValue<string>()));
        Assert.Equal(new[] { null, "goal: follow the player to the village (persistent)", "goal: fight the zombie (momentary)", "note: our chest is behind the red door", "focus: the tower on the hill" },
            turns.Select(t => t["applied"]?.GetValue<string>()));
        Assert.Equal(new[] { "Moss. We have met.", "Right behind you.", "Zombie! Get back!", "Noted.", "I see it." }, turns.Select(t => t["reply"]!["speech"]!.GetValue<string>()));
        Assert.Equal(new[] { 3, 5, 7, 9, 11 }, turns.Select(t => t["messages"]!.GetValue<int>()));
        Assert.All(turns, t => Assert.True(t["result"]!.GetValue<string>() == "published" && t["finish"]!.GetValue<string>() == "stop" && !t.ContainsKey("trigger") && !t.ContainsKey("frames")));
        var logged = persona.Select(r => r["request"]!.AsObject()).ToList();
        Assert.All(logged, request => Assert.True(EpisodeLog.BodyMatches(folder, request), $"{request["path"]} does not rebuild to the body that was sent"));
        var wire = rig.Engine.Requests.Where(r => r.Method != "GET" && r.Path.Contains(session)).Select(r => (r.Method, r.Path, r.BodySha256)).ToArray();
        Assert.Equal(wire, logged.Skip(1).Select(r => (r["method"]!.GetValue<string>(), r["path"]!.GetValue<string>(), r["sha256"]!.GetValue<string>())));
        Assert.Contains(rig.Engine.Requests, r => r.Path == "/v1/sessions" && r.BodySha256 == logged[0]["sha256"]!.GetValue<string>());
        // The session as it was created: the character and the game in the system message, the persona's own defaults.
        var created = rig.Engine.Created.Single(c => c.Id == session).Body;
        Assert.Equal(PersonaPrompt.System(PersonaPrompt.DefaultBrief, "a test game"), created["messages"]![0]!["content"]!.GetValue<string>());
        Assert.Equal(("none", PersonaPrompt.MaxTokens, PersonaPrompt.Temperature, PersonaPrompt.SchemaName), (created["reasoning_effort"]!.GetValue<string>(),
            created["max_tokens"]!.GetValue<int>(), created["temperature"]!.GetValue<double>(), created["response_format"]!["json_schema"]!["name"]!.GetValue<string>()));
        Assert.False(created.ContainsKey("stop"));
        // What the player said, with what came back, where it came from.
        var says = records.Where(r => r["kind"]!.GetValue<string>() == "say").ToList();
        Assert.Equal(new[] { ("Hello, who are you?", "mcp", "Moss. We have met.", "none"), ("Follow me to the village, and stay with me from now on.", "mcp", "Right behind you.", "goal_change"),
                ("Remember that our chest is behind the red door.", "cli", "Noted.", "note"), ("Look at that tower on the hill.", "mcp", "I see it.", "attention") },
            says.Select(s => (s["text"]!.GetValue<string>(), s["source"]!.GetValue<string>(), s["speech"]!.GetValue<string>(), s["impulse"]!["kind"]!.GetValue<string>())));
        Assert.All(says, s => Assert.False(s.ContainsKey("queued")));
        // And the conversation memory in the run folder: the five exchanges, each with what the persona was told and answered.
        var memory = JsonNode.Parse(File.ReadAllText(Path.Combine(folder, PersonaTier.MemoryFile)))!["exchanges"]!.AsArray();
        Assert.Equal(texts, memory.Select(e => e!["input"]!.GetValue<string>()));
        Assert.Equal(turns.Select(t => t["reply"]!.ToJsonString()), memory.Select(e => e!["reply"]!.ToJsonString()));
        Keep(folder, "persona-talk");
    }

    [Fact]
    public async Task ALineThatIsNotAnsweredInTime_IsQueued_AndItsReplyShowsInTheStatusLater()
    {
        await using var rig = new Rig();
        rig.Persona = (_, _) => new ScriptedReply(PersonaJson("Sorry, I was miles away.", "attention", target: "the player"), DelayMs: 700);
        var run = rig.Start(world: false, persona: true, episode: true);
        var result = await run.SayAsync("Are you there?", "mcp", TimeSpan.FromMilliseconds(150));
        Assert.Equal((true, null, null), (result!.Queued, result.Answer, result.Error));
        Assert.Null(run.Persona!.Latest);

        await Until(() => run.Persona.Latest != null, what: "the reply that was on its way");
        Assert.Equal(("Sorry, I was miles away.", "focus: the player"), (run.Persona.Latest!.Speech, run.Persona.Latest.Applied));
        await Until(() => Told(rig, "focus: the player"), what: "the impulse of the late reply applied all the same");
        await rig.StopAsync();
        rig.Episode!.Dispose();

        // The say record says it was queued; the answer is the persona's turn record after it.
        var records = EpisodeLog.Read(rig.Log.Folder!).Where(r => r["kind"]!.GetValue<string>() is "say" or "impulse" && r["op"]?.GetValue<string>() is null or "turn").ToList();
        Assert.Equal(new[] { "say", "impulse" }, records.Select(r => r["kind"]!.GetValue<string>()));
        Assert.Equal(("Are you there?", true), (records[0]["text"]!.GetValue<string>(), records[0]["queued"]!.GetValue<bool>()));
        Assert.False(records[0].ContainsKey("speech"));
        Assert.Equal(("say", "Sorry, I was miles away."), (records[1]["stimulus"]!.GetValue<string>(), records[1]["reply"]!["speech"]!.GetValue<string>()));
    }

    [Fact]
    public async Task AMomentaryGoal_CountsUntilTheNextOrientationPass_AndAPersistentOneStays()
    {
        await using var rig = new Rig();
        rig.Persona = (_, n) => new ScriptedReply(n == 1
            ? PersonaJson("On it!", "goal_change", "momentary", newGoal: "fight the zombie")
            : PersonaJson("As you wish.", "goal_adjust", "persistent", newGoal: "reach the exit by the back door"));
        // The orientation tier passes every second and never names a new long goal.
        var run = rig.Start(c => c.OrientationIntervalS = 1, world: false, orientation: true, persona: true);
        // The policy has its goal (a goal that changes before its first turn is simply the goal it starts with).
        await Until(() => rig.PolicyTurns().Length >= 2, what: "the policy under way");
        var fight = await run.SayAsync("Fight that zombie!", "mcp", Patient);
        Assert.Equal("goal: fight the zombie (momentary)", fight!.Answer!.Applied);
        Assert.Equal(("fight the zombie", "reach the exit"), (run.Status().Goal, run.Status().StandingGoal));

        // The pass is told of the momentary goal, and after it the standing goal counts again.
        await Until(() => run.Status().StandingGoal == null && rig.Log.Tiers("orientation").Length >= 1, what: "the orientation pass that ends the momentary goal");
        var passed = run.Orientation!.Passes;
        Assert.Equal("reach the exit", run.Status().Goal);
        Assert.StartsWith("goal: reach the exit\nmomentary goal by the persona: fight the zombie\nsummary so far: ", rig.OrientationTurns()[passed - 1].Text);
        await Until(() => Told(rig, "new goal: reach the exit"), what: "the policy told the standing goal again");
        Assert.Equal(1, TimesTold(rig, "new goal: fight the zombie"));
        var back = rig.Log.Events().Last(e => e.Kind == OrientationTier.GoalEvent).Details;
        Assert.Equal(("orientation", "reach the exit", "fight the zombie", "momentary_over"),
            (back["by"]!.GetValue<string>(), back["goal"]!.GetValue<string>(), back["was"]!.GetValue<string>(), back["reason"]!.GetValue<string>()));
        Assert.Equal("reach the exit", rig.Log.Tiers("orientation")[passed - 1]["new_goal"]!.GetValue<string>());

        // A persistent goal is the standing goal: the passes that follow leave it alone.
        var adjust = await run.SayAsync("Use the back door from now on.", "mcp", Patient);
        Assert.Equal(("goal_adjust", "goal: reach the exit by the back door (persistent)"), (adjust!.Answer!.Impulse.Kind, adjust.Answer.Applied));
        passed = run.Orientation.Passes;
        await Until(() => run.Orientation.Passes >= passed + 2, what: "two more orientation passes");
        await rig.StopAsync();
        Assert.Equal(("reach the exit by the back door", null), (run.Status().Goal, run.Status().StandingGoal));
        Assert.StartsWith("goal: reach the exit by the back door\nsummary so far: ", rig.OrientationTurns()[^1].Text);
        Assert.Equal(1, TimesTold(rig, "new goal: reach the exit by the back door"));
        Assert.Equal(1, TimesTold(rig, "new goal: reach the exit"));
        Assert.Equal(3, rig.Log.Events().Count(e => e.Kind == OrientationTier.GoalEvent));
    }

    [Fact]
    public async Task AnOrientationPassThatNamesTheMomentaryGoal_MakesItTheStandingGoal()
    {
        await using var rig = new Rig();
        rig.Persona = (_, _) => new ScriptedReply(PersonaJson("On it!", "goal_change", "momentary", newGoal: "fight the zombie"));
        rig.Orientation = (turn, n) => new ScriptedReply(OrientationJson($"summary {n}", "on_track", newGoal: turn.Text!.Contains("momentary goal by the persona") ? "fight the zombie" : null));
        var run = rig.Start(c => c.OrientationIntervalS = 1, world: false, orientation: true, persona: true);
        await Until(() => rig.PolicyTurns().Length >= 2, what: "the policy under way");
        await run.SayAsync("Fight that zombie!", "mcp", Patient);
        await Until(() => run.Status().Goal == "fight the zombie" && run.Status().StandingGoal == null && run.Orientation!.Passes >= 1, what: "the pass that adopts the momentary goal");
        var passed = run.Orientation!.Passes;
        await Until(() => run.Orientation.Passes >= passed + 1, what: "one more pass");
        await rig.StopAsync();

        // The policy was told the goal once, when the persona set it; making it the standing goal is no news to it.
        Assert.Equal(1, TimesTold(rig, "new goal: fight the zombie"));
        Assert.False(Told(rig, "new goal: reach the exit"));
        Assert.Equal("fight the zombie", run.Status().Goal);
        var adopted = rig.Log.Events().Last(e => e.Kind == OrientationTier.GoalEvent).Details;
        Assert.Equal(("orientation", "fight the zombie", "reach the exit"), (adopted["by"]!.GetValue<string>(), adopted["goal"]!.GetValue<string>(), adopted["was"]!.GetValue<string>()));
        Assert.Null(adopted["reason"]);
        Assert.StartsWith("goal: fight the zombie\nsummary so far: ", rig.OrientationTurns()[^1].Text);
    }

    [Fact]
    public async Task ANoteOfThePersona_IsAMemoryCandidateOfTheNextOrientationPass_AndOfNoPassAfterIt()
    {
        await using var rig = new Rig();
        rig.Persona = (_, _) => new ScriptedReply(PersonaJson("Noted.", "note", "persistent", target: "our chest is behind the red door"));
        var run = rig.Start(c => c.OrientationIntervalS = 1, world: false, orientation: true, persona: true);
        await run.SayAsync("Remember that our chest is behind the red door.", "mcp", Patient);
        await Until(() => run.Orientation!.Passes >= 2 && rig.Log.Tiers("orientation").Length >= 2, what: "two orientation passes after the note");
        await rig.StopAsync();

        // The note went into the run's notes at once, and into the first pass after it as what the summary should keep.
        Assert.Equal("our chest is behind the red door", run.Status().Notes);
        var passes = rig.OrientationTurns().Select(t => t.Text!).ToArray();
        Assert.EndsWith("\npersona candidates: 1\n- our chest is behind the red door", passes[0]);
        Assert.EndsWith("\npersona candidates: (none)", passes[1]);
        Assert.Equal(new[] { 1, 0 }, rig.Log.Tiers("orientation").Take(2).Select(l => l["candidates"]!.GetValue<int>()));
        // The orientation tier of a run with a persona is told what the two lines are.
        var created = rig.Engine.Created.Single(c => c.Id == rig.Engine.SessionsOf(OrientationPrompt.SchemaName)[0]).Body;
        Assert.Equal(OrientationPrompt.System("a test game", persona: true), created["messages"]![0]!["content"]!.GetValue<string>());
    }

    [Fact]
    public async Task AnAttentionImpulse_EndsThePolicysIdling_AndItsFocusLineIsToldOnce()
    {
        await using var rig = new Rig();
        rig.Policy = _ => "wait";
        rig.Persona = (_, _) => new ScriptedReply(PersonaJson("Over there.", "attention", target: "the tower on the hill"));
        var run = rig.Start(world: false, persona: true);
        await Until(() => run.Status().IdleSteps >= 3, what: "the policy idling on a still picture");
        var answered = rig.PolicyTurns().Length;

        await run.SayAsync("Look at that tower.", "mcp", Patient);
        await Until(() => rig.PolicyTurns().Length == answered + 1, what: "the policy turn the focus asks for");
        Assert.Contains("focus: the tower on the hill", rig.PolicyLines()[^1]);
        await Until(() => rig.Log.Steps().Count(s => s.Line != null) == answered + 1, what: "that step's record");
        Assert.False(rig.Log.Steps().Last(s => s.Line != null).Capture!.Value.Changed);

        // It answered "wait" again and idles; a later turn does not carry the focus again.
        var idle = run.Status().IdleSteps;
        await Until(() => run.Status().IdleSteps >= idle + 3, what: "idling again");
        run.SetGoal("stand still");
        await Until(() => rig.PolicyTurns().Length == answered + 2, what: "the turn for the new goal");
        Assert.Equal(new[] { "new goal: stand still" }, rig.PolicyLines()[^1]);
        Assert.Equal(1, TimesTold(rig, "focus: the tower on the hill"));
    }

    [Fact]
    public async Task AGoalSetWhileThePersonasTurnIsInFlight_IsNotReplacedByThatTurn()
    {
        await using var rig = new Rig();
        rig.Persona = (_, _) => new ScriptedReply(PersonaJson("Let's go.", "goal_change", "persistent", newGoal: "open the chest"), DelayMs: 400);
        var run = rig.Start(world: false, persona: true);
        var saying = run.SayAsync("Open that chest.", "mcp", Patient);
        await Until(() => rig.PersonaTurns().Length == 1, what: "the persona's turn in flight");
        run.SetGoal("stand still");
        var result = await saying;

        // The supervisor's goal stands; the persona's speech is its answer all the same.
        Assert.Equal(("Let's go.", "goal kept: it was replaced during the turn"), (result!.Answer!.Speech, result.Answer.Applied));
        Assert.Equal("stand still", run.Status().Goal);
        Assert.DoesNotContain(rig.Log.Events(), e => e.Kind == OrientationTier.GoalEvent);
        // Said again, it is asked about the goal that stands, and its answer replaces that one.
        var again = await run.SayAsync("Open that chest, I said.", "mcp", Patient);
        Assert.StartsWith("goal: stand still\n", rig.PersonaTurns()[1].Text);
        Assert.Equal("goal: open the chest (persistent)", again!.Answer!.Applied);
        Assert.Equal("open the chest", run.Status().Goal);
    }

    [Fact]
    public async Task AGoalImpulseThatNamesItsGoalAsTarget_IsAGoalAllTheSame_AndAnImpulseThatNamesNothingDoesNothing()
    {
        await using var rig = new Rig();
        rig.Persona = (_, n) => new ScriptedReply(n switch
        {
            // As the live model answered: the goal in target, no new_goal.
            1 => PersonaJson("Alright. I'll stay close.", "goal_change", "persistent", target: "follow the player to the village"),
            2 => PersonaJson("Somewhere else, then.", "goal_change", "persistent"),
            3 => PersonaJson("Look!", "attention"),
            _ => PersonaJson("Mark my words.", "note")
        });
        var run = rig.Start(world: false, persona: true);
        await Until(() => rig.PolicyTurns().Length >= 2, what: "the policy under way");
        var follow = await run.SayAsync("Follow me to the village.", "mcp", Patient);
        Assert.Equal("goal: follow the player to the village (persistent)", follow!.Answer!.Applied);
        Assert.Equal("follow the player to the village", run.Status().Goal);
        await Until(() => Told(rig, "new goal: follow the player to the village"), what: "the policy told the goal");

        var empty = await run.SayAsync("Do something else.", "mcp", Patient);
        Assert.Equal("nothing: the impulse names no new_goal", empty!.Answer!.Applied);
        var nowhere = await run.SayAsync("Look!", "mcp", Patient);
        Assert.Equal("nothing: the impulse names no target", nowhere!.Answer!.Applied);
        var blank = await run.SayAsync("Remember this.", "mcp", Patient);
        Assert.Equal("nothing: the impulse names no target", blank!.Answer!.Applied);
        await rig.StopAsync();
        // Nothing of the three reached the run: the goal, the notes and the policy's turns are as they were.
        Assert.Equal(("follow the player to the village", ""), (run.Status().Goal, run.Status().Notes));
        Assert.DoesNotContain(rig.PolicyLines(), lines => lines.Any(l => l.StartsWith("focus:", StringComparison.Ordinal)));
        Assert.Single(rig.Log.Events(), e => e.Kind == OrientationTier.GoalEvent);
    }

    [Fact]
    public async Task ASessionTheEngineLost_IsOpenedAgainWithTheConversation_AndAFailedTurnAnswersWithItsFailure()
    {
        await using var rig = new Rig();
        var failing = false;
        rig.Persona = (_, n) => Volatile.Read(ref failing) ? new ScriptedReply(Status: 500) : new ScriptedReply(PersonaJson($"speech {n}"));
        var run = rig.Start(world: false, persona: true);
        await run.SayAsync("one", "mcp", Patient);
        await run.SayAsync("two", "mcp", Patient);
        var first = Assert.Single(rig.Engine.SessionsOf(PersonaPrompt.SchemaName));
        var memory = JsonNode.Parse(File.ReadAllText(Path.Combine(rig.Log.Folder!, PersonaTier.MemoryFile)))!["exchanges"]!.AsArray();
        Assert.Equal(2, memory.Count);

        rig.Engine.ForgetSessions();
        var third = await run.SayAsync("three", "mcp", Patient);
        Assert.Equal("speech 3", third!.Answer!.Speech);

        // The new session opens with the system message and the two exchanges of persona-memory.json, as they were.
        var sessions = rig.Engine.SessionsOf(PersonaPrompt.SchemaName);
        Assert.Equal(2, sessions.Count);
        var messages = rig.Engine.Created.Single(c => c.Id == sessions[1]).Body["messages"]!.AsArray();
        Assert.Equal(new[] { "system", "user", "assistant", "user", "assistant" }, messages.Select(m => m!["role"]!.GetValue<string>()));
        Assert.Equal(memory.SelectMany(e => new[] { e!["input"]!.GetValue<string>(), e["reply"]!.ToJsonString() }), messages.Skip(1).Select(m => m!["content"]!.GetValue<string>()));
        Assert.Contains("the player says: one\n", messages[1]!["content"]!.GetValue<string>());
        Assert.Equal(PersonaJson("speech 2"), messages[4]!["content"]!.GetValue<string>());
        // The line that found the session gone is asked in the new one, once, and the session counts from its opening.
        var turn = Assert.Single(rig.PersonaTurns(), t => t.Session == sessions[1]);
        Assert.Equal(1, turn.Messages);
        Assert.Contains("the player says: three\n", turn.Text);
        Assert.Equal(7, rig.Log.Tiers("persona")[^1]["messages"]!.GetValue<int>());
        Assert.Equal(2, run.Persona!.Sessions);
        Assert.Equal(3, JsonNode.Parse(File.ReadAllText(Path.Combine(rig.Log.Folder!, PersonaTier.MemoryFile)))!["exchanges"]!.AsArray().Count);

        // A turn the engine fails: the line is answered with the failure's name, and the next line is answered again.
        Volatile.Write(ref failing, true);
        var failed = await run.SayAsync("four", "mcp", Patient);
        Assert.Equal((false, null, "engine:servererror"), (failed!.Queued, failed.Answer, failed.Error));
        Volatile.Write(ref failing, false);
        var fifth = await run.SayAsync("five", "mcp", Patient);
        Assert.NotNull(fifth!.Answer);
        Assert.Equal((1, "speech 3"), (run.Persona.Failures, third.Answer.Speech));
        // A run without the tier answers no line at all.
        await using var plain = new Rig();
        Assert.Null(await plain.Start(world: false).SayAsync("anyone?", "mcp", Patient));
    }
}
