namespace PlaywrightWindows.Mcp;

/// <summary>
/// Structured tool failure/status. <see cref="IsError"/>=false produces a normal result whose JSON
/// carries <c>status</c> (e.g. needs_user_confirmation, user_active) instead of an MCP error.
/// </summary>
public class ToolException : Exception
{
    public string Code { get; }
    public string? Next { get; }
    public bool IsError { get; init; } = true;
    public object? Payload { get; init; }

    public ToolException(string code, string message, string? next = null) : base(message)
    {
        Code = code;
        Next = next;
    }
}
