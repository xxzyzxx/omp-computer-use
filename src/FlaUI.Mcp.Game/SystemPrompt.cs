using System.Text;

namespace PlaywrightWindows.Mcp.Game;

/// <summary>
/// The session's one fixed message (A7), written from <see cref="ActionGrammar"/> (the words, the key vocabulary, the never
/// list) and the run's <see cref="ActionRules"/> (allowed keys, text permission, coordinate space, look unit and bound), plus
/// the profile's brief. It names nothing that changes between runs of a profile (no goal, no frame size), so the engine's
/// cache of it survives from run to run; the goal arrives in the first turn's text.
/// </summary>
public static class SystemPrompt
{
    /// <summary>
    /// <paramref name="worldState"/>: the run has a world-model tier, so some turns carry its state; the prompt says what that
    /// line is. Without the tier the prompt is the same text as before the tier existed.
    /// </summary>
    public static string Build(ActionRules rules, string? brief, bool worldState = false)
    {
        var allowed = rules.AllowKeys;
        var keys = allowed == null ? ActionGrammar.CanonicalKeys : ActionGrammar.CanonicalKeys.Where(allowed.Contains).ToList();
        var buttons = ActionGrammar.Buttons.Select(b => b.Name).Where(b => allowed == null || allowed.Contains(b)).ToList();
        var canClick = allowed == null || allowed.Contains("lmb");
        var canRightClick = allowed == null || allowed.Contains("rmb");
        var pointer = new List<string>();
        if (canClick) pointer.Add("click x y");
        if (canRightClick) pointer.Add("rclick x y");
        if (canClick) pointer.Add("dclick x y");
        pointer.Add("move x y");
        var where = rules.PointerSpace == ActionRules.ThousandSpace
            ? "x y run from 0 0 (top left) to 1000 1000 (bottom right) of the picture"
            : "x y are pixels of the picture, 0 0 is its top left corner";

        var b = new StringBuilder();
        b.Append("You play a video game. Each user turn shows the game's newest picture. Answer with exactly one line, nothing else.\n");
        b.Append("The line is the complete input from now on:\n");
        b.Append("- keys and buttons to hold, separated by spaces; everything not named is released. Example: w shift\n");
        b.Append($"- end it with two signed numbers to turn the camera: dx dy, + is right/down, - is left/up, one unit = {rules.LookUnit} mouse counts, at most {rules.MaxLook}. Example: w +12 -3\n");
        b.Append($"- {ActionGrammar.Tap} <key> presses a key once. Example: w {ActionGrammar.Tap} space\n");
        b.Append($"- {ActionGrammar.Keep} holds the same as before; {ActionGrammar.Wait} holds nothing\n");
        b.Append($"- {string.Join(", ", pointer)}: act at a point; {where}\n");
        if (rules.AllowText) b.Append($"- {ActionGrammar.Type} <text> types the text\n");
        b.Append($"- {ActionGrammar.Done} <message> when the goal is reached; {ActionGrammar.Fail} <message> when it cannot be reached\n");
        b.Append($"- optional at the end: {ActionGrammar.NoteMark} a short note to remember\n");
        b.Append("Keys: ").Append(KeyList(keys)).Append('\n');
        if (buttons.Count > 0) b.Append("Mouse buttons: ").Append(string.Join(' ', buttons)).Append('\n');
        b.Append("Never: Windows keys, print screen, alt+tab, alt+esc, ctrl+esc, alt+f4, ctrl+alt+del.\n");
        b.Append("Some user turns start with text: the goal, your notes, or why your last line was not used.");
        if (worldState)
        {
            b.Append("\nA line \"world-state (age N s): {...}\" is a watcher's report of the game from N seconds ago: state is what the picture showed, events what happened, predict what it expects. Use it; the picture is newer.");
        }
        if (!string.IsNullOrWhiteSpace(brief)) b.Append("\nThe game: ").Append(brief.Trim());
        return b.ToString();
    }

    /// <summary>Key names, with runs of letters, digits and function keys written as ranges (a-z, 0-9, f1-f12).</summary>
    public static string KeyList(IReadOnlyList<string> keys)
    {
        var set = new HashSet<string>(keys, StringComparer.OrdinalIgnoreCase);
        var parts = new List<string>();
        var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Range(IEnumerable<string> run, string label)
        {
            var names = run.ToList();
            if (names.All(set.Contains))
            {
                parts.Add(label);
                taken.UnionWith(names);
            }
        }
        Range(Enumerable.Range('a', 26).Select(c => ((char)c).ToString()), "a-z");
        Range(Enumerable.Range(0, 10).Select(d => d.ToString()), "0-9");
        Range(Enumerable.Range(1, 12).Select(n => "f" + n), "f1-f12");
        parts.AddRange(keys.Where(k => !taken.Contains(k)));
        return string.Join(' ', parts);
    }
}
