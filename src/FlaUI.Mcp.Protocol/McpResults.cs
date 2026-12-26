using System.Text.Json;

namespace PlaywrightWindows.Mcp;

/// <summary>
/// The shapes of a tool result both executables return: a single-line JSON header (<c>ok</c>, and <c>code</c> or
/// <c>status</c> with <c>message</c> and <c>next</c> on a refusal), optionally followed by an image.
/// </summary>
public static class McpResults
{
    public static McpToolResult Text(string text) => new()
    {
        Content = new List<McpContent> { new() { Type = "text", Text = text } }
    };

    /// <summary>Error result. <paramref name="next"/> tells the model what to do now; always provide one.</summary>
    public static McpToolResult Error(string message, string? next = null) => new()
    {
        Content = new List<McpContent>
        {
            new() { Type = "text", Text = next == null ? message : $"{message} Next: {next}" }
        },
        IsError = true
    };

    /// <summary>
    /// The result of a refusal: <c>{"ok": false, "code" (an error) or "status" (not an error), "message", "next", "data"?}</c>.
    /// </summary>
    public static McpToolResult FromToolException(ToolException ex)
    {
        var payload = new Dictionary<string, object?>
        {
            ["ok"] = false,
            [ex.IsError ? "code" : "status"] = ex.Code,
            ["message"] = ex.Message,
            ["next"] = ex.Next
        };
        if (ex.Payload is { } data)
        {
            payload["data"] = data;
        }
        return new McpToolResult
        {
            Content = new List<McpContent> { new() { Type = "text", Text = JsonSerializer.Serialize(payload, McpProtocol.JsonOptions) } },
            IsError = ex.IsError ? true : null
        };
    }

    /// <summary>Structured JSON result (single-line JSON so the host shows it compactly).</summary>
    public static McpToolResult Json(object payload) => new()
    {
        Content = new List<McpContent> { new() { Type = "text", Text = JsonSerializer.Serialize(payload, McpProtocol.JsonOptions) } }
    };

    /// <summary>JSON header + image; <paramref name="mimeType"/> must match the encoding of <paramref name="image"/>.</summary>
    public static McpToolResult JsonImage(object payload, byte[] image, string mimeType = "image/png") => new()
    {
        Content = new List<McpContent>
        {
            new() { Type = "text", Text = JsonSerializer.Serialize(payload, McpProtocol.JsonOptions) },
            new() { Type = "image", Data = Convert.ToBase64String(image), MimeType = mimeType }
        }
    };
}
