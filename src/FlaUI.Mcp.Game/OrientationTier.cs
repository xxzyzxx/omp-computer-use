using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace PlaywrightWindows.Mcp.Game;

/// <summary>The orientation session's fixed part: its system prompt and its response format (enforced by the engine's grammar).</summary>
public static class OrientationPrompt
{
    public const string SchemaName = "orientation";

    /// <summary>The reply's token cap: a summary of up to six sentences, a status, and now and then a goal and a note.</summary>
    public const int MaxTokens = 320;

    public const double Temperature = 0.2;

    public static readonly IReadOnlyList<string> GoalStatuses = new[] { "on_track", "done", "blocked", "stalled" };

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
                ["required"] = WorldModelPrompt.Strings("summary_update", "goal_status"),
                ["properties"] = new JsonObject
                {
                    ["summary_update"] = new JsonObject { ["type"] = "string", ["maxLength"] = 600 },
                    ["goal_status"] = new JsonObject { ["type"] = "string", ["enum"] = WorldModelPrompt.Strings(GoalStatuses.ToArray()) },
                    ["new_long_goal"] = new JsonObject { ["type"] = "string", ["maxLength"] = 200 },
                    ["plan_note"] = new JsonObject { ["type"] = "string", ["maxLength"] = 160 }
                }
            }
        }
    }.ToJsonString();

    /// <summary>The user text of the exchange a new session opens with when a pass has been answered; its answer is that reply.</summary>
    public const string OpeningText = "Your last pass?";

    /// <summary>
    /// <paramref name="persona"/>: the run has a persona tier, so a pass may be told of a momentary goal; the prompt says what
    /// that line is. <paramref name="montage"/>: a pass is shown the montage, and the prompt says what the picture is.
    /// Without either the prompt is the same text as before they existed.
    /// </summary>
    public static string System(string? brief, bool persona = false, bool montage = false)
    {
        var b = new StringBuilder();
        b.Append("You keep the long view for a character that plays a video game: its memory, and whether its goal still fits. A fast loop plays and a watcher reports what happens; ");
        b.Append(montage ? "you see the game only as the one picture a turn may carry. " : "you see no pictures. ");
        b.Append("Each user turn gives the standing goal, your summary so far and the watcher's events since your last pass. Answer with one JSON object:\n");
        b.Append("- summary_update: the whole summary written again with what matters of the new events, at most six sentences: where the character is, what it has, what it learned, what went wrong.\n");
        b.Append("- goal_status: ").Append(string.Join(", ", GoalStatuses)).Append(". stalled: nothing moved toward the goal since your last pass.\n");
        b.Append("- new_long_goal: only when the standing goal should be replaced (it is done, or it cannot be reached): the new goal in one or two sentences. Leave it out otherwise.\n");
        b.Append("- plan_note: optional, one sentence of advice for the next minute.\n");
        if (persona)
        {
            b.Append("A line \"momentary goal by the persona\" names what the character does first for now, on the player's word or its own impulse. ");
            b.Append("After your pass the standing goal counts again, unless you make the momentary goal the new_long_goal. ");
            b.Append("The persona candidates are what the character was asked to remember: take them into the summary.\n");
        }
        if (montage)
        {
            b.Append("The picture is a grid of up to eight frames of the game, oldest first from left to right and top to bottom, each with the second of the run it was taken at written under it: the last minutes at a glance. ");
            b.Append("The line \"pictures\" gives the same times; the events' times are on the same clock.\n");
        }
        b.Append("Write the JSON on one line, without line breaks or indentation.");
        if (!string.IsNullOrWhiteSpace(brief)) b.Append("\nThe game: ").Append(brief.Trim());
        return b.ToString();
    }
}

/// <summary>What an orientation pass left, for the status.</summary>
public sealed record OrientationState(int Pass, string Trigger, string Summary, string GoalStatus, string? NewGoal, string? PlanNote, long At);

/// <summary>
/// The orientation tier: the long view. A text-only session of its own, on a client of its own, that every
/// <c>orientationIntervalS</c> seconds, and when the loop falls still (the policy starts to idle, or the run leaves the
/// running state: the "sleep" in which a mind consolidates), reads the world model's events since its last pass, its own
/// summary so far and the standing goal, and answers with the summary rewritten, the goal's status and, when the goal should
/// change, a new one. A new goal goes through the run's own goal path, so the policy tier is told "new goal: ..." on its
/// next step, exactly as after <c>game_goal</c>. A pass also ends a momentary goal of the persona: it is told of it, and
/// after the pass the standing goal counts again, the one it was or the new one the pass names (which may be the momentary
/// goal itself, made the standing one). Every answered pass is written to <c>long-term-summary.json</c> in the run
/// folder. A pass started by stillness is skipped when the world model has reported nothing since the last pass: there is
/// nothing to consolidate. The session is cut back at an eighth of the context budget and gets its last
/// <see cref="KeepTurns"/> exchanges again; a session the engine lost is created again with its last reply as the opening
/// exchange (the summary travels in every turn's text anyway). With <c>montageOn</c> every pass carries one picture, the
/// montage the supervisor composes from the ring when the pass begins (<see cref="Montage"/>); a pass for which none could
/// be composed is text only.
/// </summary>
public sealed class OrientationTier
{
    /// <summary>Exchanges the session keeps when it is cut back.</summary>
    public const int KeepTurns = 4;

    /// <summary>The session's share of <c>contextBudgetTokens</c>: an eighth (4,000 of 32,000; a pass is a few hundred tokens).</summary>
    public const int BudgetShare = 8;

    /// <summary>Events of one pass's digest; older ones of a long gap are counted, not listed.</summary>
    public const int DigestEvents = 40;

    public const string SummaryFile = "long-term-summary.json";

    public const string IntervalTrigger = "interval", IdleTrigger = "idle", PauseTrigger = "pause";

    private readonly GameDriverConfig _c;
    private readonly WorldModelTier? _world;
    private readonly PersonaTier? _persona;
    private readonly IRunRecorder _recorder;
    private readonly TimeProvider _time;
    private readonly Func<double> _runMs;
    private readonly Func<GoalView> _goal;
    private readonly Func<GoalView, string?, GoalSettled> _settle;
    private readonly Func<bool> _running;
    private readonly Func<MontagePicture?>? _montage;
    private readonly int _keepAliveMs;
    private readonly int _triggerGapMs;
    private readonly TierSession _session;
    private readonly SemaphoreSlim _wake = new(0);
    private readonly object _lock = new();
    private string? _triggered;
    private OrientationState? _latest;
    private string _summary = "";
    private string? _lastReply;
    private int _cursor, _noted, _passes, _failures;
    private Task _loop = Task.CompletedTask;

    /// <summary>
    /// <paramref name="goal"/> reads the run's goal when a pass begins; <paramref name="settle"/> is the supervisor: it is
    /// given the goal the pass read and the new long goal the pass named (null: none) and says what the run did.
    /// <paramref name="persona"/>: the run's persona tier, whose notes are a pass's memory candidates; null without one.
    /// <paramref name="montage"/>: the supervisor's composer of a pass's picture (null: passes are text only); it returns
    /// null when there is nothing to show.
    /// </summary>
    public OrientationTier(GameDriverConfig config, string? brief, IEngine engine, WorldModelTier? world, EpisodeLog? episode, IRunRecorder recorder,
        TimeProvider time, Func<double> runMs, Func<GoalView> goal, Func<GoalView, string?, GoalSettled> settle, Func<bool> running, int keepAliveMs, int triggerGapMs,
        PersonaTier? persona = null, Func<MontagePicture?>? montage = null)
    {
        _persona = persona;
        _montage = montage;
        _triggerGapMs = triggerGapMs;
        _c = config;
        _world = world;
        _recorder = recorder;
        _time = time;
        _runMs = runMs;
        _goal = goal;
        _settle = settle;
        _running = running;
        _keepAliveMs = keepAliveMs;
        _session = new TierSession(new TierSettings
        {
            Tier = EpisodeTiers.Orientation,
            Kind = EpisodeKinds.Orientation,
            SystemPrompt = OrientationPrompt.System(brief, persona != null, montage != null),
            ResponseFormat = OrientationPrompt.ResponseFormat,
            MaxTokens = OrientationPrompt.MaxTokens,
            Temperature = OrientationPrompt.Temperature,
            KeepTurns = KeepTurns,
            BudgetTokens = Math.Max(1, config.ContextBudgetTokens / BudgetShare),
            Model = config.Engine.Model,
            FirstTokenTimeoutMs = config.FirstTokenTimeoutMs,
            // A pass is the longest reply of the three sessions and nothing waits for it.
            TurnTimeoutMs = Math.Max(config.TurnTimeoutMs, 4 * config.FirstTokenTimeoutMs)
        }, engine, episode, time);
    }

    /// <summary>The latest answered pass; null before the first.</summary>
    public OrientationState? Latest
    {
        get
        {
            lock (_lock) return _latest;
        }
    }

    public int Passes => Volatile.Read(ref _passes);
    public int Failures => Volatile.Read(ref _failures);
    public int Sessions => _session.Created;

    /// <summary>
    /// The loop fell still: the policy began to idle (<see cref="IdleTrigger"/>) or the run left the running state
    /// (<see cref="PauseTrigger"/>). One pass follows, if the world model has reported anything since the last one.
    /// </summary>
    public void Trigger(string why)
    {
        lock (_lock) _triggered ??= why;
        if (_wake.CurrentCount == 0) _wake.Release();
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
            Console.Error.WriteLine("orientation tier: its pass did not end within 5 s of the stop");
            return;
        }
        await _session.DeleteAsync();
    }

    private async Task RunAsync(CancellationToken stop)
    {
        var lastPass = _time.GetTimestamp();
        long? passedAt = null;
        var interval = TimeSpan.FromSeconds(_c.OrientationIntervalS);
        try
        {
            while (true)
            {
                stop.ThrowIfCancellationRequested();
                // Until the interval is over, a trigger, or the time to keep the connection, whichever comes first.
                var left = interval - _time.GetElapsedTime(lastPass);
                if (left > TimeSpan.Zero)
                {
                    var wait = left < TimeSpan.FromMilliseconds(_keepAliveMs) ? left : TimeSpan.FromMilliseconds(_keepAliveMs);
                    using var cts = CancellationTokenSource.CreateLinkedTokenSource(stop);
                    var woken = _wake.WaitAsync(cts.Token);
                    await Task.WhenAny(woken, Task.Delay(wait, _time, cts.Token));
                    cts.Cancel();
                    try
                    {
                        await woken;
                    }
                    catch (OperationCanceledException)
                    {
                        // the wait ended first
                    }
                    stop.ThrowIfCancellationRequested();
                }
                string? trigger;
                lock (_lock)
                {
                    trigger = _triggered;
                    _triggered = null;
                }
                // A policy that waits on a moving picture falls idle again and again: stillness asks for a pass only when the
                // last one is a while ago, or the tier would pass without end. The interval's pass is not held back by this.
                if (trigger != null && passedAt is { } at && _time.GetElapsedTime(at) < TimeSpan.FromMilliseconds(_triggerGapMs)) trigger = null;
                if (trigger == null && _time.GetElapsedTime(lastPass) < interval)
                {
                    await _session.KeepAliveAsync(_keepAliveMs, stop);
                    continue;
                }
                trigger ??= IntervalTrigger;
                var cursor = _cursor;
                var events = _world?.EventsSince(ref cursor) ?? Array.Empty<WorldEvent>();
                var noted = _noted;
                var candidates = _persona?.CandidatesSince(ref noted) ?? Array.Empty<string>();
                // Stillness with nothing new to consolidate is no reason for a pass; the interval's pass comes anyway, unless the
                // run is paused and nothing was reported: then nothing can have moved, and the interval starts again.
                if (events.Count == 0 && candidates.Count == 0 && (trigger != IntervalTrigger || !_running()))
                {
                    if (trigger == IntervalTrigger) lastPass = _time.GetTimestamp();
                    continue;
                }
                lastPass = _time.GetTimestamp();
                passedAt = lastPass;
                // One montage per pass, composed once: a pass that is sent again to a new session shows the same picture.
                var montage = _montage?.Invoke();
                var turn = await PassAsync(trigger, events, candidates, montage, stop);
                if (turn.Lost) turn = await PassAsync(trigger, events, candidates, montage, stop);
                if (turn.Dead) return;
                // The events and the candidates of a pass that got no answer are told again in the next one.
                if (turn.Ok) (_cursor, _noted) = (cursor, noted);
            }
        }
        catch (OperationCanceledException)
        {
            // the run ended
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"orientation tier stopped: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private async Task<TierTurn> PassAsync(string trigger, IReadOnlyList<WorldEvent> events, IReadOnlyList<string> candidates, MontagePicture? montage,
        CancellationToken stop)
    {
        var goal = _goal();
        var text = Input(goal.Standing, _summary, events, _world?.Latest, _runMs() / 1000, goal.Momentary ? goal.Goal : null, candidates, montage?.TimesS);
        var pictures = montage == null ? Array.Empty<FrameEntry>() : new[] { montage.Picture };
        var turn = await _session.TurnAsync(pictures, text, Opening, trigger, reply => new TierNote(Apply(trigger, goal, reply)), stop);
        var number = Interlocked.Increment(ref _passes);
        if (!turn.Ok) Interlocked.Increment(ref _failures);
        _recorder.Tier(EpisodeTiers.Orientation, new
        {
            pass = number,
            at_ms = Math.Round(_runMs(), 1),
            trigger,
            outcome = turn.Outcome,
            events = events.Count,
            candidates = candidates.Count,
            montage = montage == null ? null : new { file = montage.Picture.File, frames = montage.Frames, bytes = montage.Picture.Encoded.Length, compose_ms = Math.Round(montage.ComposeMs, 2) },
            goal_status = turn.Ok ? Latest?.GoalStatus : null,
            new_goal = turn.Ok ? Latest?.NewGoal : null,
            ms = new { total = Math.Round(turn.TotalMs, 2), first_token = Math.Round(turn.FirstTokenMs, 2), decode = Math.Round(turn.DecodeMs, 2) },
            tokens = turn.Result?.Usage is { } u ? new { prompt = u.PromptTokens, cached = u.CachedTokens, completion = u.CompletionTokens } : null,
            messages = turn.Result?.SessionMessages
        });
        return turn;
    }

    /// <summary>
    /// A pass's text: the standing goal (and the persona's momentary goal while one is in flight), the summary so far, the
    /// world model's events since the last pass (the newest <see cref="DigestEvents"/>, with their time in the run; salient
    /// ones marked) and its latest state, and the persona's memory candidates since the last pass (what its note impulses
    /// asked the character to remember). A pass with a montage ends with a <c>pictures</c> line: when the frames of its
    /// grid were taken, in seconds of the run, in the grid's order.
    /// </summary>
    internal static string Input(string goal, string summary, IReadOnlyList<WorldEvent> events, WorldState? latest, double runSeconds, string? momentary = null,
        IReadOnlyList<string>? candidates = null, IReadOnlyList<double>? pictures = null)
    {
        var b = new StringBuilder();
        b.Append("goal: ").Append(goal).Append('\n');
        if (momentary != null) b.Append("momentary goal by the persona: ").Append(momentary).Append('\n');
        b.Append("summary so far: ").Append(summary.Length == 0 ? "(none yet)" : summary).Append('\n');
        b.Append(CultureInfo.InvariantCulture, $"running for {runSeconds:0} s. events since the last pass: ");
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
                b.Append(CultureInfo.InvariantCulture, $"- at {e.AtS:0} s {e.Kind}{(e.Salient ? " (salient)" : "")}: {e.Text}\n");
            }
        }
        b.Append("latest state: ").Append(latest == null || latest.State.Length == 0 ? "(none)" : latest.State).Append('\n');
        if (candidates is not { Count: > 0 })
        {
            b.Append("persona candidates: (none)");
        }
        else
        {
            b.Append("persona candidates: ").Append(candidates.Count);
            foreach (var candidate in candidates) b.Append("\n- ").Append(candidate);
        }
        if (pictures is { Count: > 0 })
        {
            b.Append("\npictures: ").Append(pictures.Count).Append(", taken at ")
                .Append(string.Join(", ", pictures.Select(t => Math.Max(0, t).ToString("0", CultureInfo.InvariantCulture)))).Append(" s");
        }
        return b.ToString();
    }

    /// <summary>What a new session opens with: the last reply as an exchange.</summary>
    private IReadOnlyList<TurnMessage>? Opening()
        => _lastReply is { } reply ? new[] { new TurnMessage("user", OrientationPrompt.OpeningText), new TurnMessage("assistant", reply) } : null;

    /// <summary>The run event of a goal the tier replaced.</summary>
    public const string GoalEvent = "game_run_goal";

    /// <summary>
    /// A pass was answered: its summary is the summary from now on and goes to disk, and what it said about the goal goes
    /// to the run, which settles it (a new long goal becomes the standing goal; a momentary goal of the persona ends),
    /// unless the goal was replaced while the pass was in flight (the pass answered a goal that no longer stands). Returns
    /// what was done with the goal, for the episode record.
    /// </summary>
    private string? Apply(string trigger, GoalView goal, JsonObject reply)
    {
        var summary = Text(reply["summary_update"]) ?? "";
        var status = Text(reply["goal_status"]) ?? "on_track";
        var newGoal = Text(reply["new_long_goal"])?.Trim();
        var note = Text(reply["plan_note"])?.Trim();
        if (string.IsNullOrEmpty(newGoal)) newGoal = null;
        if (string.IsNullOrEmpty(note)) note = null;
        if (summary.Length > 0) _summary = summary;
        _lastReply = reply.ToJsonString(McpProtocol.JsonOptions);
        var settled = _settle(goal, newGoal);
        var state = new OrientationState(Passes + 1, trigger, _summary, status, settled.Replaced != null ? settled.Goal : null, note, _time.GetTimestamp());
        lock (_lock) _latest = state;
        Persist(state, settled.Goal);
        if (settled.Replaced != null)
        {
            _recorder.Event(GoalEvent, new { by = EpisodeTiers.Orientation, goal = settled.Goal, was = settled.Replaced, goal_status = status, trigger, reason = settled.Reason });
        }
        return settled.Applied;
    }

    /// <summary>The summary and what the pass said about the goal, as <c>long-term-summary.json</c> in the run folder, replaced whole.</summary>
    private void Persist(OrientationState state, string goal)
    {
        if (_recorder.Folder is not { } folder) return;
        try
        {
            var json = JsonSerializer.Serialize(new
            {
                summary = state.Summary,
                goal_status = state.GoalStatus,
                goal = state.NewGoal ?? goal,
                plan_note = state.PlanNote,
                pass = state.Pass,
                trigger = state.Trigger,
                at_s = Math.Round(_runMs() / 1000, 1)
            }, McpProtocol.JsonOptions);
            var path = Path.Combine(folder, SummaryFile);
            File.WriteAllText(path + ".tmp", json, new UTF8Encoding(false));
            File.Move(path + ".tmp", path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"{SummaryFile} not written: {ex.Message}");
        }
    }

    private static string? Text(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    /// <summary>The tier's part of the run's status.</summary>
    public object Status()
    {
        var latest = Latest;
        return new
        {
            passes = Passes,
            failures = Failures,
            sessions = Sessions,
            goal_status = latest?.GoalStatus,
            plan_note = latest?.PlanNote,
            summary = latest?.Summary,
            age_s = latest == null ? (double?)null : Math.Round(_time.GetElapsedTime(latest.At).TotalSeconds, 1)
        };
    }
}
