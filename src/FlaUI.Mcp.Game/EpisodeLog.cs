using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace PlaywrightWindows.Mcp.Game;

/// <summary>The <c>kind</c> of an episode record.</summary>
public static class EpisodeKinds
{
    public const string Episode = "episode", Frame = "frame", World = "world", Policy = "policy", Impulse = "impulse", Orientation = "orientation", Say = "say",
        Montage = "montage";
}

/// <summary>The tiers whose engine requests an episode keeps; the replay harness selects by them.</summary>
public static class EpisodeTiers
{
    public const string Policy = "policy", World = "world", Orientation = "orientation", Persona = "persona";
}

/// <summary>What an exchange record did with the tier's session.</summary>
public static class EpisodeOps
{
    public const string Create = "create", Turn = "turn", Truncate = "truncate", Delete = "delete", Idle = "idle";
}

/// <summary>
/// One request of a tier to the engine (or, for <see cref="EpisodeOps.Idle"/>, the turn the policy tier did not send), as the
/// episode log keeps it. The kinds <c>policy</c>, <c>world</c>, <c>orientation</c> and <c>impulse</c> (the persona tier's
/// turn) share this shape; a field a kind does not use is absent from its record.
/// </summary>
public sealed record EpisodeExchange
{
    /// <summary><see cref="EpisodeKinds"/>: policy, world, orientation or impulse.</summary>
    public required string Kind { get; init; }

    /// <summary><see cref="EpisodeTiers"/>.</summary>
    public required string Tier { get; init; }

    /// <summary><see cref="EpisodeOps"/>.</summary>
    public required string Op { get; init; }

    public string? Session { get; init; }

    /// <summary>The request exactly as sent; its body is copied out before this call returns.</summary>
    public SentRequest? Request { get; init; }

    /// <summary>The ring frame the turn answered: the image in the request's body is this frame's file.</summary>
    public FrameEntry? Frame { get; init; }

    /// <summary>
    /// The pictures a tier's turn showed for the first time, oldest first: ring frames are written as <c>frames</c> (their
    /// numbers), an orientation pass's montage as <c>montage</c> (its file).
    /// </summary>
    public IReadOnlyList<FrameEntry>? Frames { get; init; }

    /// <summary>
    /// The frames whose pictures the request's body carries, in the body's order, when that is more than <see cref="Frames"/>:
    /// a turn that sends earlier exchanges again carries their pictures ahead of its own.
    /// </summary>
    public IReadOnlyList<FrameEntry>? BodyFrames { get; init; }

    /// <summary>The reply: for the policy tier the line with its finish reason, token counts and message count; for the others the reply's JSON.</summary>
    public object? Reply { get; init; }

    /// <summary>A tier's reply as it came when it was not the JSON its schema asks for (cut off at the token cap).</summary>
    public string? ReplyText { get; init; }

    /// <summary>A tier's turn: the finish reason, the token counts and the session's message count after it (a policy turn has them in its reply).</summary>
    public string? Finish { get; init; }

    public TurnUsage? Usage { get; init; }
    public int? Messages { get; init; }

    /// <summary>The failure of a request that got no reply (<c>engine:first_token_timeout</c>, ...).</summary>
    public string? Error { get; init; }

    /// <summary>Latencies in milliseconds: the step's stage times for a policy turn; total, first token and decode for the other tiers.</summary>
    public object? Ms { get; init; }

    // policy
    public int? Step { get; init; }
    public int? Segment { get; init; }

    /// <summary>The parsed action of a policy turn (<see cref="EpisodeLog.ActionNode"/>); absent for a rejected line.</summary>
    public JsonNode? Action { get; init; }

    /// <summary>
    /// What became of a policy line: applied, rejected:&lt;error&gt;, refused:&lt;code&gt;, not_applied, done, fail, opening. Of a
    /// tier's reply: published, or rejected:&lt;why&gt; (the exchange is then taken out of the session again).
    /// </summary>
    public string? Result { get; init; }

    /// <summary>Why a line was rejected.</summary>
    public string? Reason { get; init; }

    /// <summary>Why a truncate happened: the segment's reason, rejected, too_large, malformed.</summary>
    public string? Why { get; init; }

    // orientation
    /// <summary>What started an orientation pass: interval, idle, pause.</summary>
    public string? Trigger { get; init; }

    // impulse
    /// <summary>What stimulated the persona: say, salient_event.</summary>
    public string? Stimulus { get; init; }

    /// <summary>What the run did with an impulse (the goal it set, or none).</summary>
    public string? Applied { get; init; }

    // world
    /// <summary>The verdict of a world turn's check of its last predictions: confirmed, refuted, unclear.</summary>
    public string? Check { get; init; }

    /// <summary>
    /// The run's cross-check of a world turn's verdict: true when it counts as a prediction miss (refuted while the
    /// picture had not changed since the prediction); written for every world turn that has a verdict.
    /// </summary>
    public bool? Miss { get; init; }
}

/// <summary>A <c>say</c> record: what a person told the character through <c>game_say</c> and what came back.</summary>
public sealed record EpisodeSay
{
    public required string Text { get; init; }

    /// <summary>Where the text came from: mcp or cli.</summary>
    public string? Source { get; init; }

    public string? Speech { get; init; }

    /// <summary>The persona's impulse as it replied it.</summary>
    public object? Impulse { get; init; }

    /// <summary>The persona's turn did not finish in time: the answer comes later, as an <c>impulse</c> record.</summary>
    public bool Queued { get; init; }
}

/// <summary>
/// The episode log of a run (<c>gameDriver.recordEpisode</c>): <c>episode.jsonl</c> in the run folder, one JSON object per line,
/// and beside it every frame the ring took as <c>f-&lt;n&gt;.jpg</c> (<c>.png</c> with that frame format), n the frame's number
/// in six digits. It holds what a replay needs to send a tier's requests to an engine again without the game. Every record
/// starts with <c>kind</c>, <c>ts</c> (UTC) and <c>t_ms</c> (milliseconds since the episode began):
/// <list type="bullet">
/// <item><c>episode</c>: the first line; the format version and the run's settings.</item>
/// <item><c>frame</c>: n, file, changed, diff, keyframe, width, height, bytes, capture_ms, encode_ms, method.</item>
/// <item><c>montage</c>: the picture of an orientation pass, <c>m-&lt;n&gt;.jpg</c>: n, file, frames (the ring frames it shows,
/// oldest first), times_s (when each was taken, seconds of the run), width, height, bytes, compose_ms.</item>
/// <item><c>policy</c>, <c>world</c>, <c>orientation</c>, <c>impulse</c>: <see cref="EpisodeExchange"/>.</item>
/// <item><c>say</c>: <see cref="EpisodeSay"/>.</item>
/// </list>
/// A request is kept exactly as sent: <c>request.parts</c> is the body in pieces, a string for text as it was and
/// <c>{"frame": "f-000012.jpg"}</c> for the base64 of that file's bytes, with the body's length (<c>bytes</c>) and
/// <c>sha256</c>, so a reader can prove it rebuilt the same bytes (<see cref="RebuildBody"/>, <see cref="BodyMatches"/>). The
/// API key is a header of the client and never part of a body. A write that fails ends the log with one line on standard
/// error; the run goes on.
/// </summary>
public sealed class EpisodeLog : IDisposable
{
    public const string FileName = "episode.jsonl";
    public const int Version = 1;

    private static readonly JsonSerializerOptions Options = McpProtocol.JsonOptions;

    private readonly object _lock = new();
    private readonly TimeProvider _time;
    private readonly long _start;
    private StreamWriter? _log;

    public EpisodeLog(string folder, TimeProvider? time = null)
    {
        Folder = folder;
        _time = time ?? TimeProvider.System;
        _start = _time.GetTimestamp();
        Directory.CreateDirectory(folder);
        // One episode per folder: a run that reuses a folder (--run-dir) starts its frame numbers at 1 again.
        _log = new StreamWriter(new FileStream(Path.Combine(folder, FileName), FileMode.Create, FileAccess.Write, FileShare.Read), new UTF8Encoding(false));
    }

    public string Folder { get; }

    /// <summary>The file name of frame <paramref name="seq"/>.</summary>
    public static string FrameFile(long seq, string mimeType)
        => $"f-{seq.ToString("D6", CultureInfo.InvariantCulture)}.{(mimeType == "image/png" ? "png" : "jpg")}";

    /// <summary>The file name of the <paramref name="n"/>-th montage of a run (always a JPEG).</summary>
    public static string MontageFile(int n) => $"m-{n.ToString("D6", CultureInfo.InvariantCulture)}.jpg";

    /// <summary>The episode file of a picture: a ring frame's follows from its number, any other picture names its own.</summary>
    public static string FileOf(FrameEntry picture) => picture.File ?? FrameFile(picture.Seq, picture.MimeType);

    /// <summary>The first record: the format version and <paramref name="settings"/> (the run's goal, window and capture settings).</summary>
    public void Start(object settings)
    {
        var record = Head(EpisodeKinds.Episode, _time.GetUtcNow().UtcDateTime, 0);
        record["version"] = Version;
        if (JsonSerializer.SerializeToNode(settings, Options) is JsonObject more)
        {
            foreach (var (key, value) in more) record[key] = value?.DeepClone();
        }
        Write(record);
    }

    /// <summary>A frame of the ring: its file, then its record.</summary>
    public void Frame(FrameEntry entry)
    {
        lock (_lock)
        {
            if (_log == null) return;
        }
        var file = FrameFile(entry.Seq, entry.MimeType);
        try
        {
            using var stream = new FileStream(Path.Combine(Folder, file), FileMode.Create, FileAccess.Write, FileShare.Read);
            stream.Write(entry.Encoded.Span);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Fail(ex);
            return;
        }
        var record = Head(EpisodeKinds.Frame, entry.Utc, Ms(entry.Timestamp));
        record["n"] = entry.Seq;
        record["file"] = file;
        record["changed"] = entry.Changed;
        record["diff"] = entry.Diff is { } diff ? JsonValue.Create(Math.Round(diff, 3)) : null;
        record["keyframe"] = entry.Keyframe;
        record["width"] = entry.Width;
        record["height"] = entry.Height;
        record["bytes"] = entry.Encoded.Length;
        record["capture_ms"] = Math.Round(entry.CaptureMs, 2);
        record["encode_ms"] = Math.Round(entry.EncodeMs, 2);
        record["method"] = entry.Method;
        Write(record);
    }

    /// <summary>The montage of an orientation pass: its file, then its record. Written before the pass's own record, which names the file.</summary>
    public void Montage(MontagePicture montage)
    {
        lock (_lock)
        {
            if (_log == null) return;
        }
        var picture = montage.Picture;
        var file = FileOf(picture);
        try
        {
            using var stream = new FileStream(Path.Combine(Folder, file), FileMode.Create, FileAccess.Write, FileShare.Read);
            stream.Write(picture.Encoded.Span);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Fail(ex);
            return;
        }
        var record = Head(EpisodeKinds.Montage, picture.Utc, Ms(picture.Timestamp));
        record["n"] = picture.Seq;
        record["file"] = file;
        var frames = new JsonArray();
        foreach (var frame in montage.Frames) frames.Add(frame);
        record["frames"] = frames;
        var times = new JsonArray();
        foreach (var time in montage.TimesS) times.Add(Math.Round(time, 1));
        record["times_s"] = times;
        record["width"] = picture.Width;
        record["height"] = picture.Height;
        record["bytes"] = picture.Encoded.Length;
        record["compose_ms"] = Math.Round(montage.ComposeMs, 2);
        Write(record);
    }

    /// <summary>A request of a tier and what came back.</summary>
    public void Exchange(EpisodeExchange exchange)
    {
        var record = Head(exchange.Kind, _time.GetUtcNow().UtcDateTime, Ms(_time.GetTimestamp()));
        record["tier"] = exchange.Tier;
        record["op"] = exchange.Op;
        if (exchange.Session != null) record["session"] = exchange.Session;
        if (exchange.Step is { } step) record["step"] = step;
        if (exchange.Segment is { } segment) record["segment"] = segment;
        if (exchange.Trigger != null) record["trigger"] = exchange.Trigger;
        if (exchange.Stimulus != null) record["stimulus"] = exchange.Stimulus;
        if (exchange.Frame != null) record["frame"] = exchange.Frame.Seq;
        if (exchange.Frames != null)
        {
            var numbers = new JsonArray();
            string? montage = null;
            foreach (var frame in exchange.Frames)
            {
                if (frame.File != null) montage = frame.File;
                else numbers.Add(frame.Seq);
            }
            if (numbers.Count > 0 || montage == null) record["frames"] = numbers;
            if (montage != null) record["montage"] = montage;
        }
        if (exchange.Why != null) record["why"] = exchange.Why;
        if (exchange.Request is { } sent)
        {
            var shown = exchange.BodyFrames ?? exchange.Frames ?? (exchange.Frame != null ? new[] { exchange.Frame } : null);
            record["request"] = RequestNode(sent, shown);
        }
        if (exchange.Reply != null) record["reply"] = JsonSerializer.SerializeToNode(exchange.Reply, Options);
        if (exchange.ReplyText != null) record["reply_text"] = exchange.ReplyText;
        if (exchange.Finish != null) record["finish"] = exchange.Finish;
        if (exchange.Usage is { } usage)
        {
            record["usage"] = new JsonObject { ["prompt"] = usage.PromptTokens, ["cached"] = usage.CachedTokens, ["completion"] = usage.CompletionTokens };
        }
        if (exchange.Messages is { } messages) record["messages"] = messages;
        if (exchange.Error != null) record["error"] = exchange.Error;
        if (exchange.Action != null) record["action"] = exchange.Action.DeepClone();
        if (exchange.Result != null) record["result"] = exchange.Result;
        if (exchange.Reason != null) record["reason"] = exchange.Reason;
        if (exchange.Applied != null) record["applied"] = exchange.Applied;
        if (exchange.Check != null) record["check"] = exchange.Check;
        if (exchange.Miss is { } miss) record["miss"] = miss;
        if (exchange.Ms != null) record["ms"] = JsonSerializer.SerializeToNode(exchange.Ms, Options);
        Write(record);
    }

    /// <summary>What a person said to the character and what it answered.</summary>
    public void Say(EpisodeSay say)
    {
        var record = Head(EpisodeKinds.Say, _time.GetUtcNow().UtcDateTime, Ms(_time.GetTimestamp()));
        record["text"] = say.Text;
        if (say.Source != null) record["source"] = say.Source;
        if (say.Speech != null) record["speech"] = say.Speech;
        if (say.Impulse != null) record["impulse"] = JsonSerializer.SerializeToNode(say.Impulse, Options);
        if (say.Queued) record["queued"] = true;
        Write(record);
    }

    /// <summary>The parsed action of a policy line: its kind and only what the line named.</summary>
    public static JsonNode ActionNode(ParsedAction action)
    {
        var node = new JsonObject { ["kind"] = action.Kind.ToString().ToLowerInvariant() };
        if (action.Keys.Count > 0) node["keys"] = Names(action.Keys.Select(k => k.Name));
        if (action.Buttons.Count > 0) node["buttons"] = Names(action.Buttons.Select(ActionGrammar.ButtonName));
        if (action.TapKeys.Count > 0) node["tap_keys"] = Names(action.TapKeys.Select(k => k.Name));
        if (action.TapButtons.Count > 0) node["tap_buttons"] = Names(action.TapButtons.Select(ActionGrammar.ButtonName));
        if (action.Look is { } look) node["look"] = new JsonArray(look.Dx, look.Dy);
        if (action.Kind == ActionKind.Pointer)
        {
            node["pointer"] = action.Pointer.ToString().ToLowerInvariant();
            node["x"] = action.X;
            node["y"] = action.Y;
        }
        if (action.Text != null) node["text"] = action.Text;
        if (action.Note != null) node["note"] = action.Note;
        return node;
    }

    private static JsonArray Names(IEnumerable<string> names)
    {
        var array = new JsonArray();
        foreach (var name in names) array.Add(name);
        return array;
    }

    /// <summary>
    /// The body in pieces: text as sent, and each picture's base64 as a reference to its frame's file when the frames of all
    /// its pictures are known (<paramref name="shown"/>, in the body's order); else the body whole.
    /// </summary>
    private static JsonObject RequestNode(SentRequest sent, IReadOnlyList<FrameEntry>? shown)
    {
        var body = sent.Body.Span;
        var parts = new JsonArray();
        var at = 0;
        if (shown != null && shown.Count == sent.Images.Count)
        {
            for (var i = 0; i < shown.Count; i++)
            {
                var span = sent.Images[i];
                parts.Add(Encoding.UTF8.GetString(body[at..span.Offset]));
                parts.Add(new JsonObject { ["frame"] = FileOf(shown[i]) });
                at = span.Offset + span.Length;
            }
        }
        if (at < body.Length) parts.Add(Encoding.UTF8.GetString(body[at..]));
        return new JsonObject
        {
            ["method"] = sent.Method,
            ["path"] = "/" + sent.Path,
            ["parts"] = parts,
            ["bytes"] = body.Length,
            ["sha256"] = Convert.ToHexString(SHA256.HashData(body)).ToLowerInvariant()
        };
    }

    private JsonObject Head(string kind, DateTime utc, double tMs) => new()
    {
        ["kind"] = kind,
        ["ts"] = utc.ToString("o", CultureInfo.InvariantCulture),
        ["t_ms"] = Math.Round(tMs, 1)
    };

    private double Ms(long timestamp) => (timestamp - _start) * 1000.0 / _time.TimestampFrequency;

    private void Write(JsonObject record)
    {
        var line = record.ToJsonString(Options);
        lock (_lock)
        {
            if (_log == null) return;
            try
            {
                _log.WriteLine(line);
                _log.Flush();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Fail(ex);
            }
        }
    }

    private void Fail(Exception ex)
    {
        lock (_lock)
        {
            if (_log == null) return;
            Console.Error.WriteLine($"episode log stopped: {ex.Message}");
            try
            {
                _log.Dispose();
            }
            catch (Exception inner) when (inner is IOException or UnauthorizedAccessException)
            {
                // already broken
            }
            _log = null;
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            _log?.Dispose();
            _log = null;
        }
    }

    // ----- reading -----

    /// <summary>The records of the episode in <paramref name="folder"/>, in file order.</summary>
    public static List<JsonObject> Read(string folder)
    {
        var records = new List<JsonObject>();
        using var stream = new FileStream(Path.Combine(folder, FileName), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        while (reader.ReadLine() is { } line)
        {
            if (line.Length > 0) records.Add(JsonNode.Parse(line)!.AsObject());
        }
        return records;
    }

    /// <summary>The body a record's <c>request</c> stands for: its text parts as written and the base64 of each frame file it names.</summary>
    public static byte[] RebuildBody(string folder, JsonObject request)
    {
        using var body = new MemoryStream();
        foreach (var part in request["parts"]!.AsArray())
        {
            var bytes = part is JsonObject frame
                ? Encoding.ASCII.GetBytes(Convert.ToBase64String(File.ReadAllBytes(Path.Combine(folder, frame["frame"]!.GetValue<string>()))))
                : Encoding.UTF8.GetBytes(part!.GetValue<string>());
            body.Write(bytes);
        }
        return body.ToArray();
    }

    /// <summary>True when the rebuilt body has the length and the SHA-256 the record gives for the body that was sent.</summary>
    public static bool BodyMatches(string folder, JsonObject request)
    {
        var body = RebuildBody(folder, request);
        return body.Length == request["bytes"]!.GetValue<int>()
            && Convert.ToHexString(SHA256.HashData(body)).Equals(request["sha256"]!.GetValue<string>(), StringComparison.OrdinalIgnoreCase);
    }
}
