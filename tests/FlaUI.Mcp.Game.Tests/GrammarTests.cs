using System.Drawing;
using PlaywrightWindows.Mcp.Game;

namespace FlaUI.Mcp.Game.Tests;

/// <summary>The action grammar (A1 to A7), the key policy (S7), the frame geometry and the configuration.</summary>
public class GrammarTests
{
    private static readonly ActionRules Rules = new() { FrameWidth = 448, FrameHeight = 256 };

    private static ParsedAction Ok(string line, ActionRules? rules = null)
    {
        var outcome = ActionParser.Parse(line, rules ?? Rules);
        Assert.True(outcome.Ok, $"'{line}' was rejected: {outcome.Error} ({outcome.Reason})");
        return outcome.Action!;
    }

    private static string Bad(string line, ActionRules? rules = null)
    {
        var outcome = ActionParser.Parse(line, rules ?? Rules);
        Assert.False(outcome.Ok, $"'{line}' was accepted.");
        return outcome.Error!;
    }

    [Fact]
    public void AStateLine_NamesTheCompleteInput()
    {
        var action = Ok("w shift tap space +12 -3 # door on the left");
        Assert.Equal(ActionKind.State, action.Kind);
        Assert.Equal(new[] { "w", "shift" }, action.Keys.Select(k => k.Name));
        Assert.Equal(new[] { "space" }, action.TapKeys.Select(k => k.Name));
        Assert.Equal((120, -30), action.Look);
        Assert.Equal("door on the left", action.Note);

        var state = action.ToState(lookMs: 100, ttlMs: 700);
        Assert.Equal(new[] { "w", "shift" }, state.Keys.Select(k => k.Name));
        Assert.Equal(700, state.TtlMs);
        Assert.Equal(120, state.Look!.Dx);
        Assert.Equal(-30, state.Look.Dy);
        Assert.Equal(100, state.Look.Ms);
    }

    [Fact]
    public void ALook_NeedsASignOnDx_AndTakesDyWithout()
    {
        Assert.Equal((50, 0), Ok("w +5 0").Look);
        Assert.Equal((-50, 20), Ok("-5 +2").Look);
        Assert.Null(Ok("w +0 -0").Look);
        Assert.Equal("missing_argument", Bad("w +5"));
        Assert.Equal("extra_argument", Bad("w +5 -3 a"));
        Assert.Equal("look_too_large", Bad("+100 0"));
        // Two digits without a sign are the digit keys, not a look.
        Assert.Equal(new[] { "1", "2" }, Ok("1 2").Keys.Select(k => k.Name));
    }

    [Theory]
    [InlineData("lmb", "lmb")]
    [InlineData("w rmb", "rmb")]
    public void Buttons_AreHeldLikeKeys(string line, string button)
        => Assert.Contains(button, Ok(line).Buttons.Select(ActionGrammar.ButtonName));

    [Fact]
    public void KeepWaitDoneAndFail()
    {
        Assert.Equal(ActionKind.Keep, Ok(".").Kind);
        Assert.Equal(ActionKind.Wait, Ok(" wait ").Kind);
        Assert.Equal(ActionKind.Done, Ok("done reached the exit").Kind);
        Assert.Equal(ActionKind.Fail, Ok("fail stuck at the door").Kind);
    }

    [Fact]
    public void PointerActions_StayInsideTheFrame_InEitherSpace()
    {
        var click = Ok("click 224 128");
        Assert.Equal(ActionKind.Pointer, click.Kind);
        Assert.Equal(PointerKind.Click, click.Pointer);
        Assert.Equal((224d, 128d), (click.X, click.Y));
        Assert.Equal("outside_frame", Bad("click 448 10"));
        Assert.Equal("outside_frame", Bad("click 10 256"));
        Assert.Equal("missing_argument", Bad("click 10"));

        var thousand = Rules with { PointerSpace = ActionRules.ThousandSpace };
        var middle = Ok("move 500 500", thousand);
        Assert.InRange(middle.X, 223, 225);
        Assert.InRange(middle.Y, 127, 129);
        Assert.Equal("outside_frame", Bad("click 1001 0", thousand));
    }

    [Theory]
    [InlineData("lwin")]
    [InlineData("win")]
    [InlineData("printscreen")]
    [InlineData("alt tab")]
    [InlineData("alt f4")]
    [InlineData("ctrl esc")]
    [InlineData("alt esc")]
    [InlineData("ctrl alt delete")]
    [InlineData("tap lwin")]
    public void S7_KeysTheModelMayNeverSend(string line) => Assert.Contains(Bad(line), new[] { "forbidden_key", "forbidden_combo" });

    [Fact]
    public void S7_TheKillChordIsRefused()
    {
        var rules = Rules with { VirtualKeyOf = key => key.Name switch { "ctrl" => 0x11u, "alt" => 0x12u, "esc" => 0x1Bu, _ => 0u }, IsKillChord = (_, vk) => vk == 0x1B };
        Assert.False(ActionParser.Parse("ctrl alt esc", rules).Ok);
    }

    [Fact]
    public void S7_AllowKeysNarrows_AndTextNeedsThePermission()
    {
        var (allowed, unknown) = ActionRules.Allowed(new[] { "w", "lshift", "lmb", "nonsense" });
        Assert.Equal(new[] { "nonsense" }, unknown);
        var narrow = Rules with { AllowKeys = allowed };
        Ok("w shift lmb", narrow);
        Assert.Equal("key_not_allowed", Bad("a", narrow));
        Assert.Equal("key_not_allowed", Bad("rclick 10 10", narrow));
        Ok("click 10 10", narrow);

        Assert.NotEqual(ActionKind.Type, ActionParser.Parse("type hello", Rules).Action?.Kind);
        Assert.Equal(ActionKind.Type, Ok("type hello world", Rules with { AllowText = true }).Kind);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("jump over the wall")]
    [InlineData("{\"keys\":[\"w\"]}")]
    [InlineData("w tap")]
    [InlineData("w tap w")]
    [InlineData("click a b")]
    public void UnreadableLines_AreNamedErrors(string line) => Assert.False(string.IsNullOrEmpty(Bad(line)));

    [Fact]
    public void TheParserIsTotal()
    {
        var random = new Random(20261226);
        var words = new[] { "w", "a", "shift", "tap", "click", "rclick", "move", "done", "fail", "type", ".", "wait", "#", "+5", "-99", "+1000", "0", "448", "lmb", "esc",
            "ctrl", "alt", "f4", "\t", "é", "💥", "--", "+", "-", "+ 5", "9999999999999999999999", "\0", "\"", "{", "win", "tab" };
        for (var i = 0; i < 20000; i++)
        {
            var line = string.Join(random.Next(4) == 0 ? "" : " ", Enumerable.Range(0, random.Next(0, 9)).Select(_ => words[random.Next(words.Length)]));
            if (random.Next(5) == 0) line = new string(Enumerable.Range(0, random.Next(0, 400)).Select(_ => (char)random.Next(1, 0x3000)).ToArray());
            var outcome = ActionParser.Parse(line, Rules);
            Assert.True(outcome.Ok ^ outcome.Error != null, line);
            if (outcome.Action is { Kind: ActionKind.State } state) state.ToState(100, 1000);
            if (outcome.Action is { Kind: ActionKind.Pointer } p) Assert.True(p.X >= 0 && p.X < 448 && p.Y >= 0 && p.Y < 256, line);
        }
        Assert.False(ActionParser.Parse(null, Rules).Ok);
    }

    [Fact]
    public void TheSystemPrompt_IsWrittenFromTheGrammar_AndItsExamplesParse()
    {
        var prompt = SystemPrompt.Build(Rules, "A test scene.");
        Assert.Contains("A test scene.", prompt);
        Assert.DoesNotContain("type <text>", prompt);
        Assert.Contains("type <text>", SystemPrompt.Build(Rules with { AllowText = true }, null));
        Assert.Contains("1000 1000", SystemPrompt.Build(Rules with { PointerSpace = ActionRules.ThousandSpace }, null));
        foreach (var example in new[] { "w shift", "w +12 -3", "w tap space", ".", "wait" }) Ok(example);
        Assert.True(prompt.Length < 1600, $"The system prompt has {prompt.Length} characters.");
        // A narrowed key list is the one the prompt names.
        var narrow = SystemPrompt.Build(Rules with { AllowKeys = ActionRules.Allowed(new[] { "w", "a" }).Allowed }, null);
        Assert.Contains("Keys: w a\n", narrow.Replace("a w", "w a"));
        Assert.DoesNotContain("rclick", narrow);
    }

    [Theory]
    [InlineData(1280, 720, 448, 32, 448, 256)]
    [InlineData(3840, 2160, 448, 32, 448, 256)]
    [InlineData(1280, 720, 896, 32, 896, 512)]
    [InlineData(1024, 768, 448, 32, 448, 320)]
    [InlineData(2560, 1080, 448, 32, 448, 192)]
    public void FrameGeometry_PutsBothSidesOnTheGrid_WithoutStretching(int cw, int ch, int width, int grid, int w, int h)
    {
        var geometry = FrameGeometry.For(new Size(cw, ch), width, grid);
        Assert.Equal((w, h), (geometry.Width, geometry.Height));
        var shown = geometry.Crop?.Size ?? new Size(cw, ch);
        Assert.InRange((double)shown.Width / shown.Height / ((double)w / h), 0.99, 1.01);
        if (geometry.Crop is { } crop) Assert.True(crop.X >= 0 && crop.Y >= 0 && crop.Right <= cw && crop.Bottom <= ch);
    }

    [Fact]
    public void Config_DefaultsClampsAndCaps()
    {
        var notes = new List<string>();
        var config = GameDriverConfig.Parse("""{ "yolo": true, "gameDriver": { "frameWidth": 100000, "deadManMs": 5, "engine": { "url": " http://localhost:1 " }, "pointerSpace": "1000" } }""");
        config.Normalize(notes);
        Assert.Equal(4096, config.FrameWidth);
        Assert.Equal(100, config.DeadManMs);
        Assert.Equal("http://localhost:1", config.Engine.Url);
        Assert.Equal("1000", config.PointerSpace);
        Assert.Equal(2, notes.Count);
        Assert.Equal(32, new GameDriverConfig().FrameGrid);

        Assert.Equal(600, GameDriverConfig.Cap(600, null));
        Assert.Equal(60, GameDriverConfig.Cap(600, 60));
        Assert.Equal(600, GameDriverConfig.Cap(600, 6000));
        Assert.Equal(60, GameDriverConfig.Cap(0, 60));
    }

    [Theory]
    [InlineData("http://127.0.0.1:8080", true)]
    [InlineData("http://localhost:8080/", true)]
    [InlineData("http://[::1]:8080", true)]
    [InlineData("http://192.168.0.10:8080", false)]
    [InlineData("https://api.example.org", false)]
    [InlineData("ftp://127.0.0.1", false)]
    public void S10_OnlyLoopbackCountsAsLocal(string url, bool local) => Assert.Equal(local, EngineKey.IsLoopback(url));

    [Fact]
    public void Notes_AreBounded_AndARepeatedNoteAddsNothing()
    {
        var memory = new RunMemory();
        memory.AddNote("door on the left");
        memory.AddNote("door on the left");
        memory.AddNote("key in the chest");
        memory.AddNote("key in the chest");
        Assert.Equal("door on the left; key in the chest", memory.Notes);
        for (var i = 0; i < 200; i++) memory.AddNote($"note number {i} with some text");
        Assert.True(memory.Notes.Length <= 700, memory.Notes.Length.ToString());
        Assert.EndsWith("note number 199 with some text", memory.Notes);
        var carry = memory.CarryOver("reach the exit", 12, 40);
        Assert.StartsWith("goal: reach the exit", carry);
        Assert.Contains("notes: ", carry);
    }

    [Fact]
    public void TheInstructions_FitTheHost_AndTheDriverCarriesNoUiAutomation()
    {
        Assert.InRange(DriverInstructions.Build().Length, 200, DriverInstructions.MaxLength);
        var assembly = typeof(GameRun).Assembly;
        Assert.DoesNotContain(assembly.GetReferencedAssemblies(), a => a.Name!.Contains("UIA", StringComparison.OrdinalIgnoreCase) || a.Name == "FlaUI.Mcp");
        var folder = Path.GetDirectoryName(assembly.Location)!;
        var driverOutput = Path.GetFullPath(Path.Combine(folder, "..", "..", "..", "..", "..", "src", "FlaUI.Mcp.Game", "bin"));
        foreach (var name in new[] { "FlaUI.UIA3.dll", "FlaUI.UIA2.dll", "Interop.UIAutomationClient.dll", "FlaUI.Mcp.dll" })
        {
            Assert.False(File.Exists(Path.Combine(folder, name)), $"{name} is beside the driver's tests.");
            if (Directory.Exists(driverOutput)) Assert.Empty(Directory.GetFiles(driverOutput, name, SearchOption.AllDirectories));
        }
    }
}
