using System.Text;
using FlaUI.Core.Input;
using FlaUI.Core.WindowsAPI;
using PlaywrightWindows.Mcp.Core;
using Xunit;

namespace FlaUI.Mcp.Tests;

/// <summary>The held-input watchdog's line protocol and release decision: pure, no process, no input.</summary>
public class InputWatchdogProtocolTests
{
    [Fact]
    public void Line_RoundTripsEveryItemKind()
    {
        var items = new List<HeldItem>
        {
            new(HeldKind.Key, 0x7E),
            new(HeldKind.Key, 0x2E, Extended: true),
            new(HeldKind.ScanKey, 0x11),
            new(HeldKind.ScanKey, 0x4D, Extended: true),
            new(HeldKind.Button, Native.VK_LBUTTON),
            new(HeldKind.Button, Native.VK_RBUTTON),
            new(HeldKind.Button, Native.VK_MBUTTON),
            new(HeldKind.Button, Native.VK_XBUTTON1),
            new(HeldKind.Button, Native.VK_XBUTTON2)
        };
        var line = HeldLine.Format(items);
        Assert.Equal("key:7E key:2E:ext scan:11 scan:4D:ext button:left button:right button:middle button:x1 button:x2", line);
        Assert.Equal(items, HeldLine.Parse(line));
    }

    [Fact]
    public void Line_EmptySetIsAnEmptyLine()
    {
        Assert.Equal("", HeldLine.Format(Array.Empty<HeldItem>()));
        Assert.Empty(HeldLine.Parse(""));
        Assert.Empty(HeldLine.Parse(null));
    }

    [Fact]
    public void Parse_SkipsTokensItCannotRead_AndKeepsTheRest()
    {
        var items = HeldLine.Parse("key:7E bogus key:ZZ scan:11:shift button:thumb key:41:ext:x scan:1D");
        Assert.Equal(new[] { new HeldItem(HeldKind.Key, 0x7E), new HeldItem(HeldKind.ScanKey, 0x1D) }, items);
    }

    [Fact]
    public void Watch_ReleasesWhatTheLastLineHolds_NewestFirst_OnlyWhatIsStillDown()
    {
        // The server held ctrl, then ctrl+shift+F15 and the left button; the last line before the end is what counts.
        var input = new StringReader("key:11\nkey:11 key:10\nkey:11 key:10 key:7E button:left\n");
        var down = new HashSet<ushort> { 0x11, 0x7E, Native.VK_LBUTTON }; // the user already let go of shift
        var released = new List<HeldItem>();

        var count = InputWatchdogProcess.Watch(input, item => down.Contains(item.Code), released.Add);

        Assert.Equal(3, count);
        Assert.Equal(new[]
        {
            new HeldItem(HeldKind.Button, Native.VK_LBUTTON),
            new HeldItem(HeldKind.Key, 0x7E),
            new HeldItem(HeldKind.Key, 0x11)
        }, released);
    }

    [Fact]
    public void Watch_AfterAnEmptyLastLine_OrNoLineAtAll_SendsNothing()
    {
        var released = new List<HeldItem>();
        Assert.Equal(0, InputWatchdogProcess.Watch(new StringReader("key:7E\n\n"), _ => true, released.Add));
        Assert.Equal(0, InputWatchdogProcess.Watch(new StringReader(""), _ => true, released.Add));
        Assert.Empty(released);
    }

    [Fact]
    public void Watch_ReleasesTheRest_WhenOneReleaseFails()
    {
        var released = new List<HeldItem>();
        var count = InputWatchdogProcess.Watch(new StringReader("key:11 key:7E\n"), _ => true, item =>
        {
            if (item.Code == 0x7E) throw new InvalidOperationException("input blocked");
            released.Add(item);
        });
        Assert.Equal(2, count);
        Assert.Equal(new[] { new HeldItem(HeldKind.Key, 0x11) }, released);
    }

    [Fact]
    public void ReleasePlan_ProbesEveryItem_AndKeepsTheOrderNewestFirst()
    {
        var probed = new List<HeldItem>();
        var plan = InputWatchdogProcess.ReleasePlan("scan:11 button:right", item =>
        {
            probed.Add(item);
            return true;
        });
        Assert.Equal(new[] { new HeldItem(HeldKind.Button, Native.VK_RBUTTON), new HeldItem(HeldKind.ScanKey, 0x11) }, plan);
        Assert.Equal(2, probed.Count);
        Assert.Equal(Native.VK_RBUTTON, InputWatchdogProcess.ProbeKey(plan[0]));
    }
}

/// <summary>The two-step start: the command line of each copy, which copy is the watchdog, and the starter's exit code.</summary>
public class InputWatchdogStartTests
{
    [Fact]
    public void CommandLine_IsTheQuotedExecutable_AndOnlyTheHiddenArgument()
    {
        // Both copies get exactly this, so a host's `args is [InputWatchdog.Argument]` branch takes both.
        Assert.Equal("\"C:\\Program Files\\Host\\Host.exe\" --input-watchdog", InputWatchdogLaunch.CommandLine(@"C:\Program Files\Host\Host.exe"));
    }

    [Fact]
    public void IsWatchdog_OnlyWhenTheStarterVariableNamesTheParent()
    {
        Assert.True(InputWatchdogProcess.IsWatchdog("4712", 4712));
        Assert.False(InputWatchdogProcess.IsWatchdog(null, 4712));   // started by a host: the starter
        Assert.False(InputWatchdogProcess.IsWatchdog("4712", 9100)); // a variable a host inherited names another process
        Assert.False(InputWatchdogProcess.IsWatchdog("0", 0));       // the parent could not be read
        Assert.False(InputWatchdogProcess.IsWatchdog(" 4712", 4712));
    }

    [Fact]
    public void WatchdogId_IsThePositiveExitCode_AndNothingElse()
    {
        Assert.Equal(25484, InputWatchdogProcess.WatchdogId(25484));
        Assert.Null(InputWatchdogProcess.WatchdogId(0));
        Assert.Null(InputWatchdogProcess.WatchdogId(unchecked((uint)-87)));  // the starter's negated Win32 error
        Assert.Null(InputWatchdogProcess.WatchdogId(0xE0434352));            // an unhandled .NET exception
        Assert.Null(InputWatchdogProcess.WatchdogId(0xC0000005));            // an access violation
    }
}

/// <summary>
/// The server side against a fake pipe and the injector's recording sink: lazy start, the line before every
/// down event and after every up event, the release mirroring the press, and the failure policy.
/// </summary>
[Collection(InjectorSinkCollection.Name)]
public class InputWatchdogServerTests : IDisposable
{
    private readonly List<string> _log = new();
    private readonly List<Native.INPUT> _sent = new();
    private int _starts;
    private bool _failStart;

    /// <summary>A pipe end that records each line into the shared log, or throws like a broken pipe.</summary>
    private sealed class LogWriter : TextWriter
    {
        private readonly List<string> _log;

        public LogWriter(List<string> log) => _log = log;

        public bool Broken { get; set; }

        public override Encoding Encoding => Encoding.UTF8;

        public override void WriteLine(string? value)
        {
            if (Broken) throw new IOException("The pipe is being closed.");
            _log.Add("line:" + value);
        }

        protected override void Dispose(bool disposing) => _log.Add("closed");
    }

    private LogWriter? _writer;

    public InputWatchdogServerTests()
    {
        HeldInput.ReleaseAll();
        GameInput.ReleaseAll();
        Injector.Sink = inputs =>
        {
            foreach (var input in inputs)
            {
                _sent.Add(input);
                _log.Add("input:" + Describe(input));
            }
        };
        InputWatchdog.Current = new InputWatchdog(() =>
        {
            _starts++;
            if (_failStart) throw new System.ComponentModel.Win32Exception(2, "The system cannot find the file specified.");
            _writer = new LogWriter(_log);
            return (_writer, null);
        });
    }

    public void Dispose()
    {
        InputWatchdog.Current?.Dispose();
        InputWatchdog.Current = null;
        HeldInput.ReleaseAll();
        GameInput.ReleaseAll();
        Injector.Sink = null;
    }

    private static string Describe(Native.INPUT input)
    {
        if (input.type == Native.INPUT_MOUSE) return $"mouse {input.U.mi.dwFlags:X}";
        return (input.U.ki.dwFlags & Native.KEYEVENTF_KEYUP) != 0 ? "up" : "down";
    }

    [Fact]
    public void NothingHeld_StartsNoWatchdog()
    {
        Injector.Tap(VirtualKeyShort.F15);
        Injector.TypeUnicode("a");
        Injector.TypeWithKeys('A');
        Assert.Equal(0, _starts);
        Assert.Equal("not_started", InputWatchdog.Current!.Status);
    }

    [Fact]
    public void FirstHold_StartsTheWatchdogOnce_AndEveryLineIsTheWholeSet_BeforeDownAfterUp()
    {
        HeldInput.Press(VirtualKeyShort.CONTROL);
        HeldInput.Press(VirtualKeyShort.F15);
        HeldInput.Release(VirtualKeyShort.F15);
        HeldInput.Release(VirtualKeyShort.CONTROL);

        Assert.Equal(1, _starts);
        Assert.Equal("running", InputWatchdog.Current!.Status);
        Assert.Equal(new[]
        {
            "line:key:11", "input:down",
            "line:key:11 key:7E", "input:down",
            "input:up", "line:key:11",
            "input:up", "line:"
        }, _log);
    }

    [Fact]
    public void ClickAndDragButtons_AndGameInput_ShareOneLine()
    {
        HeldInput.MouseDown(MouseButton.Left);
        GameInput.KeyDown(ScanCodes.Require("w"));
        GameInput.ButtonDown(GameButton.Right);
        var button = HeldLine.Format(new[] { Injector.HeldButton(MouseButton.Left) });
        Assert.Contains($"line:{button} scan:11 button:right", _log);

        GameInput.ReleaseAll();
        Assert.Equal("line:" + button, _log.Last(l => l.StartsWith("line:")));
        HeldInput.MouseUp(MouseButton.Left);
        Assert.Equal("line:", _log[^1]);
    }

    [Fact]
    public void ReleaseInput_MirrorsThePress_ForEveryKind()
    {
        // Virtual keys, plain and extended.
        foreach (var key in new[] { VirtualKeyShort.F15, VirtualKeyShort.DELETE })
        {
            _sent.Clear();
            HeldInput.Press(key);
            var down = _sent.Single().U.ki;
            var up = InputWatchdogProcess.ReleaseInput(Injector.HeldKey(key)).U.ki;
            Assert.Equal((down.wVk, down.wScan, down.dwFlags | Native.KEYEVENTF_KEYUP), (up.wVk, up.wScan, up.dwFlags));
            HeldInput.Release(key);
        }

        // Scan-code keys, plain and extended.
        foreach (var name in new[] { "w", "right" })
        {
            _sent.Clear();
            var key = ScanCodes.Require(name);
            GameInput.KeyDown(key);
            var down = _sent.Single().U.ki;
            var up = InputWatchdogProcess.ReleaseInput(new HeldItem(HeldKind.ScanKey, key.Code, key.Extended)).U.ki;
            Assert.Equal((down.wVk, down.wScan, down.dwFlags | Native.KEYEVENTF_KEYUP), (up.wVk, up.wScan, up.dwFlags));
            GameInput.KeyUp(key);
        }

        // Buttons: the release is the up event of the physical button the down event pressed.
        foreach (var button in new[] { MouseButton.Left, MouseButton.Right, MouseButton.Middle, MouseButton.XButton1, MouseButton.XButton2 })
        {
            _sent.Clear();
            HeldInput.MouseDown(button);
            HeldInput.MouseUp(button);
            var upEvent = _sent.Last().U.mi;
            var released = InputWatchdogProcess.ReleaseInput(Injector.HeldButton(button)).U.mi;
            Assert.Equal((upEvent.dwFlags, upEvent.mouseData), (released.dwFlags, released.mouseData));
        }
    }

    [Fact]
    public void StartFailure_SendsTheInputAnyway_AndTheNextHoldTriesAgain()
    {
        _failStart = true;
        HeldInput.Press(VirtualKeyShort.F15);
        Assert.Contains("input:down", _log);
        Assert.Equal("failed", InputWatchdog.Current!.Status);
        HeldInput.Release(VirtualKeyShort.F15);
        Assert.Equal(1, _starts);   // releasing to an empty set starts nothing

        _failStart = false;
        HeldInput.Press(VirtualKeyShort.F15);
        Assert.Equal(2, _starts);
        Assert.Equal("running", InputWatchdog.Current.Status);
        Assert.Contains("line:key:7E", _log);
    }

    [Fact]
    public void BrokenPipe_SendsTheInputAnyway_AndTheNextHoldStartsANewWatchdog()
    {
        HeldInput.Press(VirtualKeyShort.F15);
        _writer!.Broken = true;
        HeldInput.Release(VirtualKeyShort.F15);
        Assert.Equal("input:up", _log[^2]);
        Assert.Equal("closed", _log[^1]);
        Assert.Equal("failed", InputWatchdog.Current!.Status);

        HeldInput.Press(VirtualKeyShort.F15);
        Assert.Equal(2, _starts);
        Assert.Equal(new[] { "line:key:7E", "input:down" }, _log.TakeLast(2));
    }

    [Fact]
    public void Dispose_ClosesThePipe_AfterTheServerReleasedEverything()
    {
        HeldInput.Press(VirtualKeyShort.F15);
        HeldInput.ReleaseAll();
        InputWatchdog.Current!.Dispose();
        Assert.Equal(new[] { "line:", "closed" }, _log.TakeLast(2));
    }
}
