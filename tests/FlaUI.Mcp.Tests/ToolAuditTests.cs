using System.Text.Json;
using System.Text.Json.Nodes;
using PlaywrightWindows.Mcp;
using PlaywrightWindows.Mcp.Core;
using PlaywrightWindows.Mcp.Safety;
using Xunit;

namespace FlaUI.Mcp.Tests;

/// <summary>The <c>timing</c> member of tool-call audit records: present for image calls, with only the stages that apply.</summary>
public class ToolAuditTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "wcu-tool-audit-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    private sealed class DelegateTool(string name, Func<ToolContext, Task<McpToolResult>> run) : ToolBase
    {
        public override string Name => name;
        public override string Description => "Audit record test tool";
        public override object InputSchema => new { type = "object" };
        public override ToolKind Kind => ToolKind.Perception;
        public override Task<McpToolResult> ExecuteAsync(JsonElement? arguments, ToolContext ctx) => run(ctx);
    }

    private ToolRegistry NewRegistry(AuditLog audit)
    {
        var config = new ServerConfig { BlockHarnessTerminal = false, GrantsPath = "" };
        var gate = new SafetyGate(new SafetyState(config), new AccessPolicy(config), new DenyPrompter(), new NullOverlay(), config);
        return new ToolRegistry(gate, config, audit);
    }

    /// <summary>The records of the run by tool name, the last one per tool (a nested call is recorded too).</summary>
    private Dictionary<string, JsonObject> Records()
        => Directory.GetFiles(_dir, "audit-*.jsonl").SelectMany(File.ReadLines)
            .Select(line => JsonNode.Parse(line)!.AsObject())
            .GroupBy(r => (string)r["tool"]!)
            .ToDictionary(g => g.Key, g => g.Last());

    private static McpToolResult Image() => ToolBase.JsonImageResult(new { ok = true }, new byte[] { 1, 2, 3 });

    [Fact]
    public async Task ImageCall_RecordsTheStagesThatApply_GameInputAddsInjectMs_OthersNoTiming()
    {
        var audit = new AuditLog(_dir);
        var registry = NewRegistry(audit);
        registry.RegisterTool(new DelegateTool("shot", ctx =>
        {
            ctx.Timing = new StageTiming { CaptureMs = 12.3456, ScaleMs = 3.2, EncodeMs = 20, ImageBytes = 4096, Method = "screen-client" };
            return Task.FromResult(Image());
        }));
        registry.RegisterTool(new DelegateTool("clipboard", ctx =>
        {
            ctx.Timing = new StageTiming { ScaleMs = 1.5, EncodeMs = 2.5, ImageBytes = 10, Method = "clipboard" };
            return Task.FromResult(Image());
        }));
        registry.RegisterTool(new DelegateTool("inject", ctx =>
        {
            ctx.Timing = new StageTiming { InjectMs = 51.25 };
            return Task.FromResult(ToolBase.JsonResult(new { ok = true }));
        }));
        registry.RegisterTool(new DelegateTool("inject_and_shot", async ctx =>
        {
            ctx.Timing = new StageTiming { InjectMs = 60 };
            var shot = await ctx.CallTool!("shot", null);
            var result = ToolBase.JsonResult(new { ok = true });
            result.Content.AddRange(shot.Content);
            return result;
        }));
        registry.RegisterTool(new DelegateTool("plain", _ => Task.FromResult(ToolBase.JsonResult(new { ok = true }))));

        foreach (var name in new[] { "shot", "clipboard", "inject", "inject_and_shot", "plain" })
        {
            await registry.ExecuteToolAsync(name, null);
        }
        audit.Dispose(); // closes the append handle, so the file can be read
        var records = Records();

        var shotTiming = records["shot"]["timing"]!.AsObject();
        Assert.Equal(new[] { "capture_ms", "scale_ms", "encode_ms", "image_bytes", "method" }, shotTiming.Select(p => p.Key));
        Assert.Equal(12.35, (double)shotTiming["capture_ms"]!);
        Assert.Equal(3.2, (double)shotTiming["scale_ms"]!);
        Assert.Equal(20, (double)shotTiming["encode_ms"]!);
        Assert.Equal(4096, (int)shotTiming["image_bytes"]!);
        Assert.Equal("screen-client", (string)shotTiming["method"]!);

        Assert.Equal(new[] { "scale_ms", "encode_ms", "image_bytes", "method" }, records["clipboard"]["timing"]!.AsObject().Select(p => p.Key));
        Assert.Equal(new[] { "inject_ms" }, records["inject"]["timing"]!.AsObject().Select(p => p.Key));
        Assert.Equal(51.25, (double)records["inject"]["timing"]!["inject_ms"]!);

        // The nested screenshot's stages land in the outer record too, next to the sequence time.
        var combined = records["inject_and_shot"]["timing"]!.AsObject();
        Assert.Equal(new[] { "capture_ms", "scale_ms", "encode_ms", "image_bytes", "method", "inject_ms" }, combined.Select(p => p.Key));
        Assert.Equal(60, (double)combined["inject_ms"]!);
        Assert.Equal(4096, (int)combined["image_bytes"]!);

        Assert.False(records["plain"].ContainsKey("timing"));
    }

    [Fact]
    public void AbsorbImage_KeepsTheFirstImage()
    {
        var outer = new StageTiming { InjectMs = 5 };
        outer.AbsorbImage(new StageTiming { CaptureMs = 1, ImageBytes = 100, Method = "printwindow" });
        outer.AbsorbImage(new StageTiming { CaptureMs = 9, ImageBytes = 900, Method = "bitblt" });
        Assert.Equal(1, outer.CaptureMs);
        Assert.Equal(100, outer.ImageBytes);
        Assert.Equal("printwindow", outer.Method);
        Assert.Equal(5, outer.InjectMs);
    }
}
