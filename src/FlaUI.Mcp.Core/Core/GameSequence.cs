using System.Drawing;
using System.Text.Json;

namespace PlaywrightWindows.Mcp.Core;

public enum GameEventKind
{
    KeyDown,
    KeyUp,
    KeyTap,
    MouseMove,
    MouseTo,
    ButtonDown,
    ButtonUp,
    Click,
    Scroll,
    Text,
    Wait,
    WaitChange,
    WaitStill
}

public enum GameButton
{
    Left,
    Right,
    Middle
}

/// <summary>One step of a <c>windows_game_input</c> sequence, already validated.</summary>
public sealed record GameEvent(GameEventKind Kind)
{
    public ScanKey Key { get; init; }
    public GameButton Button { get; init; }
    /// <summary>Relative mouse delta in mouse counts (MouseMove).</summary>
    public int Dx { get; init; }
    public int Dy { get; init; }
    /// <summary>Image-pixel target (MouseTo).</summary>
    public double X { get; init; }
    public double Y { get; init; }
    public string? ImageId { get; init; }
    /// <summary>Hold time (KeyTap/Click), move duration (MouseMove), delay (Wait) or timeout (WaitChange/WaitStill), in ms.</summary>
    public int Ms { get; init; }
    /// <summary>Where a WaitChange/WaitStill looks, in pixels of <see cref="ImageId"/> (default the latest image); null for the whole picture.</summary>
    public RectangleF? Region { get; init; }
    /// <summary>WaitChange: share of the region's cells that must differ from the baseline.</summary>
    public double MinChange { get; init; } = FrameWatcher.DefaultMinChange;
    /// <summary>WaitChange: image whose grid is the baseline (default the picture when the wait starts).</summary>
    public string? Since { get; init; }
    /// <summary>WaitStill: how long the region must stay without motion.</summary>
    public int QuietMs { get; init; } = ScreenSettle.QuietMs;
    /// <summary>WaitStill: share of the region's cells that may change between samples without counting as motion.</summary>
    public double Tolerance { get; init; } = ScreenSettle.MotionRatio;
    /// <summary>MouseTo: refuse a frame older than this; null leaves it to the sequence's max_frame_age_ms.</summary>
    public int? MaxFrameAgeMs { get; init; }
    /// <summary>MouseTo: <see cref="GameSequence.VerifyPatch"/> or <see cref="GameSequence.VerifyGeometry"/>; null leaves it to the sequence's verify.</summary>
    public string? Verify { get; init; }
    /// <summary>Wheel notches, positive = up/away from the user (Scroll).</summary>
    public int Amount { get; init; }
    public string? Text { get; init; }

    /// <summary>Time this step is expected to take, for the sequence budget.</summary>
    public int PlannedMs => Kind switch
    {
        GameEventKind.KeyTap or GameEventKind.Click or GameEventKind.MouseMove or GameEventKind.Wait
            or GameEventKind.WaitChange or GameEventKind.WaitStill => Ms,
        GameEventKind.Text => (Text?.Length ?? 0) * GameSequence.TextCharMs,
        GameEventKind.Scroll => Math.Abs(Amount) * GameSequence.ScrollNotchMs,
        _ => 0
    };

    public string Describe() => Kind switch
    {
        GameEventKind.KeyDown => $"key_down {Key.Name}",
        GameEventKind.KeyUp => $"key_up {Key.Name}",
        GameEventKind.KeyTap => $"key {Key.Name} {Ms}ms",
        GameEventKind.MouseMove => $"mouse_move {Dx},{Dy}",
        GameEventKind.MouseTo => $"mouse_to {X:0},{Y:0}",
        GameEventKind.ButtonDown => $"button_down {Button.ToString().ToLowerInvariant()}",
        GameEventKind.ButtonUp => $"button_up {Button.ToString().ToLowerInvariant()}",
        GameEventKind.Click => $"click {Button.ToString().ToLowerInvariant()} {Ms}ms",
        GameEventKind.Scroll => $"scroll {Amount}",
        GameEventKind.Text => $"text ({Text?.Length ?? 0} chars)",
        GameEventKind.WaitChange => $"wait_change {Ms}ms",
        GameEventKind.WaitStill => $"wait_still {Ms}ms",
        _ => $"wait {Ms}ms"
    };
}

/// <summary>
/// Pure parser for the <c>events</c> array of <c>windows_game_input</c>. Each event is an object with a
/// <c>do</c> field. The whole sequence runs inside the server with millisecond timing, so one model round trip
/// can hold a key, turn the camera and click.
/// </summary>
public static class GameSequence
{
    public const int MaxEvents = 200;
    public const int MaxTotalMs = 30000;
    public const int MaxStepMs = 10000;
    public const int MaxDelta = 20000;
    public const int MaxTextChars = 256;
    public const int DefaultTapMs = 50;
    public const int TextCharMs = 12;
    public const int ScrollNotchMs = 15;
    public const int MaxFrameAgeLimitMs = 600_000;

    /// <summary>Values of <c>verify</c>: the frame's geometry only (default), or also the picture around the target.</summary>
    public const string VerifyGeometry = "geometry", VerifyPatch = "patch";

    private const string Shape =
        "Each event is {\"do\": ...}: key_down/key_up {key}; key {key, hold_ms}; mouse_move {dx, dy, ms}; " +
        "mouse_to {x, y, image_id, max_frame_age_ms, verify}; button_down/button_up {button}; click {button, hold_ms}; scroll {amount}; " +
        "text {text}; wait {ms}; wait_change {timeout_ms, region, image_id, min_change, since}; " +
        "wait_still {timeout_ms, quiet_ms, region, image_id, tolerance}.";

    private const string StateShape =
        "state is {keys: [key names to hold], buttons: [left|right|middle to hold], tap: [key names or {\"button\": ...} to press " +
        "once], look: {dx, dy, ms=100}, ttl_ms=1000 (100..10000)}; it replaces the previous state completely, {} releases everything.";

    private static readonly HashSet<string> StateFields = new(StringComparer.Ordinal) { "keys", "buttons", "tap", "look", "ttl_ms" };

    /// <summary>
    /// Index of the first event whose key press would complete the kill-switch chord, given the keys already
    /// held; -1 when none does. Modifiers count while they are down (a tapped modifier is up again before the
    /// next event). Pure: <paramref name="virtualKeyOf"/> and <paramref name="isKillChord"/> (MOD_ flags,
    /// virtual key) are supplied by the caller.
    /// </summary>
    public static int FirstKillChord(IReadOnlyList<GameEvent> events, IEnumerable<ScanKey> held,
        Func<ScanKey, uint> virtualKeyOf, Func<uint, uint, bool> isKillChord)
    {
        var down = new HashSet<ScanKey>(held);
        for (var i = 0; i < events.Count; i++)
        {
            var ev = events[i];
            switch (ev.Kind)
            {
                case GameEventKind.KeyUp:
                    down.Remove(ev.Key);
                    break;
                case GameEventKind.KeyDown or GameEventKind.KeyTap:
                    var vk = virtualKeyOf(ev.Key);
                    if (Safety.KillChordDetector.ModifierOf(vk) != 0)
                    {
                        if (ev.Kind == GameEventKind.KeyDown) down.Add(ev.Key);
                        break;
                    }
                    uint modifiers = 0;
                    foreach (var key in down) modifiers |= Safety.KillChordDetector.ModifierOf(virtualKeyOf(key));
                    if (isKillChord(modifiers, vk)) return i;
                    break;
            }
        }
        return -1;
    }

    /// <summary>
    /// Whether a windows_game_input call carries a <c>state</c> (true) or <c>events</c> (false): exactly one of them, else
    /// bad_request. <c>release_all</c> is a third, separate form handled before this.
    /// </summary>
    public static bool IsStateCall(JsonElement? arguments)
    {
        bool Has(string name) => arguments is { ValueKind: JsonValueKind.Object } a
            && a.TryGetProperty(name, out var p) && p.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined);
        var events = Has("events");
        var state = Has("state");
        if (events && state)
        {
            throw new ToolException("bad_request", "Pass either events or state, not both.",
                "events runs a timed sequence and returns when it is done; state says what should be held from now on and returns at once. Send them in separate calls.");
        }
        if (!events && !state)
        {
            throw new ToolException("bad_request", "Pass events (a timed sequence) or state (what should be held from now on).", $"{Shape} {StateShape}");
        }
        return state;
    }

    /// <summary>
    /// Parses a <c>state</c> object into the complete <see cref="DesiredState"/> it describes; bad_request for unknown fields,
    /// values out of range, and a key or button both held and tapped.
    /// </summary>
    public static DesiredState ParseState(JsonElement state)
    {
        if (state.ValueKind != JsonValueKind.Object) throw BadState("state must be an object.");
        foreach (var field in state.EnumerateObject())
        {
            if (!StateFields.Contains(field.Name)) throw BadState($"state has an unknown field '{field.Name}'.");
        }
        var keys = Names(state, "keys").Select(ScanCodes.Require).Distinct().ToList();
        var buttons = Names(state, "buttons").Select(name => ButtonNamed(name, "state.buttons", StateShape)).Distinct().ToList();
        var tapKeys = new List<ScanKey>();
        var tapButtons = new List<GameButton>();
        if (state.TryGetProperty("tap", out var tap) && tap.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
        {
            if (tap.ValueKind != JsonValueKind.Array) throw BadState("state.tap must be an array of key names and {\"button\": ...} objects.");
            foreach (var item in tap.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String)
                {
                    var key = ScanCodes.Require(item.GetString());
                    if (!tapKeys.Contains(key)) tapKeys.Add(key);
                }
                else if (item.ValueKind == JsonValueKind.Object && Str(item, "button") is { } name)
                {
                    var button = ButtonNamed(name, "state.tap", StateShape);
                    if (!tapButtons.Contains(button)) tapButtons.Add(button);
                }
                else
                {
                    throw BadState("state.tap entries are key names (\"e\") or button objects ({\"button\": \"left\"}).");
                }
            }
        }
        if (tapKeys.FirstOrDefault(keys.Contains) is { Name: not null } heldTap)
        {
            throw BadState($"state.tap names '{heldTap.Name}', which state.keys holds: a held key cannot also be tapped.");
        }
        if (tapButtons.Where(buttons.Contains).Select(b => (GameButton?)b).FirstOrDefault() is { } heldButton)
        {
            throw BadState($"state.tap names the {heldButton.ToString().ToLowerInvariant()} button, which state.buttons holds: a held button cannot also be tapped.");
        }
        LookRequest? look = null;
        if (state.TryGetProperty("look", out var l) && l.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
        {
            if (l.ValueKind != JsonValueKind.Object) throw BadState("state.look must be {dx, dy, ms}.");
            var dx = IntAt(l, "dx", 0, -MaxDelta, MaxDelta, "state.look.dx", StateShape);
            var dy = IntAt(l, "dy", 0, -MaxDelta, MaxDelta, "state.look.dy", StateShape);
            if (dx == 0 && dy == 0) throw BadState("state.look needs a non-zero dx or dy (relative mouse counts).");
            look = new LookRequest(dx, dy, IntAt(l, "ms", DesiredState.DefaultLookMs, 1, MaxStepMs, "state.look.ms", StateShape));
        }
        return new DesiredState
        {
            Keys = keys,
            Buttons = buttons,
            TapKeys = tapKeys,
            TapButtons = tapButtons,
            Look = look,
            TtlMs = IntAt(state, "ttl_ms", DesiredState.DefaultTtlMs, DesiredState.MinTtlMs, DesiredState.MaxTtlMs, "state.ttl_ms", StateShape)
        };
    }

    /// <summary>
    /// True when the state would complete the kill-switch chord: one of its held or tapped keys with the modifiers it holds.
    /// Everything the state does not name is released first, so only its own modifiers count.
    /// </summary>
    public static bool StateKillChord(DesiredState state, Func<ScanKey, uint> virtualKeyOf, Func<uint, uint, bool> isKillChord)
    {
        uint modifiers = 0;
        foreach (var key in state.Keys) modifiers |= Safety.KillChordDetector.ModifierOf(virtualKeyOf(key));
        foreach (var key in state.Keys.Concat(state.TapKeys))
        {
            var vk = virtualKeyOf(key);
            if (Safety.KillChordDetector.ModifierOf(vk) == 0 && isKillChord(modifiers, vk)) return true;
        }
        return false;
    }

    public static IReadOnlyList<GameEvent> Parse(JsonElement? arguments)
    {
        if (arguments is not { ValueKind: JsonValueKind.Object } a
            || !a.TryGetProperty("events", out var list)
            || list.ValueKind != JsonValueKind.Array)
        {
            throw Bad("events must be an array of event objects.");
        }
        return ParseEvents(list);
    }

    public static IReadOnlyList<GameEvent> ParseEvents(JsonElement list)
    {
        var events = new List<GameEvent>();
        var total = 0L;
        var index = 0;
        foreach (var item in list.EnumerateArray())
        {
            if (events.Count >= MaxEvents)
            {
                throw Bad($"Too many events (limit {MaxEvents}); split the sequence across calls.");
            }
            var ev = ParseOne(item, index++);
            total += ev.PlannedMs;
            if (total > MaxTotalMs)
            {
                throw Bad($"The sequence would run longer than {MaxTotalMs} ms; split it across calls.");
            }
            events.Add(ev);
        }
        if (events.Count == 0)
        {
            throw Bad("events is empty.");
        }
        return events;
    }

    private static GameEvent ParseOne(JsonElement item, int index)
    {
        if (item.ValueKind != JsonValueKind.Object)
        {
            throw Bad($"events[{index}] must be an object.");
        }
        var verb = Str(item, "do") ?? Str(item, "action") ?? Str(item, "type");
        switch (verb?.Trim().ToLowerInvariant())
        {
            case "key_down":
                return new GameEvent(GameEventKind.KeyDown) { Key = ScanCodes.Require(Str(item, "key")) };
            case "key_up":
                return new GameEvent(GameEventKind.KeyUp) { Key = ScanCodes.Require(Str(item, "key")) };
            case "key":
            case "tap":
                return new GameEvent(GameEventKind.KeyTap)
                {
                    Key = ScanCodes.Require(Str(item, "key")),
                    Ms = Int(item, "hold_ms", DefaultTapMs, 1, MaxStepMs, index)
                };
            case "mouse_move":
            case "look":
                var dx = Int(item, "dx", 0, -MaxDelta, MaxDelta, index);
                var dy = Int(item, "dy", 0, -MaxDelta, MaxDelta, index);
                if (dx == 0 && dy == 0)
                {
                    throw Bad($"events[{index}] mouse_move needs a non-zero dx or dy (relative mouse counts).");
                }
                return new GameEvent(GameEventKind.MouseMove) { Dx = dx, Dy = dy, Ms = Int(item, "ms", 0, 0, MaxStepMs, index) };
            case "mouse_to":
                if (!item.TryGetProperty("x", out _) || !item.TryGetProperty("y", out _))
                {
                    throw Bad($"events[{index}] mouse_to needs x and y (pixels of the latest screenshot).");
                }
                return new GameEvent(GameEventKind.MouseTo)
                {
                    X = Dbl(item, "x", index),
                    Y = Dbl(item, "y", index),
                    ImageId = Str(item, "image_id"),
                    MaxFrameAgeMs = item.TryGetProperty("max_frame_age_ms", out _) ? Int(item, "max_frame_age_ms", 0, 1, MaxFrameAgeLimitMs, index) : null,
                    Verify = ParseVerify(Str(item, "verify"), $"events[{index}].verify")
                };
            case "button_down":
                return new GameEvent(GameEventKind.ButtonDown) { Button = Button(item, index) };
            case "button_up":
                return new GameEvent(GameEventKind.ButtonUp) { Button = Button(item, index) };
            case "click":
                return new GameEvent(GameEventKind.Click)
                {
                    Button = Button(item, index),
                    Ms = Int(item, "hold_ms", DefaultTapMs, 1, MaxStepMs, index)
                };
            case "scroll":
                var amount = Int(item, "amount", 0, -100, 100, index);
                if (amount == 0)
                {
                    throw Bad($"events[{index}] scroll needs a non-zero amount (wheel notches, positive = up).");
                }
                return new GameEvent(GameEventKind.Scroll) { Amount = amount };
            case "text":
                var text = Str(item, "text");
                if (string.IsNullOrEmpty(text) || text.Length > MaxTextChars)
                {
                    throw Bad($"events[{index}] text must be 1..{MaxTextChars} characters.");
                }
                return new GameEvent(GameEventKind.Text) { Text = text };
            case "wait":
            case "sleep":
                return new GameEvent(GameEventKind.Wait) { Ms = Int(item, "ms", 0, 1, MaxStepMs, index) };
            case "wait_change":
                return new GameEvent(GameEventKind.WaitChange)
                {
                    Ms = Timeout(item, index),
                    Region = Region(item, index),
                    ImageId = Str(item, "image_id"),
                    MinChange = Ratio(item, "min_change", FrameWatcher.DefaultMinChange, 0, false, $"events[{index}].min_change"),
                    Since = Str(item, "since")
                };
            case "wait_still":
                return new GameEvent(GameEventKind.WaitStill)
                {
                    Ms = Timeout(item, index),
                    Region = Region(item, index),
                    ImageId = Str(item, "image_id"),
                    QuietMs = Int(item, "quiet_ms", ScreenSettle.QuietMs, 1, MaxStepMs, index),
                    Tolerance = Ratio(item, "tolerance", ScreenSettle.MotionRatio, 0, true, $"events[{index}].tolerance")
                };
            default:
                throw Bad($"events[{index}] has unknown do='{verb ?? ""}'.");
        }
    }

    /// <summary>
    /// The sequence's own <c>max_frame_age_ms</c> and <c>verify</c>, which apply to every absolute event that does not set
    /// its own. bad_request for values out of range.
    /// </summary>
    public static (int? MaxFrameAgeMs, string? Verify) ParseBinding(JsonElement? arguments)
    {
        if (arguments is not { ValueKind: JsonValueKind.Object } a) return (null, null);
        int? maxAge = null;
        if (a.TryGetProperty("max_frame_age_ms", out var p) && p.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
        {
            if (p.ValueKind != JsonValueKind.Number || !p.TryGetInt32(out var value) || value < 1 || value > MaxFrameAgeLimitMs)
            {
                throw Bad($"max_frame_age_ms must be an integer between 1 and {MaxFrameAgeLimitMs}.");
            }
            maxAge = value;
        }
        return (maxAge, ParseVerify(Str(a, "verify"), "verify"));
    }

    /// <summary>What an absolute event is checked with: its own options, else the sequence's (geometry only by default).</summary>
    public static BindOptions BindingOf(GameEvent ev, (int? MaxFrameAgeMs, string? Verify) sequence)
        => new(ev.MaxFrameAgeMs ?? sequence.MaxFrameAgeMs, (ev.Verify ?? sequence.Verify) == VerifyPatch);

    private static string? ParseVerify(string? value, string what)
    {
        if (value == null) return null;
        var verify = value.Trim().ToLowerInvariant();
        if (verify is VerifyGeometry or VerifyPatch) return verify;
        throw Bad($"{what} must be \"{VerifyGeometry}\" or \"{VerifyPatch}\" (got '{value}').");
    }

    private static int Timeout(JsonElement item, int index)
    {
        if (!item.TryGetProperty("timeout_ms", out _))
        {
            throw Bad($"events[{index}] needs timeout_ms (how long the wait may take; a wait that runs out does not stop the sequence).");
        }
        return Int(item, "timeout_ms", 0, 1, MaxStepMs, index);
    }

    /// <summary>
    /// The optional <c>region</c> {x, y, width, height} of a wait, in image pixels; bad_request when it is not such an
    /// object with a positive size. Shared with windows_wait.
    /// </summary>
    public static RectangleF? Region(JsonElement item, int index) => ParseRegion(item, "region", $"events[{index}].region");

    /// <summary>The optional rectangle <paramref name="name"/> of <paramref name="item"/>; <paramref name="what"/> names it in errors.</summary>
    public static RectangleF? ParseRegion(JsonElement item, string name, string what)
    {
        if (!item.TryGetProperty(name, out var r) || r.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) return null;
        double Get(string part)
        {
            if (r.ValueKind == JsonValueKind.Object && r.TryGetProperty(part, out var p) && p.ValueKind == JsonValueKind.Number) return p.GetDouble();
            throw new ToolException("bad_request", $"{what} must be {{x, y, width, height}} in image pixels (missing the number '{part}').",
                "Pass region={\"x\":0,\"y\":0,\"width\":100,\"height\":100} in pixels of image_id (default the latest image), or omit it.");
        }
        var region = new RectangleF((float)Get("x"), (float)Get("y"), (float)Get("width"), (float)Get("height"));
        if (region.Width <= 0 || region.Height <= 0)
        {
            throw new ToolException("bad_request", $"{what} width and height must be positive (got {region.Width}x{region.Height}).",
                "Pass a region with a positive width and height, or omit it.");
        }
        return region;
    }

    /// <summary>
    /// The optional share <paramref name="name"/> of <paramref name="item"/>: above <paramref name="min"/> (or equal to it with
    /// <paramref name="minInclusive"/>) and at most 1; <paramref name="what"/> names it in errors. Shared with windows_wait.
    /// </summary>
    public static double Ratio(JsonElement item, string name, double defaultValue, double min, bool minInclusive, string what)
    {
        const string next = "Pass a share of the region's cells between 0 and 1 (e.g. 0.02), or omit it for the default.";
        if (!item.TryGetProperty(name, out var p) || p.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) return defaultValue;
        if (p.ValueKind != JsonValueKind.Number) throw new ToolException("bad_request", $"{what} must be a number (a share of the region's cells, 0..1).", next);
        var value = p.GetDouble();
        if (value > 1 || value < min || (!minInclusive && value <= min))
        {
            throw new ToolException("bad_request", $"{what} must be {(minInclusive ? "at least" : "above")} {min} and at most 1 (got {value}).", next);
        }
        return value;
    }

    /// <summary>
    /// Splits a relative move into <paramref name="steps"/> deltas whose sums are exactly dx and dy
    /// (rounding error is carried, never dropped).
    /// </summary>
    public static IReadOnlyList<(int Dx, int Dy)> SplitDelta(int dx, int dy, int steps)
    {
        steps = Math.Max(1, steps);
        var result = new List<(int, int)>(steps);
        int sentX = 0, sentY = 0;
        for (var i = 1; i <= steps; i++)
        {
            var targetX = (int)Math.Round((double)dx * i / steps, MidpointRounding.AwayFromZero);
            var targetY = (int)Math.Round((double)dy * i / steps, MidpointRounding.AwayFromZero);
            var stepX = targetX - sentX;
            var stepY = targetY - sentY;
            sentX = targetX;
            sentY = targetY;
            if (stepX != 0 || stepY != 0) result.Add((stepX, stepY));
        }
        return result;
    }

    /// <summary>How many chunks a relative move is sent in: ~8 ms cadence when timed, else ≤120 counts per chunk.</summary>
    public static int StepsFor(int dx, int dy, int ms)
    {
        var largest = Math.Max(Math.Abs(dx), Math.Abs(dy));
        var steps = ms > 0 ? ms / 8 : (int)Math.Ceiling(largest / 120.0);
        return Math.Clamp(steps, 1, Math.Max(1, Math.Min(largest, 500)));
    }

    private static GameButton Button(JsonElement item, int index) => ButtonNamed(Str(item, "button") ?? "left", $"events[{index}]", Shape);

    private static GameButton ButtonNamed(string name, string what, string hint) => name.Trim().ToLowerInvariant() switch
    {
        "left" => GameButton.Left,
        "right" => GameButton.Right,
        "middle" => GameButton.Middle,
        _ => throw new ToolException("bad_request", $"{what} has unknown button '{name}' (use left, right or middle).", hint)
    };

    /// <summary>The string array <paramref name="name"/> of a state; empty when absent.</summary>
    private static IEnumerable<string> Names(JsonElement state, string name)
    {
        if (!state.TryGetProperty(name, out var list) || list.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) return Array.Empty<string>();
        if (list.ValueKind != JsonValueKind.Array || list.EnumerateArray().Any(item => item.ValueKind != JsonValueKind.String))
        {
            throw BadState($"state.{name} must be an array of names.");
        }
        return list.EnumerateArray().Select(item => item.GetString()!).ToList();
    }

    private static string? Str(JsonElement item, string name)
    {
        if (!item.TryGetProperty(name, out var p)) return null;
        return p.ValueKind switch
        {
            JsonValueKind.String => p.GetString(),
            JsonValueKind.Number => p.GetRawText(),
            _ => null
        };
    }

    private static int Int(JsonElement item, string name, int defaultValue, int min, int max, int index)
        => IntAt(item, name, defaultValue, min, max, $"events[{index}].{name}", Shape);

    private static int IntAt(JsonElement item, string name, int defaultValue, int min, int max, string what, string hint)
    {
        var value = defaultValue;
        if (item.TryGetProperty(name, out var p))
        {
            if (p.ValueKind == JsonValueKind.Number)
            {
                value = p.TryGetInt32(out var i) ? i : (int)Math.Round(p.GetDouble());
            }
            else if (p.ValueKind == JsonValueKind.String && int.TryParse(p.GetString(), out var s))
            {
                value = s;
            }
            else if (p.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
            {
                throw new ToolException("bad_request", $"{what} must be an integer.", hint);
            }
        }
        if (value < min || value > max)
        {
            throw new ToolException("bad_request", $"{what} must be between {min} and {max} (got {value}).", hint);
        }
        return value;
    }

    private static double Dbl(JsonElement item, string name, int index)
    {
        var p = item.GetProperty(name);
        if (p.ValueKind == JsonValueKind.Number) return p.GetDouble();
        if (p.ValueKind == JsonValueKind.String && double.TryParse(p.GetString(),
                System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var d))
        {
            return d;
        }
        throw Bad($"events[{index}].{name} must be a number.");
    }

    private static ToolException Bad(string message) => new("bad_request", message, Shape);

    private static ToolException BadState(string message) => new("bad_request", message, StateShape);
}
