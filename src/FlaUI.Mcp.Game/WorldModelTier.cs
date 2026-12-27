using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace PlaywrightWindows.Mcp.Game;

/// <summary>An event the world model reported, with the run's time (seconds) when its state was published.</summary>
public sealed record WorldEvent(double AtS, string Kind, string Text, bool Salient);

/// <summary>
/// A world state as the world-model tier published it: the reply's JSON (compact), its <c>state</c> sentence, whether one of
/// its events is salient, and when it was published. The policy tier reads the latest one; it never waits for one.
/// </summary>
public sealed record WorldState(int Turn, string Json, string State, bool Salient, long PublishedAt, long Frame)
{
    /// <summary>The line a policy turn carries: the state with its age, the seconds since it was published.</summary>
    public string Line(TimeProvider time) => Line(time.GetElapsedTime(PublishedAt).TotalSeconds);

    public string Line(double ageSeconds) => string.Create(CultureInfo.InvariantCulture, $"world-state (age {ageSeconds:0.0} s): {Json}");
}

/// <summary>
/// The world-model session's fixed part: its system prompt and its response format. The format's schema is enforced by the
/// engine's grammar (<c>strict</c>), so a reply is the JSON object or, at the token cap, a cut-off one. The string and list
/// bounds keep a whole reply near <see cref="MaxTokens"/>: a state of two sentences, at most three events, two predictions.
/// </summary>
public static class WorldModelPrompt
{
    public const string SchemaName = "world_state";

    /// <summary>
    /// The reply's token cap. The format's own limits (<see cref="StateChars"/> and the others) are what keeps a reply short:
    /// the largest reply they admit is about 245 tokens written on one line, and the cap leaves room for the white space the
    /// engine's grammar lets the model put between the parts. A reply the cap cuts off is no JSON and is thrown away, so the
    /// cap must not be what ends a reply that is within its limits. A usual reply is 130 to 180 tokens.
    /// </summary>
    public const int MaxTokens = 280;

    /// <summary>The longest texts the format admits, in characters; the engine's grammar ends a longer one there.</summary>
    public const int StateChars = 160, EventChars = 60, PredictChars = 50, CheckChars = 40;

    /// <summary>The most events and predictions a reply holds.</summary>
    public const int MaxEvents = 3, MaxPredictions = 2;

    /// <summary>Low, not zero: the state is a description, and a little variety keeps it from repeating itself word for word.</summary>
    public const double Temperature = 0.2;

    public static readonly IReadOnlyList<string> EventKinds = new[] { "damage", "death", "discovery", "mob", "chat", "block_change", "prediction_miss", "other" };

    /// <summary>
    /// The kinds of event that can be salient. A salient event ends the policy's idling, stimulates the persona and, for
    /// damage and death, begins the combat burst, so it has to be rare. The other three kinds are never salient, whatever a
    /// reply marks: <c>block_change</c> and <c>other</c> are what a model reaches for when nothing of note happened (on the
    /// game test target the live model marked every one of 113 reports of a bar that moves by itself as a salient
    /// block_change, which kept the persona turning at its rate limit and the policy from ever idling), and a
    /// <c>prediction_miss</c> is the watcher's own bookkeeping, which the run counts itself (<see cref="PredictionCheck"/>).
    /// </summary>
    public static readonly IReadOnlyList<string> SalientKinds = new[] { "damage", "death", "discovery", "mob", "chat" };

    /// <summary>True when an event of that kind marked salient counts as salient.</summary>
    public static bool CanBeSalient(string? kind) => kind != null && SalientKinds.Contains(kind);

    public static readonly IReadOnlyList<string> Verdicts = new[] { "confirmed", "refuted", "unclear" };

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
                ["required"] = Strings("state", "events", "predict", "check"),
                ["properties"] = new JsonObject
                {
                    ["state"] = new JsonObject { ["type"] = "string", ["maxLength"] = StateChars },
                    ["events"] = new JsonObject
                    {
                        ["type"] = "array",
                        ["maxItems"] = MaxEvents,
                        ["items"] = new JsonObject
                        {
                            ["type"] = "object",
                            ["additionalProperties"] = false,
                            ["required"] = Strings("kind", "text", "salient"),
                            ["properties"] = new JsonObject
                            {
                                ["kind"] = new JsonObject { ["type"] = "string", ["enum"] = Strings(EventKinds.ToArray()) },
                                ["text"] = new JsonObject { ["type"] = "string", ["maxLength"] = EventChars },
                                ["salient"] = new JsonObject { ["type"] = "boolean" }
                            }
                        }
                    },
                    ["predict"] = new JsonObject
                    {
                        ["type"] = "array",
                        ["maxItems"] = MaxPredictions,
                        ["items"] = new JsonObject { ["type"] = "string", ["maxLength"] = PredictChars }
                    },
                    ["check"] = new JsonObject
                    {
                        ["type"] = "object",
                        ["additionalProperties"] = false,
                        ["required"] = Strings("verdict", "text"),
                        ["properties"] = new JsonObject
                        {
                            ["verdict"] = new JsonObject { ["type"] = "string", ["enum"] = Strings(Verdicts.ToArray()) },
                            ["text"] = new JsonObject { ["type"] = "string", ["maxLength"] = CheckChars }
                        }
                    }
                }
            }
        }
    }.ToJsonString();

    /// <summary>The user text of the exchange a new session opens with when a state exists; its answer is that state.</summary>
    public const string OpeningText = "The world state so far?";

    public static string System(string? brief)
    {
        var b = new StringBuilder();
        b.Append("You watch a video game through its pictures and keep its world state for the player. Each user turn shows the newest pictures, oldest first, and says how old they are. Answer with one JSON object:\n");
        b.Append("- state: what the newest picture shows, in one or two short sentences of at most ").Append(StateChars)
            .Append(" characters together: where the player is, what is near, and what the screen says (health, held item, an open menu).\n");
        b.Append("- events: what happened since the pictures before, at most ").Append(MaxEvents).Append(", each in at most ").Append(EventChars)
            .Append(" characters; an empty list when nothing did, and when what moved before only goes on moving. kind is one of ").Append(string.Join(", ", EventKinds))
            .Append(". salient is true only for what the player must react to at once or will want to remember: damage, death, a mob that is a threat, something found for the first time, a chat line for the player.")
            .Append(" A block_change, a prediction_miss and an other are never salient, and nothing is salient twice. Most events are not salient.\n");
        b.Append("- predict: what the next pictures will show, at most ").Append(MaxPredictions).Append(" short sentences of at most ").Append(PredictChars).Append(" characters each.\n");
        b.Append("- check: your predictions of the turn before against these pictures: verdict ").Append(string.Join(", ", Verdicts))
            .Append(", and in at most ").Append(CheckChars).Append(" characters why; unclear when there were none.\n");
        b.Append("Say only what the pictures show. A text over its limit is cut off there, so stay under it. Write the JSON on one line, without line breaks or indentation.");
        if (!string.IsNullOrWhiteSpace(brief)) b.Append("\nThe game: ").Append(brief.Trim());
        return b.ToString();
    }

    internal static JsonArray Strings(params string[] values)
    {
        var array = new JsonArray();
        foreach (var value in values) array.Add(value);
        return array;
    }
}

/// <summary>What the run made of a world turn's check: the verdict, whether it is a miss, the misses in a row after it, and whether one turn follows at once.</summary>
public readonly record struct CheckOutcome(string Verdict, bool Miss, int MissesInRow, bool Immediate);

/// <summary>
/// The run's cross-check of the world model's own check. Every world reply says whether the predictions of the turn before
/// held (<c>check.verdict</c>: confirmed, refuted, unclear). A refuted verdict is a prediction miss when the picture did not
/// change between the prediction and the pictures that refuted it (the change detector saw no change: no frame since the
/// predicting turn's newest one became a keyframe): the game did nothing that could have surprised the model, so its
/// picture of the game was wrong. A refuted verdict after a change is the game moving on, not a miss.
/// Misses in a row are counted until a confirmed verdict or the second unclear verdict in a row ends the row (one unclear
/// verdict, or a refuted one after a change, leaves it as it is). From the third miss in a row
/// (<see cref="RaiseAfter"/>) the tier's cadence is raised: that miss and every further one asks for one turn at once, on
/// the next frame, whatever the cadence and however still the picture; the end of the row ends that. Pure state.
/// </summary>
public sealed class PredictionCheck
{
    public const string Confirmed = "confirmed", Refuted = "refuted", Unclear = "unclear";

    /// <summary>Misses in a row from which every miss asks for a turn at once.</summary>
    public const int RaiseAfter = 3;

    /// <summary>Unclear verdicts in a row that end a row of misses.</summary>
    public const int UnclearEnds = 2;

    private int _inRow, _unclearInRow;

    /// <summary>Misses in the run so far.</summary>
    public int Misses { get; private set; }

    public int ConfirmedCount { get; private set; }
    public int RefutedCount { get; private set; }
    public int UnclearCount { get; private set; }

    /// <summary>Misses in a row now.</summary>
    public int MissesInRow => _inRow;

    /// <summary>The cadence is raised: three or more misses in a row.</summary>
    public bool Raised => _inRow >= RaiseAfter;

    /// <summary>
    /// A world turn's verdict. <paramref name="predicted"/>: the turn before it made a prediction this one could check;
    /// <paramref name="pixelChange"/>: the picture changed since that prediction.
    /// </summary>
    public CheckOutcome Observe(string? verdict, bool predicted, bool pixelChange)
    {
        switch (verdict)
        {
            case Confirmed:
                ConfirmedCount++;
                _inRow = _unclearInRow = 0;
                return new CheckOutcome(Confirmed, false, 0, false);
            case Refuted:
                RefutedCount++;
                _unclearInRow = 0;
                if (!predicted || pixelChange) return new CheckOutcome(Refuted, false, _inRow, false);
                Misses++;
                _inRow++;
                return new CheckOutcome(Refuted, true, _inRow, _inRow >= RaiseAfter);
            default:
                UnclearCount++;
                if (++_unclearInRow >= UnclearEnds) _inRow = 0;
                return new CheckOutcome(Unclear, false, _inRow, false);
        }
    }
}

/// <summary>
/// The world-model tier: a session of its own, on a client of its own, that is shown the ring's frames and keeps a small
/// JSON state of the game (what the picture shows, what happened, what it expects, whether its last expectation held). It
/// is the beliefs under the policy: a policy turn carries the latest published state as text and never waits for a newer
/// one. Cadence: a turn every <c>worldModelCadenceTicks</c> capture ticks, and at once on a frame that passed the change
/// gate, at most one turn per <c>worldModelMinIntervalMs</c>. A turn shows the frames the session has not seen yet (at
/// most <see cref="MaxFramesPerTurn"/>, the newest) and says how old they are. A picture that is the one the session saw
/// last, thumbnail for thumbnail (a frozen screen), gets no turn: the cadence turn exists for what the change gate lets
/// through (a heart less, a chat line), not for nothing at all. Every published reply goes to <c>world-state.json</c> in the
/// run folder. The session is cut back at a quarter of the context budget and gets its last <c>worldModelKeepTurns</c>
/// exchanges again; a session the engine lost is created again with its last state as the opening exchange and the newest
/// frame as its first turn. Every reply's check of its own last predictions goes through the run's cross-check
/// (<see cref="PredictionCheck"/>), which may ask for one turn at once. While the load governor has slowed the run
/// (<c>skip</c>) the tier takes no turns: the frames stay unseen and the newest of them are its first turn afterwards.
/// </summary>
public sealed class WorldModelTier
{
    /// <summary>The session's share of <c>contextBudgetTokens</c>: a quarter (8,000 of 32,000: about 25 turns of two frames).</summary>
    public const int BudgetShare = 4;

    /// <summary>A turn shows at most this many frames, the newest: a tier that fell behind does not send the whole ring.</summary>
    public const int MaxFramesPerTurn = 4;

    /// <summary>Events kept for the orientation tier's digest.</summary>
    public const int KeepEvents = 200;

    public const string StateFile = "world-state.json";

    private readonly GameDriverConfig _c;
    private readonly FrameRing _ring;
    private readonly IRunRecorder _recorder;
    private readonly TimeProvider _time;
    private readonly Func<double> _runMs;
    private readonly int _keepAliveMs;
    private readonly TierSession _session;
    private readonly object _lock = new();
    private readonly List<WorldEvent> _events = new();
    private readonly PredictionCheck _check = new();
    private readonly Func<bool>? _skip;
    private int _eventsDropped;
    private WorldState? _latest;
    private Task _loop = Task.CompletedTask;
    private int _turns, _published, _failures, _skipped;

    /// <summary>The keyframe of the newest frame of the last published turn, and whether that turn predicted anything: what the next check is held against.</summary>
    private long _predictedKey;
    private bool _predicted;

    /// <summary><paramref name="skip"/>: true while the tier is to take no turns (the load governor has slowed the run); null never.</summary>
    public WorldModelTier(GameDriverConfig config, string? brief, IEngine engine, FrameRing ring, EpisodeLog? episode, IRunRecorder recorder, TimeProvider time,
        Func<double> runMs, int keepAliveMs, Func<bool>? skip = null)
    {
        _skip = skip;
        _c = config;
        _ring = ring;
        _recorder = recorder;
        _time = time;
        _runMs = runMs;
        _keepAliveMs = keepAliveMs;
        _session = new TierSession(new TierSettings
        {
            Tier = EpisodeTiers.World,
            Kind = EpisodeKinds.World,
            SystemPrompt = WorldModelPrompt.System(brief),
            ResponseFormat = WorldModelPrompt.ResponseFormat,
            MaxTokens = WorldModelPrompt.MaxTokens,
            Temperature = WorldModelPrompt.Temperature,
            KeepTurns = config.WorldModelKeepTurns,
            BudgetTokens = Math.Max(1, config.ContextBudgetTokens / BudgetShare),
            Model = config.Engine.Model,
            FirstTokenTimeoutMs = config.FirstTokenTimeoutMs,
            TurnTimeoutMs = config.TurnTimeoutMs
        }, engine, episode, time);
    }

    /// <summary>
    /// Called with the salient events of a reply right after it was published (on the tier's task): the stimulus of the
    /// persona tier. Set before <see cref="Start"/>.
    /// </summary>
    public Action<IReadOnlyList<WorldEvent>>? SalientPublished { get; set; }

    /// <summary>The latest published state; null before the first.</summary>
    public WorldState? Latest
    {
        get
        {
            lock (_lock) return _latest;
        }
    }

    public int Turns => Volatile.Read(ref _turns);
    public int Published => Volatile.Read(ref _published);
    public int Failures => Volatile.Read(ref _failures);
    public int Sessions => _session.Created;
    public int Rollovers => _session.Rollovers;

    /// <summary>Turns that were due and not taken because the load governor had slowed the run.</summary>
    public int Skipped => Volatile.Read(ref _skipped);

    /// <summary>Prediction misses in the run so far (<see cref="PredictionCheck"/>).</summary>
    public int PredictionMisses
    {
        get
        {
            lock (_lock) return _check.Misses;
        }
    }

    /// <summary>The events published after the first <paramref name="cursor"/> ones, and the cursor after them.</summary>
    public IReadOnlyList<WorldEvent> EventsSince(ref int cursor)
    {
        lock (_lock)
        {
            var from = Math.Max(0, cursor - _eventsDropped);
            var result = _events.Skip(from).ToList();
            cursor = _eventsDropped + _events.Count;
            return result;
        }
    }

    public void Start(CancellationToken stop) => _loop = Task.Run(() => RunAsync(stop));

    /// <summary>Waits for the loop (its token is cancelled by the run) and deletes the session.</summary>
    public async Task StopAsync()
    {
        try
        {
            await _loop.WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch (TimeoutException)
        {
            Console.Error.WriteLine("world-model tier: its turn did not end within 5 s of the stop");
            return;
        }
        await _session.DeleteAsync();
    }

    private async Task RunAsync(CancellationToken stop)
    {
        long seen = 0, sentThrough = 0, lastStart = 0, stillKey = 0;
        var ticks = 0;
        // Nothing was shown yet, so the first frame is something to see; later "something" means a frame since the last turn is
        // not, thumbnail for thumbnail, the picture the session saw last.
        bool changed = false, something = true, stillExact = false, turned = false;
        // A turn the cross-check asked for at once (a prediction miss in a raised row): it goes out with the next frame,
        // whatever the cadence and however still the picture.
        var atOnce = false;
        var retryMs = 0;
        try
        {
            while (true)
            {
                stop.ThrowIfCancellationRequested();
                var sinceLast = turned ? _time.GetElapsedTime(lastStart).TotalMilliseconds : double.MaxValue;
                var pending = seen > sentThrough;
                var wanted = (ticks >= _c.WorldModelCadenceTicks && something) || ((changed || atOnce) && sinceLast >= _c.WorldModelMinIntervalMs);
                var due = pending && sinceLast >= retryMs && wanted;
                var skipping = _skip?.Invoke() == true;
                if (due && skipping)
                {
                    // The run is slowed for the load of others: the turn that was due is not taken. Its frames stay unseen, and
                    // the cadence counts again from here (a frame must come before the next turn can be due, and be skipped).
                    if (ticks > 0) Interlocked.Increment(ref _skipped);
                    ticks = 0;
                    due = false;
                }
                if (!due)
                {
                    // A changed frame the rate limit (or a failure's pause) holds back goes out when that has passed; otherwise
                    // the next frame decides.
                    double wait = _keepAliveMs;
                    var held = !skipping && pending && (changed || atOnce || (ticks >= _c.WorldModelCadenceTicks && something));
                    if (held) wait = Math.Clamp(Math.Max(retryMs, changed || atOnce ? _c.WorldModelMinIntervalMs : 0) - sinceLast, 1, _keepAliveMs);
                    var entry = await _ring.NextAsync(seen, TimeSpan.FromMilliseconds(wait), _time, stop);
                    if (entry == null)
                    {
                        if (!held) await _session.KeepAliveAsync(_keepAliveMs, stop);
                        continue;
                    }
                    for (var n = seen + 1; n <= entry.Seq; n++)
                    {
                        var frame = n == entry.Seq ? entry : _ring.Find(n);
                        if (frame == null) continue;
                        ticks++;
                        if (frame.Changed) changed = true;
                        if (!(stillExact && frame.Keyframe == stillKey && frame.Diff is 0.0)) something = true;
                    }
                    seen = entry.Seq;
                    continue;
                }

                var frames = new List<FrameEntry>(MaxFramesPerTurn);
                for (var n = Math.Max(sentThrough + 1, seen - MaxFramesPerTurn + 1); n <= seen; n++)
                {
                    if (_ring.Find(n) is { } frame) frames.Add(frame);
                }
                if (frames.Count == 0)
                {
                    sentThrough = seen;
                    continue;
                }
                lastStart = _time.GetTimestamp();
                turned = true;
                var (turn, immediate) = await TurnAsync(frames, stop);
                if (turn.Lost)
                {
                    // The engine lost the session: a new one opens with the last state and is shown the newest frame.
                    frames = new List<FrameEntry> { frames[^1] };
                    (turn, immediate) = await TurnAsync(frames, stop);
                }
                if (turn.Dead) return;
                if (turn.Outcome.StartsWith("engine:", StringComparison.Ordinal))
                {
                    // The frames stay unseen; the next try waits, longer each time, so a struggling engine is not hammered.
                    retryMs = Math.Min(Math.Max(1000, retryMs * 2), 8000);
                    continue;
                }
                retryMs = 0;
                sentThrough = seen;
                ticks = 0;
                changed = something = false;
                // One turn at once per miss of a raised row; any other outcome of the turn that was asked for ends the asking.
                atOnce = immediate;
                var last = frames[^1];
                stillKey = last.Keyframe;
                stillExact = last.Seq == last.Keyframe || last.Diff is 0.0;
            }
        }
        catch (OperationCanceledException)
        {
            // the run ended
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"world-model tier stopped: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private async Task<(TierTurn Turn, bool Immediate)> TurnAsync(List<FrameEntry> frames, CancellationToken stop)
    {
        CheckOutcome? check = null;
        var turn = await _session.TurnAsync(frames, AgeLine(frames, _time.GetTimestamp()), Opening, null, reply =>
        {
            // Before the turn is logged: its record carries the verdict and what the run made of it.
            var outcome = Check(reply, frames[^1]);
            check = outcome;
            return new TierNote(Check: outcome.Verdict, Miss: outcome.Miss);
        }, stop);
        var number = Interlocked.Increment(ref _turns);
        if (turn.Reply is { } reply) Publish(number, reply, frames[^1]);
        else Interlocked.Increment(ref _failures);
        _recorder.Tier(EpisodeTiers.World, new
        {
            turn = number,
            at_ms = Math.Round(_runMs(), 1),
            outcome = turn.Outcome,
            check = check?.Verdict,
            miss = check?.Miss,
            misses_in_row = check?.MissesInRow,
            at_once = check is { Immediate: true } ? true : (bool?)null,
            frames = frames.Select(f => f.Seq),
            ms = new { total = Math.Round(turn.TotalMs, 2), first_token = Math.Round(turn.FirstTokenMs, 2), decode = Math.Round(turn.DecodeMs, 2) },
            tokens = turn.Result?.Usage is { } u ? new { prompt = u.PromptTokens, cached = u.CachedTokens, completion = u.CompletionTokens } : null,
            messages = turn.Result?.SessionMessages
        });
        return (turn, check is { Immediate: true });
    }

    /// <summary>
    /// The cross-check of a reply's verdict (<see cref="PredictionCheck"/>): held against whether the picture changed
    /// between the newest frame of the turn that predicted and the newest frame of this one, and against whether that turn
    /// predicted anything. This reply's own predictions are what the next turn's verdict is held against.
    /// </summary>
    private CheckOutcome Check(JsonObject reply, FrameEntry newest)
    {
        var verdict = Text(reply["check"]?["verdict"]);
        CheckOutcome outcome;
        lock (_lock) outcome = _check.Observe(verdict, _predicted, newest.Keyframe != _predictedKey);
        _predicted = reply["predict"] is JsonArray { Count: > 0 };
        _predictedKey = newest.Keyframe;
        return outcome;
    }

    /// <summary>How old the turn's frames are, oldest first: the one line of text a world turn carries.</summary>
    internal string AgeLine(IReadOnlyList<FrameEntry> frames, long now)
    {
        var ages = frames.Select(f => _time.GetElapsedTime(f.Timestamp, now).TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture));
        return frames.Count == 1 ? $"1 picture, taken {ages.First()} s ago." : $"{frames.Count} pictures, taken {string.Join(", ", ages)} s ago.";
    }

    /// <summary>What a new session opens with: the last published state as an exchange, so the model continues from it.</summary>
    private IReadOnlyList<TurnMessage>? Opening()
        => Latest is { } latest ? new[] { new TurnMessage("user", WorldModelPrompt.OpeningText), new TurnMessage("assistant", latest.Json) } : null;

    private void Publish(int turn, JsonObject reply, FrameEntry newest)
    {
        var json = reply.ToJsonString(McpProtocol.JsonOptions);
        var salient = false;
        var events = new List<WorldEvent>();
        var at = _runMs() / 1000;
        if (reply["events"] is JsonArray list)
        {
            foreach (var item in list)
            {
                if (item is not JsonObject one) continue;
                var kind = Text(one["kind"]) ?? "other";
                // What the reply marks counts only for the kinds that can be salient.
                var isSalient = one["salient"] is JsonValue flag && flag.TryGetValue<bool>(out var value) && value && WorldModelPrompt.CanBeSalient(kind);
                salient |= isSalient;
                events.Add(new WorldEvent(at, kind, Text(one["text"]) ?? "", isSalient));
            }
        }
        var state = new WorldState(turn, json, Text(reply["state"]) ?? "", salient, _time.GetTimestamp(), newest.Seq);
        lock (_lock)
        {
            _latest = state;
            _events.AddRange(events);
            if (_events.Count > KeepEvents)
            {
                var drop = _events.Count - KeepEvents;
                _events.RemoveRange(0, drop);
                _eventsDropped += drop;
            }
        }
        Interlocked.Increment(ref _published);
        Persist(json);
        if (salient) SalientPublished?.Invoke(events.Where(e => e.Salient).ToList());
    }

    /// <summary>The latest reply as <c>world-state.json</c> in the run folder, replaced whole (a reader never sees half a file).</summary>
    private void Persist(string json)
    {
        if (_recorder.Folder is not { } folder) return;
        try
        {
            var path = Path.Combine(folder, StateFile);
            File.WriteAllText(path + ".tmp", json, new UTF8Encoding(false));
            File.Move(path + ".tmp", path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"{StateFile} not written: {ex.Message}");
        }
    }

    private static string? Text(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    /// <summary>The tier's part of the run's status.</summary>
    public object Status()
    {
        var latest = Latest;
        (int Misses, int InRow, bool Raised, int Confirmed, int Refuted, int Unclear) check;
        lock (_lock) check = (_check.Misses, _check.MissesInRow, _check.Raised, _check.ConfirmedCount, _check.RefutedCount, _check.UnclearCount);
        return new
        {
            turns = Turns,
            published = Published,
            failures = Failures,
            sessions = Sessions,
            rollovers = Rollovers,
            skipped_for_load = Skipped,
            prediction_misses = check.Misses,
            misses_in_row = check.InRow,
            cadence_raised = check.Raised,
            checks = new { confirmed = check.Confirmed, refuted = check.Refuted, unclear = check.Unclear },
            age_s = latest == null ? (double?)null : Math.Round(_time.GetElapsedTime(latest.PublishedAt).TotalSeconds, 1),
            state = latest?.State
        };
    }
}
