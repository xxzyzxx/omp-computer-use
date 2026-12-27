using System.Text.Json;
using System.Text.Json.Nodes;

namespace PlaywrightWindows.Mcp.Game;

/// <summary>What a tier's session is made of: who it is in the logs, its fixed prompt and format, and how much it keeps.</summary>
public sealed record TierSettings
{
    /// <summary>The tier's name in the run log and its <see cref="EpisodeTiers"/> name.</summary>
    public required string Tier { get; init; }

    /// <summary>The <see cref="EpisodeKinds"/> of its episode records.</summary>
    public required string Kind { get; init; }

    public required string SystemPrompt { get; init; }

    /// <summary>The session's <c>response_format</c> as JSON text.</summary>
    public required string ResponseFormat { get; init; }

    public required int MaxTokens { get; init; }
    public required double Temperature { get; init; }

    /// <summary>Exchanges kept, and sent again, when the session is cut back to its opening.</summary>
    public required int KeepTurns { get; init; }

    /// <summary>The session is cut back when a turn's prompt and reply reach this many tokens: the tier's share of the context budget.</summary>
    public required int BudgetTokens { get; init; }

    /// <summary>The model, or null to ask the engine for the one it has loaded.</summary>
    public string? Model { get; init; }

    public required int FirstTokenTimeoutMs { get; init; }
    public required int TurnTimeoutMs { get; init; }
}

/// <summary>
/// What a tier made of a reply, for the turn's episode record: what the run did with it (<see cref="Applied"/>; null for
/// nothing), and for a world turn the verdict of its check and whether the run counts it as a prediction miss.
/// </summary>
public sealed record TierNote(string? Applied = null, string? Check = null, bool? Miss = null);

/// <summary>
/// What became of a tier's turn. <see cref="Reply"/> is the reply's JSON when it is what the tier asked for
/// (<see cref="Outcome"/> <c>published</c>); otherwise the outcome says why not: <c>rejected:&lt;why&gt;</c> (the exchange is
/// taken out of the session again), <c>engine:&lt;failure&gt;</c> (no reply), and with <see cref="Lost"/> the session was gone
/// (it is created again for the next turn, which the tier sends at once with what a new session needs).
/// </summary>
public sealed record TierTurn(string Outcome, JsonObject? Reply, string? Text, TurnResult? Result, bool Lost, bool Dead, double TotalMs, double FirstTokenMs,
    double DecodeMs)
{
    public const string Published = "published";

    public bool Ok => Reply != null;
}

/// <summary>
/// The session of a slow tier (world model, orientation) on a client of its own, so its turns run beside the policy's on
/// another connection and never hold a policy step up. The session's reply is the JSON its response format describes. What
/// both tiers need is here once:
/// <list type="bullet">
/// <item>Creation on the first turn, with the opening exchange the tier gives (its last state, after a loss); deletion at
/// the end.</item>
/// <item>A session that is gone (404: expired, evicted, the server restarted) is dropped; the turn reports
/// <see cref="TierTurn.Lost"/> and the next one creates it again.</item>
/// <item>The budget: when a turn's prompt and reply reach <see cref="TierSettings.BudgetTokens"/>, the session is truncated to
/// its opening and the next turn sends the last <see cref="TierSettings.KeepTurns"/> exchanges ahead of its own message.
/// The server's truncate keeps a prefix, so "the system message and the last turns" can only be had by sending those turns
/// again; their pictures cost no new encoding (the engine caches a picture by its content), only the prompt's read.</item>
/// <item>A reply that is not the JSON asked for (cut off at the token cap) is taken out of the session again.</item>
/// <item>A GET of the session while nothing goes out keeps the connection, as the policy's client does.</item>
/// <item>Every request goes to the episode log under the tier's kind, in the order it was sent.</item>
/// </list>
/// One caller at a time (the tier's own loop).
/// </summary>
public sealed class TierSession
{
    private sealed record Exchange(TurnMessage User, string Reply, IReadOnlyList<FrameEntry> Frames);

    private readonly TierSettings _s;
    private readonly IEngine _engine;
    private readonly EpisodeLog? _episode;
    private readonly TimeProvider _time;
    private readonly Queue<Exchange> _kept = new();
    private EngineSession? _session;
    private string? _model;
    private int _messages, _opening, _tokens;
    private bool _resend;

    public TierSession(TierSettings settings, IEngine engine, EpisodeLog? episode, TimeProvider time)
    {
        _s = settings;
        _engine = engine;
        _episode = episode;
        _time = time;
        _model = settings.Model;
    }

    /// <summary>Sessions created so far (1 for a run that never lost its session).</summary>
    public int Created { get; private set; }

    /// <summary>Times the session was cut back to its opening because it reached its budget.</summary>
    public int Rollovers { get; private set; }

    /// <summary>The session's message count as the client knows it; 0 without a session.</summary>
    public int Messages => _session == null ? 0 : _messages;

    /// <summary>Prompt and reply tokens of the last answered turn.</summary>
    public int Tokens => _tokens;

    public string? SessionId => _session?.Id;

    /// <summary>
    /// One turn: <paramref name="frames"/> (oldest first, may be empty) and <paramref name="text"/> as the user message.
    /// <paramref name="opening"/> gives the exchange a new session opens with (null or empty: the system message alone).
    /// <paramref name="trigger"/> is what started the turn, for its episode record. <paramref name="apply"/> is called once
    /// with a reply the tier can use, before the turn is logged, and returns what the tier made of it for the record
    /// (null for nothing).
    /// </summary>
    public async Task<TierTurn> TurnAsync(IReadOnlyList<FrameEntry> frames, string text, Func<IReadOnlyList<TurnMessage>?> opening, string? trigger,
        Func<JsonObject, TierNote?>? apply, CancellationToken cancel)
    {
        var start = _time.GetTimestamp();
        try
        {
            if (_session == null) await CreateAsync(opening(), cancel);
            var session = _session!;
            if (_tokens >= _s.BudgetTokens && _messages > _opening)
            {
                _messages = await TruncateAsync(session.Id, _opening, "budget", cancel);
                _tokens = 0;
                _resend = true;
                Rollovers++;
            }

            List<TurnMessage>? prior = null;
            IReadOnlyList<FrameEntry> bodyFrames = frames;
            if (_resend && _kept.Count > 0)
            {
                prior = new List<TurnMessage>(_kept.Count * 2);
                var all = new List<FrameEntry>();
                foreach (var kept in _kept)
                {
                    prior.Add(kept.User);
                    prior.Add(new TurnMessage("assistant", kept.Reply));
                    all.AddRange(kept.Frames);
                }
                all.AddRange(frames);
                bodyFrames = all;
            }
            var user = new TurnMessage("user", text, frames.Count == 0 ? null : frames.Select(f => f.Encoded).ToArray(), frames.Count == 0 ? "image/jpeg" : frames[0].MimeType);
            var before = _messages;
            TurnResult result;
            try
            {
                result = await _engine.TurnAsync(session.Id, new TurnRequest(default, user.MimeType, text, _s.FirstTokenTimeoutMs, _s.TurnTimeoutMs)
                {
                    Images = user.Images,
                    Prior = prior,
                    WholeReply = true
                }, cancel);
            }
            catch (EngineException ex)
            {
                var failure = "engine:" + GameRun.Name(ex.Failure);
                _episode?.Exchange(Started(Record(EpisodeOps.Turn, session.Id), trigger) with
                {
                    Request = _engine.LastSent,
                    Frames = frames.Count > 0 ? frames : null,
                    BodyFrames = bodyFrames,
                    Error = failure
                });
                if (ex.Failure == EngineFailure.TooLarge && prior != null)
                {
                    // The exchanges sent again are themselves too much for the engine: the session goes on from its opening.
                    _kept.Clear();
                    _resend = false;
                }
                return Failed(ex, start);
            }
            _resend = false;
            _messages = result.SessionMessages ?? before + (prior?.Count ?? 0) + 2;
            if (result.Usage is { } usage) _tokens = usage.PromptTokens + usage.CompletionTokens;

            var reply = Parse(result.Text);
            var why = reply != null ? null : result.FinishReason == "length" ? "rejected:length" : "rejected:invalid_json";
            var ms = (Total: Ms(start, _time.GetTimestamp()), First: Ms(result.RequestStart, result.FirstToken == 0 ? result.Finished : result.FirstToken),
                Decode: result.FirstToken == 0 ? 0 : Ms(result.FirstToken, result.Finished));
            var sent = _engine.LastSent;
            var note = reply != null ? apply?.Invoke(reply) : null;
            _episode?.Exchange(Started(Record(EpisodeOps.Turn, session.Id), trigger) with
            {
                Request = sent,
                Frames = frames.Count > 0 ? frames : null,
                BodyFrames = bodyFrames,
                Reply = reply,
                ReplyText = reply == null ? result.Text : null,
                Finish = result.FinishReason,
                Usage = result.Usage,
                Messages = _messages,
                Result = why ?? TierTurn.Published,
                Applied = note?.Applied,
                Check = note?.Check,
                Miss = note?.Miss,
                Ms = new { total = Math.Round(ms.Total, 2), first_token = Math.Round(ms.First, 2), decode = Math.Round(ms.Decode, 2) }
            });
            if (reply == null)
            {
                // The session keeps only replies the tier could use, as the policy's keeps only lines it could parse.
                try
                {
                    _messages = await TruncateAsync(session.Id, before, "rejected", cancel);
                    if (prior != null) _resend = true;
                }
                catch (EngineException ex)
                {
                    if (ex.Failure is EngineFailure.SessionGone or EngineFailure.ModelGone) Lose(ex.Failure == EngineFailure.ModelGone);
                }
                return new TierTurn(why!, null, result.Text, result, false, false, ms.Total, ms.First, ms.Decode);
            }
            _kept.Enqueue(new Exchange(user, result.Text, frames));
            while (_kept.Count > _s.KeepTurns) _kept.Dequeue();
            return new TierTurn(TierTurn.Published, reply, result.Text, result, false, false, ms.Total, ms.First, ms.Decode);
        }
        catch (EngineException ex)
        {
            // The session could not be created, or its truncate failed.
            return Failed(ex, start);
        }
    }

    private TierTurn Failed(EngineException ex, long start)
    {
        var lost = ex.Failure is EngineFailure.SessionGone or EngineFailure.ModelGone;
        if (lost) Lose(ex.Failure == EngineFailure.ModelGone);
        if (ex.Failure == EngineFailure.TooLarge) _tokens = int.MaxValue; // cut back before the next turn
        return new TierTurn("engine:" + GameRun.Name(ex.Failure), null, null, null, lost, ex.Failure == EngineFailure.Unauthorized, Ms(start, _time.GetTimestamp()), 0, 0);
    }

    /// <summary>The session is gone on the server: the next turn creates a new one, which starts from the tier's opening, not from the kept exchanges.</summary>
    private void Lose(bool modelGone)
    {
        _session = null;
        if (modelGone && _s.Model == null) _model = null;
        _kept.Clear();
        _resend = false;
        _tokens = 0;
    }

    private async Task CreateAsync(IReadOnlyList<TurnMessage>? opening, CancellationToken cancel)
    {
        _model ??= await _engine.ResolveModelAsync(cancel);
        var session = await _engine.CreateSessionAsync(new SessionSpec(_model, _s.SystemPrompt, _s.MaxTokens, _s.Temperature)
        {
            ResponseFormat = _s.ResponseFormat,
            Opening = opening is { Count: > 0 } ? opening : null
        }, cancel);
        _session = session;
        _messages = _opening = session.Messages;
        _tokens = 0;
        Created++;
        _episode?.Exchange(Record(EpisodeOps.Create, session.Id) with
        {
            Request = _engine.LastSent,
            Reply = new { id = session.Id, messages = session.Messages, model = session.Model }
        });
    }

    private async Task<int> TruncateAsync(string sessionId, int keep, string why, CancellationToken cancel)
    {
        var count = await _engine.TruncateAsync(sessionId, keep, cancel);
        _episode?.Exchange(Record(EpisodeOps.Truncate, sessionId) with { Request = _engine.LastSent, Reply = new { messages = count }, Why = why });
        return count;
    }

    /// <summary>A GET of the session when nothing went out for <paramref name="idleMs"/>: keeps the connection and notices a session that is gone.</summary>
    public async Task KeepAliveAsync(int idleMs, CancellationToken cancel)
    {
        if (_session == null || _time.GetElapsedTime(_engine.LastRequestTimestamp).TotalMilliseconds < idleMs) return;
        try
        {
            await _engine.GetSessionAsync(_session.Id, cancel);
        }
        catch (EngineException ex) when (ex.Failure is EngineFailure.SessionGone or EngineFailure.ModelGone)
        {
            Lose(ex.Failure == EngineFailure.ModelGone);
        }
        catch (EngineException)
        {
            // The policy's client is the one that pauses the run for the engine; this one tries again with its next turn.
        }
    }

    /// <summary>Deletes the session at the end of the run (bounded: a dead engine must not keep the run from ending).</summary>
    public async Task DeleteAsync()
    {
        if (_session is not { } session) return;
        string deleted;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await _engine.DeleteSessionAsync(session.Id, cts.Token);
            deleted = "yes";
        }
        catch (EngineException ex) when (ex.Failure is EngineFailure.SessionGone or EngineFailure.ModelGone)
        {
            deleted = "already gone";
        }
        catch (Exception ex)
        {
            deleted = $"failed: {ex.Message}";
        }
        _episode?.Exchange(Record(EpisodeOps.Delete, session.Id) with { Request = _engine.LastSent, Reply = new { deleted } });
        _session = null;
    }

    private EpisodeExchange Record(string op, string sessionId) => new() { Kind = _s.Kind, Tier = _s.Tier, Op = op, Session = sessionId };

    /// <summary>What started a turn, in the field the tier's records have for it: the persona's <c>stimulus</c>, the others' <c>trigger</c>.</summary>
    private EpisodeExchange Started(EpisodeExchange record, string? by)
        => _s.Kind == EpisodeKinds.Impulse ? record with { Stimulus = by } : record with { Trigger = by };

    /// <summary>The reply as a JSON object, or null when it is not one.</summary>
    private static JsonObject? Parse(string text)
    {
        try
        {
            return JsonNode.Parse(text) as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private double Ms(long from, long to) => from == 0 || to == 0 ? 0 : (to - from) * 1000.0 / _time.TimestampFrequency;
}
