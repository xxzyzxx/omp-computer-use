using System.Globalization;
using System.Text.Json;
using PlaywrightWindows.Mcp.Core;

namespace PlaywrightWindows.Mcp.Game;

/// <summary>
/// <c>FlaUI.Mcp.Game.exe run --window &lt;spec&gt; --goal "&lt;text&gt;" [--max-seconds n] [--max-steps n] [--engine &lt;url&gt;]
/// [--frame-width n] [--run-dir &lt;path&gt;] [--config &lt;path&gt;]</c>: the same run as game_start, from a terminal. One status line a
/// second on standard output, a summary at the end, an exit code per stop reason (<see cref="ExitCodes"/>). Ctrl+C stops the run
/// as game_stop does. While the run goes, a line <c>say &lt;text&gt;</c> on standard input is game_say: the persona's reply is
/// printed as one <c>say:</c> line.
/// </summary>
public static class CommandLine
{
    /// <summary>The exit code of each way a run can end (documented in the README).</summary>
    public static class ExitCodes
    {
        public const int Done = 0, Failed = 1, Usage = 2, Stopped = 3, KillSwitch = 4, WindowGone = 5, MaxSeconds = 6, MaxSteps = 7,
            EngineUnavailable = 8, EngineUnauthorized = 9, Error = 10, DriverBusy = 11, EngineNotLocal = 12;

        public static int For(string? stopReason) => stopReason switch
        {
            StopReasons.Done => Done,
            StopReasons.Failed => Failed,
            StopReasons.Stopped => Stopped,
            StopReasons.KillSwitch => KillSwitch,
            StopReasons.WindowGone => WindowGone,
            StopReasons.MaxSeconds => MaxSeconds,
            StopReasons.MaxSteps => MaxSteps,
            StopReasons.EngineUnavailable => EngineUnavailable,
            StopReasons.EngineUnauthorized => EngineUnauthorized,
            _ => Error
        };
    }

    public const string Usage =
        "usage: FlaUI.Mcp.Game.exe run --window <spec> --goal \"<text>\" [--max-seconds n] [--max-steps n] [--engine <url>] " +
        "[--frame-width n] [--run-dir <path>] [--config <path>]\n" +
        "         while it runs, on standard input: say <text>   (speak to the character; its reply is printed)\n" +
        "       FlaUI.Mcp.Game.exe --version\n" +
        "       FlaUI.Mcp.Game.exe            (an MCP server on stdio with game_start, game_stop, game_goal, game_say, game_status)";

    /// <summary>The parsed arguments of <c>run</c>, or the reason they do not parse.</summary>
    public sealed record Options(string? Window, string Goal, int? MaxSeconds, int? MaxSteps, string? Engine, int? FrameWidth, string? RunDir, string? Config);

    /// <summary>Parses the arguments after <c>run</c> (pure; unit-tested). Null and an error text when they are wrong.</summary>
    public static (Options? Options, string? Error) Parse(IReadOnlyList<string> args)
    {
        string? window = null, goal = null, engine = null, runDir = null, config = null;
        int? maxSeconds = null, maxSteps = null, frameWidth = null;
        for (var i = 0; i < args.Count; i++)
        {
            var name = args[i];
            if (i + 1 >= args.Count) return (null, $"{name} needs a value");
            var value = args[++i];
            switch (name)
            {
                case "--window": window = value; break;
                case "--goal": goal = value; break;
                case "--engine": engine = value; break;
                case "--run-dir": runDir = value; break;
                case "--config": config = value; break;
                case "--max-seconds" or "--max-steps" or "--frame-width":
                    if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number) || number < 0)
                    {
                        return (null, $"{name} needs a whole number, got '{value}'");
                    }
                    if (name == "--max-seconds") maxSeconds = number;
                    else if (name == "--max-steps") maxSteps = number;
                    else frameWidth = number;
                    break;
                default:
                    return (null, $"unknown argument {name}");
            }
        }
        if (string.IsNullOrWhiteSpace(goal)) return (null, "--goal is required");
        return (new Options(window, goal, maxSeconds, maxSteps, engine, frameWidth, runDir, config), null);
    }

    public static async Task<int> RunAsync(string[] args)
    {
        var (options, error) = Parse(args);
        if (options == null)
        {
            Console.Error.WriteLine(error);
            Console.Error.WriteLine(Usage);
            return ExitCodes.Usage;
        }
        await using var host = DriverHost.Create(options.Config != null ? new[] { "--config", options.Config } : Array.Empty<string>());
        foreach (var note in host.Notes) Console.Error.WriteLine($"[config] {note}");
        using var cancel = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            cancel.Cancel();
        };

        RunStatus status;
        try
        {
            status = host.Runs.Start(options.Window, options.Goal, options.MaxSeconds, options.MaxSteps,
                new RunOverrides(options.Engine, options.FrameWidth, options.RunDir));
        }
        catch (ToolException ex)
        {
            Console.Error.WriteLine($"{ex.Code}: {ex.Message}");
            return ex.Code switch
            {
                "driver_busy" => ExitCodes.DriverBusy,
                "engine_not_local" => ExitCodes.EngineNotLocal,
                _ => ExitCodes.Usage
            };
        }
        var run = host.Runs.Current!;
        Console.WriteLine($"run started on {status.Window} ({status.Profile}), folder {status.RunDir}");
        _ = Task.Run(() => ReadCommandsAsync(host, Console.In, Console.Out));
        using (cancel.Token.Register(() => run.Stop(StopReasons.Stopped, "Ctrl+C")))
        {
            while (!run.Completion.IsCompleted)
            {
                try
                {
                    await run.Completion.WaitAsync(TimeSpan.FromSeconds(1));
                }
                catch (TimeoutException)
                {
                    Console.WriteLine(Line(run.Status()));
                }
            }
        }
        var final = run.Status();
        Console.WriteLine(Line(final));
        Console.WriteLine("summary: " + JsonSerializer.Serialize(final.ToJson(), McpProtocol.JsonOptions));
        return ExitCodes.For(final.Reason);
    }

    /// <summary>
    /// The command line's standing input while a run goes: <c>say &lt;text&gt;</c> is game_say. Ends with the input (a closed or
    /// absent standard input reads as its end) and never keeps the process: it runs beside the run, not ahead of its end.
    /// </summary>
    internal static async Task ReadCommandsAsync(DriverHost host, TextReader input, TextWriter output)
    {
        try
        {
            while (await input.ReadLineAsync() is { } line)
            {
                var (text, error) = SayCommand(line);
                if (error != null) await Console.Error.WriteLineAsync(error);
                if (text == null) continue;
                try
                {
                    var result = await host.Runs.SayAsync(text, "cli");
                    await output.WriteLineAsync(SayLine(result));
                }
                catch (ToolException ex)
                {
                    await output.WriteLineAsync($"say: {ex.Code}: {ex.Message}");
                }
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
            // the input is gone
        }
    }

    /// <summary>The text of a <c>say &lt;text&gt;</c> line (pure; unit-tested): null with no error for an empty line, null with one for anything else.</summary>
    public static (string? Text, string? Error) SayCommand(string line)
    {
        var trimmed = line.Trim();
        if (trimmed.Length == 0) return (null, null);
        if (trimmed.Equals("say", StringComparison.OrdinalIgnoreCase)) return (null, "say needs text: say <what the player says>");
        if (!trimmed.StartsWith("say ", StringComparison.OrdinalIgnoreCase)) return (null, $"unknown command (only: say <text>): {trimmed}");
        return (trimmed[4..].Trim(), null);
    }

    /// <summary>The one line a <c>say</c> is answered with: the speech, the impulse and what the run did with it.</summary>
    public static string SayLine(PersonaSayResult result)
    {
        if (result.Answer is not { } answer) return "say: queued (the reply is on its way; the status line shows the run)";
        var impulse = answer.Impulse;
        var line = $"say: \"{answer.Speech}\" impulse={impulse.Kind}";
        if (impulse.Kind != PersonaPrompt.None) line += $" durability={impulse.Durability}";
        return answer.Applied != null ? line + $" applied=\"{answer.Applied}\"" : line;
    }

    /// <summary>One status line: elapsed, state, steps, rate, step time, tokens, segments, rejects, connections, last action.</summary>
    public static string Line(RunStatus s)
    {
        var median = s.StepTimes is { } times ? JsonSerializer.SerializeToElement(times).GetProperty("median").GetDouble() : 0;
        var state = s.Reason == null ? s.StateName : $"{s.StateName}({s.Reason})";
        var last = s.LastActions.Count > 0 ? s.LastActions[^1] : "";
        var line = FormattableString.Invariant(
            $"{s.ElapsedSeconds,6:0.0}s {state} steps={s.Steps} {s.StepsPerSecond:0.0}/s step={median:0}ms tokens={s.SegmentTokens}/{s.Budget} seg={s.Segments} bad={s.Unreadable} conn={s.Connections} last=\"{last}\"");
        return s.Message != null ? line + $" message=\"{s.Message}\"" : line;
    }
}
