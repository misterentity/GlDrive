using System.IO;
using FluentFTP;
using GlDrive.Config;
using GlDrive.Ftp;
using GlDrive.Services;
using Xunit;

namespace GlDrive.Tests;

public sealed class NewReleaseMonitorRecoveryTests
{
    [Fact]
    public async Task Incident_login_hold_backs_off_immediately_and_rechecks_for_early_recovery()
    {
        using var stop = new CancellationTokenSource();
        var calls = 0;
        var delays = new List<double>();
        var monitor = Monitor((_, _) => ++calls == 1
            ? throw new FtpLoginHeldException("deferred", false, DateTime.UtcNow.AddHours(4), siteHealthHold: true)
            : Task.FromResult(Dirs()), (delay, ct) =>
        {
            delays.Add(delay.TotalSeconds);
            if (delays.Count == 3) stop.Cancel();
            ct.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        });
        await monitor.PollLoop(stop.Token).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(new double[] { 10, 300, 10 }, delays);
    }

    [Theory]
    [InlineData("/recent", false)]
    [InlineData("/recent/TV", false)]
    [InlineData("/recent", true)]
    [InlineData("/recent/TV", true)]
    public async Task ClosedSessionRetriesOnlyTheAffectedListing(string affectedPath, bool atCompletion)
    {
        var calls = new List<string>();
        var monitor = Monitor((path, _) =>
        {
            calls.Add(path);
            if (path == affectedPath && calls.Count(p => p == path) == 1)
            {
                var reply = new FtpReply { Code = "421", Message = "Timeout: closing control connection." };
                if (atCompletion) CpsvDataHelper.ValidateCompletion(reply);
                else throw new DataCommandRejectedException("TYPE A", reply, false);
            }
            return Task.FromResult(path == "/recent" ? Dirs("TV") : Dirs("Example"));
        });

        await monitor.PollCycle(CancellationToken.None);
        Assert.Equal(2, calls.Count(p => p == affectedPath));
        Assert.Equal(3, calls.Count);
    }

    [Theory]
    [InlineData("421", 2)]
    [InlineData("426", 2)]
    [InlineData("550", 1)]
    public async Task PersistentRejectionEndsThePoll(string code, int expectedCalls)
    {
        int calls = 0;
        var monitor = Monitor((_, _) =>
        {
            calls++;
            throw new DataCommandRejectedException("LIST", new FtpReply { Code = code }, code == "550");
        });
        await Assert.ThrowsAsync<DataCommandRejectedException>(() => monitor.PollCycle(CancellationToken.None));
        Assert.Equal(expectedCalls, calls);
    }

    [Fact]
    public async Task Interrupted_data_listing_retries_once_per_cycle_and_keeps_prior_snapshot()
    {
        var round = 0;
        var calls = new List<string>();
        var monitor = Monitor((path, _) =>
        {
            if (path == "/recent") return Task.FromResult(Dirs("TV", "Movies"));
            calls.Add(path);
            if (round == 1 && calls.Count(p => p == path) == 1)
                throw new DataCommandRejectedException("LIST", new FtpReply { Code = "426", Message = "Connection closed: SSL failure." }, true);
            return Task.FromResult(round == 0 ? Dirs("old") : Dirs("old", "new"));
        });
        var detected = new List<string>();
        monitor.NewReleaseDetected += (_, _, path) => detected.Add(path);
        await monitor.PollCycle(CancellationToken.None);
        calls.Clear();
        round = 1;
        var error = await Assert.ThrowsAsync<IOException>(() => monitor.PollCycle(CancellationToken.None));
        Assert.Contains("1 category listing(s) failed", error.Message);
        Assert.Equal(new[] { "/recent/TV", "/recent/TV", "/recent/Movies" }, calls);
        Assert.Equal(new[] { "/recent/TV/new" }, detected);
        round = 2;
        await monitor.PollCycle(CancellationToken.None);
        Assert.Equal(new[] { "/recent/TV/new", "/recent/Movies/new" }, detected);
    }

    [Fact]
    public async Task Explicit_login_hold_stops_remaining_categories()
    {
        var calls = 0;
        var monitor = Monitor((path, _) =>
        {
            calls++;
            if (path == "/recent") return Task.FromResult(Dirs("TV", "Movies", "Other"));
            throw new FtpLoginHeldException("login deferred", false, DateTime.UtcNow.AddMinutes(1), loginRateHold: true);
        });
        await Assert.ThrowsAsync<FtpLoginHeldException>(() => monitor.PollCycle(CancellationToken.None));
        Assert.Equal(2, calls);
    }

    private static FtpListItem[] Dirs(params string[] names) => names.Select(name =>
        new FtpListItem { Name = name, Type = FtpObjectType.Directory }).ToArray();

    private static NewReleaseMonitor Monitor(
        Func<string, CancellationToken, Task<FtpListItem[]>> list,
        Func<TimeSpan, CancellationToken, Task>? delay = null) =>
        new(new NotificationConfig { Enabled = true, WatchPath = "/recent", PollIntervalSeconds = 10 },
            () => MountState.Connected, list, () => 0, "fixture",
            delay ?? ((_, ct) => { ct.ThrowIfCancellationRequested(); return Task.CompletedTask; }));

    [Fact]
    public async Task Internal_cancellation_retries_backs_off_and_resets_after_recovery()
    {
        using var stop = new CancellationTokenSource();
        var calls = 0;
        var delays = new List<double>();
        var monitor = Monitor((_, _) =>
        {
            calls++;
            return calls <= 3
                ? Task.FromException<FtpListItem[]>(new OperationCanceledException("data TLS deadline"))
                : Task.FromResult(Dirs());
        }, (delay, ct) =>
        {
            delays.Add(delay.TotalSeconds);
            if (delays.Count == 5) stop.Cancel();
            ct.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        });
        await monitor.PollLoop(stop.Token).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(4, calls);
        Assert.Equal(new double[] { 10, 10, 10, 20, 10 }, delays);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Failed_category_keeps_snapshot_and_other_categories_continue(bool deadline)
    {
        var round = 0;
        var monitor = Monitor((path, _) =>
        {
            if (path == "/recent") return Task.FromResult(Dirs("TV", "Movies"));
            if (path == "/recent/TV" && round == 1)
                return Task.FromException<FtpListItem[]>(deadline
                    ? new OperationCanceledException("data deadline") : new IOException("connection reset"));
            return Task.FromResult(round == 0 ? Dirs("old") : Dirs("old", "new"));
        });
        var detected = new List<string>();
        monitor.NewReleaseDetected += (_, _, path) => detected.Add(path);
        await monitor.PollCycle(CancellationToken.None);
        round = 1;
        var error = await Assert.ThrowsAsync<IOException>(() => monitor.PollCycle(CancellationToken.None));
        Assert.Contains("1 category listing(s) failed; first /recent/TV", error.Message);
        Assert.NotNull(error.InnerException);
        Assert.Equal(new[] { "/recent/Movies/new" }, detected);
        round = 2;
        await monitor.PollCycle(CancellationToken.None);
        await monitor.PollCycle(CancellationToken.None);
        Assert.Equal(new[] { "/recent/Movies/new", "/recent/TV/new" }, detected);
    }

    [Fact]
    public async Task Zipscript_indicator_links_are_not_reported_as_new_releases()
    {
        var round = 0;
        var monitor = Monitor((path, _) =>
        {
            if (path == "/recent") return Task.FromResult(Dirs("TV"));
            if (round == 0) return Task.FromResult(Dirs("old"));
            var items = Dirs("old", "Show.S01E01.1080p.WEB.H264-GRP").ToList();
            items.AddRange(new[] { "[incomplete]-Show.S01E01.1080p.WEB.H264-GRP",
                    "(no-sfv)-Show.S01E01.1080p.WEB.H264-GRP", "[no-nfo]-Show.S01E01.1080p.WEB.H264-GRP" }
                .Select(name => new FtpListItem { Name = name, Type = FtpObjectType.Link }));
            return Task.FromResult(items.ToArray());
        });
        var detected = new List<string>();
        monitor.NewReleaseDetected += (_, release, _) => detected.Add(release);
        await monitor.PollCycle(CancellationToken.None);
        round = 1;
        await monitor.PollCycle(CancellationToken.None);
        Assert.Equal(new[] { "Show.S01E01.1080p.WEB.H264-GRP" }, detected);
    }

    [Fact]
    public async Task Calendar_buckets_are_not_announced_or_sent_to_release_consumers()
    {
        var round = 0;
        var monitor = Monitor((path, _) => Task.FromResult(path == "/recent"
            ? Dirs("music")
            : round == 0 ? Dirs("old")
            : Dirs("old", "0101", "0229", "1106", "1112", "1113", "1231",
                "Artist.Album.2026-GRP", "1917", "1232", "0000", "Short", "1113-Album")));
        var detected = new List<(string Category, string Release, string Path)>();
        monitor.NewReleaseDetected += (category, release, path) => detected.Add((category, release, path));
        await monitor.PollCycle(CancellationToken.None);
        round = 1;
        await monitor.PollCycle(CancellationToken.None);
        await monitor.PollCycle(CancellationToken.None);
        var expected = new[] { "Artist.Album.2026-GRP", "1917", "1232", "0000", "Short", "1113-Album" };
        Assert.Equal(expected.Order(), detected.Select(row => row.Release).Order());
        Assert.All(detected, row =>
        {
            Assert.Equal("music", row.Category);
            Assert.Equal("/recent/music/" + row.Release, row.Path);
        });
    }

    [Fact]
    public async Task Shutdown_inside_category_does_not_continue_to_other_categories()
    {
        using var stop = new CancellationTokenSource();
        var paths = new List<string>();
        var monitor = Monitor((path, ct) =>
        {
            paths.Add(path);
            if (path == "/recent") return Task.FromResult(Dirs("TV", "Movies"));
            stop.Cancel();
            return Task.FromCanceled<FtpListItem[]>(ct);
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => monitor.PollCycle(stop.Token));
        Assert.Equal(new[] { "/recent", "/recent/TV" }, paths);
    }

    [Fact]
    public async Task Partial_cycles_activate_poll_backoff()
    {
        using var stop = new CancellationTokenSource();
        var polls = new List<double>();
        var monitor = Monitor((path, _) => path == "/recent"
            ? Task.FromResult(Dirs("TV"))
            : Task.FromException<FtpListItem[]>(new IOException("LIST failed")), (delay, ct) =>
        {
            if (delay.TotalSeconds >= 10)
            {
                polls.Add(delay.TotalSeconds);
                if (polls.Count == 4) stop.Cancel();
            }
            ct.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        });
        await monitor.PollLoop(stop.Token).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(new double[] { 10, 10, 10, 20 }, polls);
    }

    [Fact]
    public async Task Failed_initial_listing_seeds_on_recovery_without_old_release_notifications()
    {
        var fail = true;
        var monitor = Monitor((path, _) => path == "/recent"
            ? Task.FromResult(Dirs("TV"))
            : fail ? Task.FromException<FtpListItem[]>(new IOException("LIST failed"))
            : Task.FromResult(Dirs("existing")));
        var notifications = 0;
        monitor.NewReleaseDetected += (_, _, _) => notifications++;
        await Assert.ThrowsAsync<IOException>(() => monitor.PollCycle(CancellationToken.None));
        fail = false;
        await monitor.PollCycle(CancellationToken.None);
        Assert.Equal(0, notifications);
    }
}
