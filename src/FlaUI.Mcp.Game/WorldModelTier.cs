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
            .Append(" characters; an empty list when nothing did. kind is one of ").Append(string.Join(", ", EventKinds))
            .Append(". salient is true only for what the player must react to or will want to remember: damage, death, something new found, a prediction that failed.\n");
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
/// frame as its first turn.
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
    private int _eventsDropped;
    private WorldState? _latest;
    private Task _loop = Task.CompletedTask;
    private int _turns, _published, _failures;

    public WorldModelTier(GameDriverConfig config, string? brief, IEngine engine, FrameRing ring, EpisodeLog? episode, IRunRecorder recorder, TimeProvider time,
        Func<double> runMs, int keepAliveMs)
    {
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
        var retryMs = 0;
        try
        {
            while (true)
            {
                stop.ThrowIfCancellationRequested();
                var sinceLast = turned ? _time.GetElapsedTime(lastStart).TotalMilliseconds : double.MaxValue;
                var pending = seen > sentThrough;
                var due = pending && sinceLast >= retryMs
                    && ((ticks >= _c.WorldModelCadenceTicks && something) || (changed && sinceLast >= _c.WorldModelMinIntervalMs));
                if (!due)
                {
                    // A changed frame the rate limit (or a failure's pause) holds back goes out when that has passed; otherwise
                    // the next frame decides.
                    double wait = _keepAliveMs;
                    var held = pending && (changed || (ticks >= _c.WorldModelCadenceTicks && something));
                    if (held) wait = Math.Clamp(Math.Max(retryMs, changed ? _c.WorldModelMinIntervalMs : 0) - sinceLast, 1, _keepAliveMs);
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
                var turn = await TurnAsync(frames, stop);
                if (turn.Lost)
                {
                    // The engine lost the session: a new one opens with the last state and is shown the newest frame.
                    frames = new List<FrameEntry> { frames[^1] };
                    turn = await TurnAsync(frames, stop);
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

    private async Task<TierTurn> TurnAsync(List<FrameEntry> frames, CancellationToken stop)
    {
        var turn = await _session.TurnAsync(frames, AgeLine(frames, _time.GetTimestamp()), Opening, null, null, stop);
        var number = Interlocked.Increment(ref _turns);
        if (turn.Reply is { } reply) Publish(number, reply, frames[^1]);
        else Interlocked.Increment(ref _failures);
        _recorder.Tier(EpisodeTiers.World, new
        {
            turn = number,
            at_ms = Math.Round(_runMs(), 1),
            outcome = turn.Outcome,
            frames = frames.Select(f => f.Seq),
            ms = new { total = Math.Round(turn.TotalMs, 2), first_token = Math.Round(turn.FirstTokenMs, 2), decode = Math.Round(turn.DecodeMs, 2) },
            tokens = turn.Result?.Usage is { } u ? new { prompt = u.PromptTokens, cached = u.CachedTokens, completion = u.CompletionTokens } : null,
            messages = turn.Result?.SessionMessages
        });
        return turn;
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
                var isSalient = one["salient"] is JsonValue flag && flag.TryGetValue<bool>(out var value) && value;
                salient |= isSalient;
                events.Add(new WorldEvent(at, Text(one["kind"]) ?? "other", Text(one["text"]) ?? "", isSalient));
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
        return new
        {
            turns = Turns,
            published = Published,
            failures = Failures,
            sessions = Sessions,
            rollovers = Rollovers,
            age_s = latest == null ? (double?)null : Math.Round(_time.GetElapsedTime(latest.PublishedAt).TotalSeconds, 1),
            state = latest?.State
        };
    }
}
