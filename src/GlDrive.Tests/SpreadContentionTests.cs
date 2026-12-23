using System.IO;
using System.Reflection;
using FluentFTP;
using GlDrive.Config;
using GlDrive.Ftp;
using GlDrive.Services;
using GlDrive.Spread;
using GlDrive.Tls;
using Xunit;

namespace GlDrive.Tests;

public sealed class SpreadContentionTests
{
    private static SpreadJob Job() => new("TV", "Release", SpreadMode.Race, new(), new(), new(), new(), new(), new());

    [Fact]
    public async Task Concurrent_files_share_one_create_but_each_session_enters_the_directory()
    {
        using var job = Job();
        var creating = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var created = new List<string>();
        var exists = false;
        var attempts = 0;
        var entered = 0;
        async Task<FtpReply> Execute(string command, CancellationToken ct)
        {
            if (command == "CWD /") return new() { Code = "250" };
            if (command == "MKD Release")
            {
                if (++attempts > 1) return new() { Code = "553", Message = "Denied by dirscript" };
                await creating.Task.WaitAsync(ct);
                exists = true;
                return new() { Code = "257" };
            }
            Assert.True(command is "CWD Release" or "CWD /Release");
            if (exists) entered++;
            return new() { Code = exists ? "250" : "550" };
        }
        var first = job.PrepareDestinationAsync("dest", Execute, "/Release", default, created.Add, null);
        var second = job.PrepareDestinationAsync("dest", Execute, "/Release", default, created.Add, null);
        creating.SetResult();
        var results = await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(3));
        Assert.All(results, result => Assert.True(result.Ok));
        Assert.Equal(1, attempts);
        Assert.Equal(2, entered);
        Assert.Equal("/Release", Assert.Single(created));
    }

    [Fact]
    public async Task Waiting_cancel_does_not_issue_commands_or_open_gate_and_fault_releases_it()
    {
        using var job = Job();
        var pending = new TaskCompletionSource<FtpReply>(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = job.PrepareDestinationAsync("a", (_, _) => pending.Task, "/Release", default, _ => { }, null);
        var calls = 0;
        Task<FtpReply> Enter(string command, CancellationToken ct)
        {
            calls++;
            return Task.FromResult(new FtpReply { Code = "250" });
        }
        using var stop = new CancellationTokenSource();
        var waiting = job.PrepareDestinationAsync("a", Enter, "/Release/CD1", stop.Token, _ => { }, null);
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.Equal(0, calls);
        Assert.True((await job.PrepareDestinationAsync("b", Enter, "/Release", default, _ => { }, null)
            .WaitAsync(TimeSpan.FromSeconds(2))).Ok);
        var next = job.PrepareDestinationAsync("a", Enter, "/Release", default, _ => { }, null);
        Assert.False(next.IsCompleted);
        pending.SetException(new IOException());
        await Assert.ThrowsAsync<IOException>(() => first);
        Assert.True((await next.WaitAsync(TimeSpan.FromSeconds(2))).Ok);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task Genuine_directory_rejection_still_fails_without_ownership_or_parent_creation()
    {
        using var job = Job();
        var sent = new List<string>();
        var created = new List<string>();
        var result = await job.PrepareDestinationAsync("dest", (command, _) =>
        {
            sent.Add(command);
            return Task.FromResult(command switch
            {
                "CWD /REQUEST" => new FtpReply { Code = "250" },
                "CWD Release" => new FtpReply { Code = "550" },
                _ => new FtpReply { Code = "553", Message = "Denied by dirscript" }
            });
        }, "/REQUEST/Release", default, created.Add, "/REQUEST");
        Assert.False(result.Ok);
        Assert.Equal("553", result.Code);
        Assert.Empty(created);
        Assert.Equal(new[] { "CWD /REQUEST", "CWD Release", "MKD Release" }, sent);
    }

    [Fact]
    public void Only_unscanned_sources_get_one_contention_fallback_per_idle_sweep()
    {
        using var job = Job();
        var sources = Assert.IsType<HashSet<string>>(Field("_sourceServersField").GetValue(job));
        sources.UnionWith(["src", "alternate"]);
        var busy = new OperationCanceledException();
        Assert.False(job.TryReserveInitialScan("src", busy));
        Field("_completionRetries").SetValue(job, 1);
        Assert.False(job.TryReserveInitialScan("dest", busy));
        Assert.False(job.TryReserveInitialScan("src", new IOException()));
        Assert.False(job.TryReserveInitialScan("src", new FtpLoginHeldException("hold", false, DateTime.UtcNow.AddMinutes(1))));
        Assert.True(job.TryReserveInitialScan("src", busy));
        Assert.False(job.TryReserveInitialScan("alternate", busy));
        Field("_completionRetries").SetValue(job, 2);
        Assert.True(job.TryReserveInitialScan("alternate", busy));
        Field("_sourceScanSucceeded").SetValue(job, true);
        Field("_completionRetries").SetValue(job, 3);
        Assert.False(job.TryReserveInitialScan("src", busy));
        static FieldInfo Field(string name) => typeof(SpreadJob).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!;
    }

    private sealed class StoppedDispatcher : SynchronizationContext
    {
        public override void Post(SendOrPostCallback d, object? state) { }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Idle_monitor_can_stop_after_the_starting_dispatcher_stops_pumping(bool connection)
    {
        var factory = new FtpClientFactory(new ServerConfig { Connection = new() { Host = "test.invalid" } },
            new CertificateManager(Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".json")));
        await using var pool = new FtpConnectionPool(factory, 1);
        var keepalive = new ConnectionMonitor(pool, factory, new() { KeepaliveIntervalSeconds = 60 });
        var poll = new NewReleaseMonitor(pool, new() { Enabled = true, PollIntervalSeconds = 60 }, () => MountState.Connected);
        var previous = SynchronizationContext.Current;
        try
        {
            SynchronizationContext.SetSynchronizationContext(new StoppedDispatcher());
            if (connection) keepalive.Start();
            else poll.Start();
        }
        finally { SynchronizationContext.SetSynchronizationContext(previous); }
        await Task.Run(() => connection ? keepalive.StopAsync() : poll.StopAsync()).WaitAsync(TimeSpan.FromSeconds(2));
    }
}
