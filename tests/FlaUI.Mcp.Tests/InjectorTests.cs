using System.Drawing;
using System.Drawing.Imaging;
using System.Text.Json;
using FlaUI.Core.Input;
using FlaUI.Core.WindowsAPI;
using PlaywrightWindows.Mcp;
using PlaywrightWindows.Mcp.Core;
using PlaywrightWindows.Mcp.Safety;
using Xunit;

namespace FlaUI.Mcp.Tests;

public class PointerPathTests
{
    [Theory]
    [InlineData(0.5, 1.0, 0)]      // already there
    [InlineData(1, 1.0, 50)]       // shortest move
    [InlineData(200, 1.0, 100)]    // half of a long move
    [InlineData(400, 1.0, 150)]    // a long move
    [InlineData(5000, 1.0, 150)]   // capped
    [InlineData(600, 3.0, 100)]    // 300% display: 600 physical px are 200 logical
    [InlineData(1200, 3.0, 150)]
    [InlineData(400, 3.0, 83)]
    public void Duration_ScalesWithLogicalDistance(double distance, double dpiScale, int expectedMs)
    {
        Assert.Equal(expectedMs, PointerPath.DurationMs(distance, dpiScale));
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(50, 7)]
    [InlineData(150, 19)]
    public void Steps_AreAboutEightMillisecondsApart(int durationMs, int steps)
    {
        Assert.Equal(steps, PointerPath.StepsFor(durationMs));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(7)]
    [InlineData(19)]
    [InlineData(100)]
    public void Points_EndExactlyOnTargetAndNeverOvershoot(int steps)
    {
        var from = new Point(-1200, 2100);
        var to = new Point(3711, -37);
        var points = PointerPath.Points(from, to, steps);

        Assert.Equal(steps, points.Length);
        Assert.Equal(to, points[^1]);
        var previous = from;
        foreach (var p in points)
        {
            Assert.InRange(p.X, previous.X, to.X);   // x only grows towards the target
            Assert.InRange(p.Y, to.Y, previous.Y);   // y only shrinks towards it
            previous = p;
        }
    }

    [Fact]
    public void Ease_IsCubicInOut()
    {
        Assert.Equal(0, PointerPath.Ease(0));
        Assert.Equal(1, PointerPath.Ease(1));
        Assert.Equal(0.5, PointerPath.Ease(0.5), 6);
        Assert.Equal(4 * 0.25 * 0.25 * 0.25, PointerPath.Ease(0.25), 6);
        Assert.Equal(1 - PointerPath.Ease(0.2), PointerPath.Ease(0.8), 6); // symmetric
        Assert.Equal(0, PointerPath.Ease(-3));
        Assert.Equal(1, PointerPath.Ease(7));
    }

    [Theory]
    [InlineData(0, 3840)]
    [InlineData(-2160, 4320)]   // second monitor above the primary
    [InlineData(-1920, 7680)]
    [InlineData(0, 1366)]
    public void Normalize_LandsOnEveryPixel(int origin, int size)
    {
        var desktop = new Rectangle(origin, origin, size, size);
        for (var offset = 0; offset < size; offset++)
        {
            var (x, y) = Injector.Normalize(new Point(origin + offset, origin + offset), desktop);
            Assert.InRange(x, 0, 65535);
            // Windows maps the normalised value back with (n * size) >> 16.
            Assert.Equal(offset, (int)(((long)x * size) >> 16));
            Assert.Equal(offset, (int)(((long)y * size) >> 16));
        }
    }
}

public class TypingPlanTests
{
    private static string Joined(IEnumerable<TypingChunk> chunks) => string.Concat(chunks.Select(c => c.Text ?? (c.Key == VirtualKeyShort.TAB ? "\t" : "\n")));

    [Fact]
    public void PlainText_SplitsAtSixteenUnits()
    {
        var chunks = TypingPlan.Chunks(new string('a', 40));
        Assert.Equal(new[] { 16, 16, 8 }, chunks.Select(c => c.Text!.Length));
        Assert.All(chunks, c => Assert.False(c.IsKey));
        Assert.Equal(40, chunks.Sum(c => c.SourceLength));
    }

    [Fact]
    public void SurrogatePair_IsNeverSplitAcrossChunks()
    {
        // 15 letters, then an emoji that needs two units: it must move to the next chunk whole.
        var text = new string('x', 15) + "😀" + "y";
        var chunks = TypingPlan.Chunks(text);
        Assert.Equal(new string('x', 15), chunks[0].Text);
        Assert.Equal("😀y", chunks[1].Text);
        Assert.All(chunks, c => Assert.False(char.IsHighSurrogate(c.Text![^1])));
        Assert.All(chunks, c => Assert.False(char.IsLowSurrogate(c.Text![0])));
    }

    [Fact]
    public void EmojiSequence_StaysInOneChunk()
    {
        const string family = "👨‍👩‍👧‍👦"; // four emoji joined by ZWJ: 11 UTF-16 units, one text element
        Assert.Equal(11, family.Length);
        var chunks = TypingPlan.Chunks(new string('x', 10) + family + new string('z', 3));
        Assert.Equal(new string('x', 10), chunks[0].Text);
        Assert.Equal(family + "zzz", chunks[1].Text);
    }

    [Fact]
    public void CombiningMarks_StayWithTheirBase()
    {
        const string e = "e\u0301"; // e + combining acute
        var text = new string('x', 15) + e;
        var chunks = TypingPlan.Chunks(text);
        Assert.Equal(new string('x', 15), chunks[0].Text);
        Assert.Equal(e, chunks[1].Text);
    }

    [Fact]
    public void OversizedCluster_SplitsBetweenCodePointsOnly()
    {
        // A letter with 20 combining marks (21 units), then a family whose four members each carry a skin
        // tone: one text element of 19 units made of surrogate pairs and joiners.
        const string family = "\U0001F468\U0001F3FB\u200D\U0001F469\U0001F3FB\u200D\U0001F467\U0001F3FB\u200D\U0001F466\U0001F3FB";
        Assert.Equal(19, family.Length);
        var cluster = "a" + string.Concat(Enumerable.Repeat("\u0301", 20)) + family;
        var chunks = TypingPlan.Chunks(cluster, maxUnits: 16);
        Assert.Equal(cluster, Joined(chunks));
        Assert.Equal(cluster.Length, chunks.Sum(c => c.SourceLength));
        Assert.All(chunks, c => Assert.InRange(c.Text!.Length, 1, 16));
        Assert.All(chunks, c => Assert.False(char.IsHighSurrogate(c.Text![^1])));
        Assert.All(chunks, c => Assert.False(char.IsLowSurrogate(c.Text![0])));
    }

    [Fact]
    public void LineBreaksAndTabs_BecomeKeys()
    {
        var chunks = TypingPlan.Chunks("ab\r\ncd\nef\rgh\tij");
        Assert.Equal(
            new[] { "ab", null, "cd", null, "ef", null, "gh", null, "ij" },
            chunks.Select(c => c.Text));
        Assert.Equal(
            new[] { VirtualKeyShort.RETURN, VirtualKeyShort.RETURN, VirtualKeyShort.RETURN, VirtualKeyShort.TAB },
            chunks.Where(c => c.IsKey).Select(c => c.Key));
        // CRLF is one Enter that consumes both characters, so the caller can resume from the right offset.
        Assert.Equal(2, chunks[1].SourceLength);
        Assert.Equal("ab\r\ncd\nef\rgh\tij".Length, chunks.Sum(c => c.SourceLength));
    }

    [Fact]
    public void EmptyText_HasNoChunks()
    {
        Assert.Empty(TypingPlan.Chunks(""));
    }
}

public class SignatureTests
{
    [Fact]
    public void OnlyInjectedAndSignedEventsAreOurs()
    {
        var signed = new IntPtr(Injector.Signature);
        Assert.True(Injector.IsOurs(injected: true, signed));
        Assert.False(Injector.IsOurs(injected: true, IntPtr.Zero));             // another program's injected input
        Assert.False(Injector.IsOurs(injected: true, new IntPtr(0xFF515700)));  // someone else's signature
        Assert.False(Injector.IsOurs(injected: false, signed));                 // hardware cannot be ours
        Assert.False(Injector.IsOurs(injected: false, IntPtr.Zero));
    }
}

[CollectionDefinition(Name, DisableParallelization = true)]
public class InjectorSinkCollection
{
    public const string Name = "Injector sink";
}

/// <summary>Tests that replace SendInput with a recording sink; they share process-wide state.</summary>
[Collection(InjectorSinkCollection.Name)]
public class InjectorSinkTests : IDisposable
{
    private readonly List<Native.INPUT> _sent = new();

    public InjectorSinkTests()
    {
        HeldInput.ReleaseAll();
        Injector.Sink = inputs => _sent.AddRange(inputs);
    }

    public void Dispose()
    {
        HeldInput.ReleaseAll();
        Injector.Sink = null;
    }

    private static IntPtr Extra(Native.INPUT input)
        => input.type == Native.INPUT_MOUSE ? input.U.mi.dwExtraInfo : input.U.ki.dwExtraInfo;

    [Fact]
    public void EveryInputIsStamped()
    {
        Injector.TypeUnicode("hé");
        Injector.Tap(VirtualKeyShort.RETURN);
        Injector.Wheel(new Point(10, 10), 3, horizontal: false);
        HeldInput.MouseDown(MouseButton.Left, default, new Point(5, 5));
        HeldInput.MouseUp(MouseButton.Left);

        Assert.NotEmpty(_sent);
        Assert.All(_sent, input => Assert.Equal(new IntPtr(Injector.Signature), Extra(input)));
    }

    [Fact]
    public void TypeUnicode_SendsDownUpPerUnitWithoutVirtualKeys()
    {
        var batches = 0;
        Injector.Sink = inputs =>
        {
            batches++;
            _sent.AddRange(inputs);
        };
        var clock = System.Diagnostics.Stopwatch.StartNew();
        Injector.TypeUnicode("a😀");
        clock.Stop();

        // One packet per SendInput call, paced: a burst of packets collapses into repeated characters in
        // Windows 11 Notepad.
        Assert.Equal(3, batches);
        Assert.True(clock.ElapsedMilliseconds >= 2 * Injector.UnicodePaceMs - 5, $"3 packets took only {clock.ElapsedMilliseconds} ms.");
        Assert.Equal(6, _sent.Count); // 3 UTF-16 units, down + up each
        Assert.All(_sent, input =>
        {
            Assert.Equal(Native.INPUT_KEYBOARD, input.type);
            Assert.Equal(0, input.U.ki.wVk);
            Assert.NotEqual(0u, input.U.ki.dwFlags & Native.KEYEVENTF_UNICODE);
        });
        Assert.Equal("a😀", new string(_sent.Where(i => (i.U.ki.dwFlags & Native.KEYEVENTF_KEYUP) == 0).Select(i => (char)i.U.ki.wScan).ToArray()));
    }

    [Fact]
    public void Wheel_MovesThereAndScrollsInOneBatch()
    {
        Injector.Wheel(new Point(10, 10), -2, horizontal: false);

        Assert.Equal(2, _sent.Count);
        Assert.NotEqual(0u, _sent[0].U.mi.dwFlags & Native.MOUSEEVENTF_ABSOLUTE);
        Assert.Equal(Native.MOUSEEVENTF_WHEEL, _sent[1].U.mi.dwFlags);
        Assert.Equal(-2 * Native.WHEEL_DELTA, unchecked((int)_sent[1].U.mi.mouseData));
    }

    [Fact]
    public void ArrowKeys_CarryTheExtendedFlag()
    {
        Injector.Tap(VirtualKeyShort.LEFT);
        Injector.Tap(VirtualKeyShort.KEY_A);

        Assert.NotEqual(0u, _sent[0].U.ki.dwFlags & Native.KEYEVENTF_EXTENDEDKEY);
        Assert.Equal(0u, _sent[2].U.ki.dwFlags & Native.KEYEVENTF_EXTENDEDKEY);
    }

    [Fact]
    public void HeldInput_ReleasesInReversePressOrder()
    {
        HeldInput.Press(VirtualKeyShort.CONTROL);
        HeldInput.Press(VirtualKeyShort.SHIFT);
        HeldInput.MouseDown(MouseButton.Left);
        HeldInput.Press(VirtualKeyShort.KEY_A);
        Assert.Equal((3, 1), HeldInput.Snapshot());
        _sent.Clear();

        HeldInput.ReleaseAll();

        Assert.Equal((0, 0), HeldInput.Snapshot());
        Assert.Equal(4, _sent.Count);
        Assert.Equal((ushort)VirtualKeyShort.KEY_A, _sent[0].U.ki.wVk);
        Assert.Equal(Native.MOUSEEVENTF_LEFTUP, _sent[1].U.mi.dwFlags);
        Assert.Equal((ushort)VirtualKeyShort.SHIFT, _sent[2].U.ki.wVk);
        Assert.Equal((ushort)VirtualKeyShort.CONTROL, _sent[3].U.ki.wVk);
        Assert.All(new[] { _sent[0], _sent[2], _sent[3] }, i => Assert.NotEqual(0u, i.U.ki.dwFlags & Native.KEYEVENTF_KEYUP));
    }

    [Fact]
    public void HeldInput_ReleaseOfOneKeyKeepsTheOthersTracked()
    {
        HeldInput.Press(VirtualKeyShort.CONTROL);
        HeldInput.Press(VirtualKeyShort.KEY_S);
        HeldInput.Release(VirtualKeyShort.KEY_S);
        HeldInput.Release(VirtualKeyShort.KEY_S); // not held any more: no second key-up
        _sent.Clear();

        HeldInput.ReleaseAll();

        Assert.Single(_sent);
        Assert.Equal((ushort)VirtualKeyShort.CONTROL, _sent[0].U.ki.wVk);
    }

    [Fact]
    public void AbortedMove_ReleasesHeldButtonsButNotKeys()
    {
        HeldInput.Press(VirtualKeyShort.CONTROL);
        HeldInput.MouseDown(MouseButton.Left);
        var from = Injector.CursorPosition();
        var steps = 0;

        var ex = Assert.Throws<ToolException>(() => Injector.MoveTo(new Point(from.X + 300, from.Y + 200), () =>
        {
            if (++steps == 3) throw new ToolException("user_active", "the user took the mouse");
        }, steps: 10));

        Assert.Equal("user_active", ex.Code);
        Assert.Equal((1, 0), HeldInput.Snapshot());                              // ctrl still tracked, button released
        Assert.Equal(Native.MOUSEEVENTF_LEFTUP, _sent[^1].U.mi.dwFlags);         // and the last thing sent was its release
        Assert.Equal(2, _sent.Count(i => i.type == Native.INPUT_MOUSE && (i.U.mi.dwFlags & Native.MOUSEEVENTF_MOVE) != 0)); // stopped mid-path
    }

    [Fact]
    public void Move_WithExplicitSteps_SendsExactlyThatManyMoves()
    {
        var from = Injector.CursorPosition();
        Injector.MoveTo(new Point(from.X + 40, from.Y + 40), steps: 12);
        Assert.Equal(12, _sent.Count);
        Assert.All(_sent, i => Assert.Equal(
            Native.MOUSEEVENTF_MOVE | Native.MOUSEEVENTF_ABSOLUTE | Native.MOUSEEVENTF_VIRTUALDESK, i.U.mi.dwFlags));
    }
}

public class FreshnessTests
{
    private static Bitmap Gray(byte level, int width = 640, int height = 400)
    {
        var bmp = new Bitmap(width, height, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(bmp);
        g.Clear(Color.FromArgb(255, level, level, level));
        return bmp;
    }

    /// <summary>Thumbnail of a 640x400 gray image (10x10 px per cell) with some cells set to other levels.</summary>
    private static byte[] Thumb(byte level, params (int cx, int cy, byte level)[] cells)
    {
        using var bmp = Gray(level);
        using (var g = Graphics.FromImage(bmp))
        {
            foreach (var (cx, cy, cellLevel) in cells)
            {
                using var brush = new SolidBrush(Color.FromArgb(255, cellLevel, cellLevel, cellLevel));
                g.FillRectangle(brush, cx * 10, cy * 10, 10, 10);
            }
        }
        return ImageOps.Thumbnail(bmp);
    }

    private static readonly Rectangle Source = new(100, 50, 640, 400);

    /// <summary>Centre of a thumbnail cell in physical pixels of <see cref="Source"/>.</summary>
    private static Point At(int cx, int cy) => new(Source.X + cx * 10 + 5, Source.Y + cy * 10 + 5);

    [Fact]
    public void Thumbnail_IsMeanLuminancePerCell()
    {
        var thumb = Thumb(100, (3, 2, 200));
        Assert.Equal(ImageOps.ThumbnailWidth * ImageOps.ThumbnailHeight, thumb.Length);
        Assert.Equal(100, thumb[0]);
        Assert.Equal(200, thumb[2 * ImageOps.ThumbnailWidth + 3]);
        Assert.Equal(100, thumb[2 * ImageOps.ThumbnailWidth + 4]);
    }

    [Fact]
    public void Thumbnail_SeesAChangeAnywhereInACell()
    {
        using var bmp = Gray(0);
        bmp.SetPixel(37, 23, Color.White); // one pixel in cell (3,2): 255/100 of a level
        using var big = Gray(0);
        using (var g = Graphics.FromImage(big)) g.FillRectangle(Brushes.White, 30, 20, 5, 10); // half of cell (3,2)
        Assert.Equal(2, ImageOps.Thumbnail(bmp)[2 * ImageOps.ThumbnailWidth + 3]);
        Assert.Equal(127, ImageOps.Thumbnail(big)[2 * ImageOps.ThumbnailWidth + 3]);
    }

    [Fact]
    public void ThumbnailCell_MapsPhysicalPointsAndClamps()
    {
        Assert.Equal((0, 0), ImageOps.ThumbnailCell(Source, new Point(100, 50)));
        Assert.Equal((63, 39), ImageOps.ThumbnailCell(Source, new Point(739, 449)));
        Assert.Equal((32, 20), ImageOps.ThumbnailCell(Source, new Point(100 + 320, 50 + 200)));
        Assert.Equal((63, 39), ImageOps.ThumbnailCell(Source, new Point(5000, 5000)));
        Assert.Equal((0, 0), ImageOps.ThumbnailCell(Source, new Point(-5, -5)));
    }

    [Fact]
    public void Unchanged_IsFresh()
    {
        Assert.Null(TargetResolver.PixelChange(Thumb(100), Thumb(100), Source, new[] { At(10, 10) }));
    }

    [Fact]
    public void ChangeElsewhere_BelowTheGlobalLimit_IsFresh()
    {
        // A fully changed cell far from the target: 255/2560 of a level across the image.
        Assert.Null(TargetResolver.PixelChange(Thumb(0), Thumb(0, (50, 30, 255)), Source, new[] { At(10, 10) }));
    }

    [Theory]
    [InlineData(11, false)]
    [InlineData(12, true)]
    public void GlobalLimit_IsTwelveLevels(byte shift, bool stale)
    {
        var reason = TargetResolver.PixelChange(Thumb(100), Thumb((byte)(100 + shift)), Source, new[] { At(10, 10) });
        Assert.Equal(stale, reason != null);
        if (stale) Assert.Contains("across the image", reason);
    }

    [Theory]
    [InlineData(79, false)]
    [InlineData(80, true)]
    public void TargetCellLimit_IsEightyLevels(byte change, bool stale)
    {
        // Only the target cell changes: the 3x3 mean is change/9, far below its limit.
        var reason = TargetResolver.PixelChange(Thumb(100), Thumb(100, (10, 10, (byte)(100 + change))), Source, new[] { At(10, 10) });
        Assert.Equal(stale, reason != null);
        if (stale) Assert.Contains("at physical", reason);
    }

    [Theory]
    [InlineData(26, false)]   // 8 neighbours x 26 / 9 = 23.1
    [InlineData(27, true)]    // 8 neighbours x 27 / 9 = 24
    public void NeighborhoodLimit_IsTwentyFourLevels(byte change, bool stale)
    {
        var level = (byte)(100 + change);
        var ring = new (int, int, byte)[]
        {
            (9, 9, level), (10, 9, level), (11, 9, level), (9, 10, level),
            (11, 10, level), (9, 11, level), (10, 11, level), (11, 11, level)
        };
        var reason = TargetResolver.PixelChange(Thumb(100), Thumb(100, ring), Source, new[] { At(10, 10) });
        Assert.Equal(stale, reason != null);
        if (stale) Assert.Contains("around physical", reason);
    }

    [Fact]
    public void Drag_ChecksBothEndpoints()
    {
        var before = Thumb(100);
        var after = Thumb(100, (40, 20, 255));
        Assert.Null(TargetResolver.PixelChange(before, after, Source, new[] { At(10, 10) }));
        var reason = TargetResolver.PixelChange(before, after, Source, new[] { At(10, 10), At(40, 20) });
        Assert.Contains($"({At(40, 20).X},{At(40, 20).Y})", reason);
    }

    [Fact]
    public void DifferentSizes_AreStale()
    {
        Assert.NotNull(TargetResolver.PixelChange(new byte[10], new byte[12], Source, Array.Empty<Point>()));
    }

    // ----- frame age against the user-input clock -----

    [Theory]
    [InlineData(1000, long.MinValue, false)]  // the user never touched anything
    [InlineData(1000, 999, false)]            // input before the capture
    [InlineData(1000, 1000, false)]           // same tick: the capture already shows it
    [InlineData(1000, 1001, true)]            // input after the capture
    public void UserInputSince_ComparesTicks(long frameTick, long lastInputTick, bool expected)
    {
        Assert.Equal(expected, TargetResolver.UserInputSince(frameTick, lastInputTick));
    }

    private static FrameStore StoreWithFrame(long createdTick, bool game = false)
    {
        var frames = new FrameStore();
        frames.Add(new ImageFrame("s1", "screenshot", new Rectangle(0, 0, 800, 600), 400, 300, 0.5, 1, null, DateTime.UtcNow)
        {
            CreatedTick = createdTick, Game = game
        });
        return frames;
    }

    private static SafetyState State(bool staleOnUserInput = true, bool yolo = false)
        => new(new ServerConfig { GrantsPath = "", BlockHarnessTerminal = false, StaleImageOnUserInput = staleOnUserInput, Yolo = yolo });

    [Fact]
    public void ResolveImagePoint_FrameOlderThanUserInput_IsStale()
    {
        var state = State();
        var frames = StoreWithFrame(Environment.TickCount64 - 5000);
        TargetResolver.ResolveImagePoint(frames, "s1", 10, 10, state); // no input yet: fine

        state.NoteUserInput("mouse");

        var ex = Assert.Throws<ToolException>(() => TargetResolver.ResolveImagePoint(frames, "s1", 10, 10, state));
        Assert.Equal("stale_image", ex.Code);
        Assert.Contains("mouse", ex.Message);
        Assert.Contains("windows_screenshot", ex.Next);
    }

    [Fact]
    public void ResolveImagePoint_FrameNewerThanUserInput_IsFresh()
    {
        var state = State();
        state.NoteUserInput("keyboard");
        var frames = StoreWithFrame(Environment.TickCount64 + 1);
        var (physical, _) = TargetResolver.ResolveImagePoint(frames, "s1", 10, 10, state);
        Assert.Equal(new Point(20, 20), physical);
    }

    [Fact]
    public void ResolveImagePoint_StaysOnInYolo_OffForGameFramesAndByConfig()
    {
        var old = Environment.TickCount64 - 5000;

        var yolo = State(yolo: true);
        yolo.NoteUserInput("mouse");
        Assert.Equal("stale_image", Assert.Throws<ToolException>(() => TargetResolver.ResolveImagePoint(StoreWithFrame(old), "s1", 10, 10, yolo)).Code);

        var game = State();
        game.NoteUserInput("mouse");
        TargetResolver.ResolveImagePoint(StoreWithFrame(old, game: true), "s1", 10, 10, game);

        var off = State(staleOnUserInput: false);
        off.NoteUserInput("mouse");
        TargetResolver.ResolveImagePoint(StoreWithFrame(old), "s1", 10, 10, off);
    }
}

public class KillChordTests
{
    private const uint LCtrl = 0xA2, RCtrl = 0xA3, LAlt = 0xA4, RAlt = 0xA5, LShift = 0xA0, Pause = 0x13, Cancel = 0x03, F9 = 0x78;

    private static KillChordDetector Detector(string hotkey)
    {
        var (mods, vk) = HotkeyParser.Parse(hotkey);
        return new KillChordDetector(mods, vk);
    }

    [Fact]
    public void Chord_FiresOncePerPress()
    {
        var d = Detector("ctrl+alt+f9");
        Assert.False(d.OnKey(LCtrl, down: true));
        Assert.False(d.OnKey(LAlt, down: true));
        Assert.True(d.OnKey(F9, down: true));
        Assert.False(d.OnKey(F9, down: true));   // auto-repeat while held
        Assert.False(d.OnKey(F9, down: false));
        Assert.True(d.OnKey(F9, down: true));    // a second press fires again
    }

    [Fact]
    public void Chord_NeedsEveryModifier()
    {
        var d = Detector("ctrl+alt+f9");
        d.OnKey(LCtrl, down: true);
        Assert.False(d.OnKey(F9, down: true));   // alt missing
        d.OnKey(F9, down: false);
        d.OnKey(LAlt, down: true);
        d.OnKey(LCtrl, down: false);
        Assert.False(d.OnKey(F9, down: true));   // ctrl released again
        d.OnKey(F9, down: false);
        Assert.False(d.OnKey(F9, down: true));
    }

    [Fact]
    public void Chord_AcceptsEitherSideAndIgnoresExtraModifiers()
    {
        var d = Detector("ctrl+alt+f9");
        d.OnKey(RCtrl, down: true);
        d.OnKey(RAlt, down: true);
        d.OnKey(LShift, down: true); // a stuck or extra modifier must never disable the kill switch
        Assert.True(d.OnKey(F9, down: true));
    }

    [Fact]
    public void ModifierPressedAfterTheKey_DoesNotFire()
    {
        var d = Detector("ctrl+alt+f9");
        Assert.False(d.OnKey(F9, down: true));
        Assert.False(d.OnKey(LCtrl, down: true));
        Assert.False(d.OnKey(LAlt, down: true));
        Assert.False(d.OnKey(F9, down: true)); // still the same press
    }

    [Fact]
    public void CtrlPause_ArrivesAsBreak()
    {
        // With Ctrl down the Pause key reports VK_CANCEL, not VK_PAUSE: a Ctrl+Pause chord must accept both.
        var d = Detector("ctrl+alt+pause");
        d.OnKey(LCtrl, down: true);
        d.OnKey(LAlt, down: true);
        Assert.True(d.IsChordKey(Cancel));
        Assert.True(d.OnKey(Cancel, down: true));
        d.OnKey(Cancel, down: false);
        Assert.True(d.OnKey(Pause, down: true));

        var noCtrl = Detector("alt+pause");
        noCtrl.OnKey(LAlt, down: true);
        Assert.False(noCtrl.IsChordKey(Cancel));
        Assert.False(noCtrl.OnKey(Cancel, down: true));
    }

    [Fact]
    public void OsModifierState_CoversAMissedKeyDown()
    {
        var d = Detector("ctrl+alt+f9");
        // The hook never saw Ctrl+Alt go down (installed too late); the OS says they are held.
        Assert.True(d.OnKey(F9, down: true, osModifiers: Native.MOD_CONTROL | Native.MOD_ALT));
        d.OnKey(F9, down: false);
        Assert.False(d.OnKey(F9, down: true, osModifiers: Native.MOD_CONTROL));
    }

    [Fact]
    public async Task HookAndHotkeyForOnePress_FireOnce()
    {
        var fired = 0;
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var kill = new KillSwitch(() =>
        {
            Interlocked.Increment(ref fired);
            done.TrySetResult();
        });

        kill.FireFromHook();   // the keyboard hook sees the chord first
        kill.Trigger();        // WM_HOTKEY for the same press follows in the same pump cycle
        kill.FireFromHook();

        await done.Task.WaitAsync(TimeSpan.FromSeconds(3));
        await Task.Delay(100);
        Assert.Equal(1, Volatile.Read(ref fired));
        Assert.Equal(1, kill.FireCount);
    }
}

/// <summary>
/// The server must never press its own kill-switch chord: a registered hotkey fires for injected keys too
/// and the keystroke never reaches the application.
/// </summary>
[Collection(InjectorSinkCollection.Name)]
public class OwnKillChordTests : IDisposable
{
    private const uint Ctrl = Native.MOD_CONTROL, Alt = Native.MOD_ALT, Shift = Native.MOD_SHIFT;
    private const uint S = 0x53, Pause = 0x13, Cancel = 0x03;

    public void Dispose() => Injector.Sink = null;

    private static bool Refused(ServerConfig config, string chord)
    {
        var parsed = KeyChords.ParseSequence(new[] { chord }).Single();
        return config.IsKillChord(KeyChords.ModifierFlags(parsed.Modifiers), (uint)parsed.Key);
    }

    [Fact]
    public void KeyChord_MatchesTheHotkeyExactly_AsRegisterHotKeyDoes()
    {
        var config = new ServerConfig { KillSwitchHotkey = "ctrl+shift+s" };
        Assert.True(Refused(config, "ctrl+shift+s"));
        Assert.True(Refused(config, "Shift+Control+S"));
        Assert.False(Refused(config, "ctrl+s"));
        Assert.False(Refused(config, "shift+s"));
        // An extra modifier is a different hotkey: it reaches the application and does not fire the kill switch.
        Assert.False(Refused(config, "ctrl+alt+shift+s"));
        Assert.False(Refused(config, "ctrl+shift+a"));
    }

    [Fact]
    public void KillChord_FollowsTheConfiguredHotkey_IncludingItsBreakForm()
    {
        var config = new ServerConfig { KillSwitchHotkey = "ctrl+alt+pause" };
        Assert.True(config.IsKillChord(Ctrl | Alt, Pause));
        Assert.True(config.IsKillChord(Ctrl | Alt, Cancel));
        Assert.False(config.IsKillChord(Ctrl | Shift, S));

        config.KillSwitchHotkey = "alt+pause";
        Assert.True(config.IsKillChord(Alt, Pause));
        Assert.False(config.IsKillChord(Alt, Cancel));

        // A hotkey that does not parse reserves nothing (the kill switch reports it as not armed).
        config.KillSwitchHotkey = "ctrl+nonsense";
        Assert.False(config.IsKillChord(Ctrl, S));
    }

    private static GameEvent Down(string key) => new(GameEventKind.KeyDown) { Key = ScanCodes.Require(key) };
    private static GameEvent Up(string key) => new(GameEventKind.KeyUp) { Key = ScanCodes.Require(key) };
    private static GameEvent Tap(string key) => new(GameEventKind.KeyTap) { Key = ScanCodes.Require(key), Ms = 50 };

    private static int FirstKillChord(IEnumerable<string> held, params GameEvent[] events)
    {
        var config = new ServerConfig { KillSwitchHotkey = "ctrl+shift+s" };
        // Layout-independent stand-in for MapVirtualKey.
        uint VirtualKeyOf(ScanKey key) => key.Name switch
        {
            "ctrl" => 0xA2,
            "shift" => 0xA0,
            "alt" => 0xA4,
            "s" => S,
            "w" => 0x57,
            _ => 0
        };
        return GameSequence.FirstKillChord(events, held.Select(ScanCodes.Require), VirtualKeyOf, config.IsKillChord);
    }

    [Fact]
    public void GameSequence_FindsTheEventThatWouldCompleteTheChord()
    {
        // Sprint + sneak + back in a game is Ctrl+Shift+S.
        Assert.Equal(2, FirstKillChord(Array.Empty<string>(), Down("ctrl"), Down("shift"), Tap("s")));
        Assert.Equal(3, FirstKillChord(Array.Empty<string>(), Down("ctrl"), Down("shift"), Tap("w"), Down("s")));
        // Modifiers left down by an earlier call (keep_held) count.
        Assert.Equal(0, FirstKillChord(new[] { "ctrl", "shift" }, Tap("s")));

        Assert.Equal(-1, FirstKillChord(Array.Empty<string>(), Down("shift"), Tap("s")));
        Assert.Equal(-1, FirstKillChord(Array.Empty<string>(), Down("ctrl"), Down("shift"), Up("ctrl"), Tap("s")));
        // A tapped modifier is up again before the next event.
        Assert.Equal(-1, FirstKillChord(Array.Empty<string>(), Tap("ctrl"), Down("shift"), Tap("s")));
        Assert.Equal(-1, FirstKillChord(Array.Empty<string>(), Down("ctrl"), Down("shift"), Down("alt"), Tap("s")));
    }

    [Fact]
    public void KeysModeTyping_SendsAReservedCombinationAsUnicodeInstead()
    {
        var sent = new List<Native.INPUT>();
        Injector.Sink = inputs => sent.AddRange(inputs);

        // "S" is Shift+S on a Latin layout: a virtual key press wrapped in Shift.
        Injector.TypeWithKeys('S');
        Assert.Contains(sent, input => input.U.ki.wVk == S);

        // With that combination reserved the character still arrives, as a packet that presses no key.
        sent.Clear();
        Injector.TypeWithKeys('S', (modifiers, vk) => modifiers == Shift && vk == S);
        Assert.Equal(2, sent.Count);
        Assert.All(sent, input =>
        {
            Assert.Equal(0, input.U.ki.wVk);
            Assert.Equal('S', input.U.ki.wScan);
            Assert.NotEqual(0u, input.U.ki.dwFlags & Native.KEYEVENTF_UNICODE);
        });
    }
}

public class UserInputNoticeTests
{
    private sealed class FakeTool(string name, ToolKind kind, bool observes, Func<McpToolResult> run) : ToolBase
    {
        public override string Name => name;
        public override string Description => "user-input notice test tool";
        public override object InputSchema => new { type = "object" };
        public override ToolKind Kind => kind;
        public override bool ObservesScreen => observes;
        public override Task<McpToolResult> ExecuteAsync(JsonElement? arguments, ToolContext ctx) => Task.FromResult(run());
    }

    private static (ToolRegistry Registry, SafetyState State) NewRegistry()
    {
        var config = new ServerConfig { BlockHarnessTerminal = false, GrantsPath = "" };
        var state = new SafetyState(config);
        var gate = new SafetyGate(state, new AccessPolicy(config), new DenyPrompter(), new NullOverlay(), config);
        var registry = new ToolRegistry(gate, config);
        registry.RegisterTool(new FakeTool("act", ToolKind.Action, false, () => ToolBase.JsonResult(new { ok = true, method = "mouse" })));
        registry.RegisterTool(new FakeTool("look", ToolKind.Perception, true, () => ToolBase.JsonResult(new { ok = true })));
        registry.RegisterTool(new FakeTool("list", ToolKind.Perception, false, () => ToolBase.JsonResult(new { ok = true })));
        registry.RegisterTool(new FakeTool("busy", ToolKind.Action, false,
            () => ToolBase.FromToolException(new ToolException("user_active", "the user is active") { IsError = false })));
        registry.RegisterTool(new FakeTool("stale", ToolKind.Action, false,
            () => ToolBase.FromToolException(new ToolException("stale_image", "out of date"))));
        return (registry, state);
    }

    private static async Task<JsonElement> Call(ToolRegistry registry, string tool)
    {
        var result = await registry.ExecuteToolAsync(tool, null);
        return JsonDocument.Parse(result.Content[0].Text!).RootElement.Clone();
    }

    private static bool Flagged(JsonElement result)
        => result.TryGetProperty(ToolRegistry.UserInputFlag, out var flag) && flag.ValueKind == JsonValueKind.True;

    [Fact]
    public async Task FirstActionAfterUserInput_CarriesTheFlagOnce()
    {
        var (registry, state) = NewRegistry();
        Assert.False(Flagged(await Call(registry, "act")));

        state.NoteUserInput("mouse");
        var first = await Call(registry, "act");
        Assert.True(Flagged(first));
        Assert.StartsWith("{\"ok\":true,\"userInputSinceObservation\":true", first.GetRawText()); // survives batch summaries
        Assert.Equal("mouse", first.GetProperty("method").GetString());

        Assert.False(Flagged(await Call(registry, "act")));
    }

    [Fact]
    public async Task ObservationAfterTheInput_ClearsIt_OtherPerceptionToolsDoNot()
    {
        var (registry, state) = NewRegistry();
        state.NoteUserInput("keyboard");
        await Task.Delay(30); // the observation must start on a later tick than the input
        await Call(registry, "list");
        Assert.True(Flagged(await Call(registry, "act")));

        state.NoteUserInput("keyboard");
        await Task.Delay(30);
        await Call(registry, "look");
        Assert.False(Flagged(await Call(registry, "act")));
    }

    [Fact]
    public async Task UserActiveResult_KeepsTheFlagForTheResultAfterTheEpisode()
    {
        var (registry, state) = NewRegistry();
        state.NoteUserInput("mouse");

        var waiting = await Call(registry, "busy");
        Assert.Equal("user_active", waiting.GetProperty("status").GetString());
        Assert.False(Flagged(waiting));

        Assert.True(Flagged(await Call(registry, "act")));
    }

    [Fact]
    public async Task ErrorResults_CarryItToo()
    {
        var (registry, state) = NewRegistry();
        state.NoteUserInput("mouse");
        var stale = await Call(registry, "stale");
        Assert.Equal("stale_image", stale.GetProperty("code").GetString());
        Assert.True(Flagged(stale));
    }
}
