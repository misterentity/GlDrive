using System.IO;
using GlDrive.AiAgent;
using Xunit;

namespace GlDrive.Tests;

public sealed class AgentResponseDumpTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "gldrive-dumps-" + Guid.NewGuid().ToString("N"));
    public void Dispose() { try { Directory.Delete(_root, true); } catch { } }

    [Fact]
    public void Response_dumps_keep_only_the_newest_ten()
    {
        var dir = Path.Combine(_root, "dumps");
        var start = new DateTime(2026, 1, 1, 0, 0, 0);
        for (var i = 0; i < 14; i++) AgentClient.DumpResponse(dir, "response " + i, start.AddMinutes(i));
        File.WriteAllText(Path.Combine(dir, "agent-memo.md"), "kept");

        var dumps = Directory.GetFiles(dir, "last-response-*.txt").Select(Path.GetFileName).Order().ToList();
        Assert.Equal(AgentClient.MaxResponseDumps, dumps.Count);
        Assert.Equal("last-response-20260101-000400.txt", dumps[0]);
        Assert.Equal("response 13", File.ReadAllText(Path.Combine(dir, "last-response-20260101-001300.txt")));
        Assert.True(File.Exists(Path.Combine(dir, "agent-memo.md")));
    }
}
