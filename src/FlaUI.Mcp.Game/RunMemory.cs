using System.Text;

namespace PlaywrightWindows.Mcp.Game;

/// <summary>
/// What a run remembers across context segments (section 7): the model's latest notes (A4, a bounded number of characters,
/// oldest dropped first) and its last few action lines. At a segment start the next turn's text is the carry-over: the goal,
/// the notes, the last actions and how long the run has been going.
/// </summary>
public sealed class RunMemory
{
    public const int NoteChars = 300, RecentActions = 5;

    private readonly Queue<string> _recent = new();
    private string _notes = "";

    public string Notes => _notes;

    public IReadOnlyCollection<string> Recent => _recent;

    public void AddNote(string? note)
    {
        if (string.IsNullOrWhiteSpace(note)) return;
        // A model that repeats its note every step adds nothing.
        if (_notes.Length > 0 && (_notes.Equals(note.Trim(), StringComparison.Ordinal) || _notes.EndsWith("; " + note.Trim(), StringComparison.Ordinal))) return;
        var joined = _notes.Length == 0 ? note.Trim() : _notes + "; " + note.Trim();
        if (joined.Length > NoteChars)
        {
            // Drop whole older notes first, then cut the front of what is left.
            var cut = joined.Length - NoteChars;
            var next = joined.IndexOf("; ", cut, StringComparison.Ordinal);
            joined = next >= 0 && next + 2 < joined.Length ? joined[(next + 2)..] : joined[cut..];
        }
        _notes = joined;
    }

    public void AddAction(string line)
    {
        _recent.Enqueue(line.Length <= 80 ? line : line[..80]);
        while (_recent.Count > RecentActions) _recent.Dequeue();
    }

    /// <summary>The text of a segment's first turn: goal, notes, last actions and elapsed time, one per line.</summary>
    public string CarryOver(string goal, double elapsedSeconds, int steps)
    {
        var b = new StringBuilder();
        b.Append("goal: ").Append(goal);
        if (_notes.Length > 0) b.Append("\nnotes: ").Append(_notes);
        if (_recent.Count > 0) b.Append("\nlast actions: ").Append(string.Join(" | ", _recent));
        if (steps > 0) b.Append($"\nrunning for {elapsedSeconds:0} s, {steps} steps");
        return b.ToString();
    }
}

/// <summary>
/// Step times of a run: the newest <see cref="Capacity"/> steps' stage times and end timestamps, from which the status takes
/// medians, p90 and steps a second over the last 10 s. Adding a step allocates nothing.
/// </summary>
public sealed class StepStats
{
    public const int Capacity = 512;

    private readonly StepStages[] _stages = new StepStages[Capacity];
    private readonly long[] _ends = new long[Capacity];
    private int _count, _next;

    public int Count => _count;

    public void Add(StepStages stages, long endTimestamp)
    {
        _stages[_next] = stages;
        _ends[_next] = endTimestamp;
        _next = (_next + 1) % Capacity;
        if (_count < Capacity) _count++;
    }

    /// <summary>Steps that ended in the last <paramref name="windowMs"/> per second (over the run's age when it is younger).</summary>
    public double StepsPerSecond(long now, long frequency, double windowMs, double runAgeMs)
    {
        var since = now - (long)(windowMs * frequency / 1000);
        var n = 0;
        for (var i = 0; i < _count; i++)
        {
            if (_ends[i] >= since) n++;
        }
        var span = Math.Min(windowMs, runAgeMs);
        return span <= 0 ? 0 : n * 1000.0 / span;
    }

    /// <summary>Median and p90 of the whole step and the median of each stage, in ms; null without steps.</summary>
    public object? Summary()
    {
        if (_count == 0) return null;
        var buffer = new double[_count];
        double Pick(Func<StepStages, double> select, double quantile)
        {
            for (var i = 0; i < _count; i++) buffer[i] = select(_stages[i]);
            Array.Sort(buffer, 0, _count);
            var index = Math.Clamp((int)Math.Ceiling(quantile * _count) - 1, 0, _count - 1);
            return Math.Round(buffer[index], 1);
        }
        return new
        {
            median = Pick(s => s.Total, 0.5),
            p90 = Pick(s => s.Total, 0.9),
            stages = new
            {
                frame_wait = Pick(s => s.FrameWait, 0.5),
                capture = Pick(s => s.Capture, 0.5),
                encode = Pick(s => s.Encode, 0.5),
                first_token = Pick(s => s.FirstToken, 0.5),
                decode = Pick(s => s.Decode, 0.5),
                apply = Pick(s => s.Apply, 0.5),
                rest = Pick(s => s.Rest, 0.5)
            },
            samples = _count
        };
    }
}
