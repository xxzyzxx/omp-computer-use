using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace PlaywrightWindows.Mcp.Game;

/// <summary>What the engine said it is doing when it was asked: the requests it serves and the requests that wait for a slot.</summary>
public readonly record struct EngineLoad(int Running, int Queued);

/// <summary>The engine's status as the load governor reads it; the tests script it.</summary>
public interface IEngineStatus : IAsyncDisposable
{
    /// <summary>What the engine serves now. Throws <see cref="EngineException"/> when it cannot be read.</summary>
    Task<EngineLoad> LoadAsync(CancellationToken cancel);
}

/// <summary>
/// <c>GET /v1/status</c> of the engine on a client of its own (never one of the sessions' connections: a poll must not wait
/// behind a turn), with the run's engine URL and API key. The engine answers this route and closes the connection, so every
/// poll opens one; at one poll in ten seconds that is nothing. It reads; it never posts.
/// </summary>
public sealed class EngineStatusClient : IEngineStatus
{
    /// <summary>A poll that is not answered within this long counts as failed: the status is asked for, not waited for.</summary>
    public const int TimeoutMs = 3000;

    private readonly HttpClient _http;

    public EngineStatusClient(string baseUrl, string? apiKey)
    {
        var handler = new SocketsHttpHandler
        {
            UseProxy = false,
            MaxConnectionsPerServer = 1,
            AutomaticDecompression = DecompressionMethods.None,
            ConnectTimeout = TimeSpan.FromMilliseconds(TimeoutMs)
        };
        _http = new HttpClient(handler) { BaseAddress = new Uri(baseUrl.TrimEnd('/') + "/"), Timeout = Timeout.InfiniteTimeSpan };
        if (!string.IsNullOrEmpty(apiKey)) _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
    }

    public async Task<EngineLoad> LoadAsync(CancellationToken cancel)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        cts.CancelAfter(TimeoutMs);
        try
        {
            using var response = await _http.GetAsync("v1/status", HttpCompletionOption.ResponseContentRead, cts.Token);
            var status = (int)response.StatusCode;
            if (!response.IsSuccessStatusCode)
            {
                var failure = status is 401 or 403 ? EngineFailure.Unauthorized : status >= 500 ? EngineFailure.ServerError : EngineFailure.Rejected;
                throw new EngineException(failure, $"HTTP {status} on GET v1/status", status);
            }
            return Parse(await response.Content.ReadAsByteArrayAsync(cts.Token));
        }
        catch (OperationCanceledException) when (!cancel.IsCancellationRequested)
        {
            throw new EngineException(EngineFailure.Unavailable, $"no status within {TimeoutMs} ms");
        }
        catch (JsonException ex)
        {
            throw new EngineException(EngineFailure.Malformed, $"the engine's status is not JSON ({ex.Message})", inner: ex);
        }
        catch (HttpRequestException ex)
        {
            throw new EngineException(EngineFailure.Unavailable, $"the engine is unreachable ({ex.GetBaseException().Message})", inner: ex);
        }
        catch (IOException ex)
        {
            throw new EngineException(EngineFailure.Unavailable, $"the engine is unreachable ({ex.GetBaseException().Message})", inner: ex);
        }
    }

    /// <summary>
    /// The load in a status body: <c>concurrency.running</c> and <c>concurrency.queued</c> (the requests in the engine's
    /// slots and the requests waiting for one); from an engine that has no such object, <c>activity.in_flight</c> as the
    /// running count. A body with neither is not a status this governor can read.
    /// </summary>
    public static EngineLoad Parse(ReadOnlyMemory<byte> body)
    {
        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        if (root.ValueKind == JsonValueKind.Object)
        {
            if (root.TryGetProperty("concurrency", out var concurrency) && concurrency.ValueKind == JsonValueKind.Object && Count(concurrency, "running") is { } running)
            {
                return new EngineLoad(running, Count(concurrency, "queued") ?? 0);
            }
            if (root.TryGetProperty("activity", out var activity) && activity.ValueKind == JsonValueKind.Object && Count(activity, "in_flight") is { } inFlight)
            {
                return new EngineLoad(inFlight, 0);
            }
        }
        throw new EngineException(EngineFailure.Malformed, "the engine's status names no running requests");
    }

    private static int? Count(JsonElement parent, string name)
        => parent.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var count) ? Math.Max(0, count) : null;

    public ValueTask DisposeAsync()
    {
        _http.Dispose();
        return ValueTask.CompletedTask;
    }
}

/// <summary>
/// The engine load governor: the run shares its engine with whoever else uses it, and backs off while they do. Every
/// <c>pollMs</c> (ten seconds) it reads what the engine serves (<see cref="IEngineStatus"/>) and takes the run's own turns
/// out of that count: the engine counts every request it serves, the run's four sessions among them, and a governor that
/// counted those would slow the run down for its own work. The run's turns are counted generously (every turn that was in
/// flight at any moment of the poll, or ended <see cref="OwnGraceMs"/> before it), so what is left is load that is
/// certainly not the run's; a request of others can hide behind a turn of the run for one poll, never the other way round. On
/// <see cref="BusyPolls"/> polls in a row with such load the run is slowed (the supervisor doubles the capture timer's
/// period and the world model takes no turns; the orientation and the persona tier go on as they are); on
/// <see cref="ClearPolls"/> polls in a row without it the run is back at its own rate. A poll that fails says nothing
/// either way and breaks both rows; after <see cref="FailedPolls"/> failed polls in a row a slowed run is let go again
/// (nothing is known, and an engine that does not answer is the policy client's business). An engine whose status cannot be
/// read at all (no such route, no permission, another format) ends the governor for the run with one event. The governor
/// reads; it never changes anything on the engine.
/// </summary>
public sealed class LoadGovernor
{
    public const int BusyPolls = 2, ClearPolls = 2, FailedPolls = 3;

    /// <summary>The run event of a change: slowed, back at its own rate, or the governor giving up.</summary>
    public const string Event = "game_run_governor";

    /// <summary>The tier name of a poll's line in the run log.</summary>
    public const string LogName = "governor";

    /// <summary>
    /// A turn of the run that ended this long before a poll was sent still counts as the run's own: the engine may count a
    /// request as served a moment longer than the client that got its last byte.
    /// </summary>
    public const int OwnGraceMs = 50;

    private readonly IEngineStatus _status;
    private readonly Func<long, int> _own;
    private readonly Action<bool> _apply;
    private readonly IRunRecorder _recorder;
    private readonly TimeProvider _time;
    private readonly Func<double> _runMs;
    private readonly TimeSpan _poll;
    private readonly object _lock = new();
    private Task _loop = Task.CompletedTask;
    private int _polls, _failures, _slowdowns, _busyInRow, _clearInRow, _failedInRow;
    private volatile bool _slowed;
    private string? _off;
    private (EngineLoad Load, int Own, int Foreign)? _last;

    /// <summary>
    /// <paramref name="own"/>: the run's turns that are in flight or ended at or after the given timestamp.
    /// <paramref name="apply"/>: the supervisor's part of a change (true: slow down; false: the run's own rate again).
    /// </summary>
    public LoadGovernor(IEngineStatus status, Func<long, int> own, Action<bool> apply, IRunRecorder recorder, TimeProvider time, Func<double> runMs, int pollMs)
    {
        _status = status;
        _own = own;
        _apply = apply;
        _recorder = recorder;
        _time = time;
        _runMs = runMs;
        _poll = TimeSpan.FromMilliseconds(Math.Max(1, pollMs));
    }

    /// <summary>The run is slowed for the load of others.</summary>
    public bool Slowed => _slowed;

    public int Polls => Volatile.Read(ref _polls);
    public int Slowdowns => Volatile.Read(ref _slowdowns);

    public void Start(CancellationToken stop) => _loop = Task.Run(() => RunAsync(stop));

    /// <summary>Waits for the loop (its token is cancelled by the run).</summary>
    public async Task StopAsync()
    {
        try
        {
            await _loop.WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch (TimeoutException)
        {
            Console.Error.WriteLine("load governor: its poll did not end within 5 s of the stop");
        }
    }

    private async Task RunAsync(CancellationToken stop)
    {
        try
        {
            while (true)
            {
                await Task.Delay(_poll, _time, stop);
                if (!await PollAsync(stop)) return;
            }
        }
        catch (OperationCanceledException)
        {
            // the run ended
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"load governor stopped: {ex.GetType().Name}: {ex.Message}");
            if (_slowed) Set(false);
        }
    }

    /// <summary>One poll and what follows from it; false when the governor is done for the run.</summary>
    private async Task<bool> PollAsync(CancellationToken stop)
    {
        var number = Interlocked.Increment(ref _polls);
        var since = _time.GetTimestamp() - OwnGraceMs * _time.TimestampFrequency / 1000;
        EngineLoad load;
        try
        {
            load = await _status.LoadAsync(stop);
        }
        catch (EngineException ex)
        {
            Interlocked.Increment(ref _failures);
            _busyInRow = _clearInRow = 0;
            var outcome = "engine:" + GameRun.Name(ex.Failure);
            var unreadable = ex.Failure is EngineFailure.Unauthorized or EngineFailure.Rejected or EngineFailure.Malformed;
            var letGo = _slowed && (unreadable || ++_failedInRow >= FailedPolls);
            if (letGo) Set(false);
            _recorder.Tier(LogName, new { poll = number, at_ms = Math.Round(_runMs(), 1), outcome, message = ex.Message, slowed = _slowed });
            if (letGo) _recorder.Event(Event, new { slowed = false, why = outcome, poll = number });
            if (!unreadable) return true;
            lock (_lock) _off = outcome;
            _recorder.Event(Event, new { off = outcome, message = ex.Message, poll = number });
            return false;
        }
        _failedInRow = 0;
        var own = _own(since);
        var foreign = Math.Max(0, load.Running + load.Queued - own);
        if (foreign > 0)
        {
            _busyInRow++;
            _clearInRow = 0;
        }
        else
        {
            _clearInRow++;
            _busyInRow = 0;
        }
        lock (_lock) _last = (load, own, foreign);
        bool? change = !_slowed && _busyInRow >= BusyPolls ? true : _slowed && _clearInRow >= ClearPolls ? false : null;
        if (change is { } slowed) Set(slowed);
        _recorder.Tier(LogName, new
        {
            poll = number,
            at_ms = Math.Round(_runMs(), 1),
            outcome = "ok",
            running = load.Running,
            queued = load.Queued,
            own,
            others = foreign,
            slowed = _slowed
        });
        if (change != null)
        {
            _recorder.Event(Event, new { slowed = _slowed, running = load.Running, queued = load.Queued, own, others = foreign, poll = number });
        }
        return true;
    }

    private void Set(bool slowed)
    {
        _slowed = slowed;
        if (slowed) Interlocked.Increment(ref _slowdowns);
        _apply(slowed);
    }

    /// <summary>The governor's part of the run's status.</summary>
    public object Status()
    {
        lock (_lock)
        {
            return new
            {
                slowed = _slowed,
                polls = Polls,
                failures = Volatile.Read(ref _failures),
                slowdowns = Slowdowns,
                off = _off,
                last = _last is { } last ? new { running = last.Load.Running, queued = last.Load.Queued, own = last.Own, others = last.Foreign } : null
            };
        }
    }
}
