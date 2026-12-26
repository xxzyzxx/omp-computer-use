using System.Diagnostics;
using System.Globalization;
using System.IO.Pipes;
using System.Text;

namespace PlaywrightWindows.Mcp.Core;

/// <summary>How a held item was pressed, which is how the watchdog must release it.</summary>
public enum HeldKind
{
    /// <summary>A virtual-key event (Injector, through <see cref="HeldInput"/>).</summary>
    Key,

    /// <summary>A hardware scan-code event (<see cref="GameInput"/>).</summary>
    ScanKey,

    /// <summary>A mouse button event.</summary>
    Button
}

/// <summary>
/// A key or button this process holds down, with what a release needs to mirror the press. <see cref="Code"/>
/// is the virtual key (<see cref="HeldKind.Key"/>), the scan code (<see cref="HeldKind.ScanKey"/>) or the
/// virtual key of the physical mouse button the down event pressed (<see cref="HeldKind.Button"/>: after any
/// left/right swap, so the release is the same event and GetAsyncKeyState, which reports physical buttons,
/// probes the right one). <see cref="Extended"/> is the KEYEVENTF_EXTENDEDKEY flag of the down event.
/// </summary>
public readonly record struct HeldItem(HeldKind Kind, ushort Code, bool Extended = false);

/// <summary>
/// The watchdog's line protocol: one line is the complete held set, items separated by spaces, an empty line
/// the empty set. Items are <c>key:7E</c> / <c>key:2E:ext</c> (virtual key, hex), <c>scan:1E</c> /
/// <c>scan:4B:ext</c> (scan code, hex) and <c>button:left|right|middle|x1|x2</c>. Every line carries the
/// full state, so a lost or reordered line cannot leave the watchdog with a wrong picture for long.
/// </summary>
public static class HeldLine
{
    private static readonly string[] ButtonNames = { "", "left", "right", "", "middle", "x1", "x2" };

    public static string Format(IEnumerable<HeldItem> items)
        => string.Join(' ', items.Select(item => item.Kind switch
        {
            HeldKind.Button => "button:" + ButtonNames[item.Code],
            _ => $"{(item.Kind == HeldKind.Key ? "key" : "scan")}:{item.Code:X}{(item.Extended ? ":ext" : "")}"
        }));

    /// <summary>The items of a line in order; tokens that do not parse are skipped (the watchdog must not die on one).</summary>
    public static List<HeldItem> Parse(string? line)
    {
        var items = new List<HeldItem>();
        if (string.IsNullOrWhiteSpace(line)) return items;
        foreach (var token in line.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = token.Split(':');
            if (parts.Length < 2) continue;
            if (parts[0] == "button")
            {
                var code = Array.IndexOf(ButtonNames, parts[1]);
                if (code > 0 && parts.Length == 2) items.Add(new HeldItem(HeldKind.Button, (ushort)code));
                continue;
            }
            HeldKind? kind = parts[0] switch { "key" => HeldKind.Key, "scan" => HeldKind.ScanKey, _ => null };
            if (kind == null
                || parts.Length > 3
                || (parts.Length == 3 && parts[2] != "ext")
                || !ushort.TryParse(parts[1], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var value))
            {
                continue;
            }
            items.Add(new HeldItem(kind.Value, value, parts.Length == 3));
        }
        return items;
    }
}

/// <summary>Which tracker a held set comes from; the watchdog line is the union of both.</summary>
internal enum HeldSource
{
    Keys,
    Game
}

/// <summary>
/// The host's end of the held-input watchdog. Keys and buttons that are down are tracked only inside this
/// process, and a host ended by TerminateProcess runs no cleanup, so the first time input is about to be held a
/// copy of the host's executable is started with <see cref="Argument"/> (<see cref="InputWatchdogProcess"/>).
/// That copy is only a starter: it starts the watchdog, a second copy that reads the same pipe, and exits, so the
/// watchdog's parent is gone and a kill of the host's process tree does not reach it; the starter also leaves
/// the host's job object where the job allows that. The first hold waits until the starter has handed over.
/// After every change of the held set the complete set goes down the watchdog's stdin as one line, before a down
/// event and after an up event; when that pipe ends because the host is gone, the watchdog releases what the
/// last line still holds. A safety net, not a gate: when it cannot be started or its pipe breaks, one line
/// goes to stderr, the input is sent anyway, and the next hold starts it again.
/// </summary>
public sealed class InputWatchdog : IDisposable
{
    /// <summary>The hidden command-line argument a host's entry point dispatches on before any other setup.</summary>
    public const string Argument = "--input-watchdog";

    /// <summary>How long a first hold waits for the starter to hand over; it normally takes one runtime start.</summary>
    private const uint HandOverMs = 2000;

    /// <summary>
    /// The watchdog the host's entry point attached. Null in-process (the test graphs, where
    /// Environment.ProcessPath is the test host) and with <c>inputWatchdog: false</c>: nothing is started then.
    /// </summary>
    public static InputWatchdog? Current { get; set; }

    private enum State
    {
        NotStarted,
        Running,
        Failed
    }

    private readonly Func<(TextWriter Input, Process? Process)> _start;
    private readonly object _lock = new();
    private IReadOnlyList<HeldItem> _keys = Array.Empty<HeldItem>();
    private IReadOnlyList<HeldItem> _game = Array.Empty<HeldItem>();
    private TextWriter? _input;
    private Process? _process;
    private State _state = State.NotStarted;
    private bool _disposed;

    /// <summary>A watchdog that starts <paramref name="executable"/> (the host's own path) with <see cref="Argument"/>.</summary>
    public InputWatchdog(string executable) : this(() => Start(executable))
    {
    }

    /// <summary>Test seam: <paramref name="start"/> returns the pipe the lines go to and the process reading it, if any.</summary>
    internal InputWatchdog(Func<(TextWriter Input, Process? Process)> start) => _start = start;

    /// <summary>windows_status value: <c>not_started</c>, <c>running</c> or <c>failed</c> (also when its process died).</summary>
    public string Status
    {
        get
        {
            lock (_lock)
            {
                return _state switch
                {
                    State.NotStarted => "not_started",
                    State.Running when !Exited => "running",
                    _ => "failed"
                };
            }
        }
    }

    private bool Exited => _process?.HasExited ?? false;

    /// <summary>
    /// Records the held set of one tracker and writes the combined set. Called under the tracker's lock right
    /// before a down event and right after an up event; starts the process first when something is about to be
    /// held and no watchdog is running.
    /// </summary>
    internal void Update(HeldSource source, IReadOnlyList<HeldItem> items)
    {
        lock (_lock)
        {
            if (_disposed) return;
            if (source == HeldSource.Keys) _keys = items;
            else _game = items;
            var line = HeldLine.Format(_keys.Concat(_game));
            if (_input != null && Exited)
            {
                Fail($"process exited (code {_process!.ExitCode})");
                Close();
            }
            if (_input == null)
            {
                if (line.Length == 0) return;
                Launch();
                if (_input == null) return;
            }
            try
            {
                _input.WriteLine(line);
                _input.Flush();
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException)
            {
                Fail($"pipe broke ({ex.Message})");
                Close();
            }
        }
    }

    /// <summary>
    /// Closes the pipe. On a clean shutdown the host has released its held input first, so the last line
    /// is empty and the watchdog exits without sending anything. The process itself is never killed.
    /// </summary>
    public void Dispose()
    {
        lock (_lock)
        {
            _disposed = true;
            Close();
        }
    }

    private void Launch()
    {
        Close();
        try
        {
            (_input, _process) = _start();
            _state = State.Running;
        }
        catch (Exception ex)
        {
            Fail($"could not be started ({ex.Message})");
        }
    }

    private void Fail(string what)
    {
        if (_state != State.Failed)
        {
            Console.Error.WriteLine($"input watchdog {what}; input is sent without it, the next hold starts it again");
        }
        _state = State.Failed;
    }

    private void Close()
    {
        try { _input?.Dispose(); } catch (IOException) { /* the reader is already gone */ }
        _process?.Dispose();
        _input = null;
        _process = null;
    }

    /// <summary>
    /// Starts the watchdog: the starter gets the read end of a new pipe as its stdin and no other handle
    /// (<see cref="InputWatchdogLaunch"/>), this process keeps only the write end, which is not inheritable, so the
    /// pipe ends exactly when this process is gone.
    /// </summary>
    private static (TextWriter, Process?) Start(string executable)
    {
        var pipe = new AnonymousPipeServerStream(PipeDirection.Out, HandleInheritability.Inheritable);
        try
        {
            Native.PROCESS_INFORMATION starter;
            try
            {
                starter = InputWatchdogLaunch.Start(executable, pipe.ClientSafePipeHandle.DangerousGetHandle(), leaveJob: true);
            }
            finally
            {
                pipe.DisposeLocalCopyOfClientHandle();
            }
            var watchdog = HandOver(starter);
            return (new StreamWriter(pipe, new UTF8Encoding(false)), watchdog);
        }
        catch
        {
            pipe.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Waits until the starter has exited and opens the watchdog it started, whose process id is the starter's
    /// exit code (<see cref="InputWatchdogProcess.WatchdogId"/>). A starter that has not handed over in time is
    /// ended: nothing has been written to the pipe yet, so a watchdog it may have started reads end of input
    /// with no line and exits without sending anything.
    /// </summary>
    private static Process HandOver(Native.PROCESS_INFORMATION starter)
    {
        try
        {
            if (Native.WaitForSingleObject(starter.hProcess, HandOverMs) != Native.WAIT_OBJECT_0)
            {
                Native.TerminateProcess(starter.hProcess, 0);
                throw new TimeoutException($"its starter did not hand over within {HandOverMs} ms");
            }
            Native.GetExitCodeProcess(starter.hProcess, out var code);
            var process = Process.GetProcessById(
                InputWatchdogProcess.WatchdogId(code) ?? throw new InvalidOperationException($"its starter exited with code {(int)code}"));
            _ = process.SafeHandle; // keeps a handle open, so its exit and exit code stay readable
            return process;
        }
        finally
        {
            Native.CloseHandle(starter.hThread);
            Native.CloseHandle(starter.hProcess);
        }
    }
}
