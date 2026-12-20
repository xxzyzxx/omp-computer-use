using System.Text.Json;
using System.Text.Json.Nodes;
using PlaywrightWindows.Mcp.Safety;

namespace PlaywrightWindows.Mcp;

/// <summary>
/// The audit record of one MCP tool call. <see cref="AuditLog"/> itself lives in the core library and knows
/// nothing of tools; this builds the record from the tool, its context and its result and appends it.
/// </summary>
public static class ToolAudit
{
    public static void Record(this AuditLog audit, ToolBase tool, JsonElement? arguments, ToolContext ctx, McpToolResult result, TimeSpan elapsed)
    {
        var firstText = result.Content.FirstOrDefault(c => c.Type == "text")?.Text ?? "";
        string? status = null;
        string? code = null;
        if (firstText.StartsWith('{'))
        {
            try
            {
                var node = JsonNode.Parse(firstText);
                status = node?["status"]?.GetValue<string>();
                code = node?["code"]?.GetValue<string>();
            }
            catch
            {
                // Not a JSON header; keep the raw summary.
            }
        }

        var entry = new JsonObject
        {
            ["ts"] = DateTime.UtcNow.ToString("o"),
            ["session"] = audit.SessionId,
            ["tool"] = tool.Name,
            ["kind"] = tool.Kind.ToString().ToLowerInvariant(),
            ["target_app"] = ctx.TargetApp,
            ["args"] = AuditLog.Redact(arguments, tool.RedactedArguments),
            ["ok"] = result.IsError != true && status == null,
            ["status"] = status,
            ["code"] = code,
            ["is_error"] = result.IsError == true,
            ["result"] = Summarize(firstText),
            ["images"] = result.Content.Count(c => c.Type == "image"),
            ["screenshot_sha256"] = ctx.ScreenshotSha256,
            ["duration_ms"] = (int)elapsed.TotalMilliseconds
        };
        if (ctx.Timing is { } timing) entry["timing"] = timing.ToJson();
        audit.Write(entry);
    }

    private static string Summarize(string text)
    {
        // Screen text is data; keep only a short, single-line prefix in the log.
        var oneLine = text.Replace("\r", "").Replace("\n", " ");
        return oneLine.Length <= 300 ? oneLine : oneLine[..300] + "…";
    }
}
