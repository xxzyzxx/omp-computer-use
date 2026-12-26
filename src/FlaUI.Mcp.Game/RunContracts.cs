using PlaywrightWindows.Mcp.Core;

namespace PlaywrightWindows.Mcp.Game;

/// <summary>The run's target window as the loop checks it before every step (S1, S2).</summary>
public interface IGameWindow
{
    string Handle { get; }

    /// <summary>Exists, still a game window by the profiles, in front, minimized, and its client size.</summary>
    WindowProbe Probe();
}

public readonly record struct WindowProbe(bool Exists, bool IsGame, bool Foreground, bool Minimized, int ClientWidth, int ClientHeight);

/// <summary>Before the next frame: take the newest, or first wait (at most <see cref="TimeoutMs"/>) for the picture to change from <see cref="Baseline"/>.</summary>
public readonly record struct FrameAsk(bool WaitForChange, int TimeoutMs, ImageFrame? Baseline)
{
    public static FrameAsk Newest => new(false, 0, null);
}

/// <summary>
/// One encoded frame, in a buffer the grabber reuses (valid until the next grab), with the frame's geometry for binding a
/// pointer action and the time each stage took.
/// </summary>
public sealed class GrabbedFrame
{
    public ReadOnlyMemory<byte> Encoded { get; set; }
    public string MimeType { get; set; } = "image/jpeg";
    public int Width { get; set; }
    public int Height { get; set; }

    /// <summary>The frame's geometry (null for frames of the tests' synthetic source, which bind nothing).</summary>
    public ImageFrame? Frame { get; set; }

    public double WaitMs { get; set; }
    public double CaptureMs { get; set; }
    public double EncodeMs { get; set; }

    /// <summary>The wait for a change was satisfied (false: no wait, or it timed out).</summary>
    public bool Changed { get; set; }

    public string Method { get; set; } = "";
}

/// <summary>Frames of the run's window at the run's frame geometry.</summary>
public interface IFrameGrabber : IDisposable
{
    Task<GrabbedFrame> GrabAsync(FrameAsk ask, FrameGeometry geometry, CancellationToken cancel);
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
    void Step(StepRecord step, GrabbedFrame? frame);
}

/// <summary>Where one step's time went, in milliseconds.</summary>
public readonly record struct StepStages(double FrameWait, double Capture, double Encode, double FirstToken, double Decode, double Apply, double Rest, double Total);

/// <summary>One step as the run log keeps it.</summary>
public sealed record StepRecord(int Step, int Segment, double AtMs, StepStages Stages, string? Line, string Outcome, TurnUsage? Usage, TurnTimings? Timings,
    int FrameWidth, int FrameHeight, string? Text);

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
