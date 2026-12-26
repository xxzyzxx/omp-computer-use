using System.ComponentModel;
using System.Globalization;
using System.Text;

namespace PlaywrightWindows.Mcp.Core;

/// <summary>
/// What a copy of the host's executable started with <see cref="InputWatchdog.Argument"/> runs (the host's entry
/// point calls <see cref="Run"/> before any other setup, so it starts fast and stays small). Two copies run in a
/// row. The one the host started is the starter: it starts the second copy with the same stdin and exits with
/// that copy's process id, so the copy's parent is gone before the host sends its first down event; the copy
/// inherits the starter's job, which is not the host's when the host's job allowed breakaway. The second copy is
/// the watchdog: it reads the host's held-set lines and remembers the last one. End of input means the host is
/// gone (clean exit, crash, TerminateProcess, a kill of its process tree, its job closed): it then releases,
/// newest first, every item of that last set Windows still reports down, with the same kind of event it was
/// pressed with and the injector's signature (so other instances do not count the releases as the user), and
/// exits. Its exit code is the number of items it released.
/// </summary>
public static class InputWatchdogProcess
{
    /// <summary>Set by the starter for the copy it starts, to its own process id: the copy is the watchdog.</summary>
    internal const string StarterVariable = "INPUT_WATCHDOG_STARTER";

    private const uint MAPVK_VK_TO_VSC = 0, MAPVK_VSC_TO_VK_EX = 3;

    /// <summary>The whole watchdog process: the starter's work or the watchdog's. Returns the process exit code.</summary>
    public static int Run()
    {
        var starter = Environment.GetEnvironmentVariable(StarterVariable);
        if (starter == null || !IsWatchdog(starter, Native.GetParentProcessId((uint)Environment.ProcessId))) return StartWatchdog();
        using var input = new StreamReader(Console.OpenStandardInput(), Encoding.ASCII);
        return Watch(input, IsDown, item => Injector.Send(ReleaseInput(item)));
    }

    /// <summary>
    /// True when the starter variable names this process's parent: a starter started it. A variable left in an
    /// environment a host inherited names another process, so that host's copy still starts as a starter. Pure;
    /// unit-tested.
    /// </summary>
    internal static bool IsWatchdog(string? starter, uint parentProcessId)
        => parentProcessId != 0 && starter == parentProcessId.ToString(CultureInfo.InvariantCulture);

    /// <summary>
    /// The watchdog's process id from the starter's exit code: positive is a process id; zero or negative (the
    /// negated Win32 error of a failed start, or the code of a crash) is none. Pure; unit-tested.
    /// </summary>
    internal static int? WatchdogId(uint starterExitCode) => (int)starterExitCode > 0 ? (int)starterExitCode : null;

    /// <summary>The starter's work: start the watchdog with this process's stdin and exit with its process id.</summary>
    private static int StartWatchdog()
    {
        Environment.SetEnvironmentVariable(StarterVariable, Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
        try
        {
            var watchdog = InputWatchdogLaunch.Start(Environment.ProcessPath!, Native.GetStdHandle(Native.STD_INPUT_HANDLE), leaveJob: false);
            Native.CloseHandle(watchdog.hThread);
            Native.CloseHandle(watchdog.hProcess);
            return watchdog.dwProcessId;
        }
        catch (Win32Exception ex)
        {
            return -ex.NativeErrorCode;
        }
    }

    /// <summary>Reads to the end of <paramref name="input"/>, then releases what the last line still holds. Returns how many items were released.</summary>
    public static int Watch(TextReader input, Func<HeldItem, bool> isDown, Action<HeldItem> release)
    {
        var last = "";
        try
        {
            for (var line = input.ReadLine(); line != null; line = input.ReadLine()) last = line;
        }
        catch (IOException)
        {
            // A broken pipe is the end of input too: the host is gone either way.
        }
        var plan = ReleasePlan(last, isDown);
        foreach (var item in plan)
        {
            try { release(item); } catch (Exception) { /* release the rest regardless */ }
        }
        return plan.Count;
    }

    /// <summary>The items of <paramref name="lastLine"/> that <paramref name="isDown"/> reports down, newest first. Pure; unit-tested.</summary>
    public static IReadOnlyList<HeldItem> ReleasePlan(string? lastLine, Func<HeldItem, bool> isDown)
    {
        var items = HeldLine.Parse(lastLine);
        var plan = new List<HeldItem>(items.Count);
        for (var i = items.Count - 1; i >= 0; i--)
        {
            if (isDown(items[i])) plan.Add(items[i]);
        }
        return plan;
    }

    /// <summary>
    /// The virtual key GetAsyncKeyState is asked about: the key itself, the physical button, or what the active
    /// layout maps a scan code to. 0 when a scan code maps to nothing.
    /// </summary>
    internal static int ProbeKey(HeldItem item) => item.Kind == HeldKind.ScanKey
        ? (int)Native.MapVirtualKeyW(item.Extended ? 0xE000u | item.Code : item.Code, MAPVK_VSC_TO_VK_EX)
        : item.Code;

    /// <summary>A scan code with no virtual key cannot be asked about and is released anyway: an extra up is harmless.</summary>
    private static bool IsDown(HeldItem item)
    {
        var vk = ProbeKey(item);
        return vk == 0 || (Native.GetAsyncKeyState(vk) & 0x8000) != 0;
    }

    /// <summary>The up event that mirrors the item's down event (unsigned; <see cref="Injector.Send"/> signs it). Pure; unit-tested.</summary>
    internal static Native.INPUT ReleaseInput(HeldItem item)
    {
        var extended = item.Extended ? Native.KEYEVENTF_EXTENDEDKEY : 0u;
        return item.Kind switch
        {
            HeldKind.Key => Keyboard(item.Code, (ushort)Native.MapVirtualKeyW(item.Code, MAPVK_VK_TO_VSC), Native.KEYEVENTF_KEYUP | extended),
            HeldKind.ScanKey => Keyboard(0, item.Code, Native.KEYEVENTF_SCANCODE | Native.KEYEVENTF_KEYUP | extended),
            _ => item.Code switch
            {
                Native.VK_RBUTTON => Mouse(Native.MOUSEEVENTF_RIGHTUP),
                Native.VK_MBUTTON => Mouse(Native.MOUSEEVENTF_MIDDLEUP),
                Native.VK_XBUTTON1 => Mouse(Native.MOUSEEVENTF_XUP, Native.XBUTTON1),
                Native.VK_XBUTTON2 => Mouse(Native.MOUSEEVENTF_XUP, Native.XBUTTON2),
                _ => Mouse(Native.MOUSEEVENTF_LEFTUP)
            }
        };
    }

    private static Native.INPUT Keyboard(ushort vk, ushort scan, uint flags) => new()
    {
        type = Native.INPUT_KEYBOARD,
        U = new Native.InputUnion { ki = new Native.KEYBDINPUT { wVk = vk, wScan = scan, dwFlags = flags } }
    };

    private static Native.INPUT Mouse(uint flags, uint data = 0) => new()
    {
        type = Native.INPUT_MOUSE,
        U = new Native.InputUnion { mi = new Native.MOUSEINPUT { mouseData = data, dwFlags = flags } }
    };
}
