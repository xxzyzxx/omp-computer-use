namespace PlaywrightWindows.Mcp.Core;

/// <summary>Length limit for screen text (window titles, element names) quoted in tool results.</summary>
public static class TextLimit
{
    public static string Truncate(string? text, int max) =>
        text == null ? "" : text.Length <= max ? text : text[..max];
}
