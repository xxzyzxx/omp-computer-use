namespace PlaywrightWindows.Mcp.Core;

/// <summary>A relative mouse movement spread over <paramref name="Ms"/> milliseconds.</summary>
public sealed record LookRequest(int Dx, int Dy, int Ms);

/// <summary>
/// The complete input a game should have now (windows_game_input <c>state</c>): the keys and mouse buttons that should be
/// down, keys and buttons to tap once, a camera movement to start, and the dead-man limit after which everything is let
/// go unless another state arrives.
/// </summary>
public sealed record DesiredState
{
    public const int DefaultTtlMs = 1000, MinTtlMs = 100, MaxTtlMs = 10000, TapMs = 50, DefaultLookMs = 100;

    public IReadOnlyList<ScanKey> Keys { get; init; } = Array.Empty<ScanKey>();
    public IReadOnlyList<GameButton> Buttons { get; init; } = Array.Empty<GameButton>();
    public IReadOnlyList<ScanKey> TapKeys { get; init; } = Array.Empty<ScanKey>();
    public IReadOnlyList<GameButton> TapButtons { get; init; } = Array.Empty<GameButton>();
    public LookRequest? Look { get; init; }
    public int TtlMs { get; init; } = DefaultTtlMs;
}

/// <summary>
/// What one state did: what was pressed and released to reach it, what was tapped, what is held now, how much of a running
/// look it cut off, and when the hold expires (null when nothing is held and no look runs).
/// </summary>
public sealed record StateChange(
    IReadOnlyList<ScanKey> PressedKeys, IReadOnlyList<GameButton> PressedButtons,
    IReadOnlyList<ScanKey> ReleasedKeys, IReadOnlyList<GameButton> ReleasedButtons,
    IReadOnlyList<ScanKey> TappedKeys, IReadOnlyList<GameButton> TappedButtons,
    IReadOnlyList<ScanKey> HeldKeys, IReadOnlyList<GameButton> HeldButtons,
    (int Dx, int Dy)? LookDropped, int? ExpiresInMs);

/// <summary>
/// Where the state's input goes: <see cref="GameInput"/> in a host, a recorder in the unit tests. Everything is called
/// under <see cref="SyncRoot"/>, which the sink's own input also takes (it is reentrant), so a state, an event sequence and
/// every release see one consistent held set.
/// </summary>
public interface IGameInputSink
{
    object SyncRoot { get; }

    /// <summary>The keys and buttons held down now (all of them, whoever pressed them).</summary>
    IReadOnlyCollection<ScanKey> HeldKeys { get; }
    IReadOnlyCollection<GameButton> HeldButtons { get; }

    void KeyDown(ScanKey key);
    void KeyUp(ScanKey key);
    void ButtonDown(GameButton button);
    void ButtonUp(GameButton button);
    void MoveRelative(int dx, int dy);

    /// <summary>Releases everything held, as the kill switch does.</summary>
    void ReleaseAll();

    /// <summary>An instruction arrived for what is held: the hold counts as new for any cap on how long input may stay down.</summary>
    void Renew();
}

/// <summary>
/// The desired-state applier for game input: one call carries the complete state and returns at once. It presses what is
/// missing and releases what is no longer wanted (against everything the game path holds, so a state replaces whatever was
/// held before it), taps keys and buttons for <see cref="DesiredState.TapMs"/> without adding them to the held set, starts a
/// relative movement spread over its time, and arms the dead-man limit: if no new state arrives within
/// <see cref="DesiredState.TtlMs"/>, everything is released and a running movement stops. Every new state replaces the
/// previous one completely and restarts the limit; an empty state releases everything.
///
/// The limit, the movement and the tap releases run on timers of the <see cref="TimeProvider"/> (the system's in a host, a
/// manual clock in the unit tests), never on the tool call, which has already returned. An event sequence suspends the
/// state while it runs (<see cref="BeginSequence"/>: it starts from the held set, and the limit and movement stop), and
/// either releases everything at its end, which clears the state, or keeps what is held, which re-arms the limit
/// (<see cref="EndSequence"/>). Whatever releases all game input (the kill switch, the game losing the foreground or
/// exiting, release_all, a cancelled call, shutdown) clears the state through <see cref="ClearLocked"/>.
/// </summary>
public sealed class GameInputState
{
    /// <summary>The gap between the steps of a movement.</summary>
    public const int LookStepMs = 8;

    private readonly IGameInputSink _sink;
    private readonly TimeProvider _time;
    private readonly Dictionary<ScanKey, ITimer> _tapKeys = new();
    private readonly Dictionary<GameButton, ITimer> _tapButtons = new();
    private ITimer? _limit;
    private long _deadline;
    private int _ttlMs = DesiredState.DefaultTtlMs;
    private bool _active, _suspended;
    private Look? _look;

    public GameInputState(IGameInputSink sink, TimeProvider time)
    {
        _sink = sink;
        _time = time;
    }

    /// <summary>A movement in progress: where it started and how much of it was sent.</summary>
    private sealed class Look
    {
        public required LookRequest Request { get; init; }
        public required long Start { get; init; }
        public int SentX, SentY;
        public ITimer? Timer;
    }

    /// <summary>
    /// True while a movement is being sent. The caller holds <see cref="IGameInputSink.SyncRoot"/>: the foreground watchdog
    /// stops a movement with nothing held as it releases held input, so it never moves the cursor in the window that came
    /// in front.
    /// </summary>
    public bool LookRunningLocked => _look != null;

    /// <summary>True while a state's limit is armed (or suspended by a sequence).</summary>
    public bool Active
    {
        get
        {
            lock (_sink.SyncRoot) return _active;
        }
    }

    /// <summary>
    /// Applies <paramref name="desired"/> and returns at once. <paramref name="ensureCursor"/> runs before any button goes
    /// down and may throw to refuse the whole state (a button press would land outside the game); then nothing changes and
    /// the previous state stays in force.
    /// </summary>
    public StateChange Apply(DesiredState desired, Action ensureCursor)
    {
        lock (_sink.SyncRoot)
        {
            var heldKeys = _sink.HeldKeys.Where(k => !_tapKeys.ContainsKey(k)).ToList();
            var heldButtons = _sink.HeldButtons.Where(b => !_tapButtons.ContainsKey(b)).ToList();
            var pressKeys = desired.Keys.Where(k => !heldKeys.Contains(k)).ToList();
            var releaseKeys = heldKeys.Where(k => !desired.Keys.Contains(k)).ToList();
            var pressButtons = desired.Buttons.Where(b => !heldButtons.Contains(b)).ToList();
            var releaseButtons = heldButtons.Where(b => !desired.Buttons.Contains(b)).ToList();
            if (pressButtons.Count > 0 || desired.TapButtons.Count > 0) ensureCursor();

            var dropped = StopLookLocked();
            foreach (var button in releaseButtons) _sink.ButtonUp(button);
            foreach (var key in releaseKeys) _sink.KeyUp(key);
            foreach (var key in pressKeys)
            {
                // A key still down from a tap is already pressed: it just stays down now.
                if (!CancelTapLocked(key)) _sink.KeyDown(key);
            }
            foreach (var button in pressButtons)
            {
                if (!CancelTapLocked(button)) _sink.ButtonDown(button);
            }
            foreach (var key in desired.TapKeys) TapLocked(key);
            foreach (var button in desired.TapButtons) TapLocked(button);
            if (desired.Look is { } look) StartLookLocked(look);

            _ttlMs = desired.TtlMs;
            _suspended = false;
            var holds = desired.Keys.Count > 0 || desired.Buttons.Count > 0 || _look != null;
            if (holds) ArmLocked();
            else DisarmLocked();
            return new StateChange(pressKeys, pressButtons, releaseKeys, releaseButtons, desired.TapKeys, desired.TapButtons,
                desired.Keys.ToList(), desired.Buttons.ToList(), dropped, holds ? _ttlMs : null);
        }
    }

    /// <summary>An event sequence takes over the held input: the limit and a running movement stop; what is held stays held.</summary>
    public void BeginSequence()
    {
        lock (_sink.SyncRoot)
        {
            if (!_active) return;
            _suspended = true;
            _limit?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            StopLookLocked();
        }
    }

    /// <summary>
    /// A sequence that kept its held input ended: a state it suspended is back in force over whatever is held now, with
    /// the state's limit counted from now; with nothing held it ends.
    /// </summary>
    public void EndSequence()
    {
        lock (_sink.SyncRoot)
        {
            if (!_suspended) return;
            _suspended = false;
            if (_sink.HeldKeys.Count > 0 || _sink.HeldButtons.Count > 0) ArmLocked();
            else DisarmLocked();
        }
    }

    /// <summary>
    /// Ends the state without releasing anything: the limit, a running movement and pending tap releases stop. The caller
    /// holds <see cref="IGameInputSink.SyncRoot"/> and releases the input itself (everything that releases all game input
    /// calls this first).
    /// </summary>
    public void ClearLocked()
    {
        DisarmLocked();
        _suspended = false;
        StopLookLocked();
        foreach (var timer in _tapKeys.Values) timer.Dispose();
        foreach (var timer in _tapButtons.Values) timer.Dispose();
        _tapKeys.Clear();
        _tapButtons.Clear();
    }

    /// <summary>A key went down through another path (an event): a pending tap release of it must not let it go. Caller holds the lock.</summary>
    public bool CancelTapLocked(ScanKey key)
    {
        if (!_tapKeys.Remove(key, out var timer)) return false;
        timer.Dispose();
        return true;
    }

    /// <summary>A button went down through another path: a pending tap release of it must not let it go. Caller holds the lock.</summary>
    public bool CancelTapLocked(GameButton button)
    {
        if (!_tapButtons.Remove(button, out var timer)) return false;
        timer.Dispose();
        return true;
    }

    private void ArmLocked()
    {
        _active = true;
        _deadline = _time.GetTimestamp() + _ttlMs * _time.TimestampFrequency / 1000;
        _limit ??= _time.CreateTimer(_ => Expire(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        _limit.Change(TimeSpan.FromMilliseconds(_ttlMs), Timeout.InfiniteTimeSpan);
        _sink.Renew();
    }

    private void DisarmLocked()
    {
        _active = false;
        _limit?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    /// <summary>The limit ran out: everything the state holds goes up. A late or early timer call re-arms for what is left.</summary>
    private void Expire()
    {
        lock (_sink.SyncRoot)
        {
            if (!_active || _suspended) return;
            var remaining = _deadline - _time.GetTimestamp();
            if (remaining > 0)
            {
                _limit!.Change(TimeSpan.FromMilliseconds(Math.Ceiling(remaining * 1000.0 / _time.TimestampFrequency)), Timeout.InfiniteTimeSpan);
                return;
            }
            ClearLocked();
            _sink.ReleaseAll();
        }
    }

    private void TapLocked(ScanKey key)
    {
        // Tapping a key whose last tap is still down starts that tap again.
        if (CancelTapLocked(key)) _sink.KeyUp(key);
        _sink.KeyDown(key);
        ITimer? timer = null;
        timer = _time.CreateTimer(_ =>
        {
            lock (_sink.SyncRoot)
            {
                if (!_tapKeys.TryGetValue(key, out var current) || current != timer) return;
                _tapKeys.Remove(key);
                current.Dispose();
                _sink.KeyUp(key);
            }
        }, null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        _tapKeys[key] = timer;
        timer.Change(TimeSpan.FromMilliseconds(DesiredState.TapMs), Timeout.InfiniteTimeSpan);
    }

    private void TapLocked(GameButton button)
    {
        if (CancelTapLocked(button)) _sink.ButtonUp(button);
        _sink.ButtonDown(button);
        ITimer? timer = null;
        timer = _time.CreateTimer(_ =>
        {
            lock (_sink.SyncRoot)
            {
                if (!_tapButtons.TryGetValue(button, out var current) || current != timer) return;
                _tapButtons.Remove(button);
                current.Dispose();
                _sink.ButtonUp(button);
            }
        }, null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        _tapButtons[button] = timer;
        timer.Change(TimeSpan.FromMilliseconds(DesiredState.TapMs), Timeout.InfiniteTimeSpan);
    }

    private void StartLookLocked(LookRequest request)
    {
        var look = new Look { Request = request, Start = _time.GetTimestamp() };
        look.Timer = _time.CreateTimer(_ => StepLook(look), null, TimeSpan.FromMilliseconds(LookStepMs), TimeSpan.FromMilliseconds(LookStepMs));
        _look = look;
    }

    /// <summary>
    /// One step of a movement: everything due by now, so the steps always add up to exactly the movement's dx and dy by its
    /// end, however late a timer call comes (rounding is carried, never dropped).
    /// </summary>
    private void StepLook(Look look)
    {
        lock (_sink.SyncRoot)
        {
            if (_look != look) return;
            var request = look.Request;
            var elapsed = _time.GetElapsedTime(look.Start).TotalMilliseconds;
            var share = Math.Min(1.0, elapsed / request.Ms);
            var x = (int)Math.Round(request.Dx * share, MidpointRounding.AwayFromZero);
            var y = (int)Math.Round(request.Dy * share, MidpointRounding.AwayFromZero);
            if (x != look.SentX || y != look.SentY)
            {
                _sink.MoveRelative(x - look.SentX, y - look.SentY);
                look.SentX = x;
                look.SentY = y;
            }
            if (share < 1) return;
            look.Timer!.Dispose();
            _look = null;
        }
    }

    /// <summary>Stops a running movement; what it had not sent yet, or null when nothing was left.</summary>
    private (int Dx, int Dy)? StopLookLocked()
    {
        if (_look is not { } look) return null;
        look.Timer!.Dispose();
        _look = null;
        var left = (look.Request.Dx - look.SentX, look.Request.Dy - look.SentY);
        return left == (0, 0) ? null : left;
    }
}
