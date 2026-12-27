using System.Drawing;
using System.Text.Json;
using System.Text.Json.Nodes;
using PlaywrightWindows.Mcp.Core;
using PlaywrightWindows.Mcp.Game;
using Xunit.Abstractions;
using static FlaUI.Mcp.Game.Tests.TierRig;
using Rig = FlaUI.Mcp.Game.Tests.TierRig;

namespace FlaUI.Mcp.Game.Tests;

/// <summary>
/// What the run does as the supervisor of its tiers beyond passing their word on: the cross-check of the world model's own
/// check (prediction misses and the raised cadence), the montage an orientation pass is shown, the combat burst, and the
/// engine load governor. On the scripted engine, with the run's parts as plain objects.
/// </summary>
public class SupervisorTests
{
    private readonly ITestOutputHelper _output;

    public SupervisorTests(ITestOutputHelper output) => _output = output;

    // ---- the prediction self-check ----

    [Fact]
    public void PredictionCheck_CountsARefutedVerdictOnAnUnchangedPictureAsAMiss_AndRaisesTheCadenceFromTheThirdInARow()
    {
        var check = new PredictionCheck();
        // Nothing was predicted: a refuted verdict has nothing to miss. After a change the game moved on: no miss either.
        Assert.Equal(new CheckOutcome("refuted", false, 0, false), check.Observe("refuted", predicted: false, pixelChange: false));
        Assert.Equal(new CheckOutcome("refuted", false, 0, false), check.Observe("refuted", predicted: true, pixelChange: true));
        Assert.Equal(new CheckOutcome("refuted", true, 1, false), check.Observe("refuted", true, false));
        // One unclear verdict, and a refuted one after a change, leave the row as it is.
        Assert.Equal(new CheckOutcome("unclear", false, 1, false), check.Observe("unclear", true, false));
        Assert.Equal(new CheckOutcome("refuted", false, 1, false), check.Observe("refuted", true, true));
        Assert.Equal(new CheckOutcome("refuted", true, 2, false), check.Observe("refuted", true, false));
        Assert.False(check.Raised);
        // The third miss in a row raises the cadence: it and every further one ask for a turn at once.
        Assert.Equal(new CheckOutcome("refuted", true, 3, true), check.Observe("refuted", true, false));
        Assert.True(check.Raised);
        Assert.Equal(new CheckOutcome("refuted", true, 4, true), check.Observe("refuted", true, false));
        // One unclear verdict asks for nothing and ends nothing; the second in a row ends the row.
        Assert.Equal(new CheckOutcome("unclear", false, 4, false), check.Observe("unclear", true, false));
        Assert.True(check.Raised);
        Assert.Equal(new CheckOutcome("unclear", false, 0, false), check.Observe("unclear", true, false));
        Assert.False(check.Raised);
        // A confirmed verdict ends a row at once; a verdict that is none of the three counts as unclear.
        for (var n = 1; n <= 3; n++) Assert.Equal(n, check.Observe("refuted", true, false).MissesInRow);
        Assert.True(check.Raised);
        Assert.Equal(new CheckOutcome("confirmed", false, 0, false), check.Observe("confirmed", true, false));
        Assert.False(check.Raised);
        Assert.Equal(new CheckOutcome("unclear", false, 0, false), check.Observe(null, true, false));
        Assert.Equal((7, 1, 10, 4), (check.Misses, check.ConfirmedCount, check.RefutedCount, check.UnclearCount));
    }

    [Fact]
    public async Task World_LogsEveryTurnsCheck_CountsItsMisses_AndFromTheThirdInARowTurnsAtOnce()
    {
        await using var rig = new Rig();
        // A picture that never stands still and never passes the change gate: the world model turns at its cadence, and
        // nothing a prediction could be refuted by happens.
        rig.Frames.Flutter = true;
        var verdicts = new[] { "unclear", "refuted", "refuted", "refuted", "refuted", "confirmed", "refuted" };
        rig.World = (_, n) =>
        {
            // With the sixth turn the picture changes for good: the seventh verdict is about a game that moved.
            if (n == 6) rig.Frames.Picture = 150;
            return new ScriptedReply(WorldChecked($"state {n}", n <= verdicts.Length ? verdicts[n - 1] : "unclear"));
        };
        const int cadence = 4;
        var run = rig.Start(c => (c.WorldModelCadenceTicks, c.WorldModelMinIntervalMs) = (cadence, 10), episode: true);
        await Until(() => rig.Log.Tiers("world").Length >= 9, what: "nine world turns");
        await rig.StopAsync();

        var lines = rig.Log.Tiers("world").Take(9).ToArray();
        Assert.All(lines, line => Assert.Equal("published", line["outcome"]!.GetValue<string>()));
        (string Check, bool Miss, int InRow, bool AtOnce) Of(JsonObject line)
            => (line["check"]!.GetValue<string>(), line["miss"]!.GetValue<bool>(), line["misses_in_row"]!.GetValue<int>(), line["at_once"]?.GetValue<bool>() ?? false);
        Assert.Equal(new[]
        {
            ("unclear", false, 0, false),
            ("refuted", true, 1, false),
            ("refuted", true, 2, false),
            // The third miss in a row, and the one after it: each asks for a turn at once.
            ("refuted", true, 3, true),
            ("refuted", true, 4, true),
            ("confirmed", false, 0, false),
            // Refuted, but the picture changed since the prediction: the game moved, the model did not miss.
            ("refuted", false, 0, false),
            ("unclear", false, 0, false),
            ("unclear", false, 0, false)
        }, lines.Select(Of).ToArray());

        // A turn of the cadence shows the cadence's frames; the two turns that were asked for at once came with the next frame.
        int Frames(int turn) => lines[turn - 1]["frames"]!.AsArray().Count;
        double At(int turn) => lines[turn - 1]["at_ms"]!.GetValue<double>();
        Assert.Equal(new[] { cadence, cadence, cadence }, new[] { Frames(2), Frames(3), Frames(4) });
        Assert.InRange(Frames(5), 1, cadence - 1);
        Assert.InRange(Frames(6), 1, cadence - 1);
        _output.WriteLine($"world turns, ms after the turn before: cadence {At(3) - At(2):0} {At(4) - At(3):0}; at once {At(5) - At(4):0} {At(6) - At(5):0} "
            + $"(frames per turn {string.Join(' ', Enumerable.Range(1, 9).Select(Frames))})");

        // The status counts the misses; the row is over and the cadence is the usual one again.
        var world = JsonSerializer.SerializeToNode(run.Status().World)!;
        Assert.Equal((4, 0, false), (world["prediction_misses"]!.GetValue<int>(), world["misses_in_row"]!.GetValue<int>(), world["cadence_raised"]!.GetValue<bool>()));
        Assert.Equal((1, 5), (world["checks"]!["confirmed"]!.GetValue<int>(), world["checks"]!["refuted"]!.GetValue<int>()));
        Assert.Equal(4, run.World!.PredictionMisses);

        // The episode says the same, turn by turn.
        var records = EpisodeLog.Read(rig.Log.Folder!).Where(r => r["kind"]!.GetValue<string>() == EpisodeKinds.World && r["op"]!.GetValue<string>() == EpisodeOps.Turn).Take(9).ToArray();
        Assert.Equal(lines.Select(l => (Of(l).Check, Of(l).Miss)).ToArray(), records.Select(r => (r["check"]!.GetValue<string>(), r["miss"]!.GetValue<bool>())).ToArray());
        Keep(rig.Log.Folder!, "world-checks");
    }

    // ---- what can be salient ----

    [Fact]
    public async Task World_OnlySomeKindsOfEventCanBeSalient_WhateverAReplyMarks()
    {
        Assert.Equal(new[] { "damage", "death", "discovery", "mob", "chat" }, WorldModelPrompt.SalientKinds);
        Assert.All(new[] { "block_change", "prediction_miss", "other", null }, kind => Assert.False(WorldModelPrompt.CanBeSalient(kind)));
        Assert.All(WorldModelPrompt.SalientKinds, kind => Assert.Contains(kind, WorldModelPrompt.EventKinds));
        var prompt = WorldModelPrompt.System(null);
        Assert.Contains("A block_change, a prediction_miss and an other are never salient, and nothing is salient twice. Most events are not salient.", prompt);
        Assert.Contains("an empty list when nothing did, and when what moved before only goes on moving", prompt);

        await using var rig = new Rig();
        rig.Policy = _ => "wait";
        var kind = "block_change";
        // The watcher marks whatever it reports as salient.
        rig.World = (_, n) => new ScriptedReply(WorldJson($"state {n}", (Volatile.Read(ref kind), $"thing {n}", true)));
        var run = rig.Start(c => c.WorldModelMinIntervalMs = 0, persona: true);
        await Until(() => run.Status().IdleSteps >= 2 && run.World!.Published >= 1, what: "the policy idling on a still picture");
        var answered = rig.PolicyTurns().Length;
        foreach (var marked in new[] { "block_change", "other", "prediction_miss" })
        {
            // One level brighter or darker: under the change gate, so only the world model is shown the picture.
            Volatile.Write(ref kind, marked);
            var (published, idle) = (run.World!.Published, run.Status().IdleSteps);
            rig.Frames.Picture ^= 1;
            await Until(() => run.World.Published > published && run.Status().IdleSteps >= idle + 4, what: $"the world state with a {marked} event, and idle steps after it");
            // Nothing to react to: the policy idles on, and the persona has no stimulus.
            Assert.Equal(answered, rig.PolicyTurns().Length);
            Assert.False(run.World.Latest!.Salient);
        }
        Assert.Empty(rig.PersonaTurns());
        var cursor = 0;
        var events = run.World!.EventsSince(ref cursor);
        Assert.True(events.Count >= 4);
        Assert.All(events, e => Assert.False(e.Salient));
        Assert.Equal(new[] { "block_change", "other", "prediction_miss" }, events.Select(e => e.Kind).Distinct());

        // A discovery marked salient is salient: the policy's idling ends, and the persona is stimulated.
        Volatile.Write(ref kind, "discovery");
        rig.Frames.Picture ^= 1;
        await Until(() => rig.PolicyTurns().Length == answered + 1 && rig.PersonaTurns().Length == 1, what: "the turn and the persona's stimulus a salient discovery asks for");
        Assert.True(run.World.Latest!.Salient);
        var after = run.World.EventsSince(ref cursor);
        Assert.Equal(("discovery", true), (after[^1].Kind, after[^1].Salient));
        // What the policy is told is the reply as the watcher wrote it.
        Assert.Contains("\"kind\":\"discovery\"", rig.PolicyTurns()[^1].Text);
    }

    // ---- the montage ----

    private static FrameEntry Picture(long seq, Color colour, int width = 448, int height = 256)
    {
        using var bitmap = new Bitmap(width, height, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
        using (var graphics = Graphics.FromImage(bitmap)) graphics.Clear(colour);
        return new FrameEntry { Seq = seq, Timestamp = seq, Utc = DateTime.UtcNow, Encoded = ImageOps.Encode(bitmap, ImageOps.Jpeg, 90), MimeType = "image/jpeg", Width = width, Height = height };
    }

    private static FrameEntry NoPicture(long seq)
        => new() { Seq = seq, Timestamp = seq, Utc = DateTime.UtcNow, Encoded = new byte[] { 0xFF, 0xD8, 1, 2, 3, 4 }, MimeType = "image/jpeg", Width = 448, Height = 256 };

    private static bool Near(Color a, Color b, int tolerance = 14)
        => Math.Abs(a.R - b.R) <= tolerance && Math.Abs(a.G - b.G) <= tolerance && Math.Abs(a.B - b.B) <= tolerance;

    [Fact]
    public void Montage_Sample_TakesEightFramesEvenlyFromOldestToNewest()
    {
        FrameEntry[] Ring(int count) => Enumerable.Range(1, count).Select(n => NoPicture(n)).ToArray();
        // No more than eight: all of them.
        Assert.Equal(new long[] { 1, 2, 3 }, Montage.Sample(Ring(3)).Select(f => f.Seq));
        Assert.Equal(Enumerable.Range(1, 8).Select(n => (long)n), Montage.Sample(Ring(8)).Select(f => f.Seq));
        // More: eight, the oldest and the newest among them, evenly between.
        Assert.Equal(new long[] { 1, 2, 3, 4, 6, 7, 8, 9 }, Montage.Sample(Ring(9)).Select(f => f.Seq));
        Assert.Equal(new long[] { 1, 18, 35, 52, 69, 86, 103, 120 }, Montage.Sample(Ring(120)).Select(f => f.Seq));
        Assert.Empty(Montage.Sample(Array.Empty<FrameEntry>()));
    }

    [Fact]
    public void Montage_Compose_IsOneJpegOfTheFramesSize_WithEveryFrameInItsCellAndItsTimeUnderIt()
    {
        var colours = new[] { Color.Red, Color.Lime, Color.Blue, Color.Yellow, Color.Cyan, Color.Magenta, Color.Gray, Color.Orange };
        var frames = colours.Select((c, i) => Picture(i + 1, c)).ToArray();
        var captions = Enumerable.Range(0, 8).Select(i => Montage.Caption(i * 7.4)).ToArray();
        Assert.Equal(new[] { "0 s", "7 s", "15 s" }, captions.Take(3));

        var bytes = Montage.Compose(frames, captions, 448, 256, 90)!;
        Assert.Equal((0xFF, 0xD8), (bytes[0], bytes[1]));
        using var stream = new MemoryStream(bytes);
        using var montage = new Bitmap(stream);
        Assert.Equal((448, 256), (montage.Width, montage.Height));
        Assert.Equal(System.Drawing.Imaging.ImageFormat.Jpeg.Guid, montage.RawFormat.Guid);
        for (var i = 0; i < 8; i++)
        {
            // Four across, two down, in reading order: cell i is a quarter of the width and half of the height.
            var cell = Montage.Cell(i, 448, 256);
            Assert.Equal(new Rectangle(i % 4 * 112, i / 4 * 128, 112, 128), cell);
            // The frame, at its own proportions, in the upper half; its time, light on dark, in the lower half.
            var picture = Montage.PictureIn(cell, 448, 256);
            Assert.Equal(new Rectangle(cell.X, cell.Y, 112, 64), picture);
            var middle = montage.GetPixel(picture.X + picture.Width / 2, picture.Y + picture.Height / 2);
            Assert.True(Near(middle, colours[i], 40), $"cell {i}: {middle} is not {colours[i]}");
            var brightest = 0;
            for (var y = cell.Y + 68; y < cell.Bottom - 2; y++)
            {
                for (var x = cell.X + 2; x < cell.Right - 2; x++) brightest = Math.Max(brightest, montage.GetPixel(x, y).G);
            }
            Assert.True(brightest > 180, $"cell {i} has no caption (brightest {brightest})");
            Assert.True(montage.GetPixel(cell.X + 2, cell.Bottom - 2).GetBrightness() < 0.2, $"cell {i}: the caption's ground is not dark");
        }

        // Fewer frames than cells: the rest of the grid stays dark. A frame whose bytes are no picture leaves its cell dark too.
        using var fewStream = new MemoryStream(Montage.Compose(new[] { frames[0], NoPicture(2), frames[2] }, new[] { "1 s", "2 s", "3 s" }, 448, 256, 90)!);
        using var few = new Bitmap(fewStream);
        Assert.True(Near(few.GetPixel(56, 32), Color.Red, 40));
        Assert.True(few.GetPixel(112 + 56, 32).GetBrightness() < 0.1);
        Assert.True(Near(few.GetPixel(224 + 56, 32), Color.Blue, 40));
        Assert.True(few.GetPixel(336 + 56, 32).GetBrightness() < 0.1 && few.GetPixel(56, 128 + 32).GetBrightness() < 0.1);
        // Nothing that can be drawn, or nothing at all: no montage.
        Assert.Null(Montage.Compose(new[] { NoPicture(1), NoPicture(2) }, new[] { "1 s", "2 s" }, 448, 256, 90));
        Assert.Null(Montage.Compose(Array.Empty<FrameEntry>(), Array.Empty<string>(), 448, 256, 90));
        // Another frame size: the montage has that size, and a frame of another shape keeps its proportions in its cell.
        using var wideStream = new MemoryStream(Montage.Compose(new[] { Picture(1, Color.Red, 640, 480), Picture(2, Color.Lime, 448, 256) }, new[] { "1 s", "2 s" }, 640, 480, 90)!);
        using var wide = new Bitmap(wideStream);
        Assert.Equal((640, 480), (wide.Width, wide.Height));
        Assert.Equal(new Rectangle(0, 0, 160, 120), Montage.PictureIn(Montage.Cell(0, 640, 480), 640, 480));
        Assert.Equal(new Rectangle(160, 14, 160, 91), Montage.PictureIn(Montage.Cell(1, 640, 480), 448, 256));
    }

    [Fact]
    public async Task Orientation_WithTheMontage_ShowsEveryPassOnePictureOfTheRingsFrames_AndTheEpisodeHoldsIt()
    {
        await using var rig = new Rig();
        // Real pictures, each a little brighter than the one before.
        var frames = new JpegFrames { Step = 1 };
        rig.Grabber = frames;
        var run = rig.Start(c => (c.MontageOn, c.OrientationIntervalS, c.RingFrames) = (true, 1, 40), world: false, orientation: true, episode: true);
        await Until(() => rig.Log.Tiers("orientation").Length >= 2, what: "two orientation passes");
        await rig.StopAsync();

        // The session was told what the picture is, and each pass carried one.
        var created = rig.Engine.Created.Single(c => c.Body["response_format"]?["json_schema"]?["name"]?.GetValue<string>() == OrientationPrompt.SchemaName).Body;
        var prompt = created["messages"]![0]!["content"]!.GetValue<string>();
        Assert.Equal(OrientationPrompt.System("a test game", montage: true), prompt);
        Assert.Contains("the last minutes at a glance", prompt);
        Assert.DoesNotContain("you see no pictures", prompt);
        Assert.Contains("you see no pictures", OrientationPrompt.System("a test game"));
        var turns = rig.OrientationTurns();
        Assert.All(turns.Take(2), turn => Assert.Equal(1, turn.Images));

        var records = EpisodeLog.Read(rig.Log.Folder!);
        var montages = records.Where(r => r["kind"]!.GetValue<string>() == EpisodeKinds.Montage).ToArray();
        var passes = records.Where(r => r["kind"]!.GetValue<string>() == EpisodeKinds.Orientation && r["op"]!.GetValue<string>() == EpisodeOps.Turn).ToArray();
        Assert.True(montages.Length >= 2 && passes.Length >= 2);
        for (var n = 1; n <= 2; n++)
        {
            var (montage, pass, line) = (montages[n - 1], passes[n - 1], rig.Log.Tiers("orientation")[n - 1]);
            var file = EpisodeLog.MontageFile(n);
            Assert.Equal(($"m-00000{n}.jpg", n), (file, montage["n"]!.GetValue<int>()));
            Assert.Equal(file, montage["file"]!.GetValue<string>());
            // The picture is on disk as it was sent: the pass names it, and its request rebuilds to the bytes the engine got.
            Assert.Equal(file, pass["montage"]!.GetValue<string>());
            Assert.False(pass.ContainsKey("frames"));
            Assert.Contains(pass["request"]!["parts"]!.AsArray(), part => part is JsonObject named && named["frame"]!.GetValue<string>() == file);
            Assert.True(EpisodeLog.BodyMatches(rig.Log.Folder!, pass["request"]!.AsObject()));
            var bytes = File.ReadAllBytes(Path.Combine(rig.Log.Folder!, file));
            Assert.Equal(montage["bytes"]!.GetValue<int>(), bytes.Length);
            using var stream = new MemoryStream(bytes);
            using var picture = new Bitmap(stream);
            // One picture of the ring's frame size.
            var newest = run.Frames.Latest!;
            Assert.Equal((newest.Width, newest.Height), (picture.Width, picture.Height));
            Assert.Equal((newest.Width, newest.Height), (montage["width"]!.GetValue<int>(), montage["height"]!.GetValue<int>()));

            // Up to eight frames of the ring, oldest first, evenly from the oldest it held to the newest.
            var shown = montage["frames"]!.AsArray().Select(f => f!.GetValue<long>()).ToArray();
            var times = montage["times_s"]!.AsArray().Select(t => t!.GetValue<double>()).ToArray();
            Assert.InRange(shown.Length, 2, Montage.Cells);
            Assert.Equal(shown.OrderBy(s => s), shown);
            Assert.Equal(shown.Length, shown.Distinct().Count());
            Assert.Equal(shown.Length, times.Length);
            // The second pass comes a second later: the ring is full by then (40 frames at 50 ms), so eight frames show.
            if (n == 2)
            {
                Assert.Equal(Montage.Cells, shown.Length);
                Assert.InRange(shown[^1] - shown[0], 30, 39);
                // The frames grow brighter, and so do the cells: the grid is in the ring's order.
                var levels = Enumerable.Range(0, Montage.Cells).Select(i =>
                {
                    var at = Montage.PictureIn(Montage.Cell(i, picture.Width, picture.Height), picture.Width, picture.Height);
                    return (int)picture.GetPixel(at.X + at.Width / 2, at.Y + at.Height / 2).G;
                }).ToArray();
                Assert.Equal(levels.OrderBy(l => l), levels);
                Assert.True(levels[^1] - levels[0] >= 20, $"the cells do not differ as the frames do: {string.Join(' ', levels)}");
            }
            // The pass's text names the times in the grid's order (whole seconds of the run), and the run log names the picture.
            var named = System.Text.RegularExpressions.Regex.Match(turns[n - 1].Text!, @"\npictures: (\d+), taken at ((?:\d+, )*\d+) s$");
            Assert.True(named.Success, turns[n - 1].Text);
            var told = named.Groups[2].Value.Split(", ").Select(int.Parse).ToArray();
            Assert.Equal((shown.Length, shown.Length), (int.Parse(named.Groups[1].Value), told.Length));
            Assert.All(told.Zip(times), pair => Assert.InRange(pair.First - pair.Second, -0.6, 0.6));
            Assert.Equal((file, shown.Length, bytes.Length), (line["montage"]!["file"]!.GetValue<string>(), line["montage"]!["frames"]!.AsArray().Count, line["montage"]!["bytes"]!.GetValue<int>()));
            _output.WriteLine($"montage {n}: {shown.Length} frames {shown[0]}..{shown[^1]}, {picture.Width}x{picture.Height}, {bytes.Length} bytes, composed in {montage["compose_ms"]!.GetValue<double>():0.0} ms");
        }
        Keep(rig.Log.Folder!, "montage");
    }

    [Fact]
    public async Task Orientation_WhoseFramesCannotBeDrawn_PassesWithTextAlone()
    {
        await using var rig = new Rig();
        // The rig's own frames are bytes that are no picture: there is nothing to compose a montage from.
        rig.Start(c => (c.MontageOn, c.OrientationIntervalS) = (true, 1), world: false, orientation: true, episode: true);
        await Until(() => rig.Log.Tiers("orientation").Length >= 1, what: "an orientation pass");
        await rig.StopAsync();
        var turn = rig.OrientationTurns()[0];
        Assert.Equal((0, false), (turn.Images, turn.Text!.Contains("pictures:")));
        Assert.Equal("published", rig.Log.Tiers("orientation")[0]["outcome"]!.GetValue<string>());
        Assert.Null(rig.Log.Tiers("orientation")[0]["montage"]);
        Assert.DoesNotContain(EpisodeLog.Read(rig.Log.Folder!), r => r["kind"]!.GetValue<string>() == EpisodeKinds.Montage);
    }

    // ---- the combat burst ----

    [Theory]
    [InlineData("damage", true, 10, true)]
    [InlineData("death", true, 4, true)]
    // Salient, but nothing the next seconds decide.
    [InlineData("discovery", true, 10, false)]
    // Damage the watcher did not mark as salient.
    [InlineData("damage", false, 10, false)]
    // Switched off.
    [InlineData("damage", true, 0, false)]
    public async Task ASalientDamageOrDeathEvent_MakesThePolicyAnswerEveryFrameOfTheBurst_AndCarriesTheEventsText(string kind, bool salient, int ticks, bool bursts)
    {
        await using var rig = new Rig();
        rig.Policy = _ => "wait";
        var struck = 0;
        rig.World = (_, n) => new ScriptedReply(Interlocked.Exchange(ref struck, 0) == 1
            ? WorldJson("a zombie stands over the player", (kind, "a zombie hits the player", salient))
            : WorldJson($"state {n}"));
        var run = rig.Start(c => c.BurstTicks = ticks);
        // The policy waits on a still picture: idle steps, and no turn.
        await Until(() => run.Status().IdleSteps >= 3, what: "the policy idling");
        var quiet = rig.PolicyTurns().Length;
        await Task.Delay(200);
        Assert.Equal(quiet, rig.PolicyTurns().Length);

        // The picture changes once; the world model looks at it and reports the event.
        Volatile.Write(ref struck, 1);
        var changedAt = run.Status().FramesCaptured;
        rig.Frames.Picture += 20;
        await Until(() => rig.WorldReplies().Any(r => r.Reply.Contains("a zombie hits the player")), what: "the world model's report");
        // Well past any burst: fourteen more frames than its ticks, counted from the change.
        await Until(() => run.Status().FramesCaptured >= changedAt + ticks + 14, what: "the frames after the burst");
        var status = run.Status();
        await rig.StopAsync();

        var sent = rig.Log.Steps().Where(s => s.Line != null && s.Capture!.Value.Frame > changedAt).ToArray();
        var alert = $"alert: {kind}: a zombie hits the player";
        if (!bursts)
        {
            // The change and the watcher's news each get an answer; then the policy idles again.
            Assert.Empty(rig.Log.Tiers(GameRun.BurstLog));
            Assert.InRange(sent.Length, 1, 3);
            Assert.DoesNotContain(rig.PolicyLines(), lines => lines.Any(line => line.StartsWith("alert:", StringComparison.Ordinal)));
            Assert.Equal((0, 0), (status.Bursts, status.BurstTicksLeft));
            return;
        }

        var burst = Assert.Single(rig.Log.Tiers(GameRun.BurstLog));
        var (after, until) = (burst["after_frame"]!.GetValue<long>(), burst["until_frame"]!.GetValue<long>());
        Assert.Equal((ticks, $"{kind}: a zombie hits the player"), ((int)(until - after), burst["events"]!.GetValue<string>()));
        // Every frame of the burst got a turn, although the line before it was "wait" and the picture stood still ...
        var inBurst = sent.Where(s => s.Capture!.Value.Frame > after && s.Capture.Value.Frame <= until).ToArray();
        Assert.InRange(inBurst.Length, ticks - 1, ticks);
        Assert.All(inBurst, s => Assert.Equal(("wait", "applied"), (s.Line, s.Outcome)));
        Assert.True(inBurst.Count(s => s.Capture!.Value.Changed) <= 1, "the burst's frames were answered because they changed");
        // ... and after its last frame the policy idles again.
        Assert.DoesNotContain(sent, s => s.Capture!.Value.Frame > until);
        Assert.True(rig.Log.Steps().Count(s => s.Outcome == GameRun.IdleOutcome && s.Capture!.Value.Frame > until) >= 5, "no idle steps after the burst");
        // The event's text rode one policy turn, as a line of its own: the first turn the policy sent after the burst began.
        Assert.Single(rig.PolicyLines(), lines => lines.Contains(alert));
        var teller = Assert.Single(rig.Log.Steps(), s => s.Text?.Contains(alert) == true);
        Assert.InRange(teller.Capture!.Value.Frame, after - 1, after + 2);
        Assert.Equal((1, 0), (status.Bursts, status.BurstTicksLeft));
        _output.WriteLine($"burst of {ticks} ticks after frame {after}: {inBurst.Length} policy turns on frames {string.Join(' ', inBurst.Select(s => s.Capture!.Value.Frame))}; "
            + $"{sent.Length - inBurst.Length} turn(s) between the change (frame {changedAt + 1}) and the burst; idle from frame {until + 1}");
    }

    // ---- the engine load governor ----

    private sealed class ScriptedStatus : IEngineStatus
    {
        public Func<int, EngineLoad> Answer = _ => new EngineLoad(0, 0);
        public int Asked;

        public Task<EngineLoad> LoadAsync(CancellationToken cancel) => Task.FromResult(Answer(Interlocked.Increment(ref Asked)));
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [Fact]
    public async Task Governor_SlowsOnTwoBusyPollsInARow_LetsGoOnTwoClearOnes_AndTheRunsOwnTurnsAreNotLoad()
    {
        var unavailable = new EngineException(EngineFailure.Unavailable, "no status");
        // What each poll reads (running, queued) and how many of the run's own turns were in flight; null: the poll fails.
        var script = new (EngineLoad? Load, int Own)[]
        {
            (new EngineLoad(1, 0), 0),  // 1 busy
            (new EngineLoad(0, 0), 0),  // 2 clear: the row of busy polls is broken
            (new EngineLoad(2, 0), 2),  // 3 two requests, both the run's own: clear
            (new EngineLoad(1, 0), 0),  // 4 busy
            (new EngineLoad(0, 1), 0),  // 5 busy (a request waits): the second in a row -> slowed
            (new EngineLoad(0, 0), 0),  // 6 clear
            (new EngineLoad(3, 0), 2),  // 7 three, two of them the run's own: busy; the row of clear polls is broken
            (new EngineLoad(0, 0), 0),  // 8 clear
            (null, 0),                  // 9 no answer: says nothing, breaks the row
            (new EngineLoad(0, 0), 0),  // 10 clear
            (new EngineLoad(0, 0), 0),  // 11 clear, the second in a row -> the run's own rate
            (new EngineLoad(1, 0), 0),  // 12 busy
            (new EngineLoad(1, 0), 0),  // 13 busy -> slowed
            (null, 0),                  // 14
            (null, 0),                  // 15
            (null, 0),                  // 16 the third failed poll in a row -> let go
            (new EngineLoad(4, 2), 1),  // 17 busy
            (new EngineLoad(1, 0), 0)   // 18 busy -> slowed
        };
        var status = new ScriptedStatus();
        var own = 0;
        status.Answer = n =>
        {
            if (n > script.Length) throw new EngineException(EngineFailure.Rejected, "HTTP 404 on GET v1/status", 404); // 19: no such route -> off
            Volatile.Write(ref own, script[n - 1].Own);
            return script[n - 1].Load ?? throw unavailable;
        };
        var log = new RigLog();
        try
        {
            var changes = new List<(bool Slowed, int Poll)>();
            var governor = new LoadGovernor(status, _ => Volatile.Read(ref own), slowed => { lock (changes) changes.Add((slowed, Volatile.Read(ref status.Asked))); }, log,
                TimeProvider.System, () => 0, pollMs: 2);
            using var stop = new CancellationTokenSource();
            governor.Start(stop.Token);
            await Until(() => log.Events().Any(e => e.Details.ContainsKey("off")), what: "the governor giving up on an engine without a status");
            await Task.Delay(50);
            stop.Cancel();
            await governor.StopAsync();

            Assert.Equal(new[] { (true, 5), (false, 11), (true, 13), (false, 16), (true, 18), (false, 19) }, changes.ToArray());
            // It asked nineteen times and no more: an engine whose status cannot be read is not asked again.
            Assert.Equal((19, 19, false, 3), (status.Asked, governor.Polls, governor.Slowed, governor.Slowdowns));
            var polls = log.Tiers(LoadGovernor.LogName);
            Assert.Equal(19, polls.Length);
            // The run's own turns are taken out of what the engine counts.
            Assert.Equal((2, 2, 0, "ok"), (polls[2]["running"]!.GetValue<int>(), polls[2]["own"]!.GetValue<int>(), polls[2]["others"]!.GetValue<int>(), polls[2]["outcome"]!.GetValue<string>()));
            Assert.Equal((3, 2, 1), (polls[6]["running"]!.GetValue<int>(), polls[6]["own"]!.GetValue<int>(), polls[6]["others"]!.GetValue<int>()));
            Assert.Equal((4, 2, 1, 5), (polls[16]["running"]!.GetValue<int>(), polls[16]["queued"]!.GetValue<int>(), polls[16]["own"]!.GetValue<int>(), polls[16]["others"]!.GetValue<int>()));
            Assert.Equal("engine:unavailable", polls[8]["outcome"]!.GetValue<string>());
            Assert.Equal(new[] { 5, 6, 7, 8, 9, 10, 13, 14, 15, 18 }, polls.Where(p => p["slowed"]!.GetValue<bool>()).Select(p => p["poll"]!.GetValue<int>()));
            var events = log.Events().Where(e => e.Kind == LoadGovernor.Event).Select(e => e.Details).ToArray();
            Assert.Equal(new bool?[] { true, false, true, false, true, false, null }, events.Select(e => e["slowed"]?.GetValue<bool>()));
            Assert.Equal("engine:rejected", events[^1]["off"]!.GetValue<string>());
            var state = JsonSerializer.SerializeToNode(governor.Status())!;
            Assert.Equal((false, 19, 5, "engine:rejected"), (state["slowed"]!.GetValue<bool>(), state["polls"]!.GetValue<int>(), state["failures"]!.GetValue<int>(), state["off"]!.GetValue<string>()));
        }
        finally
        {
            Directory.Delete(log.Folder!, true);
        }
    }

    [Fact]
    public async Task EngineStatus_ReadsTheRequestsTheEngineServesAndHolds()
    {
        // The real engine's answer, as far as the governor reads it (Basalt 0.11, GET /v1/status).
        var body = """{"service":"basalt","model":"Qwen4-35B-A3B","loaded":true,"concurrency":{"serving":4,"requested":4,"running":2,"queued":1,"preempted":0,"preemptions":0},"activity":{"requests":25102,"in_flight":3,"last_request_at":1798331613}}"""u8.ToArray();
        Assert.Equal(new EngineLoad(2, 1), EngineStatusClient.Parse(body));
        // An engine without the slot counts: what is in flight is what it serves.
        Assert.Equal(new EngineLoad(3, 0), EngineStatusClient.Parse("""{"activity":{"requests":7,"in_flight":3}}"""u8.ToArray()));
        Assert.Equal(EngineFailure.Malformed, Assert.Throws<EngineException>(() => EngineStatusClient.Parse("""{"service":"other"}"""u8.ToArray())).Failure);

        // Over HTTP, against the scripted engine: the load, an engine without the route, and a wrong key.
        using var engine = new ScriptedEngine { OthersRunning = 2, OthersQueued = 3 };
        await using var client = new EngineStatusClient(engine.Url, null);
        Assert.Equal(new EngineLoad(2, 3), await client.LoadAsync(default));
        engine.StatusNamesLoad = false;
        Assert.Equal(EngineFailure.Malformed, (await Assert.ThrowsAsync<EngineException>(() => client.LoadAsync(default))).Failure);
        engine.StatusAnswer = 404;
        Assert.Equal(EngineFailure.Rejected, (await Assert.ThrowsAsync<EngineException>(() => client.LoadAsync(default))).Failure);
        using var locked = new ScriptedEngine("secret");
        await using var keyless = new EngineStatusClient(locked.Url, null);
        Assert.Equal(EngineFailure.Unauthorized, (await Assert.ThrowsAsync<EngineException>(() => keyless.LoadAsync(default))).Failure);
        await using var keyed = new EngineStatusClient(locked.Url, "secret");
        Assert.Equal(new EngineLoad(0, 0), await keyed.LoadAsync(default));
        // Every poll is a request of its own; the governor never posts.
        Assert.Equal(3, engine.StatusPolls);
        Assert.All(engine.Requests, r => Assert.Equal(("GET", "/v1/status"), (r.Method, r.Path)));
        var gone = new ScriptedEngine();
        var url = gone.Url;
        gone.Dispose();
        await using var nobody = new EngineStatusClient(url, null);
        Assert.Equal(EngineFailure.Unavailable, (await Assert.ThrowsAsync<EngineException>(() => nobody.LoadAsync(default))).Failure);
    }

    [Fact]
    public async Task TheGovernor_SlowsTheRunWhileOthersUseTheEngine_AndLetsItGoTwoClearPollsLater()
    {
        await using var rig = new Rig { GovernorPollMs = 60 };
        // Most polls find a turn of the run in the engine's slots; the world model turns at its cadence and has something to report.
        rig.PolicyDelayMs = 30;
        rig.Frames.Flutter = true;
        rig.World = (_, n) => new ScriptedReply(WorldJson($"state {n}", ("other", $"event {n}", false)));
        var run = rig.Start(orientation: true, persona: true);
        JsonObject[] Polls() => rig.Log.Tiers(LoadGovernor.LogName);
        // The milliseconds between the capture ticks of the ring's frames from that frame on.
        double[] Gaps(long fromSeq)
        {
            var ticks = run.Frames.Snapshot().Where(f => f.Seq >= fromSeq).Select(f => f.Timestamp).ToArray();
            return ticks.Skip(1).Select((tick, i) => (tick - ticks[i]) * 1000.0 / TimeProvider.System.TimestampFrequency).ToArray();
        }
        static double Median(double[] values) => values.OrderBy(v => v).ElementAt(values.Length / 2);

        // 1. The run's own turns are in the engine's count and are no load: nothing slows down.
        await Until(() => Polls().Length >= 5 && Polls().Count(p => p["running"]?.GetValue<int>() > 0) >= 2, what: "polls that found the run's own turns in the engine's slots");
        var alone = Polls();
        Assert.All(alone, p => Assert.Equal(("ok", 0, false), (p["outcome"]!.GetValue<string>(), p["others"]!.GetValue<int>(), p["slowed"]!.GetValue<bool>())));
        Assert.Equal(50, run.Status().FrameIntervalMs);
        var ownRate = Median(Gaps(run.Frames.LastSeq - 12));

        // 2. Requests of other clients on two polls in a row: the capture timer at twice its period, and no world turns.
        // (More of them than the run has sessions: the governor takes the run's own turns out of the engine's count
        // generously, so a single request of another client may hide behind a turn of the run for a poll.)
        rig.Engine.OthersRunning = 5;
        await Until(() => run.Status().FrameIntervalMs == 100, what: "the run slowed down");
        var slowedFrom = run.Frames.LastSeq + 2;
        await Task.Delay(150); // a world turn that was in flight when the run slowed down
        var (worldAt, skippedAt, stepsAt) = (run.World!.Turns, run.World.Skipped, run.Status().Steps);
        await Until(() => run.Frames.LastSeq >= slowedFrom + 9, what: "nine frames at the slow rate");
        var slowRate = Median(Gaps(slowedFrom));
        Assert.Equal(worldAt, run.World.Turns);
        Assert.True(run.World.Skipped >= skippedAt + 2, $"the world model skipped {run.World.Skipped - skippedAt} turns");
        // The policy goes on, at the frames' rate; the persona answers; the orientation tier passes.
        Assert.True(run.Status().Steps >= stepsAt + 5, "the policy stood still");
        var said = await run.SayAsync("Still there?", "mcp", TimeSpan.FromSeconds(10));
        Assert.Equal((false, "speech 1"), (said!.Queued, said.Answer!.Speech));
        run.Orientation!.Trigger(OrientationTier.IdleTrigger);
        await Until(() => run.Orientation.Passes >= 1, what: "an orientation pass while the run is slowed");
        Assert.Equal((100, worldAt), (run.Status().FrameIntervalMs, run.World.Turns));
        var governor = JsonSerializer.SerializeToNode(run.Status().Governor)!;
        Assert.Equal((true, 1), (governor["slowed"]!.GetValue<bool>(), governor["slowdowns"]!.GetValue<int>()));

        // 3. Two polls without it: the run's own rate, and the world model turns again.
        rig.Engine.OthersRunning = 0;
        await Until(() => run.Status().FrameIntervalMs == 50, what: "the run at its own rate again");
        var backFrom = run.Frames.LastSeq + 2;
        await Until(() => run.World.Turns > worldAt && run.Frames.LastSeq >= backFrom + 9, what: "world turns and frames at the run's own rate");
        var backRate = Median(Gaps(backFrom));
        await rig.StopAsync();

        var polls = Polls();
        // Slowed on the second busy poll in a row, let go on the second clear one.
        var busy = Array.FindIndex(polls, p => p["others"]?.GetValue<int>() > 0);
        Assert.Equal((false, true, true), (polls[busy]["slowed"]!.GetValue<bool>(), polls[busy + 1]["others"]!.GetValue<int>() > 0, polls[busy + 1]["slowed"]!.GetValue<bool>()));
        var clear = Array.FindIndex(polls, busy, p => p["others"]?.GetValue<int>() == 0);
        Assert.Equal((true, 0, false), (polls[clear]["slowed"]!.GetValue<bool>(), polls[clear + 1]["others"]!.GetValue<int>(), polls[clear + 1]["slowed"]!.GetValue<bool>()));
        Assert.Equal(new[] { true, false }, rig.Log.Events().Where(e => e.Kind == LoadGovernor.Event).Select(e => e.Details["slowed"]!.GetValue<bool>()));
        // The frames came at the timer's period: 50 ms, then 100, then 50 again.
        _output.WriteLine($"capture period, median ms: own rate {ownRate:0}, slowed {slowRate:0}, own rate again {backRate:0}; world turns skipped {run.World.Skipped}; "
            + $"polls {polls.Length}, of them with the run's own turns in the engine's count {polls.Count(p => p["running"]?.GetValue<int>() > 0)}");
        Assert.InRange(ownRate, 35, 70);
        Assert.InRange(slowRate, 85, 130);
        Assert.InRange(backRate, 35, 70);
        // The governor only ever read the status.
        Assert.All(rig.Engine.Requests.Where(r => r.Path == "/v1/status"), r => Assert.Equal("GET", r.Method));
        // (One poll may have been on its way when the run stopped.)
        Assert.InRange(rig.Engine.StatusPolls, polls.Length, polls.Length + 1);
    }
}
