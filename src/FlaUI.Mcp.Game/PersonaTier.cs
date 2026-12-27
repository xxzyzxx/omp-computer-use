using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using PlaywrightWindows.Mcp.Core;

namespace PlaywrightWindows.Mcp.Game;

/// <summary>The persona tier's reply format and the text of its prompts.</summary>
public static class PersonaPrompt
{
    public const string SchemaName = "persona";

    /// <summary>
    /// The reply's token cap. The format's own limits keep a reply short: the largest reply they admit is about 150 tokens
    /// on one line, and the cap leaves room for the white space the engine's grammar lets the model put between the parts
    /// (a reply the cap cuts off is no JSON and is thrown away). Sized from a functional sample on the live model, where
    /// a reply took 38 to 55 tokens.
    /// </summary>
    public const int MaxTokens = 200;

    /// <summary>Higher than the policy's 0 and the other tiers' 0.2: the persona is the character's voice, and a voice varies.</summary>
    public const double Temperature = 0.7;

    /// <summary>The longest texts the format admits, in characters; the engine's grammar ends a longer one there.</summary>
    public const int SpeechChars = 200, GoalChars = 160, TargetChars = 120;

    public const string None = "none", GoalChange = "goal_change", GoalAdjust = "goal_adjust", Attention = "attention", Note = "note";

    public static readonly IReadOnlyList<string> Kinds = new[] { None, GoalChange, GoalAdjust, Attention, Note };

    public const string Momentary = "momentary", Persistent = "persistent";

    public static readonly IReadOnlyList<string> Durabilities = new[] { Momentary, Persistent };

    /// <summary>The character when the configuration names none: a concise Minecraft companion.</summary>
    public const string DefaultBrief =
        "Your name is Moss. You are the player's companion in Minecraft: calm, curious and loyal, with a dry sense of humour. " +
        "You have travelled with the player for a long time, you look after them before yourself, and you say what you think in few words.";

    public static readonly string ResponseFormat = new JsonObject
    {
        ["type"] = "json_schema",
        ["json_schema"] = new JsonObject
        {
            ["name"] = SchemaName,
            ["strict"] = true,
            ["schema"] = new JsonObject
            {
                ["type"] = "object",
                ["additionalProperties"] = false,
                ["required"] = WorldModelPrompt.Strings("speech", "impulse"),
                ["properties"] = new JsonObject
                {
                    ["speech"] = new JsonObject { ["type"] = "string", ["maxLength"] = SpeechChars },
                    ["impulse"] = new JsonObject
                    {
                        ["type"] = "object",
                        ["additionalProperties"] = false,
                        ["required"] = WorldModelPrompt.Strings("kind", "durability"),
                        ["properties"] = new JsonObject
                        {
                            ["kind"] = new JsonObject { ["type"] = "string", ["enum"] = WorldModelPrompt.Strings(Kinds.ToArray()) },
                            ["durability"] = new JsonObject { ["type"] = "string", ["enum"] = WorldModelPrompt.Strings(Durabilities.ToArray()) },
                            ["new_goal"] = new JsonObject { ["type"] = "string", ["maxLength"] = GoalChars },
                            ["target"] = new JsonObject { ["type"] = "string", ["maxLength"] = TargetChars }
                        }
                    }
                }
            }
        }
    }.ToJsonString();

    public static string System(string personaBrief, string? gameBrief)
    {
        var b = new StringBuilder();
        b.Append("You are the voice and the impulses of a character in a video game. ").Append(personaBrief.Trim()).Append('\n');
        b.Append("A fast loop moves the character toward its goal and a watcher reports what happens; you see no pictures and say nothing until the player speaks to you or something salient happens. ");
        b.Append("Each user turn gives the goal, what the player said and the salient events since your last turn. Answer with one JSON object:\n");
        b.Append("- speech: what the character says aloud now, in character, at most ").Append(SpeechChars).Append(" characters; \"\" to stay silent.\n");
        b.Append("- impulse: what the character does about it: kind, durability and, by the kind, new_goal or target.\n");
        b.Append("  kind none: nothing changes; the usual answer to small talk and to events that need no reaction.\n");
        b.Append("  kind goal_change: it drops what it is doing for something else. Put the new goal in new_goal: one sentence the fast loop can act on.\n");
        b.Append("  kind goal_adjust: it keeps its goal but goes about it differently. Put the whole goal, written again with the change, in new_goal.\n");
        b.Append("  kind attention: it looks at something. Put what, in a few words, in target.\n");
        b.Append("  kind note: it remembers something. Put the note in target.\n");
        b.Append("  new_goal belongs to goal_change and goal_adjust only; target belongs to attention and note only.\n");
        b.Append("  durability is momentary (for now: the standing goal counts again when the long view next reconsiders it) or persistent (from now on, as when the player asks for it to stay so).\n");
        b.Append("Write the JSON on one line, without line breaks or indentation.");
        if (!string.IsNullOrWhiteSpace(gameBrief)) b.Append("\nThe game: ").Append(gameBrief.Trim());
        return b.ToString();
    }
}

/// <summary>What the persona wants the character to do: the impulse of a reply.</summary>
public sealed record PersonaImpulse(string Kind, string Durability, string? NewGoal, string? Target)
{
    /// <summary>The impulse as the status and the tool results show it: only what it names.</summary>
    public object ToJson() => new { kind = Kind, durability = Durability, new_goal = NewGoal, target = Target };
}

/// <summary>An answered persona turn: what the character said, its impulse, and what the run did with the impulse.</summary>
public sealed record PersonaAnswer(int Turn, string Stimulus, string Speech, PersonaImpulse Impulse, string? Applied, long At);

/// <summary>How a stimulus ended: with an answer, or with the name of what went wrong.</summary>
public sealed record PersonaOutcome(PersonaAnswer? Answer, string? Error);

/// <summary>
/// What game_say answers: the persona's reply, or <see cref="Queued"/> when it did not come in time (it comes later, in the
/// status), or <see cref="Error"/> when the turn that carried the line failed.
/// </summary>
public sealed record PersonaSayResult(bool Queued, PersonaAnswer? Answer, string? Error);

/// <summary>A line of the player on its way to the persona; <see cref="Answer"/> completes with the turn that carried it.</summary>
public sealed class PersonaSay
{
    internal readonly TaskCompletionSource<PersonaOutcome> Done = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal PersonaSay(string text, string source) => (Text, Source) = (text, source);

    public string Text { get; }

    /// <summary>Where the text came from: <c>mcp</c> or <c>cli</c>.</summary>
    public string Source { get; }

    public Task<PersonaOutcome> Answer => Done.Task;
}

/// <summary>
/// The persona tier: the character's voice and its impulses. A text-only session of its own, on a client of its own, that
/// takes a turn only when it is stimulated: by a line of the player (<c>game_say</c>) or by a world-model event marked
/// salient. Without a stimulus there is no turn and, before the first one, no session: the default loop costs nothing.
/// No two turns start closer than <c>personaMinIntervalMs</c>; the stimuli that arrive meanwhile are answered together by
/// the next turn. A turn's text is the standing goal (and a momentary goal in flight), the player's lines and the
/// salient events; the character is the system message, and the conversation is the session's own history, of which the
/// last <see cref="KeepTurns"/> exchanges are kept across a rollover and written to <c>persona-memory.json</c> in the run
/// folder: a session the engine lost is created again with them. The reply is <c>speech</c> and an <c>impulse</c>; the
/// tier applies nothing itself but hands the impulse to the run, which is the supervisor of every tier.
/// </summary>
public sealed class PersonaTier
{
    /// <summary>Exchanges the session keeps when it is cut back, and the conversation memory a new session opens with.</summary>
    public const int KeepTurns = 10;

    /// <summary>The session's share of <c>contextBudgetTokens</c>: an eighth (4,000 of 32,000; a turn is about a hundred tokens).</summary>
    public const int BudgetShare = 8;

    /// <summary>Salient events of one turn's digest; older ones of a burst are counted, not listed.</summary>
    public const int DigestEvents = 20;

    /// <summary>A player's line is cut at this many characters.</summary>
    public const int SayChars = 400;

    /// <summary>Notes kept as memory candidates for the orientation tier.</summary>
    public const int KeepCandidates = 40;

    public const string MemoryFile = "persona-memory.json";

    public const string SayStimulus = "say", SalientStimulus = "salient_event", BothStimuli = "say+salient_event";

    private sealed record Exchange(double AtS, string Input, string Reply);

    private readonly GameDriverConfig _c;
    private readonly WorldModelTier? _world;
    private readonly IRunRecorder _recorder;
    private readonly TimeProvider _time;
    private readonly Func<double> _runMs;
    private readonly Func<GoalView> _goal;
    private readonly Func<PersonaImpulse, GoalView, string?> _apply;
    private readonly int _keepAliveMs;
    private readonly TierSession _session;
    private readonly SemaphoreSlim _wake = new(0);
    private readonly object _lock = new();
    private readonly List<PersonaSay> _says = new();
    private readonly List<WorldEvent> _salient = new();
    private readonly List<Exchange> _memory = new();
    private readonly List<string> _candidates = new();
    private int _candidatesDropped;
    private PersonaAnswer? _latest;
    private int _turns, _failures;
    private bool _ended, _dead;

    /// <summary>When the last turn's request went out (0: it never did); the loop's own, set by <see cref="TurnAsync"/>.</summary>
    private long _sentAt;
    private Task _loop = Task.CompletedTask;

    /// <summary>
    /// <paramref name="goal"/> reads the run's goal when a turn begins; <paramref name="apply"/> is the supervisor: it is
    /// given the impulse of a reply and the goal the turn read, does with it what the run does, and returns what that was.
    /// </summary>
    public PersonaTier(GameDriverConfig config, string? gameBrief, IEngine engine, WorldModelTier? world, EpisodeLog? episode, IRunRecorder recorder,
        TimeProvider time, Func<double> runMs, Func<GoalView> goal, Func<PersonaImpulse, GoalView, string?> apply, int keepAliveMs)
    {
        _c = config;
        _world = world;
        _recorder = recorder;
        _time = time;
        _runMs = runMs;
        _goal = goal;
        _apply = apply;
        _keepAliveMs = keepAliveMs;
        _session = new TierSession(new TierSettings
        {
            Tier = EpisodeTiers.Persona,
            Kind = EpisodeKinds.Impulse,
            SystemPrompt = PersonaPrompt.System(config.PersonaBrief, gameBrief),
            ResponseFormat = PersonaPrompt.ResponseFormat,
            MaxTokens = PersonaPrompt.MaxTokens,
            Temperature = PersonaPrompt.Temperature,
            KeepTurns = KeepTurns,
            BudgetTokens = Math.Max(1, config.ContextBudgetTokens / BudgetShare),
            Model = config.Engine.Model,
            FirstTokenTimeoutMs = config.FirstTokenTimeoutMs,
            TurnTimeoutMs = config.TurnTimeoutMs
        }, engine, episode, time);
    }

    /// <summary>The latest answered turn; null before the first.</summary>
    public PersonaAnswer? Latest
    {
        get
        {
            lock (_lock) return _latest;
        }
    }

    public int Turns => Volatile.Read(ref _turns);
    public int Failures => Volatile.Read(ref _failures);
    public int Sessions => _session.Created;

    /// <summary>
    /// The persona's memory candidates after the first <paramref name="cursor"/> ones, and the cursor after them: what its
    /// note impulses asked the character to remember. The orientation tier reads them into its summary, where they outlast
    /// the run's short notes.
    /// </summary>
    public IReadOnlyList<string> CandidatesSince(ref int cursor)
    {
        lock (_lock)
        {
            var from = Math.Max(0, cursor - _candidatesDropped);
            var result = _candidates.Skip(from).ToList();
            cursor = _candidatesDropped + _candidates.Count;
            return result;
        }
    }

    /// <summary>Stimuli that wait for the next turn.</summary>
    public int Pending
    {
        get
        {
            lock (_lock) return _says.Count + _salient.Count;
        }
    }

    /// <summary>
    /// A line of the player: a stimulus. Its <see cref="PersonaSay.Answer"/> completes when the turn that carries it is
    /// answered, or has failed, or the run has ended.
    /// </summary>
    public PersonaSay Say(string text, string source)
    {
        var say = new PersonaSay(Line(text, SayChars), source);
        bool ended;
        lock (_lock)
        {
            ended = _ended;
            if (!ended) _says.Add(say);
        }
        if (ended) say.Done.TrySetResult(new PersonaOutcome(null, "ended"));
        else Wake();
        return say;
    }

    /// <summary>Salient events the world model just published: a stimulus.</summary>
    public void Salient(IReadOnlyList<WorldEvent> events)
    {
        if (events.Count == 0) return;
        lock (_lock)
        {
            if (_ended) return;
            _salient.AddRange(events);
        }
        Wake();
    }

    private void Wake()
    {
        if (_wake.CurrentCount == 0) _wake.Release();
    }

    public void Start(CancellationToken stop) => _loop = Task.Run(() => RunAsync(stop));

    /// <summary>Waits for the loop (its token is cancelled by the run), ends the lines nobody answered and deletes the session.</summary>
    public async Task StopAsync()
    {
        try
        {
            await _loop.WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch (TimeoutException)
        {
            Console.Error.WriteLine("persona tier: its turn did not end within 5 s of the stop");
            return;
        }
        await _session.DeleteAsync();
    }

    private async Task RunAsync(CancellationToken stop)
    {
        long lastStart = 0;
        var turned = false;
        try
        {
            while (true)
            {
                stop.ThrowIfCancellationRequested();
                if (Pending == 0)
                {
                    // Dormant: nothing is sent but, once there is a session, the GET that keeps its connection.
                    await WaitAsync(TimeSpan.FromMilliseconds(_keepAliveMs), stop);
                    if (Pending == 0)
                    {
                        await _session.KeepAliveAsync(_keepAliveMs, stop);
                        continue;
                    }
                }
                if (turned)
                {
                    // Not within the minimum interval of the turn before: what arrives while this waits joins the turn.
                    var left = TimeSpan.FromMilliseconds(_c.PersonaMinIntervalMs) - _time.GetElapsedTime(lastStart);
                    if (left > TimeSpan.Zero) await Task.Delay(left, _time, stop);
                }
                List<PersonaSay> says;
                List<WorldEvent> events;
                lock (_lock)
                {
                    says = _says.ToList();
                    _says.Clear();
                    events = _salient.ToList();
                    _salient.Clear();
                }
                if (says.Count == 0 && events.Count == 0) continue;
                lastStart = _time.GetTimestamp();
                turned = true;
                PersonaOutcome outcome;
                try
                {
                    outcome = await TurnAsync(says, events, stop);
                }
                catch (OperationCanceledException)
                {
                    foreach (var say in says) say.Done.TrySetResult(new PersonaOutcome(null, "ended"));
                    throw;
                }
                // The interval counts from when the turn's request went out, not from the creation of a session before it:
                // it is the engine that must not get two turns closer than that.
                if (_sentAt != 0) lastStart = _sentAt;
                foreach (var say in says) say.Done.TrySetResult(outcome);
                // A key the engine refuses ends the tier, as it ends the run through the policy.
                if (_dead) return;
            }
        }
        catch (OperationCanceledException)
        {
            // the run ended
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"persona tier stopped: {ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            List<PersonaSay> unanswered;
            lock (_lock)
            {
                _ended = true;
                unanswered = _says.ToList();
                _says.Clear();
                _salient.Clear();
            }
            foreach (var say in unanswered) say.Done.TrySetResult(new PersonaOutcome(null, "ended"));
        }
    }

    /// <summary>Waits for a stimulus or for the time, whichever comes first.</summary>
    private async Task WaitAsync(TimeSpan time, CancellationToken stop)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(stop);
        var woken = _wake.WaitAsync(cts.Token);
        await Task.WhenAny(woken, Task.Delay(time, _time, cts.Token));
        cts.Cancel();
        try
        {
            await woken;
        }
        catch (OperationCanceledException)
        {
            // the time ended first
        }
        stop.ThrowIfCancellationRequested();
    }

    private async Task<PersonaOutcome> TurnAsync(List<PersonaSay> says, List<WorldEvent> events, CancellationToken stop)
    {
        var goal = _goal();
        var stimulus = says.Count > 0 && events.Count > 0 ? BothStimuli : says.Count > 0 ? SayStimulus : SalientStimulus;
        var text = Input(goal, says.Select(s => s.Text).ToList(), events, _world?.Latest, _runMs() / 1000);
        PersonaAnswer? answer = null;
        string? Apply(JsonObject reply)
        {
            var (speech, impulse) = Read(reply);
            var applied = _apply(impulse, goal);
            answer = new PersonaAnswer(Turns + 1, stimulus, speech, impulse, applied, _time.GetTimestamp());
            return applied;
        }
        var turn = await _session.TurnAsync(Array.Empty<FrameEntry>(), text, Opening, stimulus, reply => new TierNote(Apply(reply)), stop);
        // The engine lost the session: a new one opens with the conversation memory, and the stimuli are asked again.
        if (turn.Lost) turn = await _session.TurnAsync(Array.Empty<FrameEntry>(), text, Opening, stimulus, reply => new TierNote(Apply(reply)), stop);
        if (turn.Dead) _dead = true;
        _sentAt = turn.Result?.RequestStart ?? 0;
        var number = Interlocked.Increment(ref _turns);
        if (turn.Ok && answer != null)
        {
            lock (_lock)
            {
                _latest = answer;
                _memory.Add(new Exchange(Math.Round(_runMs() / 1000, 1), text, turn.Reply!.ToJsonString(McpProtocol.JsonOptions)));
                while (_memory.Count > KeepTurns) _memory.RemoveAt(0);
                // A note the run took is also a candidate for the long-term summary.
                if (answer.Impulse.Kind == PersonaPrompt.Note && answer.Impulse.Target is { } noted && answer.Applied?.StartsWith("note:", StringComparison.Ordinal) == true)
                {
                    _candidates.Add(Line(noted, PersonaPrompt.TargetChars));
                    if (_candidates.Count > KeepCandidates)
                    {
                        _candidates.RemoveAt(0);
                        _candidatesDropped++;
                    }
                }
            }
            Persist();
        }
        else
        {
            Interlocked.Increment(ref _failures);
        }
        _recorder.Tier(EpisodeTiers.Persona, new
        {
            turn = number,
            at_ms = Math.Round(_runMs(), 1),
            stimulus,
            says = says.Count,
            events = events.Count,
            outcome = turn.Outcome,
            impulse = turn.Ok ? answer?.Impulse.Kind : null,
            durability = turn.Ok ? answer?.Impulse.Durability : null,
            applied = turn.Ok ? answer?.Applied : null,
            ms = new { total = Math.Round(turn.TotalMs, 2), first_token = Math.Round(turn.FirstTokenMs, 2), decode = Math.Round(turn.DecodeMs, 2) },
            tokens = turn.Result?.Usage is { } u ? new { prompt = u.PromptTokens, cached = u.CachedTokens, completion = u.CompletionTokens } : null,
            messages = turn.Result?.SessionMessages
        });
        return turn.Ok && answer != null ? new PersonaOutcome(answer, null) : new PersonaOutcome(null, turn.Outcome);
    }

    /// <summary>
    /// A turn's text: the standing goal and a momentary goal in flight, the player's lines, the salient events since the
    /// last turn (the newest <see cref="DigestEvents"/>, with their time in the run) and the world model's latest state.
    /// </summary>
    internal static string Input(GoalView goal, IReadOnlyList<string> said, IReadOnlyList<WorldEvent> events, WorldState? latest, double runSeconds)
    {
        var b = new StringBuilder();
        b.Append("goal: ").Append(goal.Standing).Append('\n');
        if (goal.Momentary) b.Append("momentary goal in flight: ").Append(goal.Goal).Append('\n');
        foreach (var line in said) b.Append("the player says: ").Append(line).Append('\n');
        b.Append(CultureInfo.InvariantCulture, $"running for {runSeconds:0} s. salient events since your last turn: ");
        if (events.Count == 0)
        {
            b.Append("(none)\n");
        }
        else
        {
            b.Append(events.Count).Append('\n');
            if (events.Count > DigestEvents) b.Append(CultureInfo.InvariantCulture, $"- ({events.Count - DigestEvents} earlier ones left out)\n");
            foreach (var e in events.Skip(Math.Max(0, events.Count - DigestEvents)))
            {
                b.Append(CultureInfo.InvariantCulture, $"- at {e.AtS:0} s {e.Kind}: {e.Text}\n");
            }
        }
        b.Append("latest state: ").Append(latest == null || latest.State.Length == 0 ? "(none)" : latest.State);
        return b.ToString();
    }

    /// <summary>A reply's speech and impulse; what the format does not name is no impulse, and a durability it does not name is momentary.</summary>
    internal static (string Speech, PersonaImpulse Impulse) Read(JsonObject reply)
    {
        var speech = Text(reply["speech"])?.Trim() ?? "";
        var impulse = reply["impulse"] as JsonObject;
        var kind = Text(impulse?["kind"]) is { } k && PersonaPrompt.Kinds.Contains(k) ? k : PersonaPrompt.None;
        var durability = Text(impulse?["durability"]) == PersonaPrompt.Persistent ? PersonaPrompt.Persistent : PersonaPrompt.Momentary;
        string? Named(string name) => Text(impulse?[name])?.Trim() is { Length: > 0 } value ? value : null;
        return (speech, new PersonaImpulse(kind, durability, Named("new_goal"), Named("target")));
    }

    /// <summary>One line of at most <paramref name="max"/> characters: line breaks and runs of blanks become one blank.</summary>
    internal static string Line(string text, int max)
    {
        var line = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return line.Length <= max ? line : line[..max];
    }

    /// <summary>What a new session opens with: the conversation memory, exchange by exchange.</summary>
    private IReadOnlyList<TurnMessage>? Opening()
    {
        lock (_lock)
        {
            if (_memory.Count == 0) return null;
            var opening = new List<TurnMessage>(_memory.Count * 2);
            foreach (var exchange in _memory)
            {
                opening.Add(new TurnMessage("user", exchange.Input));
                opening.Add(new TurnMessage("assistant", exchange.Reply));
            }
            return opening;
        }
    }

    /// <summary>The conversation memory as <c>persona-memory.json</c> in the run folder, replaced whole.</summary>
    private void Persist()
    {
        if (_recorder.Folder is not { } folder) return;
        try
        {
            string json;
            lock (_lock)
            {
                json = JsonSerializer.Serialize(new
                {
                    exchanges = _memory.Select(e => new { at_s = e.AtS, input = e.Input, reply = JsonNode.Parse(e.Reply) })
                }, McpProtocol.JsonOptions);
            }
            var path = Path.Combine(folder, MemoryFile);
            File.WriteAllText(path + ".tmp", json, new UTF8Encoding(false));
            File.Move(path + ".tmp", path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"{MemoryFile} not written: {ex.Message}");
        }
    }

    private static string? Text(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    /// <summary>The tier's part of the run's status.</summary>
    public object Status()
    {
        var latest = Latest;
        return new
        {
            turns = Turns,
            failures = Failures,
            sessions = Sessions,
            pending = Pending,
            speech = latest?.Speech,
            impulse = latest?.Impulse.ToJson(),
            applied = latest?.Applied,
            stimulus = latest?.Stimulus,
            age_s = latest == null ? (double?)null : Math.Round(_time.GetElapsedTime(latest.At).TotalSeconds, 1)
        };
    }
}
