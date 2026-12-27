using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace FlaUI.Mcp.Game.Tests;

/// <summary>
/// What the scripted engine knows about a turn when it asks the script for the reply. <see cref="HasImage"/>,
/// <see cref="Text"/> and <see cref="Images"/> are of the turn's own (last) message; <see cref="Messages"/> counts the
/// messages the request carries (more than one when a tier sends earlier exchanges again) and <see cref="AllImages"/> the
/// pictures in all of them. <see cref="Schema"/> is the name of the session's response format (<c>world_state</c>,
/// <c>orientation</c>; null for the policy session, which has none), and <see cref="SessionTurn"/> numbers the turns of that
/// session from 1.
/// </summary>
public sealed record ScriptedTurn(int Index, string Session, bool HasImage, string? Text, int ImageBytes, int Connection, string? Schema = null, int Images = 0,
    int Messages = 1, int SessionTurn = 0, int AllImages = 0);

/// <summary>
/// A scripted reply. <see cref="Status"/> other than 200 answers an error body with <see cref="Code"/>;
/// <see cref="DelayMs"/> waits before the first content event; <see cref="Stall"/> sends the response head and then
/// nothing; <see cref="Drop"/> closes the connection without an answer; <see cref="Finish"/> is the finish reason
/// (<c>length</c>: the reply was cut off at the token cap).
/// </summary>
public sealed record ScriptedReply(string Text = "wait", int Status = 200, string? Code = null, int DelayMs = 0, bool Stall = false, bool Drop = false,
    int PromptTokens = -1, string Finish = "stop");

/// <summary>One request as the scripted engine saw it; <see cref="BodySha256"/> is the lower-case hex SHA-256 of its body.</summary>
public sealed record ScriptedRequest(string Method, string Path, int Connection, int BodyBytes, DateTime At, string BodySha256 = "");

/// <summary>
/// A stand-in for the engine in the tests: the session routes over HTTP/1.1 as the real server speaks them where a client
/// can tell (keep-alive on the session routes, <c>Connection: close</c> on <c>/v1/models</c>, one chunk per event with
/// heartbeat events before the content, usage, timings and the session's message count in the finish event, the error
/// bodies and codes of the real server, an idle close). Every turn is answered by <see cref="OnTurn"/>; every request, its
/// connection and its time are recorded. <c>GET /v1/status</c> answers what the real server's does where the load governor
/// reads it: the requests in the slots (this engine's turns in flight, as the real one counts every request it serves,
/// plus <see cref="OthersRunning"/>) and the requests that wait (<see cref="OthersQueued"/>), and closes the connection.
/// </summary>
public sealed class ScriptedEngine : IDisposable
{
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _stop = new();
    private readonly ConcurrentDictionary<string, int> _sessions = new();
    private readonly ConcurrentDictionary<string, (string? Schema, int Turns)> _kinds = new();
    private readonly ConcurrentQueue<(string Id, JsonObject Body)> _creations = new();
    private readonly ConcurrentQueue<ScriptedRequest> _requests = new();
    private readonly ConcurrentBag<TcpClient> _clients = new();
    private int _connections, _turns, _created, _turnsInFlight, _statusPolls;

    public ScriptedEngine(string? key = null)
    {
        Key = key;
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        Url = $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}";
        _ = AcceptAsync();
    }

    public string Url { get; }
    public string? Key { get; }

    /// <summary>The reply to each turn; the default answers <c>wait</c>.</summary>
    public Func<ScriptedTurn, ScriptedReply> OnTurn { get; set; } = _ => new ScriptedReply();

    /// <summary>Prompt tokens reported per message of the session (so a budget can be reached quickly).</summary>
    public int TokensPerMessage { get; set; } = 60;

    /// <summary>The server closes a connection idle for this long; 0 = never.</summary>
    public int IdleCloseMs { get; set; }

    /// <summary>Requests of other clients the status says are in the engine's slots, and waiting for one.</summary>
    public volatile int OthersRunning, OthersQueued;

    /// <summary>The HTTP status of <c>GET /v1/status</c>: 200 with the load, or an error (404: an engine without the route).</summary>
    public volatile int StatusAnswer = 200;

    /// <summary>The status as the body names it: true (the real server's <c>concurrency</c> object), or false for a body without any load.</summary>
    public volatile bool StatusNamesLoad = true;

    public int StatusPolls => Volatile.Read(ref _statusPolls);

    public int Connections => Volatile.Read(ref _connections);
    public int Turns => Volatile.Read(ref _turns);
    public int SessionsCreated => Volatile.Read(ref _created);
    public IReadOnlyList<ScriptedRequest> Requests => _requests.ToArray();
    public IReadOnlyCollection<string> OpenSessions => _sessions.Keys.ToArray();

    /// <summary>Every session created, in order, with the body that created it.</summary>
    public IReadOnlyList<(string Id, JsonObject Body)> Created => _creations.ToArray();

    /// <summary>The sessions created with that response format's name (null: the policy sessions).</summary>
    public IReadOnlyList<string> SessionsOf(string? schema) => _creations.Where(c => SchemaOf(c.Body) == schema).Select(c => c.Id).ToArray();

    private static string? SchemaOf(JsonObject body) => body["response_format"]?["json_schema"]?["name"]?.GetValue<string>();

    public int Count(string method, string pathEnd) => _requests.Count(r => r.Method == method && r.Path.EndsWith(pathEnd, StringComparison.Ordinal));

    /// <summary>Forgets every session, as a restarted server does.</summary>
    public void ForgetSessions() => _sessions.Clear();

    private async Task AcceptAsync()
    {
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                var client = await _listener.AcceptTcpClientAsync(_stop.Token);
                client.NoDelay = true;
                _clients.Add(client);
                var id = Interlocked.Increment(ref _connections);
                _ = ServeAsync(client, id);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException)
        {
            // stopped
        }
    }

    private async Task ServeAsync(TcpClient client, int connection)
    {
        try
        {
            using var _ = client;
            var stream = client.GetStream();
            var buffer = new byte[64 * 1024];
            var have = 0;
            while (!_stop.IsCancellationRequested)
            {
                // Head.
                int headEnd;
                while ((headEnd = IndexOf(buffer, have, "\r\n\r\n"u8)) < 0)
                {
                    if (have == buffer.Length) Array.Resize(ref buffer, buffer.Length * 2);
                    using var idle = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
                    if (IdleCloseMs > 0) idle.CancelAfter(IdleCloseMs);
                    int read;
                    try
                    {
                        read = await stream.ReadAsync(buffer.AsMemory(have), idle.Token);
                    }
                    catch (OperationCanceledException)
                    {
                        return; // idle close (or stop)
                    }
                    if (read == 0) return;
                    have += read;
                }
                var head = Encoding.ASCII.GetString(buffer, 0, headEnd).Split("\r\n");
                var first = head[0].Split(' ');
                var method = first[0];
                var path = first.Length > 1 ? first[1] : "/";
                var length = 0;
                string? auth = null;
                foreach (var line in head.Skip(1))
                {
                    var colon = line.IndexOf(':');
                    if (colon < 0) continue;
                    var name = line[..colon].Trim();
                    var value = line[(colon + 1)..].Trim();
                    if (name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase)) length = int.Parse(value);
                    if (name.Equals("Authorization", StringComparison.OrdinalIgnoreCase)) auth = value;
                }
                var bodyStart = headEnd + 4;
                var total = bodyStart + length;
                if (buffer.Length < total) Array.Resize(ref buffer, total);
                while (have < total)
                {
                    var read = await stream.ReadAsync(buffer.AsMemory(have), _stop.Token);
                    if (read == 0) return;
                    have += read;
                }
                var body = buffer.AsSpan(bodyStart, length).ToArray();
                Buffer.BlockCopy(buffer, total, buffer, 0, have - total);
                have -= total;
                _requests.Enqueue(new ScriptedRequest(method, path, connection, length, DateTime.UtcNow,
                    Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(body)).ToLowerInvariant()));

                if (!await AnswerAsync(stream, method, path, auth, body, connection)) return;
            }
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException or OperationCanceledException)
        {
            // the client went away
        }
    }

    /// <summary>Answers one request; false closes the connection.</summary>
    private async Task<bool> AnswerAsync(NetworkStream stream, string method, string path, string? auth, byte[] body, int connection)
    {
        if (Key != null && auth != "Bearer " + Key)
        {
            await JsonAsync(stream, 401, """{"error": {"type": "authentication_error", "message": "missing or wrong API key"}}""", true);
            return true;
        }
        if (method == "GET" && path == "/v1/models")
        {
            await JsonAsync(stream, 200, """{"object": "list", "data": [{"id": "scripted-model", "object": "model"}]}""", false);
            return false; // every route but the session routes closes its connection
        }
        if (method == "GET" && path == "/v1/status")
        {
            Interlocked.Increment(ref _statusPolls);
            if (StatusAnswer != 200)
            {
                await JsonAsync(stream, StatusAnswer, Error("no status here", null), false);
                return false;
            }
            var running = Volatile.Read(ref _turnsInFlight) + OthersRunning;
            var status = new JsonObject { ["service"] = "basalt", ["model"] = "scripted-model", ["loaded"] = true };
            if (StatusNamesLoad)
            {
                status["concurrency"] = new JsonObject { ["serving"] = 4, ["requested"] = 4, ["running"] = running, ["queued"] = (int)OthersQueued, ["preempted"] = 0, ["preemptions"] = 0 };
                status["activity"] = new JsonObject { ["requests"] = Turns, ["in_flight"] = running + OthersQueued };
            }
            await JsonAsync(stream, 200, status.ToJsonString(), false);
            return false; // the real server answers this route and closes
        }
        if (method == "POST" && path == "/v1/sessions")
        {
            var request = JsonNode.Parse(body)!.AsObject();
            var id = "sess_" + Guid.NewGuid().ToString("N")[..24];
            var count = request["messages"] is JsonArray messages ? messages.Count : 0;
            _sessions[id] = count;
            _kinds[id] = (SchemaOf(request), 0);
            _creations.Enqueue((id, request));
            Interlocked.Increment(ref _created);
            await JsonAsync(stream, 200, JsonSerializer.Serialize(new { id, @object = "session", created = 0, model = request["model"]?.GetValue<string>() ?? "scripted-model", messages = count }), true);
            return true;
        }
        const string prefix = "/v1/sessions/";
        if (!path.StartsWith(prefix, StringComparison.Ordinal))
        {
            await JsonAsync(stream, 404, """{"error": {"type": "invalid_request_error", "message": "no such route"}}""", false);
            return false;
        }
        var rest = path[prefix.Length..].Split('/');
        var session = rest[0];
        var verb = rest.Length > 1 ? rest[1] : "";
        if (!_sessions.TryGetValue(session, out var stored))
        {
            await JsonAsync(stream, 404, Error($"no session {session}: it expired, was deleted or the server restarted; create a new one and send the conversation again", "session_not_found"), true);
            return true;
        }
        switch (method, verb)
        {
            case ("GET", ""):
                await JsonAsync(stream, 200, JsonSerializer.Serialize(new { id = session, model = "scripted-model", messages = stored, pictures = 0, bytes = 0, running = false }), true);
                return true;
            case ("DELETE", ""):
                _sessions.TryRemove(session, out _);
                await JsonAsync(stream, 200, JsonSerializer.Serialize(new { id = session, deleted = true }), true);
                return true;
            case ("POST", "truncate"):
                var keep = JsonNode.Parse(body)!["messages"]!.GetValue<int>();
                if (keep < 0 || keep > stored)
                {
                    await JsonAsync(stream, 400, Error($"messages: a whole number from 0 to {stored}, the messages to keep", null), true);
                    return true;
                }
                _sessions[session] = keep;
                await JsonAsync(stream, 200, JsonSerializer.Serialize(new { id = session, messages = keep }), true);
                return true;
            case ("POST", "turns"):
                return await TurnAsync(stream, session, stored, body, connection);
            default:
                await JsonAsync(stream, 404, """{"error": {"type": "invalid_request_error", "message": "no such route"}}""", true);
                return true;
        }
    }

    private async Task<bool> TurnAsync(NetworkStream stream, string session, int stored, byte[] body, int connection)
    {
        // A turn is in the engine's slots from here to its last byte, as the status counts it.
        Interlocked.Increment(ref _turnsInFlight);
        try
        {
            return await AnswerTurnAsync(stream, session, stored, body, connection);
        }
        finally
        {
            Interlocked.Decrement(ref _turnsInFlight);
        }
    }

    private async Task<bool> AnswerTurnAsync(NetworkStream stream, string session, int stored, byte[] body, int connection)
    {
        var request = JsonNode.Parse(body)!;
        string? text = null;
        var hasImage = false;
        var imageBytes = 0;
        var images = 0;
        var sent = request["messages"] as JsonArray;
        var count = sent?.Count ?? 0;
        // The turn's own message is the last one; a tier may send earlier exchanges ahead of it.
        if (count > 0 && sent![count - 1]?["content"] is JsonArray parts)
        {
            foreach (var part in parts)
            {
                if (part?["type"]?.GetValue<string>() == "text") text = part["text"]?.GetValue<string>();
                if (part?["type"]?.GetValue<string>() == "image_url")
                {
                    hasImage = true;
                    images++;
                    imageBytes = part["image_url"]?["url"]?.GetValue<string>().Length ?? 0;
                }
            }
        }
        var allImages = 0;
        foreach (var message in sent ?? new JsonArray())
        {
            if (message?["content"] is JsonArray content) allImages += content.Count(part => part?["type"]?.GetValue<string>() == "image_url");
        }
        var index = Interlocked.Increment(ref _turns);
        var kind = _kinds.AddOrUpdate(session, (null, 1), (_, was) => (was.Schema, was.Turns + 1));
        var reply = OnTurn(new ScriptedTurn(index, session, hasImage, text, imageBytes, connection, kind.Schema, images, count, kind.Turns, allImages));
        if (reply.Drop) return false;
        if (reply.Status != 200)
        {
            await JsonAsync(stream, reply.Status, Error("scripted failure", reply.Code), true);
            return true;
        }
        await WriteAsync(stream, "HTTP/1.1 200 OK\r\nServer: Scripted\r\nContent-Type: text/event-stream\r\nCache-Control: no-cache\r\nTransfer-Encoding: chunked\r\n\r\n");
        if (reply.Stall)
        {
            try
            {
                await Task.Delay(Timeout.Infinite, _stop.Token);
            }
            catch (OperationCanceledException)
            {
            }
            return false;
        }
        await EventAsync(stream, """{"id": "chatcmpl-s", "object": "chat.completion.chunk", "choices": [{"index": 0, "delta": {"role": "assistant", "content": ""}, "finish_reason": null}]}""");
        await EventAsync(stream, """{"id": "chatcmpl-s", "object": "chat.completion.chunk", "choices": [{"index": 0, "delta": {}, "finish_reason": null}]}""");
        if (reply.DelayMs > 0) await Task.Delay(reply.DelayMs, _stop.Token);
        var words = reply.Text.Split(' ');
        for (var i = 0; i < words.Length; i++)
        {
            var piece = (i == 0 ? "" : " ") + words[i];
            await EventAsync(stream, JsonSerializer.Serialize(new { id = "chatcmpl-s", choices = new[] { new { index = 0, delta = new { content = piece }, finish_reason = (string?)null } } }));
        }
        var after = stored + Math.Max(1, count) + 1;
        if (!_sessions.TryUpdate(session, after, stored)) after = stored; // forgotten or truncated meanwhile
        var prompt = reply.PromptTokens >= 0 ? reply.PromptTokens : (stored + Math.Max(1, count)) * TokensPerMessage;
        var cached = Math.Max(0, prompt - TokensPerMessage);
        await EventAsync(stream, "{\"id\": \"chatcmpl-s\", \"choices\": [{\"index\": 0, \"delta\": {}, \"finish_reason\": \"" + reply.Finish + "\"}], "
            + $"\"usage\": {{\"prompt_tokens\": {prompt}, \"completion_tokens\": {words.Length + 1}, \"total_tokens\": {prompt + words.Length + 1}, \"prompt_tokens_details\": {{\"cached_tokens\": {cached}}}}}, "
            + $"\"timings\": {{\"cache_n\": {cached}, \"prompt_n\": {prompt - cached}, \"prompt_ms\": 1.0, \"predicted_ms\": 1.0}}, "
            + $"\"session\": {{\"id\": \"{session}\", \"messages\": {after}}}}}");
        await WriteAsync(stream, "e\r\ndata: [DONE]\n\n\r\n0\r\n\r\n");
        return true;
    }

    private static string Error(string message, string? code)
        => JsonSerializer.Serialize(new { error = new { message, type = "invalid_request_error", param = (string?)null, code } });

    private static Task EventAsync(NetworkStream stream, string json)
    {
        var payload = Encoding.UTF8.GetBytes("data: " + json + "\n\n");
        var head = Encoding.ASCII.GetBytes(payload.Length.ToString("x") + "\r\n");
        var chunk = new byte[head.Length + payload.Length + 2];
        head.CopyTo(chunk, 0);
        payload.CopyTo(chunk, head.Length);
        chunk[^2] = (byte)'\r';
        chunk[^1] = (byte)'\n';
        return stream.WriteAsync(chunk).AsTask();
    }

    private static Task JsonAsync(NetworkStream stream, int status, string json, bool keepOpen)
    {
        var body = Encoding.UTF8.GetBytes(json);
        var reason = status switch { 200 => "OK", 400 => "Bad Request", 401 => "Unauthorized", 404 => "Not Found", 409 => "Conflict", 413 => "Content Too Large", _ => "Error" };
        var head = $"HTTP/1.1 {status} {reason}\r\nServer: Scripted\r\nContent-Type: application/json\r\nContent-Length: {body.Length}\r\n{(keepOpen ? "" : "Connection: close\r\n")}\r\n";
        var bytes = Encoding.ASCII.GetBytes(head).Concat(body).ToArray();
        return stream.WriteAsync(bytes).AsTask();
    }

    private static Task WriteAsync(NetworkStream stream, string text) => stream.WriteAsync(Encoding.ASCII.GetBytes(text)).AsTask();

    private static int IndexOf(byte[] buffer, int length, ReadOnlySpan<byte> pattern) => buffer.AsSpan(0, length).IndexOf(pattern);

    public void Dispose()
    {
        _stop.Cancel();
        _listener.Stop();
        foreach (var client in _clients)
        {
            try { client.Dispose(); } catch (Exception) { /* already closed */ }
        }
    }
}
