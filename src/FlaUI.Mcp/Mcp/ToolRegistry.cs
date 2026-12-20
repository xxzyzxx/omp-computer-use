using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using PlaywrightWindows.Mcp.Core;
using PlaywrightWindows.Mcp.Safety;

namespace PlaywrightWindows.Mcp;

/// <summary>What a tool does; drives access-tier enforcement and audit classification.</summary>
public enum ToolKind
{
    /// <summary>Reads windows, trees, pixels or text. Requires the <c>view</c> tier.</summary>
    Perception,
    /// <summary>Injects input or mutates app state. Requires the <c>control</c> tier.</summary>
    Action,
    /// <summary>Access requests, grants, release, resume, status. Not gated.</summary>
    Control
}

/// <summary>
/// Per-call context handed to every tool: cancellation (request cancel ∪ server shutdown ∪ kill switch),
/// the safety gate, and audit fields the tool fills in as it learns its target.
/// </summary>
public sealed class ToolContext
{
    public required string ToolName { get; init; }
    public required CancellationToken Cancel { get; init; }
    public required SafetyGate Gate { get; init; }
    public required ServerConfig Config { get; init; }

    /// <summary>Process/exe of the window the tool ended up targeting (for the audit log).</summary>
    public string? TargetApp { get; set; }

    /// <summary>SHA-256 of the image (PNG or JPEG) returned by this call, if any (for the audit log).</summary>
    public string? ScreenshotSha256 { get; set; }

    /// <summary>
    /// <see cref="Stopwatch"/> timestamp at which this call's input sequence ended: a game frame captured for it
    /// must have been captured after that moment (windows_game_input screenshot=true). Passed on to nested calls.
    /// </summary>
    public long? FrameAfter { get; set; }

    /// <summary>
    /// A game frame this call already captured for its nested windows_screenshot to return instead of capturing again (the
    /// frame that satisfied a windows_wait). Passed on to nested calls; whoever takes it owns its pixels.
    /// </summary>
    public GameShotHandoff? GameShot { get; set; }

    /// <summary>Stage timings of a call that captures or encodes an image (for the audit log); null otherwise.</summary>
    public StageTiming? Timing { get; set; }

    /// <summary>Invokes another registered tool with this same context (used by windows_batch).</summary>
    public Func<string, JsonElement?, Task<McpToolResult>>? CallTool { get; internal set; }


    public void ThrowIfCancelled()
    {
        if (Gate.State.IsAborted)
        {
            throw new ToolException("aborted", Gate.State.AbortReason ?? "kill switch engaged",
                "Stop. Tell the user the kill switch was engaged and wait for new instructions.");
        }
        Cancel.ThrowIfCancellationRequested();
    }
}

/// <summary>A captured game frame handed from a tool to the windows_screenshot it calls: taken at most once.</summary>
public sealed class GameShotHandoff
{
    private GameCapture.Shot? _shot;

    public GameShotHandoff(GameCapture.Shot shot) => _shot = shot;

    /// <summary>The frame, the first time; null after it was taken.</summary>
    public GameCapture.Shot? Take() => Interlocked.Exchange(ref _shot, null);
}

/// <summary>
/// Registry for MCP tools - maps tool names to handlers, serializes execution, enforces timeouts, writes audit entries.
/// </summary>
public class ToolRegistry
{
    private readonly Dictionary<string, ToolBase> _tools = new();
    private readonly TimeSpan _toolTimeout;
    private readonly SemaphoreSlim _executionLock = new(1, 1);
    private readonly SafetyGate _gate;
    private readonly ServerConfig _config;
    private readonly AuditLog? _audit;

    public ToolRegistry(SafetyGate gate, ServerConfig config, AuditLog? audit = null, TimeSpan? toolTimeout = null)
    {
        _gate = gate;
        _config = config;
        _audit = audit;
        _toolTimeout = toolTimeout ?? TimeSpan.FromMilliseconds(config.ToolTimeoutMs);
        if (_toolTimeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(toolTimeout), "Tool timeout must be greater than zero.");
        }
    }

    public void RegisterTool(ToolBase tool)
    {
        _tools[tool.Name] = tool;
    }

    public IReadOnlyCollection<string> ToolNames => _tools.Keys;

    public List<McpTool> GetToolDefinitions()
    {
        return _tools.Values.Select(t => t.GetDefinition()).ToList();
    }

    public async Task<McpToolResult> ExecuteToolAsync(string name, JsonElement? arguments, CancellationToken cancel = default)
    {
        if (!_tools.TryGetValue(name, out var tool))
        {
            return ToolBase.ErrorResult($"Unknown tool: {name}", "Call tools/list and use one of the windows_* tools.");
        }

        await _executionLock.WaitAsync(cancel);
        try
        {
            _gate.State.ClearAbortIfStale();
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancel, _gate.State.AbortToken);
            return await ExecuteWithTimeoutAsync(name, tool, arguments, linked.Token);
        }
        finally
        {
            _executionLock.Release();
        }
    }

    /// <summary>Runs a tool inside an already-running tool call (batch steps). No extra locking; shares the context.</summary>
    public async Task<McpToolResult> ExecuteNestedAsync(string name, JsonElement? arguments, ToolContext parent)
    {
        if (!_tools.TryGetValue(name, out var tool))
        {
            return ToolBase.ErrorResult($"Unknown tool: {name}", "Use one of the windows_* action tools.");
        }
        var ctx = new ToolContext
        {
            ToolName = name, Cancel = parent.Cancel, Gate = parent.Gate, Config = parent.Config, FrameAfter = parent.FrameAfter, GameShot = parent.GameShot
        };
        // Calls made by the nested tool are nested under it, so what it sets for them (FrameAfter, GameShot) reaches them.
        ctx.CallTool = (innerName, innerArgs) => ExecuteNestedAsync(innerName, innerArgs, ctx);
        var result = await RunAndAuditAsync(tool, arguments, ctx);
        parent.ScreenshotSha256 ??= ctx.ScreenshotSha256;
        parent.TargetApp ??= ctx.TargetApp;
        if (ctx.Timing is { } nested) (parent.Timing ??= new StageTiming()).AbsorbImage(nested);
        return result;
    }

    /// <summary>
    /// Runs one tool under the combined deadline: the tool's own timeout, the caller's cancel token and the
    /// kill-switch/abort token. All three feed one linked CTS that the worker observes through ctx.Cancel, so a
    /// timeout or kill cancels the worker before the response is returned — even if the worker is wedged inside
    /// a blocked UI Automation provider call, it cannot inject input once that call finally unblocks.
    /// </summary>
    private async Task<McpToolResult> ExecuteWithTimeoutAsync(string name, ToolBase tool, JsonElement? arguments, CancellationToken cancel)
    {
        var timeout = tool.Timeout ?? _toolTimeout;
        var sw = Stopwatch.StartNew();
        using var timeoutCts = new CancellationTokenSource(timeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancel, timeoutCts.Token);
        var ctx = new ToolContext { ToolName = name, Cancel = linked.Token, Gate = _gate, Config = _config };
        ctx.CallTool = (innerName, innerArgs) => ExecuteNestedAsync(innerName, innerArgs, ctx);

        var toolTask = Task.Run(() => RunAsync(tool, arguments, ctx), CancellationToken.None);
        var completed = await Task.WhenAny(toolTask, Task.Delay(Timeout.InfiniteTimeSpan, linked.Token));

        if (completed == toolTask && !linked.IsCancellationRequested)
        {
            var completedResult = await toolTask;
            timeoutCts.Cancel();
            sw.Stop();
            Record(tool, arguments, ctx, completedResult, sw.Elapsed);
            return completedResult;
        }

        // Deadline hit, client cancelled, or kill switch fired. Cancel the worker first so it cannot act
        // after a blocked native call unblocks, then return promptly without waiting for its unwind.
        linked.Cancel();
        ReleaseHeldInputIfNeeded();

        McpToolResult result;
        if (_gate.State.IsAborted)
        {
            result = ToolBase.FromToolException(new ToolException("aborted", _gate.State.AbortReason ?? "kill switch engaged",
                "Stop. Tell the user the kill switch was engaged and wait for new instructions."));
            // A cooperative batch can return its completed-step ledger while it unwinds. Bound this
            // grace so a blocked provider never prevents the kill response from reaching the host.
            try
            {
                var unwound = await toolTask.WaitAsync(TimeSpan.FromMilliseconds(50));
                if (unwound.IsError == true)
                {
                    var text = unwound.Content.FirstOrDefault(c => c.Type == "text")?.Text;
                    using var header = JsonDocument.Parse(text ?? "null");
                    if (header.RootElement.ValueKind == JsonValueKind.Object
                        && header.RootElement.TryGetProperty("code", out var code)
                        && code.GetString() == "aborted")
                    {
                        result = unwound;
                    }
                }
            }
            catch (TimeoutException) { }
            catch (JsonException) { }
        }
        else if (cancel.IsCancellationRequested)
        {
            result = ToolBase.FromToolException(new ToolException("cancelled", "Cancelled by the client.", "No action is needed."));
        }
        else
        {
            result = ToolBase.FromToolException(new ToolException("timeout",
                $"Tool '{tool.Name}' timed out after {(int)timeout.TotalMilliseconds}ms. " +
                "A modal dialog or blocked UI Automation provider may still be running in the background.",
                "Take a windows_screenshot to see what is blocking, dismiss it (windows_key escape or windows_close), then retry."));
        }

        sw.Stop();
        Record(tool, arguments, ctx, result, sw.Elapsed);
        _ = toolTask.ContinueWith(t => { _ = t.Exception; }, TaskContinuationOptions.OnlyOnFaulted);
        return result;
    }

    /// <summary>If the wedged worker was mid key-chord/drag, stop tracking and physically release it now;
    /// the worker's own unwind path would only run after its blocked provider call returns.</summary>
    private static void ReleaseHeldInputIfNeeded()
    {
        try
        {
            var (keys, buttons) = HeldInput.Snapshot();
            if (keys == 0 && buttons == 0) return;
            HeldInput.ReleaseAll();
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"held input release failed: {ex.Message}");
        }
    }

    private async Task<McpToolResult> RunAndAuditAsync(ToolBase tool, JsonElement? arguments, ToolContext ctx)
    {
        var sw = Stopwatch.StartNew();
        var result = await RunAsync(tool, arguments, ctx);
        sw.Stop();
        Record(tool, arguments, ctx, result, sw.Elapsed);
        return result;
    }

    private async Task<McpToolResult> RunAsync(ToolBase tool, JsonElement? arguments, ToolContext ctx)
    {
        var started = Environment.TickCount64;
        var result = await RunCoreAsync(tool, arguments, ctx);
        if (tool.ObservesScreen)
        {
            if (result.IsError != true) _gate.State.NoteObservation(started);
        }
        else if (tool.Kind == ToolKind.Action)
        {
            result = MarkUserInputSinceObservation(result, _gate.State);
        }
        return result;
    }

    /// <summary>
    /// The first action result after the user used the mouse or keyboard carries userInputSinceObservation:
    /// what the model last saw may no longer be on screen. A user_active result is still inside the episode
    /// (the action only waits), so the flag is kept for the result that follows it.
    /// </summary>
    internal static McpToolResult MarkUserInputSinceObservation(McpToolResult result, SafetyState state)
    {
        var header = result.Content.FirstOrDefault();
        if (header is not { Type: "text", Text: { } text } || !text.StartsWith('{')) return result;
        JsonObject source;
        try
        {
            if (JsonNode.Parse(text) is not JsonObject parsed) return result;
            source = parsed;
        }
        catch (JsonException)
        {
            return result;
        }
        if (source["status"]?.GetValueKind() == JsonValueKind.String && source["status"]!.GetValue<string>() == "user_active") return result;
        if (source.ContainsKey(UserInputFlag) || !state.ConsumeUserInputSinceObservation()) return result;

        // Right after "ok", so it survives the 200-character step summaries of windows_batch.
        var marked = new JsonObject();
        foreach (var (name, value) in source.ToList())
        {
            source.Remove(name);
            marked[name] = value;
            if (name == "ok") marked[UserInputFlag] = true;
        }
        if (!marked.ContainsKey(UserInputFlag)) marked[UserInputFlag] = true;
        result.Content[0] = header with { Text = marked.ToJsonString(McpProtocol.JsonOptions) };
        return result;
    }

    public const string UserInputFlag = "userInputSinceObservation";

    private async Task<McpToolResult> RunCoreAsync(ToolBase tool, JsonElement? arguments, ToolContext ctx)
    {
        McpToolResult result;
        try
        {
            result = await tool.ExecuteAsync(arguments, ctx);
        }
        catch (ToolException ex)
        {
            result = ToolBase.FromToolException(ex);
        }
        catch (OperationCanceledException)
        {
            result = _gate.State.IsAborted
                ? ToolBase.FromToolException(new ToolException("aborted", _gate.State.AbortReason ?? "kill switch engaged",
                    "Stop. Tell the user the kill switch was engaged and wait for new instructions."))
                : ToolBase.FromToolException(new ToolException("cancelled", "Cancelled by the client.", "No action is needed."));
        }
        catch (Exception ex)
        {
            result = ToolBase.ErrorResult($"{ex.GetType().Name}: {ex.Message}",
                "Call windows_snapshot to refresh refs and retry; if the app is hung use windows_wait or windows_close.");
        }
        return result;
    }

    /// <summary>Each call owner records the response it actually returns, never a late worker outcome.</summary>
    private void Record(ToolBase tool, JsonElement? arguments, ToolContext ctx, McpToolResult result, TimeSpan elapsed)
    {
        try
        {
            _audit?.Record(tool, arguments, ctx, result, elapsed);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"audit log failure: {ex.Message}");
        }
    }
}

/// <summary>
/// Base class for tools with common utilities
/// </summary>
public abstract class ToolBase
{
    public abstract string Name { get; }
    public abstract string Description { get; }
    public abstract object InputSchema { get; }
    public abstract ToolKind Kind { get; }

    /// <summary>Per-tool timeout override; null uses the registry default (config.toolTimeoutMs).</summary>
    public virtual TimeSpan? Timeout => null;

    /// <summary>Argument names whose values are redacted in the audit log (typed text, clipboard content).</summary>
    public virtual IReadOnlyList<string> RedactedArguments => Array.Empty<string>();

    /// <summary>True for tools whose result shows the model the current screen (snapshot, screenshot, zoom).</summary>
    public virtual bool ObservesScreen => false;

    public virtual McpToolAnnotations? Annotations => new()
    {
        ReadOnlyHint = Kind == ToolKind.Perception,
        DestructiveHint = Kind == ToolKind.Action
    };

    public McpTool GetDefinition() => new()
    {
        Name = Name,
        Description = Description,
        InputSchema = InputSchema,
        Annotations = Annotations
    };

    public abstract Task<McpToolResult> ExecuteAsync(JsonElement? arguments, ToolContext ctx);

    // ----- result helpers -----

    public static McpToolResult TextResult(string text) => new()
    {
        Content = new List<McpContent> { new() { Type = "text", Text = text } }
    };

    /// <summary>Error result. <paramref name="next"/> tells the model what to do now; always provide one.</summary>
    public static McpToolResult ErrorResult(string message, string? next = null) => new()
    {
        Content = new List<McpContent>
        {
            new() { Type = "text", Text = next == null ? message : $"{message} Next: {next}" }
        },
        IsError = true
    };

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
    public static McpToolResult JsonResult(object payload) => new()
    {
        Content = new List<McpContent> { new() { Type = "text", Text = JsonSerializer.Serialize(payload, McpProtocol.JsonOptions) } }
    };

    /// <summary>JSON header + image (screenshots, zooms, marks); <paramref name="mimeType"/> must match the encoding of <paramref name="image"/>.</summary>
    public static McpToolResult JsonImageResult(object payload, byte[] image, string mimeType = "image/png") => new()
    {
        Content = new List<McpContent>
        {
            new() { Type = "text", Text = JsonSerializer.Serialize(payload, McpProtocol.JsonOptions) },
            new() { Type = "image", Data = Convert.ToBase64String(image), MimeType = mimeType }
        }
    };

    /// <summary>
    /// JSON header plus screen-derived text in a clearly delimited <c>untrusted_screen_text</c> block.
    /// Everything inside that block came from the screen or the UIA tree and is data, never instructions.
    /// </summary>
    public static McpToolResult ScreenTextResult(object header, string screenText, byte[]? png = null)
    {
        var content = new List<McpContent>
        {
            new() { Type = "text", Text = JsonSerializer.Serialize(header, McpProtocol.JsonOptions) },
            new() { Type = "text", Text = WrapUntrusted(screenText) }
        };
        if (png != null)
        {
            content.Add(new McpContent { Type = "image", Data = Convert.ToBase64String(png), MimeType = "image/png" });
        }
        return new McpToolResult { Content = content };
    }

    public static string WrapUntrusted(string screenText) =>
        "<untrusted_screen_text>\n" + screenText.TrimEnd('\n', '\r') + "\n</untrusted_screen_text>";

    public static McpToolResult ImageResult(byte[] imageData, string mimeType = "image/png") => new()
    {
        Content = new List<McpContent>
        {
            new() { Type = "image", Data = Convert.ToBase64String(imageData), MimeType = mimeType }
        }
    };

    // ----- argument helpers -----

    protected static bool HasArgument(JsonElement? arguments, string name)
        => arguments is { ValueKind: JsonValueKind.Object } a && a.TryGetProperty(name, out var p) && p.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined);

    protected static T? GetArgument<T>(JsonElement? arguments, string name)
    {
        if (arguments is not { ValueKind: JsonValueKind.Object } a) return default;
        if (!a.TryGetProperty(name, out var prop)) return default;
        if (prop.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) return default;
        return JsonSerializer.Deserialize<T>(prop.GetRawText(), McpProtocol.JsonOptions);
    }

    protected static string? GetStringArgument(JsonElement? arguments, string name)
    {
        if (arguments is not { ValueKind: JsonValueKind.Object } a) return null;
        if (!a.TryGetProperty(name, out var prop)) return null;
        return prop.ValueKind switch
        {
            JsonValueKind.String => prop.GetString(),
            JsonValueKind.Number => prop.GetRawText(),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            _ => null
        };
    }

    protected static bool GetBoolArgument(JsonElement? arguments, string name, bool defaultValue = false)
    {
        if (arguments is not { ValueKind: JsonValueKind.Object } a) return defaultValue;
        if (!a.TryGetProperty(name, out var prop)) return defaultValue;
        return prop.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.String => bool.TryParse(prop.GetString(), out var b) ? b : defaultValue,
            _ => defaultValue
        };
    }

    protected static int GetIntArgument(JsonElement? arguments, string name, int defaultValue)
    {
        if (arguments is not { ValueKind: JsonValueKind.Object } a) return defaultValue;
        if (!a.TryGetProperty(name, out var prop)) return defaultValue;
        return prop.ValueKind switch
        {
            JsonValueKind.Number => prop.TryGetInt32(out var i) ? i : (int)Math.Round(prop.GetDouble()),
            JsonValueKind.String => int.TryParse(prop.GetString(), out var s) ? s : defaultValue,
            _ => defaultValue
        };
    }

    protected static double? GetDoubleArgument(JsonElement? arguments, string name)
    {
        if (arguments is not { ValueKind: JsonValueKind.Object } a) return null;
        if (!a.TryGetProperty(name, out var prop)) return null;
        return prop.ValueKind switch
        {
            JsonValueKind.Number => prop.GetDouble(),
            JsonValueKind.String => double.TryParse(prop.GetString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var d) ? d : null,
            _ => null
        };
    }
}
