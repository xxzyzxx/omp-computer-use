using System.Globalization;
using PlaywrightWindows.Mcp.Core;

namespace PlaywrightWindows.Mcp.Game;

/// <summary>What one action line asks for.</summary>
public enum ActionKind
{
    /// <summary>Keys and buttons to hold (everything else comes up), optionally a look and taps.</summary>
    State,

    /// <summary><c>.</c>: hold what the previous line held, with no new look or tap.</summary>
    Keep,

    /// <summary><c>wait</c>: hold nothing.</summary>
    Wait,

    /// <summary><c>click</c>, <c>rclick</c>, <c>dclick</c>, <c>move</c> at a point of the frame.</summary>
    Pointer,

    /// <summary><c>type</c>: type a text (only with the profile's <c>allowText</c>).</summary>
    Type,

    /// <summary><c>done</c>: the goal is reached; ends the run.</summary>
    Done,

    /// <summary><c>fail</c>: the goal cannot be reached; ends the run.</summary>
    Fail
}

public enum PointerKind
{
    Click,
    RightClick,
    DoubleClick,
    Move
}

/// <summary>
/// The grammar of an action line, in one place: the parser reads it and the system prompt is written from it, so the two
/// cannot drift. Spelling chosen with the live engine's tokenizer (E8): space-separated lower-case words from a vocabulary
/// of single-token names, signed numbers for the look (a sign after a space is one token, and it tells a look from the
/// digit keys), no joins, no JSON. One line, at most <see cref="MaxLineChars"/> characters:
/// <code>
/// line    := action [ "#" note ]
/// action  := "." | "wait" | "done" [text] | "fail" [text] | "type" text
///          | ("click" | "rclick" | "dclick" | "move") x y
///          | item { item } [ look ]          (at least one item or the look)
/// item    := key | button | "tap" (key | button)
/// look    := dx dy                           (signed integers: +12 -3, in look units)
/// button  := "lmb" | "rmb" | "mmb"
/// key     := a key name of the game input (ScanCodes) that is a word or one letter or digit
/// </code>
/// </summary>
public static class ActionGrammar
{
    public const string Keep = ".", Wait = "wait", Done = "done", Fail = "fail", Type = "type", Tap = "tap";
    public const char NoteMark = '#';
    public const int MaxLineChars = 240, MaxNoteChars = 120, MaxMessageChars = 200, MaxTextChars = 120;

    public static readonly IReadOnlyList<(string Verb, PointerKind Kind)> PointerVerbs = new[]
    {
        ("click", PointerKind.Click), ("rclick", PointerKind.RightClick), ("dclick", PointerKind.DoubleClick), ("move", PointerKind.Move)
    };

    public static readonly IReadOnlyList<(string Name, GameButton Button)> Buttons = new[]
    {
        ("lmb", GameButton.Left), ("rmb", GameButton.Right), ("mmb", GameButton.Middle)
    };

    /// <summary>Key names the model may never use whatever the profile allows (S7): they are not keys of the game input either.</summary>
    public static readonly IReadOnlyList<string> NeverKeys = new[] { "win", "lwin", "rwin", "windows", "meta", "cmd", "super", "printscreen", "prtsc", "print", "snapshot" };

    /// <summary>
    /// Key combinations the model may never send, held together or held while one is tapped (S7). Ctrl+Alt+Del also covers
    /// the keypad's delete.
    /// </summary>
    public static readonly IReadOnlyList<(string Name, string[][] AnyOf)> NeverCombos = new[]
    {
        ("alt+tab", new[] { new[] { "alt", "ralt" }, new[] { "tab" } }),
        ("alt+esc", new[] { new[] { "alt", "ralt" }, new[] { "esc" } }),
        ("ctrl+esc", new[] { new[] { "ctrl", "rctrl" }, new[] { "esc" } }),
        ("alt+f4", new[] { new[] { "alt", "ralt" }, new[] { "f4" } }),
        ("ctrl+alt+del", new[] { new[] { "ctrl", "rctrl" }, new[] { "alt", "ralt" }, new[] { "delete", "numpaddecimal" } })
    };

    /// <summary>
    /// The key names the grammar accepts, canonical name first: every ScanCodes name that is a word, a letter or a digit
    /// (punctuation aliases such as "." or "#" would collide with the grammar's own marks; their word forms stay).
    /// </summary>
    public static readonly IReadOnlyDictionary<string, ScanKey> Keys = BuildKeys();

    /// <summary>Canonical key names in the order the prompt lists them.</summary>
    public static readonly IReadOnlyList<string> CanonicalKeys = Keys.Values.Select(k => k.Name).Distinct().ToList();

    private static Dictionary<string, ScanKey> BuildKeys()
    {
        var keys = new Dictionary<string, ScanKey>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in ScanCodes.Names)
        {
            if (name.Length == 0 || !name.All(char.IsAsciiLetterOrDigit)) continue;
            if (!ScanCodes.TryGet(name, out var key) || !key.Name.All(char.IsAsciiLetterOrDigit)) continue;
            keys[name] = key;
        }
        return keys;
    }

    public static bool TryButton(string token, out GameButton button)
    {
        foreach (var (name, b) in Buttons)
        {
            if (string.Equals(name, token, StringComparison.OrdinalIgnoreCase))
            {
                button = b;
                return true;
            }
        }
        button = default;
        return false;
    }

    public static string ButtonName(GameButton button) => Buttons.First(b => b.Button == button).Name;
}

/// <summary>
/// What a line may do on this run: the frame it answers (for coordinates), the coordinate space, the look unit and bound,
/// the profile's allowed keys and text permission, and the kill-switch check (the virtual key of a hardware key and the
/// configured chord). Pure data and functions, so the parser stays pure.
/// </summary>
public sealed record ActionRules
{
    public const string PixelSpace = "pixels", ThousandSpace = "1000";

    public int FrameWidth { get; init; } = 448;
    public int FrameHeight { get; init; } = 252;
    public string PointerSpace { get; init; } = PixelSpace;
    public int LookUnit { get; init; } = 10;
    public int MaxLook { get; init; } = 99;
    public bool AllowText { get; init; }

    /// <summary>Canonical key names and button names the profile allows; null allows every key the grammar has.</summary>
    public IReadOnlySet<string>? AllowKeys { get; init; }

    public Func<ScanKey, uint> VirtualKeyOf { get; init; } = _ => 0;
    public Func<uint, uint, bool> IsKillChord { get; init; } = (_, _) => false;

    /// <summary>
    /// The profile's <c>allowKeys</c> as canonical names (aliases such as "lshift" become "shift"); names the grammar does
    /// not know are dropped and returned so the caller can report them.
    /// </summary>
    public static (IReadOnlySet<string>? Allowed, List<string> Unknown) Allowed(IEnumerable<string>? names)
    {
        var unknown = new List<string>();
        if (names == null) return (null, unknown);
        var allowed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in names)
        {
            var name = raw?.Trim() ?? "";
            if (ActionGrammar.TryButton(name, out var button)) allowed.Add(ActionGrammar.ButtonName(button));
            else if (ActionGrammar.Keys.TryGetValue(name, out var key)) allowed.Add(key.Name);
            else unknown.Add(name);
        }
        return (allowed, unknown);
    }
}

/// <summary>A line that parsed: what to do, and the optional note (A4).</summary>
public sealed record ParsedAction(ActionKind Kind)
{
    public IReadOnlyList<ScanKey> Keys { get; init; } = Array.Empty<ScanKey>();
    public IReadOnlyList<GameButton> Buttons { get; init; } = Array.Empty<GameButton>();
    public IReadOnlyList<ScanKey> TapKeys { get; init; } = Array.Empty<ScanKey>();
    public IReadOnlyList<GameButton> TapButtons { get; init; } = Array.Empty<GameButton>();

    /// <summary>The look in mouse counts (units times the look unit); null for none.</summary>
    public (int Dx, int Dy)? Look { get; init; }

    public PointerKind Pointer { get; init; }

    /// <summary>The pointer target in pixels of the frame the line answers.</summary>
    public double X { get; init; }

    public double Y { get; init; }

    /// <summary>The message of done/fail, the text of type.</summary>
    public string? Text { get; init; }

    public string? Note { get; init; }

    /// <summary>True when the line keeps keys or buttons down.</summary>
    public bool Holds => Keys.Count + Buttons.Count > 0;

    /// <summary>
    /// The state this line maps onto (A1): its keys and buttons held, its taps, its look spread over <paramref name="lookMs"/>,
    /// under the dead-man limit <paramref name="ttlMs"/>. <c>wait</c> is the empty state, which releases everything.
    /// </summary>
    public DesiredState ToState(int lookMs, int ttlMs) => Kind switch
    {
        ActionKind.Wait => new DesiredState(),
        _ => new DesiredState
        {
            Keys = Keys,
            Buttons = Buttons,
            TapKeys = TapKeys,
            TapButtons = TapButtons,
            Look = Look is { } look ? new LookRequest(look.Dx, look.Dy, lookMs) : null,
            TtlMs = ttlMs
        }
    };
}

/// <summary>A parse: the action, or a named error with a short reason. Never both.</summary>
public sealed record ParseOutcome(ParsedAction? Action, string? Error, string? Reason)
{
    public bool Ok => Action != null;

    public static ParseOutcome Of(ParsedAction action) => new(action, null, null);

    public static ParseOutcome Bad(string error, string reason) => new(null, error, reason);
}

/// <summary>
/// The one parser of action lines (A6). Total: every string gives an action or a named error, never an exception (fuzz-tested).
/// The errors: <c>empty</c>, <c>too_long</c>, <c>unknown_word</c>, <c>missing_argument</c>, <c>extra_argument</c>,
/// <c>bad_number</c>, <c>look_too_large</c>, <c>outside_frame</c>, <c>held_and_tapped</c>, <c>key_not_allowed</c>,
/// <c>forbidden_key</c>, <c>forbidden_combo</c>, <c>kill_switch_chord</c>, <c>text_not_allowed</c>.
/// </summary>
public static class ActionParser
{
    public static ParseOutcome Parse(string? line, ActionRules rules)
    {
        if (string.IsNullOrWhiteSpace(line)) return ParseOutcome.Bad("empty", "the reply was empty");
        var text = line.Trim();
        if (text.Length > ActionGrammar.MaxLineChars) return ParseOutcome.Bad("too_long", $"the line has {text.Length} characters, at most {ActionGrammar.MaxLineChars}");
        string? note = null;
        var mark = text.IndexOf(ActionGrammar.NoteMark);
        if (mark >= 0)
        {
            note = Bounded(Clean(text[(mark + 1)..]), ActionGrammar.MaxNoteChars);
            if (note.Length == 0) note = null;
            text = text[..mark].Trim();
        }
        var tokens = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length == 0) return ParseOutcome.Bad("empty", "the line has no action before the note");
        var first = tokens[0];

        if (Is(first, ActionGrammar.Keep) || Is(first, ActionGrammar.Wait))
        {
            if (tokens.Length > 1) return ParseOutcome.Bad("extra_argument", $"'{first}' takes nothing after it, got '{tokens[1]}'");
            return ParseOutcome.Of(new ParsedAction(Is(first, ActionGrammar.Keep) ? ActionKind.Keep : ActionKind.Wait) { Note = note });
        }
        if (Is(first, ActionGrammar.Done) || Is(first, ActionGrammar.Fail))
        {
            return ParseOutcome.Of(new ParsedAction(Is(first, ActionGrammar.Done) ? ActionKind.Done : ActionKind.Fail)
            {
                Text = Bounded(Clean(Rest(text, first)), ActionGrammar.MaxMessageChars),
                Note = note
            });
        }
        if (Is(first, ActionGrammar.Type))
        {
            if (!rules.AllowText) return ParseOutcome.Bad("text_not_allowed", "typing text is off for this game");
            var typed = Clean(Rest(text, first));
            if (typed.Length == 0) return ParseOutcome.Bad("missing_argument", "type needs the text after it");
            if (typed.Length > ActionGrammar.MaxTextChars) return ParseOutcome.Bad("too_long", $"type takes at most {ActionGrammar.MaxTextChars} characters");
            return ParseOutcome.Of(new ParsedAction(ActionKind.Type) { Text = typed, Note = note });
        }
        foreach (var (verb, kind) in ActionGrammar.PointerVerbs)
        {
            if (Is(first, verb)) return Pointer(tokens, kind, note, rules);
        }
        return State(tokens, note, rules);
    }

    private static ParseOutcome Pointer(string[] tokens, PointerKind kind, string? note, ActionRules rules)
    {
        var verb = tokens[0].ToLowerInvariant();
        if (tokens.Length < 3) return ParseOutcome.Bad("missing_argument", $"{verb} needs x y");
        if (tokens.Length > 3) return ParseOutcome.Bad("extra_argument", $"{verb} takes only x y, got '{tokens[3]}'");
        if (!TryInt(tokens[1], out var x) || !TryInt(tokens[2], out var y)) return ParseOutcome.Bad("bad_number", $"{verb} needs whole numbers, got '{tokens[1]} {tokens[2]}'");
        double px, py;
        if (rules.PointerSpace == ActionRules.ThousandSpace)
        {
            if (x is < 0 or > 1000 || y is < 0 or > 1000) return ParseOutcome.Bad("outside_frame", $"{x} {y} is outside 0..1000");
            px = Math.Min(rules.FrameWidth - 1, x * rules.FrameWidth / 1000.0);
            py = Math.Min(rules.FrameHeight - 1, y * rules.FrameHeight / 1000.0);
        }
        else
        {
            if (x < 0 || y < 0 || x >= rules.FrameWidth || y >= rules.FrameHeight)
            {
                return ParseOutcome.Bad("outside_frame", $"{x} {y} is outside the picture (0..{rules.FrameWidth - 1}, 0..{rules.FrameHeight - 1})");
            }
            px = x;
            py = y;
        }
        var needs = kind switch { PointerKind.Click or PointerKind.DoubleClick => "lmb", PointerKind.RightClick => "rmb", _ => null };
        if (needs != null && rules.AllowKeys != null && !rules.AllowKeys.Contains(needs))
        {
            return ParseOutcome.Bad("key_not_allowed", $"{verb} needs {needs}, which this game does not allow");
        }
        return ParseOutcome.Of(new ParsedAction(ActionKind.Pointer) { Pointer = kind, X = px, Y = py, Note = note });
    }

    private static ParseOutcome State(string[] tokens, string? note, ActionRules rules)
    {
        var keys = new List<ScanKey>();
        var buttons = new List<GameButton>();
        var tapKeys = new List<ScanKey>();
        var tapButtons = new List<GameButton>();
        int? dx = null, dy = null;
        for (var i = 0; i < tokens.Length; i++)
        {
            var token = tokens[i];
            if (dx != null && dy != null) return ParseOutcome.Bad("extra_argument", $"the look must come last, got '{token}' after it");
            // dx carries a sign (that is what tells a look from the digit keys); once dx is there, dy may come without one
            // (models write "+5 0").
            if (token[0] is '+' or '-' || (dx != null && token.All(char.IsAsciiDigit)))
            {
                if (!TryInt(token, out var value)) return ParseOutcome.Bad("bad_number", $"'{token}' is not a whole number");
                if (dx == null) dx = value;
                else dy = value;
                continue;
            }
            if (dx != null) return ParseOutcome.Bad("missing_argument", "a look is two signed numbers, dx then dy (like +12 -3)");
            var tap = Is(token, ActionGrammar.Tap);
            if (tap)
            {
                if (++i >= tokens.Length) return ParseOutcome.Bad("missing_argument", "tap needs a key or button after it");
                token = tokens[i];
            }
            if (ActionGrammar.TryButton(token, out var button))
            {
                if (!Allowed(rules, ActionGrammar.ButtonName(button))) return ParseOutcome.Bad("key_not_allowed", $"'{token.ToLowerInvariant()}' is not allowed in this game");
                Add(tap ? tapButtons : buttons, button);
                continue;
            }
            if (ActionGrammar.NeverKeys.Contains(token, StringComparer.OrdinalIgnoreCase))
            {
                return ParseOutcome.Bad("forbidden_key", $"'{token.ToLowerInvariant()}' is never sent");
            }
            if (ActionGrammar.Keys.TryGetValue(token, out var key))
            {
                if (!Allowed(rules, key.Name)) return ParseOutcome.Bad("key_not_allowed", $"'{key.Name}' is not allowed in this game");
                Add(tap ? tapKeys : keys, key);
                continue;
            }
            if (token.All(char.IsAsciiDigit)) return ParseOutcome.Bad("bad_number", $"'{token}' is no key; a look needs signs (like +12 -3)");
            return ParseOutcome.Bad("unknown_word", $"'{Bounded(token, 24)}' is no key, button or action");
        }
        if (dx != null && dy == null) return ParseOutcome.Bad("missing_argument", "a look is two signed numbers, dx then dy (like +12 -3)");
        if (tapKeys.FirstOrDefault(keys.Contains) is { Name: not null } both) return ParseOutcome.Bad("held_and_tapped", $"'{both.Name}' is both held and tapped");
        if (tapButtons.Where(buttons.Contains).Select(b => (GameButton?)b).FirstOrDefault() is { } bothButton)
        {
            return ParseOutcome.Bad("held_and_tapped", $"'{ActionGrammar.ButtonName(bothButton)}' is both held and tapped");
        }
        (int, int)? look = null;
        if (dx is { } lx && dy is { } ly)
        {
            if (Math.Abs(lx) > rules.MaxLook || Math.Abs(ly) > rules.MaxLook) return ParseOutcome.Bad("look_too_large", $"a look is at most {rules.MaxLook} per axis");
            if (lx != 0 || ly != 0) look = (lx * rules.LookUnit, ly * rules.LookUnit);
        }
        var names = keys.Concat(tapKeys).Select(k => k.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var (combo, anyOf) in ActionGrammar.NeverCombos)
        {
            if (anyOf.All(group => group.Any(names.Contains))) return ParseOutcome.Bad("forbidden_combo", $"{combo} is never sent");
        }
        var action = new ParsedAction(ActionKind.State) { Keys = keys, Buttons = buttons, TapKeys = tapKeys, TapButtons = tapButtons, Look = look, Note = note };
        if (GameSequence.StateKillChord(action.ToState(DesiredState.DefaultLookMs, DesiredState.DefaultTtlMs), rules.VirtualKeyOf, rules.IsKillChord))
        {
            return ParseOutcome.Bad("kill_switch_chord", "that is the kill-switch chord");
        }
        return ParseOutcome.Of(action);
    }

    private static bool Allowed(ActionRules rules, string name) => rules.AllowKeys == null || rules.AllowKeys.Contains(name);

    private static void Add<T>(List<T> list, T item)
    {
        if (!list.Contains(item)) list.Add(item);
    }

    private static bool Is(string token, string word) => string.Equals(token, word, StringComparison.OrdinalIgnoreCase);

    /// <summary>Whole numbers with an optional sign and at most six digits; nothing else (no exponents, no separators).</summary>
    private static bool TryInt(string token, out int value)
    {
        value = 0;
        var digits = token.AsSpan();
        if (digits.Length > 0 && digits[0] is '+' or '-') digits = digits[1..];
        if (digits.Length is 0 or > 6) return false;
        foreach (var c in digits)
        {
            if (!char.IsAsciiDigit(c)) return false;
        }
        return int.TryParse(token, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out value);
    }

    /// <summary>The text after the first word, as written.</summary>
    private static string Rest(string text, string first) => text.Length > first.Length ? text[first.Length..].Trim() : "";

    /// <summary>Control characters become spaces (a line is one line; typed text must not carry them).</summary>
    private static string Clean(string text)
    {
        if (!text.Any(char.IsControl)) return text.Trim();
        return new string(text.Select(c => char.IsControl(c) ? ' ' : c).ToArray()).Trim();
    }

    private static string Bounded(string text, int max) => text.Length <= max ? text : text[..max];
}
