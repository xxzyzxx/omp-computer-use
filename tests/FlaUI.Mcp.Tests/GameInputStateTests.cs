using System.Text.Json;
using PlaywrightWindows.Mcp;
using PlaywrightWindows.Mcp.Core;
using Xunit;

namespace FlaUI.Mcp.Tests;

/// <summary>
/// The desired-state applier of windows_game_input <c>state</c>: the diff against what is held, the dead-man limit, taps,
/// the look split over time, the hand-over to and from event sequences, and the argument rules. Time is a manual clock, so
/// every limit and step happens at an exact millisecond.
/// </summary>
public class GameInputStateTests
{
    /// <summary>A clock that only moves when told to, firing due timers in order at their exact due time.</summary>
    private sealed class ManualClock : TimeProvider
    {
        private readonly List<ManualTimer> _timers = new();
        public long NowMs { get; private set; }

        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => NowMs;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new ManualTimer(this, callback, state);
            _timers.Add(timer);
            timer.Change(dueTime, period);
            return timer;
        }

        /// <summary>Moves the clock forward, firing every timer that comes due on the way.</summary>
        public void Advance(long ms)
        {
            var target = NowMs + ms;
            while (true)
            {
                var next = _timers.Where(t => t.DueMs is { } due && due <= target).OrderBy(t => t.DueMs).FirstOrDefault();
                if (next == null) break;
                NowMs = next.DueMs!.Value;
                next.Fire();
            }
            NowMs = target;
        }

        public int LiveTimers => _timers.Count(t => t.DueMs != null);

        private sealed class ManualTimer : ITimer
        {
            private readonly ManualClock _clock;
            private readonly TimerCallback _callback;
            private readonly object? _state;
            private long _periodMs;

            public ManualTimer(ManualClock clock, TimerCallback callback, object? state)
            {
                _clock = clock;
                _callback = callback;
                _state = state;
            }

            public long? DueMs { get; private set; }

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                DueMs = dueTime == Timeout.InfiniteTimeSpan ? null : _clock.NowMs + (long)dueTime.TotalMilliseconds;
                _periodMs = period == Timeout.InfiniteTimeSpan ? 0 : (long)period.TotalMilliseconds;
                return true;
            }

            public void Fire()
            {
                DueMs = _periodMs > 0 ? DueMs + _periodMs : null;
                _callback(_state);
            }

            public void Dispose()
            {
                DueMs = null;
                _clock._timers.Remove(this);
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }

    /// <summary>Records what the applier sends and keeps the held set, as GameInput does.</summary>
    private sealed class RecordingSink : IGameInputSink
    {
        public readonly List<string> Log = new();
        public readonly HashSet<ScanKey> Keys = new();
        public readonly HashSet<GameButton> Buttons = new();
        public int ReleaseAlls, Renewals;
        public int MovedX, MovedY;
        public GameInputState? State;

        public object SyncRoot { get; } = new();
        public IReadOnlyCollection<ScanKey> HeldKeys => Keys;
        public IReadOnlyCollection<GameButton> HeldButtons => Buttons;

        public void KeyDown(ScanKey key)
        {
            Log.Add($"down {key.Name}");
            Keys.Add(key);
        }

        public void KeyUp(ScanKey key)
        {
            Log.Add($"up {key.Name}");
            Keys.Remove(key);
        }

        public void ButtonDown(GameButton button)
        {
            Log.Add($"down {button}");
            Buttons.Add(button);
        }

        public void ButtonUp(GameButton button)
        {
            Log.Add($"up {button}");
            Buttons.Remove(button);
        }

        public void MoveRelative(int dx, int dy)
        {
            Log.Add($"move {dx},{dy}");
            MovedX += dx;
            MovedY += dy;
        }

        public void ReleaseAll()
        {
            ReleaseAlls++;
            Log.Add("release all");
            State?.ClearLocked();
            Keys.Clear();
            Buttons.Clear();
        }

        public void Renew() => Renewals++;
    }

    private static readonly ScanKey W = ScanCodes.Require("w"), A = ScanCodes.Require("a"), E = ScanCodes.Require("e");

    private static (GameInputState State, RecordingSink Sink, ManualClock Clock) Create()
    {
        var clock = new ManualClock();
        var sink = new RecordingSink();
        var state = new GameInputState(sink, clock);
        sink.State = state;
        return (state, sink, clock);
    }

    private static DesiredState Hold(params ScanKey[] keys) => new() { Keys = keys };

    private static void NoCursorCheck() { }

    [Fact]
    public void Apply_ReleasesWhatIsNoLongerWanted_ThenPressesWhatIsMissing_AndReportsTheDiff()
    {
        var (state, sink, _) = Create();
        sink.KeyDown(W); // held before the state, by an earlier keep_held sequence
        sink.Log.Clear();
        var cursorChecks = 0;
        var change = state.Apply(new DesiredState { Keys = new[] { A }, Buttons = new[] { GameButton.Left } }, () => cursorChecks++);

        Assert.Equal(new[] { "up w", "down a", "down Left" }, sink.Log);
        Assert.Equal(1, cursorChecks);
        Assert.Equal(new[] { A }, change.PressedKeys);
        Assert.Equal(new[] { GameButton.Left }, change.PressedButtons);
        Assert.Equal(new[] { W }, change.ReleasedKeys);
        Assert.Equal(new[] { A }, change.HeldKeys);
        Assert.Equal(new[] { GameButton.Left }, change.HeldButtons);
        Assert.Equal(DesiredState.DefaultTtlMs, change.ExpiresInMs);
        Assert.Null(change.LookDropped);

        // The same state again changes nothing and checks no cursor: nothing is pressed.
        sink.Log.Clear();
        change = state.Apply(new DesiredState { Keys = new[] { A }, Buttons = new[] { GameButton.Left } }, () => cursorChecks++);
        Assert.Empty(sink.Log);
        Assert.Empty(change.PressedKeys);
        Assert.Empty(change.ReleasedKeys);
        Assert.Equal(1, cursorChecks);
    }

    [Fact]
    public void Apply_RefusedByTheCursorCheck_ChangesNothing_AndThePreviousLimitStillRuns()
    {
        var (state, sink, clock) = Create();
        state.Apply(Hold(W) with { TtlMs = 500 }, NoCursorCheck);
        sink.Log.Clear();
        clock.Advance(200);
        Assert.Throws<ToolException>(() => state.Apply(new DesiredState { Buttons = new[] { GameButton.Left } },
            () => throw new ToolException("cursor_outside_game", "outside")));
        Assert.Empty(sink.Log);
        Assert.Contains(W, sink.Keys);

        clock.Advance(299);
        Assert.Contains(W, sink.Keys);
        clock.Advance(1);
        Assert.Empty(sink.Keys);
        Assert.Equal(1, sink.ReleaseAlls);
    }

    [Fact]
    public void Limit_ReleasesEverythingAtTtl_UnlessANewStateRestartsIt()
    {
        var (state, sink, clock) = Create();
        var change = state.Apply(Hold(W), NoCursorCheck);
        Assert.Equal(1000, change.ExpiresInMs);
        Assert.True(state.Active);
        clock.Advance(800);

        // Refreshed before the limit: no second press, and the limit counts from now.
        sink.Log.Clear();
        state.Apply(Hold(W), NoCursorCheck);
        Assert.Empty(sink.Log);
        Assert.Equal(2, sink.Renewals);
        clock.Advance(999);
        Assert.Contains(W, sink.Keys);
        Assert.Equal(0, sink.ReleaseAlls);
        clock.Advance(1);
        Assert.Empty(sink.Keys);
        Assert.Equal(1, sink.ReleaseAlls);
        Assert.False(state.Active);

        // Nothing fires again afterwards.
        clock.Advance(5000);
        Assert.Equal(1, sink.ReleaseAlls);
    }

    [Fact]
    public void EmptyState_ReleasesEverything_AndArmsNoLimit()
    {
        var (state, sink, clock) = Create();
        state.Apply(new DesiredState { Keys = new[] { W, A }, Buttons = new[] { GameButton.Right } }, NoCursorCheck);
        sink.Log.Clear();
        var change = state.Apply(new DesiredState(), NoCursorCheck);
        Assert.Equal(new[] { "up Right", "up w", "up a" }, sink.Log);
        Assert.Empty(change.HeldKeys);
        Assert.Null(change.ExpiresInMs);
        Assert.False(state.Active);
        clock.Advance(5000);
        Assert.Equal(0, sink.ReleaseAlls);
        Assert.Equal(0, clock.LiveTimers);
    }

    [Fact]
    public void Tap_PressesFor50Ms_WithoutJoiningTheHeldSet_AndAKeyTheNextStateHoldsStaysDown()
    {
        var (state, sink, clock) = Create();
        var change = state.Apply(new DesiredState { Keys = new[] { W }, TapKeys = new[] { E } }, NoCursorCheck);
        Assert.Equal(new[] { W }, change.HeldKeys);
        Assert.Equal(new[] { E }, change.TappedKeys);
        Assert.Contains(E, sink.Keys);

        // A state that does not name the tapped key does not release it early.
        clock.Advance(20);
        state.Apply(Hold(W), NoCursorCheck);
        Assert.Contains(E, sink.Keys);
        clock.Advance(29);
        Assert.Contains(E, sink.Keys);
        clock.Advance(1);
        Assert.DoesNotContain(E, sink.Keys);
        Assert.Contains(W, sink.Keys);
        Assert.Equal(1, sink.Log.Count(l => l == "down e"));
        Assert.Equal(1, sink.Log.Count(l => l == "up e"));

        // A tap the next state holds: no second press, and the tap no longer lets it go.
        state.Apply(new DesiredState { TapKeys = new[] { E } }, NoCursorCheck);
        Assert.DoesNotContain(W, sink.Keys);
        clock.Advance(20);
        sink.Log.Clear();
        var held = state.Apply(Hold(E), NoCursorCheck);
        Assert.Empty(sink.Log);
        Assert.Equal(new[] { E }, held.PressedKeys);
        clock.Advance(100);
        Assert.Contains(E, sink.Keys);
    }

    [Fact]
    public void TapButton_ChecksTheCursor_AndReleasesTheButtonAfter50Ms()
    {
        var (state, sink, clock) = Create();
        var checks = 0;
        state.Apply(new DesiredState { TapButtons = new[] { GameButton.Left } }, () => checks++);
        Assert.Equal(1, checks);
        Assert.Contains(GameButton.Left, sink.Buttons);
        clock.Advance(50);
        Assert.Empty(sink.Buttons);
        Assert.Equal(new[] { "down Left", "up Left" }, sink.Log);
    }

    [Fact]
    public void Look_IsSpreadOverItsTime_AndAddsUpExactly()
    {
        var (state, sink, clock) = Create();
        var change = state.Apply(new DesiredState { Look = new LookRequest(437, -211, 200) }, NoCursorCheck);
        Assert.Equal(1000, change.ExpiresInMs);
        for (var t = GameInputState.LookStepMs; t <= 200; t += GameInputState.LookStepMs)
        {
            clock.Advance(GameInputState.LookStepMs);
            Assert.Equal((int)Math.Round(437.0 * t / 200, MidpointRounding.AwayFromZero), sink.MovedX);
            Assert.Equal((int)Math.Round(-211.0 * t / 200, MidpointRounding.AwayFromZero), sink.MovedY);
        }
        clock.Advance(GameInputState.LookStepMs);
        Assert.Equal((437, -211), (sink.MovedX, sink.MovedY));
        var moves = sink.Log.Count;
        clock.Advance(500);
        Assert.Equal(moves, sink.Log.Count);
    }

    [Fact]
    public void Look_ReplacedEarly_ReportsWhatItHadNotSent_AndStops()
    {
        var (state, sink, clock) = Create();
        state.Apply(new DesiredState { Look = new LookRequest(1000, -500, 1000) }, NoCursorCheck);
        clock.Advance(300);
        var change = state.Apply(new DesiredState(), NoCursorCheck);
        Assert.NotNull(change.LookDropped);
        Assert.Equal(1000, sink.MovedX + change.LookDropped!.Value.Dx);
        Assert.Equal(-500, sink.MovedY + change.LookDropped.Value.Dy);
        Assert.InRange(sink.MovedX, 280, 300);
        var sent = sink.MovedX;
        clock.Advance(2000);
        Assert.Equal(sent, sink.MovedX);
    }

    [Fact]
    public void Limit_StopsARunningLook()
    {
        var (state, sink, clock) = Create();
        state.Apply(new DesiredState { Look = new LookRequest(100, 0, 2000), TtlMs = 500 }, NoCursorCheck);
        clock.Advance(500);
        Assert.Equal(1, sink.ReleaseAlls);
        Assert.InRange(sink.MovedX, 24, 25);
        clock.Advance(3000);
        Assert.InRange(sink.MovedX, 24, 25);
        Assert.Equal(0, clock.LiveTimers);
    }

    [Fact]
    public void ASequence_SuspendsTheLimit_ThenReleasesOrRearmsIt()
    {
        var (state, sink, clock) = Create();
        state.Apply(Hold(W) with { TtlMs = 300 }, NoCursorCheck);
        clock.Advance(100);
        state.BeginSequence();
        clock.Advance(2000);
        Assert.Contains(W, sink.Keys);
        Assert.Equal(0, sink.ReleaseAlls);

        // keep_held: what the sequence left held is under the state's limit again, counted from its end.
        state.EndSequence();
        clock.Advance(299);
        Assert.Contains(W, sink.Keys);
        clock.Advance(1);
        Assert.Empty(sink.Keys);
        Assert.Equal(1, sink.ReleaseAlls);

        // Without keep_held the sequence releases everything, which ends the state: no limit fires later.
        state.Apply(Hold(W) with { TtlMs = 300 }, NoCursorCheck);
        state.BeginSequence();
        lock (sink.SyncRoot) sink.ReleaseAll();
        state.EndSequence();
        Assert.False(state.Active);
        clock.Advance(1000);
        Assert.Equal(2, sink.ReleaseAlls);
        Assert.Equal(0, clock.LiveTimers);
    }

    [Fact]
    public void ClearLocked_FromAnyReleaseAll_StopsTheLimitTheLookAndPendingTaps()
    {
        var (state, sink, clock) = Create();
        state.Apply(new DesiredState { Keys = new[] { W }, TapKeys = new[] { E }, Look = new LookRequest(500, 0, 1000) }, NoCursorCheck);
        clock.Advance(100);
        lock (sink.SyncRoot) sink.ReleaseAll(); // the kill switch, the foreground watchdog, release_all
        var log = sink.Log.Count;
        clock.Advance(5000);
        Assert.Equal(log, sink.Log.Count);
        Assert.False(state.Active);
        Assert.Equal(0, clock.LiveTimers);
    }

    private static JsonElement Json(string json) => JsonDocument.Parse(json).RootElement;

    [Fact]
    public void IsStateCall_NeedsExactlyOneOfEventsAndState()
    {
        Assert.True(GameSequence.IsStateCall(Json("""{"state":{}}""")));
        Assert.False(GameSequence.IsStateCall(Json("""{"events":[{"do":"wait","ms":5}]}""")));
        Assert.True(GameSequence.IsStateCall(Json("""{"state":{"keys":["w"]},"events":null}""")));
        Assert.Equal("bad_request", Assert.Throws<ToolException>(() => GameSequence.IsStateCall(Json("""{"state":{},"events":[]}"""))).Code);
        Assert.Equal("bad_request", Assert.Throws<ToolException>(() => GameSequence.IsStateCall(Json("""{"window":"w1"}"""))).Code);
        Assert.Equal("bad_request", Assert.Throws<ToolException>(() => GameSequence.IsStateCall(null)).Code);
    }

    [Fact]
    public void ParseState_ReadsEveryField_WithDefaults()
    {
        var state = GameSequence.ParseState(Json("""{"keys":["w","W","shift"],"buttons":["right"],"tap":["e",{"button":"left"}],"look":{"dx":30,"dy":-4}}"""));
        Assert.Equal(new[] { W, ScanCodes.Require("shift") }, state.Keys);
        Assert.Equal(new[] { GameButton.Right }, state.Buttons);
        Assert.Equal(new[] { E }, state.TapKeys);
        Assert.Equal(new[] { GameButton.Left }, state.TapButtons);
        Assert.Equal(new LookRequest(30, -4, DesiredState.DefaultLookMs), state.Look);
        Assert.Equal(DesiredState.DefaultTtlMs, state.TtlMs);

        var empty = GameSequence.ParseState(Json("{}"));
        Assert.Empty(empty.Keys);
        Assert.Null(empty.Look);
        Assert.Equal(250, GameSequence.ParseState(Json("""{"ttl_ms":250,"look":{"dx":1,"dy":0,"ms":40}}""")).TtlMs);
    }

    [Theory]
    [InlineData("""{"ttl_ms":99}""")]
    [InlineData("""{"ttl_ms":10001}""")]
    [InlineData("""{"key":["w"]}""")]
    [InlineData("""{"keys":"w"}""")]
    [InlineData("""{"keys":["w"],"tap":["w"]}""")]
    [InlineData("""{"buttons":["left"],"tap":[{"button":"left"}]}""")]
    [InlineData("""{"buttons":["back"]}""")]
    [InlineData("""{"tap":[3]}""")]
    [InlineData("""{"look":{"dx":0,"dy":0}}""")]
    [InlineData("""{"look":{"dx":5,"ms":0}}""")]
    [InlineData("""[]""")]
    public void ParseState_RefusesMalformedStates(string json)
    {
        Assert.Equal("bad_request", Assert.Throws<ToolException>(() => GameSequence.ParseState(Json(json))).Code);
    }

    [Fact]
    public void StateKillChord_CountsOnlyTheStatesOwnModifiers()
    {
        var config = new ServerConfig { KillSwitchHotkey = "ctrl+shift+s" };
        uint VirtualKeyOf(ScanKey key) => key.Name switch
        {
            "ctrl" => 0xA2,
            "shift" => 0xA0,
            "s" => 0x53,
            "w" => 0x57,
            _ => 0
        };
        bool Chord(string json) => GameSequence.StateKillChord(GameSequence.ParseState(Json(json)), VirtualKeyOf, config.IsKillChord);
        Assert.True(Chord("""{"keys":["ctrl","shift","s"]}"""));
        Assert.True(Chord("""{"keys":["ctrl","shift"],"tap":["s"]}"""));
        Assert.False(Chord("""{"keys":["ctrl"],"tap":["s"]}"""));
        Assert.False(Chord("""{"keys":["ctrl","shift","w"]}"""));
    }
}
