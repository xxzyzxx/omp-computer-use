using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using PlaywrightWindows.Mcp.Safety;

namespace PlaywrightWindows.Mcp.Game;

/// <summary>
/// A run's folder and its records. The folder holds <c>run.jsonl</c> (one line per event and per step), <c>summary.json</c>
/// (the final status) and, only with <c>saveFrames</c>, every n-th frame (S11; with <c>recordEpisode</c> the
/// <see cref="EpisodeLog"/> adds its own file and every frame); it never holds the API key, which the recorder never sees. The
/// shared audit log gets one record each for run start, stop, pause, resume and segment start, not one per step (S12).
/// </summary>
public sealed class RunRecorder : IRunRecorder
{
    private static readonly JsonSerializerOptions Options = McpProtocol.JsonOptions;

    private readonly AuditLog? _audit;
    private readonly string _runId;
    private readonly int _saveFrames;
    private readonly object _lock = new();
    private StreamWriter? _log;
    private int _unflushed;

    public RunRecorder(AuditLog? audit, string? folder, string runId, int saveFrames)
    {
        _audit = audit;
        _runId = runId;
        _saveFrames = saveFrames;
        Folder = folder;
        if (folder != null)
        {
            Directory.CreateDirectory(folder);
            _log = new StreamWriter(new FileStream(Path.Combine(folder, "run.jsonl"), FileMode.Append, FileAccess.Write, FileShare.Read), new System.Text.UTF8Encoding(false));
        }
    }

    public string? Folder { get; }

    public string RunId => _runId;

    public void Event(string kind, object details)
    {
        var node = JsonSerializer.SerializeToNode(details, Options) as JsonObject ?? new JsonObject();
        node["run"] = _runId;
        try
        {
            _audit?.Event(kind, node);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"audit log failure: {ex.Message}");
        }
        var line = new JsonObject { ["ts"] = DateTime.UtcNow.ToString("o"), ["event"] = kind, ["details"] = node.DeepClone() };
        Write(line.ToJsonString(Options), flush: true);
    }

    public void Step(StepRecord step, FrameEntry? frame)
    {
        var capture = step.Capture;
        Write(JsonSerializer.Serialize(new
        {
            step = step.Step,
            segment = step.Segment,
            at_ms = Math.Round(step.AtMs, 1),
            line = step.Line,
            outcome = step.Outcome,
            text = step.Text,
            ms = GameRun.StageTimes(step.Stages),
            tokens = step.Usage is { } u ? new { prompt = u.PromptTokens, cached = u.CachedTokens, completion = u.CompletionTokens } : null,
            engine = step.Timings is { } t ? new { prompt_ms = t.PromptMs, predicted_ms = t.PredictedMs, prompt_n = t.PromptN, cache_n = t.CacheN } : null,
            frame = new
            {
                width = step.FrameWidth,
                height = step.FrameHeight,
                bytes = frame?.Encoded.Length,
                // The ring frame the step answered: its number, its capture tick (UTC), its age when the step used it, and the
                // change detector's verdict against the keyframe before it (diff null: nothing to compare with).
                n = capture?.Frame,
                tick = capture?.Tick.ToString("o", CultureInfo.InvariantCulture),
                age_ms = capture is { } c ? Math.Round(c.AgeMs, 1) : (double?)null,
                changed = capture?.Changed,
                diff = capture?.Diff is { } d ? Math.Round(d, 3) : (double?)null
            }
        }, Options), flush: false);
        // An idle step sent nothing and keeps the number of the step before it.
        if (step.Outcome == GameRun.IdleOutcome) return;
        if (Folder == null || frame == null || _saveFrames <= 0 || step.Step <= 0 || step.Step % _saveFrames != 0) return;
        var extension = frame.MimeType == "image/png" ? "png" : "jpg";
        using var file = new FileStream(Path.Combine(Folder, $"frame-{step.Step.ToString("D6", CultureInfo.InvariantCulture)}.{extension}"), FileMode.Create, FileAccess.Write);
        file.Write(frame.Encoded.Span);
    }

    public void Tier(string tier, object record)
    {
        var node = JsonSerializer.SerializeToNode(record, Options) as JsonObject ?? new JsonObject();
        var line = new JsonObject { ["tier"] = tier };
        foreach (var (key, value) in node) line[key] = value?.DeepClone();
        Write(line.ToJsonString(Options), flush: false);
    }

    /// <summary>The final status, written when the run has ended.</summary>
    public void Summary(object status)
    {
        if (Folder == null) return;
        File.WriteAllText(Path.Combine(Folder, "summary.json"), JsonSerializer.Serialize(status, new JsonSerializerOptions(Options) { WriteIndented = true }));
    }

    private void Write(string line, bool flush)
    {
        lock (_lock)
        {
            if (_log == null) return;
            _log.WriteLine(line);
            if (flush || ++_unflushed >= 20)
            {
                _log.Flush();
                _unflushed = 0;
            }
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

    /// <summary>
    /// A new run folder under <paramref name="root"/> named by time and run id; folders beyond the newest
    /// <paramref name="keep"/> (the new one included) are deleted. Only folders this driver names (<c>run-*</c>) are touched.
    /// </summary>
    public static string NewFolder(string root, string runId, int keep)
    {
        Directory.CreateDirectory(root);
        var folder = Path.Combine(root, $"run-{DateTime.Now:yyyyMMdd-HHmmss}-{runId}");
        Directory.CreateDirectory(folder);
        var runs = new DirectoryInfo(root).GetDirectories("run-*").OrderByDescending(d => d.Name, StringComparer.Ordinal).ToList();
        foreach (var old in runs.Skip(Math.Max(1, keep)))
        {
            try
            {
                old.Delete(recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Console.Error.WriteLine($"old run folder {old.FullName} not deleted: {ex.Message}");
            }
        }
        return folder;
    }
}

/// <summary>
/// S9: one driver run at a time on the machine, by a named mutex. A mutex belongs to the thread that took it, and a run starts
/// on one thread and ends on another, so a thread of its own takes the mutex, holds it and lets it go. A driver that dies
/// holding it leaves it abandoned, which the next driver takes.
/// </summary>
public sealed class RunLock : IDisposable
{
    public const string DefaultName = @"Global\FlaUI.Mcp.Game.Driver";

    private readonly ManualResetEventSlim _release = new();
    private readonly Thread? _thread;

    private RunLock(Thread thread) => _thread = thread;

    /// <summary>The lock, or null when another driver holds it.</summary>
    public static RunLock? TryAcquire(string name = DefaultName)
    {
        var acquired = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        RunLock? owner = null;
        var thread = new Thread(() =>
        {
            using var mutex = new Mutex(false, name);
            bool held;
            try
            {
                held = mutex.WaitOne(0);
            }
            catch (AbandonedMutexException)
            {
                held = true;
            }
            acquired.SetResult(held);
            if (!held) return;
            owner!._release.Wait();
            mutex.ReleaseMutex();
        }) { IsBackground = true, Name = "game-driver-run-lock" };
        owner = new RunLock(thread);
        thread.Start();
        return acquired.Task.GetAwaiter().GetResult() ? owner : null;
    }

    public void Dispose()
    {
        _release.Set();
        _thread?.Join(2000);
    }
}
