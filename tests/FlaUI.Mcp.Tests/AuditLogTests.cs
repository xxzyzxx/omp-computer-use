using System.Text.Json.Nodes;
using PlaywrightWindows.Mcp.Safety;
using Xunit;

namespace FlaUI.Mcp.Tests;

public class AuditLogTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "wcu-audit-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    /// <summary>
    /// Every server instance appends to the same daily file through a handle of its own. Each AuditLog here
    /// has its own handle too, so this is the multi-instance case: no record may be torn, overwritten or lost.
    /// </summary>
    [Fact]
    public async Task WritersWithSeparateHandles_KeepEveryRecordWhole()
    {
        const int writers = 4, records = 250;
        static string Pad(int writer, int seq) => new((char)('a' + writer), seq * 37 % 6000);

        var logs = Enumerable.Range(0, writers).Select(_ => new AuditLog(_dir)).ToArray();
        try
        {
            using var start = new ManualResetEventSlim();
            var tasks = logs.Select((log, writer) => Task.Run(() =>
            {
                start.Wait();
                for (var seq = 0; seq < records; seq++)
                {
                    // From a few bytes to well past any 4 KiB stream buffer.
                    log.Event("probe", new { writer, seq, pad = Pad(writer, seq) });
                }
            })).ToArray();
            start.Set();
            await Task.WhenAll(tasks);
        }
        finally
        {
            foreach (var log in logs) log.Dispose();
        }

        var seen = new HashSet<(int Writer, int Seq)>();
        // One file, or two when the run crosses midnight UTC.
        foreach (var line in Directory.GetFiles(_dir, "audit-*.jsonl").SelectMany(File.ReadLines))
        {
            var details = JsonNode.Parse(line)!["details"]!;
            int writer = (int)details["writer"]!, seq = (int)details["seq"]!;
            Assert.Equal(Pad(writer, seq), (string?)details["pad"]);
            Assert.True(seen.Add((writer, seq)), $"Record {writer}/{seq} appears twice.");
        }
        Assert.Equal(writers * records, seen.Count);
    }
}
