using PlaywrightWindows.Mcp.Core;

namespace PlaywrightWindows.Mcp.Game;

/// <summary>
/// The run's goal as a slow tier reads it when its turn begins: <see cref="Goal"/> is what the policy pursues now,
/// <see cref="Standing"/> the long-horizon goal. They differ while a momentary goal of the persona is in flight
/// (<see cref="Momentary"/>). A tier's answer about the goal is applied only while the view it read still holds.
/// </summary>
public sealed record GoalView(string Goal, string Standing, bool Momentary);

/// <summary>
/// What the run did with an orientation pass's word on the goal: <see cref="Applied"/> for the pass's record (null:
/// nothing to do), <see cref="Goal"/> the goal the policy pursues afterwards, <see cref="Replaced"/> the goal that counted
/// before when the pass changed it (null: it did not), <see cref="Reason"/> <c>momentary_over</c> when the change is the
/// standing goal counting again after a momentary one.
/// </summary>
public sealed record GoalSettled(string? Applied, string Goal, string? Replaced, string? Reason);

/// <summary>The run's target window as the loop checks it before every step (S1, S2).</summary>
public interface IGameWindow
{
    string Handle { get; }

    /// <summary>Exists, still a game window by the profiles, in front, minimized, and its client size.</summary>
    WindowProbe Probe();
}

public readonly record struct WindowProbe(bool Exists, bool IsGame, bool Foreground, bool Minimized, int ClientWidth, int ClientHeight);

/// <summary>
/// One encoded frame, in a buffer the grabber reuses (valid until the next grab: the frame ring copies it), with the frame's
/// geometry for binding a pointer action and the time each stage took.
/// </summary>
public sealed class GrabbedFrame
{
    public ReadOnlyMemory<byte> Encoded { get; set; }
    public string MimeType { get; set; } = "image/jpeg";
    public int Width { get; set; }
    public int Height { get; set; }

    /// <summary>The frame's geometry (null for frames of the tests' synthetic source, which bind nothing).</summary>
    public ImageFrame? Frame { get; set; }

    /// <summary>
    /// The frame's <see cref="ChangeDetector"/> thumbnail (64x36 grayscale), also in a reused buffer; empty when the grabber
    /// has none (the tests' synthetic source), and such a frame counts as changed.
    /// </summary>
    public ReadOnlyMemory<byte> Thumbnail { get; set; }

    public double CaptureMs { get; set; }
    public double EncodeMs { get; set; }

    public string Method { get; set; } = "";
}

/// <summary>The newest frame of the run's window at a frame geometry. Called by the frame ring's producer only, one grab at a time.</summary>
public interface IFrameGrabber : IDisposable
{
    Task<GrabbedFrame> GrabAsync(FrameGeometry geometry, CancellationToken cancel);
}

/// <summary>
/// Where an action goes. Everything is applied through the core's state interface (<see cref="GameInput.ApplyState"/>, A1):
/// the driver has no second way to hold a key. A refusal throws <see cref="ToolException"/> and changes nothing.
/// </summary>
public interface IDriverInput
{
    void Apply(DesiredState state);

    /// <summary>A pointer action at a pixel of <paramref name="frame"/>, bound to it (<see cref="GameFrameBinder"/>, A2).</summary>
    Task PointerAsync(PointerKind kind, ImageFrame? frame, double x, double y, CancellationToken cancel);

    Task TypeAsync(string text, CancellationToken cancel);

    /// <summary>Releases all game input through the core's one release path.</summary>
    void ReleaseAll();

    /// <summary>Mouse movement does not count as the person's input for the next <paramref name="ms"/> (S4, as the server's game path).</summary>
    void QuietMouseMoves(int ms);
}

/// <summary>The person's key and button input (S4): the input monitor's clock of the last such input.</summary>
public interface IUserActivity
{
    /// <summary>The tick of the last key or button input that was not this process's own, or long.MinValue.</summary>
    long LastInputTick { get; }

    /// <summary>The same clock now.</summary>
    long NowTick { get; }
}

/// <summary>The run folder and the audit log (S11, S12).</summary>
public interface IRunRecorder : IDisposable
{
    string? Folder { get; }

    /// <summary>A run event: start, stop, pause, resume, segment start. Goes to the audit log and the run log.</summary>
    void Event(string kind, object details);

    /// <summary>A step: to the run log, and its frame into the folder when <c>saveFrames</c> says so.</summary>
    void Step(StepRecord step, FrameEntry? frame);

    /// <summary>
    /// A turn of a slow tier (world, orientation): one line in the run log with the tier's name, never in the audit log (S12:
    /// a tier turns about as often as the policy steps).
    /// </summary>
    void Tier(string tier, object record)
    {
    }
}

/// <summary>
/// Where one step's time went, in milliseconds. <see cref="FrameWait"/> is the wait for the step's frame from the ring;
/// <see cref="Capture"/> and <see cref="Encode"/> are what that frame cost on the capture timer (they overlap the wait and
/// are not part of <see cref="Total"/>).
/// </summary>
public readonly record struct StepStages(double FrameWait, double Capture, double Encode, double FirstToken, double Decode, double Apply, double Rest, double Total);

/// <summary>
/// The ring frame a step answered: its number, the wall-clock time of its capture tick, its age when the step used it (the
/// turn's request start, or the decision to skip the turn), and the change detector's verdict on it.
/// </summary>
public readonly record struct StepCapture(long Frame, DateTime Tick, double AgeMs, bool Changed, double? Diff);

/// <summary>One step as the run log keeps it. An idle step (outcome <c>idle</c>) sent no turn: it has no line and no tokens.</summary>
public sealed record StepRecord(int Step, int Segment, double AtMs, StepStages Stages, string? Line, string Outcome, TurnUsage? Usage, TurnTimings? Timings,
    int FrameWidth, int FrameHeight, string? Text)
{
    public StepCapture? Capture { get; init; }
}

/// <summary>The states of a run.</summary>
public enum RunState
{
    Idle,
    Running,
    Paused,
    Stopped
}

/// <summary>Why a run stopped.</summary>
public static class StopReasons
{
    public const string Stopped = "stopped", KillSwitch = "kill_switch", Done = "done", Failed = "failed", WindowGone = "window_gone",
        MaxSeconds = "max_seconds", MaxSteps = "max_steps", EngineUnavailable = "engine_unavailable", EngineUnauthorized = "engine_unauthorized",
        Error = "error";
}

/// <summary>Why a run is paused.</summary>
public static class PauseReasons
{
    public const string UserInput = "user_input", NotForeground = "not_foreground", Minimized = "minimized", EngineUnavailable = "engine_unavailable",
        EngineSlow = "engine_slow";
}
