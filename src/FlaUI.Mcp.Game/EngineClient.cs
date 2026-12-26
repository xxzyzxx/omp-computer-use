using System.Buffers;
using System.Buffers.Text;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace PlaywrightWindows.Mcp.Game;

/// <summary>How an engine request failed; each has one outcome in the run (DESIGN.md, "The engine client").</summary>
public enum EngineFailure
{
    /// <summary>Connection refused or lost, or no answer at the socket.</summary>
    Unavailable,
    /// <summary>401/403: the key is missing or wrong.</summary>
    Unauthorized,
    /// <summary>404 session_not_found: unknown, expired, evicted, deleted, or the server restarted.</summary>
    SessionGone,
    /// <summary>404 session_model_gone: the session's model was unloaded or swapped out.</summary>
    ModelGone,
    /// <summary>409 session_busy: a turn is still running on the session.</summary>
    Busy,
    /// <summary>413 session_too_large.</summary>
    TooLarge,
    /// <summary>No first content token within the first-token timeout.</summary>
    FirstTokenTimeout,
    /// <summary>No finish event within the turn timeout.</summary>
    TurnTimeout,
    /// <summary>The event stream could not be read (bad JSON, ended before its finish event).</summary>
    Malformed,
    /// <summary>Any other 4xx: the request itself is wrong.</summary>
    Rejected,
    /// <summary>5xx.</summary>
    ServerError
}

/// <summary>A failed engine request. The message never carries the API key.</summary>
public sealed class EngineException : Exception
{
    public EngineException(EngineFailure failure, string message, int status = 0, string? code = null, Exception? inner = null)
        : base(message, inner)
    {
        Failure = failure;
        Status = status;
        Code = code;
    }

    public EngineFailure Failure { get; }
    public int Status { get; }
    public string? Code { get; }
}

/// <summary>A session's fixed part: its model, its one system message and the defaults every turn inherits.</summary>
public sealed record SessionSpec(string Model, string SystemPrompt, int MaxTokens, double Temperature);

public sealed record EngineSession(string Id, int Messages, string Model);

/// <summary>One turn: the frame (an encoded image) and an optional short text, with the turn's two timeouts.</summary>
public readonly record struct TurnRequest(ReadOnlyMemory<byte> Image, string MimeType, string? Text, int FirstTokenTimeoutMs, int TurnTimeoutMs);

/// <summary>Token counts of a turn as the engine reports them.</summary>
public readonly record struct TurnUsage(int PromptTokens, int CompletionTokens, int CachedTokens);

/// <summary>The engine's own timings of a turn (llama.cpp's <c>timings</c>), when present.</summary>
public readonly record struct TurnTimings(double PromptMs, double PredictedMs, int PromptN, int CacheN);

/// <summary>
/// What a turn produced: the action line (the text up to the first line end), the finish reason, usage, timings and the
/// session's message count after the turn, and the <see cref="TimeProvider"/> timestamps of request start, first content
/// token, action complete (the finish event, or the first line end when text follows it) and the end of the stream.
/// </summary>
public sealed record TurnResult(string Text, string? FinishReason, TurnUsage? Usage, TurnTimings? Timings, int? SessionMessages,
    long RequestStart, long FirstToken, long ActionComplete, long Finished);

/// <summary>
/// A request as it went to the engine, for the episode log, which keeps bodies exactly as sent: the method, the path (no
/// leading slash, as the client sends it), the body's bytes and where in them the base64 of the turn's image is
/// (<see cref="ImageLength"/> 0: no image). The body of a turn is the client's reused buffer, valid until its next turn.
/// </summary>
public readonly record struct SentRequest(string Method, string Path, ReadOnlyMemory<byte> Body, int ImageOffset, int ImageLength);

/// <summary>The engine as the run sees it; the scripted engine of the tests and the live one look the same through it.</summary>
public interface IEngine : IAsyncDisposable
{
    /// <summary>Connections opened so far: a healthy run opens one.</summary>
    int ConnectionsOpened { get; }

    /// <summary>The last request sent (also one that failed); read it before the next request.</summary>
    SentRequest LastSent { get; }

    /// <summary>The <see cref="TimeProvider"/> timestamp of the last request's start; 0 before the first.</summary>
    long LastRequestTimestamp { get; }

    /// <summary>The model the engine has loaded (<c>GET /v1/models</c>, the first model it lists).</summary>
    Task<string> ResolveModelAsync(CancellationToken cancel);

    Task<EngineSession> CreateSessionAsync(SessionSpec spec, CancellationToken cancel);

    Task<TurnResult> TurnAsync(string sessionId, TurnRequest turn, CancellationToken cancel);

    /// <summary>Keeps the first <paramref name="messages"/> messages; returns the count after.</summary>
    Task<int> TruncateAsync(string sessionId, int messages, CancellationToken cancel);

    /// <summary>The session's message count (<c>GET /v1/sessions/{id}</c>); also keeps the connection open.</summary>
    Task<int> GetSessionAsync(string sessionId, CancellationToken cancel);

    Task DeleteSessionAsync(string sessionId, CancellationToken cancel);
}

/// <summary>
/// The session API of the engine over one kept-open HTTP/1.1 connection (one <see cref="SocketsHttpHandler"/> connection per
/// server, no proxy, no <c>Expect: 100-continue</c>, Nagle off). Requests are sequential (the run makes them one at a time);
/// the request body is built in one reused buffer, the frame's base64 written straight into it, and the event stream is read
/// with one reused buffer. The API key is a default header of the client and nothing else.
/// </summary>
public sealed class SessionEngine : IEngine
{
    private static readonly MediaTypeHeaderValue Json = new("application/json");
    private static readonly byte[] DataPrefix = "data:"u8.ToArray();
    private static readonly byte[] Done = "[DONE]"u8.ToArray();

    private readonly HttpClient _http;
    private readonly TimeProvider _time;
    private readonly ArrayBufferWriter<byte> _body = new(64 * 1024);
    private readonly byte[] _read = new byte[16 * 1024];
    private byte[] _line = new byte[4 * 1024];
    private readonly StringBuilder _text = new(64);
    private int _connections;
    private long _lastRequest;
    private int _imageOffset, _imageLength;

    public SessionEngine(string baseUrl, string? apiKey, TimeProvider? time = null)
    {
        _time = time ?? TimeProvider.System;
        var handler = new SocketsHttpHandler
        {
            UseProxy = false,
            MaxConnectionsPerServer = 1,
            // The server closes a connection idle for 30 s; the run sends a keep-alive GET after 15 s without a request.
            PooledConnectionIdleTimeout = TimeSpan.FromSeconds(25),
            PooledConnectionLifetime = Timeout.InfiniteTimeSpan,
            AutomaticDecompression = DecompressionMethods.None,
            ConnectTimeout = TimeSpan.FromSeconds(15),
            Expect100ContinueTimeout = TimeSpan.Zero,
            ConnectCallback = ConnectAsync
        };
        _http = new HttpClient(handler)
        {
            BaseAddress = new Uri(baseUrl.TrimEnd('/') + "/"),
            Timeout = Timeout.InfiniteTimeSpan,
            DefaultRequestVersion = HttpVersion.Version11,
            DefaultVersionPolicy = HttpVersionPolicy.RequestVersionExact
        };
        _http.DefaultRequestHeaders.ExpectContinue = false;
        if (!string.IsNullOrEmpty(apiKey)) _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
    }

    public int ConnectionsOpened => Volatile.Read(ref _connections);

    public long LastRequestTimestamp => Volatile.Read(ref _lastRequest);

    public SentRequest LastSent { get; private set; }

    private async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken cancel)
    {
        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(context.DnsEndPoint, cancel);
            Interlocked.Increment(ref _connections);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    public async Task<string> ResolveModelAsync(CancellationToken cancel)
    {
        using var doc = await SendJsonAsync(HttpMethod.Get, "v1/models", null, cancel);
        if (doc.RootElement.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array)
        {
            foreach (var model in data.EnumerateArray())
            {
                if (model.TryGetProperty("id", out var id) && id.GetString() is { Length: > 0 } name) return name;
            }
        }
        throw new EngineException(EngineFailure.Unavailable, "the engine lists no model");
    }

    public async Task<EngineSession> CreateSessionAsync(SessionSpec spec, CancellationToken cancel)
    {
        // Thinking off (E3: reasoning_effort "none" is fixed at creation and keeps the reply to the action line); the stop at the
        // line end and the token cap are the session's defaults (E2), so a turn carries only its message.
        var body = JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, object>
        {
            ["model"] = spec.Model,
            ["messages"] = new[] { new Dictionary<string, string> { ["role"] = "system", ["content"] = spec.SystemPrompt } },
            ["reasoning_effort"] = "none",
            ["max_tokens"] = spec.MaxTokens,
            ["temperature"] = spec.Temperature,
            ["stop"] = new[] { "\n" }
        });
        using var doc = await SendJsonAsync(HttpMethod.Post, "v1/sessions", body, cancel);
        var root = doc.RootElement;
        var id = root.TryGetProperty("id", out var i) ? i.GetString() : null;
        if (string.IsNullOrEmpty(id)) throw new EngineException(EngineFailure.Malformed, "the session was created without an id");
        var messages = root.TryGetProperty("messages", out var m) && m.TryGetInt32(out var count) ? count : 1;
        var model = root.TryGetProperty("model", out var md) ? md.GetString() ?? spec.Model : spec.Model;
        return new EngineSession(id, messages, model);
    }

    public async Task<int> TruncateAsync(string sessionId, int messages, CancellationToken cancel)
    {
        var body = JsonSerializer.SerializeToUtf8Bytes(new { messages });
        using var doc = await SendJsonAsync(HttpMethod.Post, $"v1/sessions/{Uri.EscapeDataString(sessionId)}/truncate", body, cancel);
        return doc.RootElement.TryGetProperty("messages", out var m) && m.TryGetInt32(out var count) ? count : messages;
    }

    public async Task<int> GetSessionAsync(string sessionId, CancellationToken cancel)
    {
        using var doc = await SendJsonAsync(HttpMethod.Get, $"v1/sessions/{Uri.EscapeDataString(sessionId)}", null, cancel);
        return doc.RootElement.TryGetProperty("messages", out var m) && m.TryGetInt32(out var count) ? count : -1;
    }

    public async Task DeleteSessionAsync(string sessionId, CancellationToken cancel)
    {
        using var _ = await SendJsonAsync(HttpMethod.Delete, $"v1/sessions/{Uri.EscapeDataString(sessionId)}", null, cancel);
    }

    /// <summary>
    /// One turn, streamed: the body is written into the reused buffer, the events are read as they arrive (heartbeat events
    /// without content are skipped, E1), the action line is complete at the finish event, and the stream is read to its end so
    /// the connection is clean for the next request. The first-token and turn timeouts run on the client's clock; when one
    /// fires the request is abandoned (its connection with it) and the turn appends nothing on the server.
    /// </summary>
    public async Task<TurnResult> TurnAsync(string sessionId, TurnRequest turn, CancellationToken cancel)
    {
        WriteTurnBody(turn);
        var path = $"v1/sessions/{Uri.EscapeDataString(sessionId)}/turns";
        LastSent = new SentRequest("POST", path, _body.WrittenMemory, _imageOffset, _imageLength);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        using var deadline = _time.CreateTimer(static state => ((CancellationTokenSource)state!).Cancel(), cts,
            TimeSpan.FromMilliseconds(turn.FirstTokenTimeoutMs), Timeout.InfiniteTimeSpan);
        var start = _time.GetTimestamp();
        Volatile.Write(ref _lastRequest, start);
        var state = new StreamState();
        _text.Clear();
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, path)
            {
                Content = new ReadOnlyMemoryContent(_body.WrittenMemory)
            };
            request.Content.Headers.ContentType = Json;
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token);
            if (response.StatusCode != HttpStatusCode.OK) throw await FailureAsync(response, cts.Token);
            await using var stream = await response.Content.ReadAsStreamAsync(cts.Token);
            while (true)
            {
                var read = await stream.ReadAsync(_read, cts.Token);
                if (read == 0) break;
                var hadFirst = state.FirstToken != 0;
                Feed(read, state);
                if (!hadFirst && state.FirstToken != 0 && state.Phase == 0)
                {
                    state.Phase = 1;
                    var left = turn.TurnTimeoutMs - _time.GetElapsedTime(start).TotalMilliseconds;
                    deadline.Change(TimeSpan.FromMilliseconds(Math.Max(1, left)), Timeout.InfiniteTimeSpan);
                }
                // After [DONE] the loop goes on reading to the zero chunk, so the connection goes back to the pool clean.
            }
            state.Phase = 2;
            if (state.Finish == null) throw new EngineException(EngineFailure.Malformed, "the event stream ended before its finish event");
            var end = _time.GetTimestamp();
            return new TurnResult(_text.ToString(), state.Finish, state.Usage, state.Timings, state.Messages, start, state.FirstToken,
                state.Complete == 0 ? end : state.Complete, end);
        }
        catch (OperationCanceledException) when (!cancel.IsCancellationRequested && state.Phase < 2)
        {
            throw state.Phase == 0
                ? new EngineException(EngineFailure.FirstTokenTimeout, $"no first token within {turn.FirstTokenTimeoutMs} ms")
                : new EngineException(EngineFailure.TurnTimeout, $"no finish within {turn.TurnTimeoutMs} ms");
        }
        catch (JsonException ex)
        {
            throw new EngineException(EngineFailure.Malformed, $"an event could not be read ({ex.Message})", inner: ex);
        }
        catch (HttpRequestException ex)
        {
            throw Unavailable(ex);
        }
        catch (IOException ex)
        {
            throw Unavailable(ex);
        }
    }

    /// <summary>What a turn's event stream has said so far.</summary>
    private sealed class StreamState
    {
        public int Phase; // 0: waiting for the first token, 1: for the finish, 2: done
        public int LineLength;
        public bool Ended, LineDone;
        public long FirstToken, Complete;
        public string? Finish;
        public TurnUsage? Usage;
        public TurnTimings? Timings;
        public int? Messages;
    }

    /// <summary>Splits the bytes just read into lines (a line may span reads) and reads every <c>data:</c> event in them.</summary>
    private void Feed(int count, StreamState state)
    {
        var span = _read.AsSpan(0, count);
        while (span.Length > 0)
        {
            var nl = span.IndexOf((byte)'\n');
            var part = nl < 0 ? span : span[..nl];
            if (state.LineLength + part.Length > _line.Length) Array.Resize(ref _line, Math.Max(_line.Length * 2, state.LineLength + part.Length));
            part.CopyTo(_line.AsSpan(state.LineLength));
            state.LineLength += part.Length;
            if (nl < 0) return;
            span = span[(nl + 1)..];
            var line = _line.AsSpan(0, state.LineLength).TrimEnd((byte)'\r');
            state.LineLength = 0;
            if (state.Ended || !line.StartsWith(DataPrefix)) continue;
            var payload = line[DataPrefix.Length..].TrimStart((byte)' ');
            if (payload.SequenceEqual(Done))
            {
                state.Ended = true;
                continue;
            }
            ReadEvent(payload, ref state.FirstToken, ref state.Complete, ref state.LineDone, ref state.Finish, ref state.Usage, ref state.Timings, ref state.Messages);
        }
    }

    private void ReadEvent(ReadOnlySpan<byte> payload, ref long firstToken, ref long complete, ref bool lineDone, ref string? finish,
        ref TurnUsage? usage, ref TurnTimings? timings, ref int? messages)
    {
        var reader = new Utf8JsonReader(payload);
        using var doc = JsonDocument.ParseValue(ref reader);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object) throw new EngineException(EngineFailure.Malformed, "an event is not a JSON object");
        if (root.TryGetProperty("error", out var error))
        {
            var message = error.ValueKind == JsonValueKind.Object && error.TryGetProperty("message", out var m) ? m.GetString() : error.ToString();
            throw new EngineException(EngineFailure.ServerError, $"the engine reported an error in the stream: {message}");
        }
        if (root.TryGetProperty("choices", out var choices) && choices.ValueKind == JsonValueKind.Array && choices.GetArrayLength() > 0)
        {
            var choice = choices[0];
            if (choice.TryGetProperty("delta", out var delta) && delta.ValueKind == JsonValueKind.Object
                && delta.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.String)
            {
                var piece = content.GetString();
                if (!string.IsNullOrEmpty(piece))
                {
                    if (firstToken == 0) firstToken = _time.GetTimestamp();
                    if (!lineDone)
                    {
                        var nl = piece.IndexOf('\n');
                        if (nl >= 0 && (_text.Length > 0 || nl > 0))
                        {
                            _text.Append(piece, 0, nl);
                            lineDone = true;
                            complete = _time.GetTimestamp();
                        }
                        else if (nl < 0)
                        {
                            _text.Append(piece);
                        }
                        else
                        {
                            _text.Append(piece.TrimStart('\n'));
                        }
                    }
                }
            }
            if (choice.TryGetProperty("finish_reason", out var reason) && reason.ValueKind == JsonValueKind.String)
            {
                finish = reason.GetString();
                if (complete == 0) complete = _time.GetTimestamp();
            }
        }
        if (root.TryGetProperty("usage", out var u) && u.ValueKind == JsonValueKind.Object)
        {
            var cached = u.TryGetProperty("prompt_tokens_details", out var details) && details.ValueKind == JsonValueKind.Object
                && details.TryGetProperty("cached_tokens", out var c) && c.TryGetInt32(out var cachedCount) ? cachedCount : 0;
            usage = new TurnUsage(Int(u, "prompt_tokens"), Int(u, "completion_tokens"), cached);
        }
        if (root.TryGetProperty("timings", out var t) && t.ValueKind == JsonValueKind.Object)
        {
            timings = new TurnTimings(Double(t, "prompt_ms"), Double(t, "predicted_ms"), Int(t, "prompt_n"), Int(t, "cache_n"));
        }
        if (root.TryGetProperty("session", out var s) && s.ValueKind == JsonValueKind.Object && s.TryGetProperty("messages", out var count)
            && count.TryGetInt32(out var n))
        {
            messages = n;
        }
    }

    private static int Int(JsonElement obj, string name) => obj.TryGetProperty(name, out var v) && v.TryGetInt32(out var i) ? i : 0;

    private static double Double(JsonElement obj, string name) => obj.TryGetProperty(name, out var v) && v.TryGetDouble(out var d) ? d : 0;

    /// <summary>
    /// <c>{"messages":[{"role":"user","content":[{"type":"image_url","image_url":{"url":"data:…;base64,…"}}(,{"type":"text",…})]}],"stream":true}</c>
    /// written into the reused buffer; base64 needs no JSON escaping, so it goes in as encoded.
    /// </summary>
    private void WriteTurnBody(TurnRequest turn)
    {
        _body.ResetWrittenCount();
        (_imageOffset, _imageLength) = (0, 0);
        Append("{\"messages\":[{\"role\":\"user\",\"content\":["u8);
        var image = turn.Image.Span;
        if (!image.IsEmpty)
        {
            Append("{\"type\":\"image_url\",\"image_url\":{\"url\":\"data:"u8);
            Append(Encoding.ASCII.GetBytes(turn.MimeType));
            Append(";base64,"u8);
            var span = _body.GetSpan(Base64.GetMaxEncodedToUtf8Length(image.Length));
            Base64.EncodeToUtf8(image, span, out _, out var written);
            (_imageOffset, _imageLength) = (_body.WrittenCount, written);
            _body.Advance(written);
            Append("\"}}"u8);
        }
        if (!string.IsNullOrEmpty(turn.Text))
        {
            if (!image.IsEmpty) Append(","u8);
            Append("{\"type\":\"text\",\"text\":\""u8);
            Append(JsonEncodedText.Encode(turn.Text, JavaScriptEncoder.UnsafeRelaxedJsonEscaping).EncodedUtf8Bytes);
            Append("\"}"u8);
        }
        Append("]}],\"stream\":true}"u8);
    }

    private void Append(ReadOnlySpan<byte> bytes) => _body.Write(bytes);

    private async Task<JsonDocument> SendJsonAsync(HttpMethod method, string path, byte[]? body, CancellationToken cancel)
    {
        Volatile.Write(ref _lastRequest, _time.GetTimestamp());
        LastSent = new SentRequest(method.Method, path, body, 0, 0);
        try
        {
            using var request = new HttpRequestMessage(method, path);
            if (body != null)
            {
                request.Content = new ByteArrayContent(body);
                request.Content.Headers.ContentType = Json;
            }
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseContentRead, cancel);
            if (!response.IsSuccessStatusCode) throw await FailureAsync(response, cancel);
            var bytes = await response.Content.ReadAsByteArrayAsync(cancel);
            return bytes.Length == 0 ? JsonDocument.Parse("{}") : JsonDocument.Parse(bytes);
        }
        catch (JsonException ex)
        {
            throw new EngineException(EngineFailure.Malformed, $"the engine's answer to {method} {path} is not JSON ({ex.Message})", inner: ex);
        }
        catch (HttpRequestException ex)
        {
            throw Unavailable(ex);
        }
        catch (IOException ex)
        {
            throw Unavailable(ex);
        }
    }

    private static EngineException Unavailable(Exception ex) => new(EngineFailure.Unavailable, $"the engine is unreachable ({ex.GetBaseException().Message})", inner: ex);

    /// <summary>The failure an error status and its body (<c>{"error": {"message", "type", "code"}}</c>) stand for.</summary>
    private static async Task<EngineException> FailureAsync(HttpResponseMessage response, CancellationToken cancel)
    {
        string? code = null, message = null;
        try
        {
            var bytes = await response.Content.ReadAsByteArrayAsync(cancel);
            using var doc = JsonDocument.Parse(bytes);
            if (doc.RootElement.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object)
            {
                code = error.TryGetProperty("code", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() : null;
                message = error.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() : null;
            }
        }
        catch (Exception ex) when (ex is JsonException or IOException or HttpRequestException)
        {
            // An error without a readable body: the status decides.
        }
        var status = (int)response.StatusCode;
        var text = $"HTTP {status}{(code != null ? " " + code : "")}{(message != null ? ": " + message : "")}";
        return Classify(status, code, text);
    }

    /// <summary>Status and error code to failure (pure; unit-tested).</summary>
    public static EngineException Classify(int status, string? code, string message)
    {
        var failure = status switch
        {
            401 or 403 => EngineFailure.Unauthorized,
            404 when code == "session_model_gone" => EngineFailure.ModelGone,
            404 => EngineFailure.SessionGone,
            409 => EngineFailure.Busy,
            413 => EngineFailure.TooLarge,
            >= 500 => EngineFailure.ServerError,
            _ => EngineFailure.Rejected
        };
        return new EngineException(failure, message, status, code);
    }

    public ValueTask DisposeAsync()
    {
        _http.Dispose();
        return ValueTask.CompletedTask;
    }
}
