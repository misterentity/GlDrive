using System.IO;
using System.Reflection;
using GlDrive.Config;
using GlDrive.Ftp;
using GlDrive.Spread;
using Xunit;

namespace GlDrive.Tests;

/// <summary>
/// v3.11.24 — a destination dupe verdict was credited, then revoked by the next listing.
///
/// 2026-10-20 18:01–18:06 Brothers.2026.S01E06.1080p.WEB.H264-CAKES: another racer had left a
/// 1,741,452-byte sample on sited (source: 83,380,161). glftpd's dupe checker refused our STOR
/// ("It was uploaded by altruist"), the dupe-skip credited sited as owner, and the next listing
/// saw the size mismatch and revoked it — so the file was re-sent into the same dupe 7 times and
/// the race held the only race slot for 5 min while 20 releases queued. It finished only when a
/// completion check happened to fall between a dupe-skip and the next listing.
/// </summary>
public sealed class SpreadDupeHeldOwnershipTests
{
    private const string Sample = "Sample/release-sample.mkv";

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Incomplete_inventory_waits_for_an_otherwise_dispatchable_retry(bool routeOnly)
    {
        await using var fixture = new Fixture();
        fixture.Observe("source", 0, (Sample, 100));
        fixture.Observe("destination", 0, (Sample, 40));
        var job = fixture.Job;
        Field<System.Collections.Concurrent.ConcurrentDictionary<string, bool>>(job, "_destHasMissingStub")["destination"] = true;
        Assert.True(job.HasPendingReleaseInventory());
        var future = DateTime.UtcNow.AddMinutes(1);
        var routes = Field<Dictionary<(string, string), (int, DateTime)>>(job, "_completionBackoff");
        var uploads = Field<Dictionary<(string, string), DateTime>>(job, "_uploadRetryAt");
        Assert.True(job.RecordTransferFailure(await TimeoutAsync(false), Sample, "source", "destination", future));
        if (routeOnly) uploads.Clear();
        else routes.Clear();

        Assert.Null(fixture.NextTransfer());
        Assert.True(job.ShouldWaitForUploadRetry(job.HasPendingReleaseInventory(), false, false));
        Assert.False(job.ShouldWaitForUploadRetry(true, false, true));
        Assert.False(job.ShouldWaitForUploadRetry(true, true, false));
        Assert.False(fixture.Owns("destination", Sample));

        routes.Clear();
        uploads.Clear();
        Assert.Equal(Sample, fixture.NextTransfer()!.Value.file.Name);
        Assert.False(job.ShouldWaitForUploadRetry(true, false, false));
    }

    [Theory]
    [InlineData("delivered")]
    [InlineData("denied")]
    [InlineData("capped")]
    public async Task Obsolete_retry_cannot_pin_incomplete_inventory(string reason)
    {
        await using var fixture = new Fixture();
        fixture.Observe("source", 0, (Sample, 100));
        var job = fixture.Job;
        Assert.True(job.RecordTransferFailure(await TimeoutAsync(true), Sample, "source", "destination", DateTime.UtcNow.AddMinutes(1)));
        Assert.Null(fixture.NextTransfer());
        if (reason == "delivered") fixture.Observe("destination", 1, (Sample, 100));
        if (reason == "denied") fixture.ParkOriginalSource();
        if (reason == "capped")
            Field<Dictionary<(string, string, string), int>>(job, "_failureCounts")[(Sample, "source", "destination")] = 4;

        Assert.Null(fixture.NextTransfer());
        Assert.False(job.ShouldWaitForUploadRetry(true, false, false));
    }

    [Fact]
    public async Task Transfer_settling_between_selection_and_idle_check_gets_another_pass()
    {
        await using var fixture = new Fixture();
        fixture.Observe("source", 0, (Sample, 100));
        var job = fixture.Job;
        var active = Field<HashSet<(string, string)>>(job, "_inFlightFiles");
        active.Add((Sample, "destination"));
        Assert.Null(fixture.NextTransfer());
        active.Clear();
        Assert.True(job.ShouldWaitForUploadRetry(true, false, false));
        Assert.False(job.ShouldWaitForUploadRetry(false, false, false));
        Assert.Equal(Sample, fixture.NextTransfer()!.Value.file.Name);
        Assert.False(job.ShouldWaitForUploadRetry(true, false, false));
    }

    private static async Task<FxpTransfer> TimeoutAsync(bool source)
    {
        var transfer = new FxpTransfer();
        Assert.False(await transfer.CompleteDirectAsync(72,
            (_, _) => Task.FromResult<FluentFTP.FtpReply?>(source ? null : new FluentFTP.FtpReply { Code = "226" }),
            (_, _) => Task.FromResult<FluentFTP.FtpReply?>(null), CancellationToken.None));
        return transfer;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Missing_completion_holds_the_file_across_sources_but_keeps_other_routes_open(bool source)
    {
        await using var fixture = new Fixture(includeThirdSite: true);
        fixture.Observe("source", 0, (Sample, 100), ("other.bin", 12));
        fixture.Observe("third", 0, (Sample, 100), ("other.bin", 12));
        fixture.Observe("destination", 0, (Sample, 40));
        var timeout = await TimeoutAsync(source);
        var now = DateTime.UtcNow.AddMinutes(1); // Keep the short route hold active on slow CI runners.

        Assert.True(fixture.Job.RecordTransferFailure(timeout, Sample, "source", "destination", now));
        Assert.True(Field<bool>(fixture.Job, "_forceScan"));
        Assert.False(fixture.Owns("destination", Sample));
        Assert.Equal(1, Field<Dictionary<(string, string, string), int>>(fixture.Job, "_failureCounts")[(Sample, "source", "destination")]);
        Assert.Empty(Field<Dictionary<string, DateTime>>(fixture.Job, "_destRetryAt"));
        Assert.Equal(now.AddSeconds(3), Invoke(fixture.Job, "NextBackoffExpiry"));
        var next = fixture.NextTransfer()!.Value;
        Assert.Equal(("third", "destination", "other.bin"), (next.srcId, next.dstId, next.file.Name));
        fixture.Observe("destination", 1, (Sample, 40), ("other.bin", 12));
        Assert.Null(fixture.NextTransfer());
        var holds = Field<Dictionary<(string, string), DateTime>>(fixture.Job, "_uploadRetryAt");
        Assert.Equal(now.AddSeconds(30), holds[(Sample.ToUpperInvariant(), "destination")]);
        holds[(Sample, "destination")] = DateTime.UtcNow.AddSeconds(-1);
        Assert.Equal(Sample, fixture.NextTransfer()!.Value.file.Name);
        fixture.Observe("destination", 2, (Sample, 100), ("other.bin", 12));
        Assert.True(fixture.Owns("destination", Sample));
        Assert.Null(fixture.NextTransfer());
    }

    [Fact]
    public async Task Concurrent_timeouts_share_a_rung_and_repeated_stalls_remain_bounded()
    {
        await using var fixture = new Fixture();
        var timeout = await TimeoutAsync(true);
        var start = DateTime.UtcNow;
        var routes = Field<Dictionary<(string, string), (int Count, DateTime RetryAt)>>(fixture.Job, "_completionBackoff");
        foreach (var (second, delay) in new[] { (0, 3), (1, 2), (3, 10), (13, 30), (43, 120), (163, 120) })
        {
            var now = start.AddSeconds(second);
            Assert.True(fixture.Job.RecordTransferFailure(timeout, $"file{second}", "source", "destination", now));
            Assert.Equal(now.AddSeconds(delay), routes[("source", "destination")].RetryAt);
        }
        Assert.Empty(Field<Dictionary<string, int>>(fixture.Job, "_destFailureCount"));
    }

    [Fact]
    public async Task Other_failures_still_reach_normal_protocol_failure_handling()
    {
        await using var fixture = new Fixture();
        Assert.False(fixture.Job.RecordTransferFailure(new FxpTransfer(), Sample, "source", "destination", DateTime.UtcNow));
        Assert.Null(Invoke(fixture.Job, "NextBackoffExpiry"));
        Assert.Single(Field<Dictionary<(string, string, string), int>>(fixture.Job, "_failureCounts"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Retry_caps_survive_a_listing_with_different_filename_case(bool pairCap)
    {
        await using var fixture = new Fixture();
        fixture.Observe("source", 0, (Sample, 100));
        var failures = Field<Dictionary<(string, string, string), int>>(fixture.Job, "_failureCounts");
        failures[(Sample.ToUpperInvariant(), "source", "destination")] = pairCap ? 4 : 3;
        if (!pairCap) failures[(Sample.ToLowerInvariant(), "other", "destination")] = 4;

        Assert.Null(fixture.NextTransfer());
    }

    [Fact]
    public async Task In_progress_upload_parks_only_its_destination_until_retry_or_full_listing()
    {
        await using var fixture = new Fixture();
        fixture.Observe("source", 0, (Sample, 100), ("other.bin", 12));
        fixture.Observe("destination", 0, (Sample, 40));
        var deadlines = Field<Dictionary<(string, string), DateTime>>(fixture.Job, "_uploadRetryAt");
        deadlines[(Sample.ToUpperInvariant(), "destination")] = DateTime.UtcNow.AddSeconds(30);
        Assert.False(fixture.Owns("destination", Sample));
        Assert.Equal("other.bin", fixture.NextTransfer()!.Value.file.Name);
        fixture.Observe("destination", 1, (Sample, 40), ("other.bin", 12));
        Assert.Null(fixture.NextTransfer());
        deadlines[(Sample, "destination")] = DateTime.UtcNow.AddSeconds(-1);
        Assert.Equal(Sample, fixture.NextTransfer()!.Value.file.Name);
        fixture.Observe("destination", 2, (Sample, 100), ("other.bin", 12));
        Assert.True(fixture.Owns("destination", Sample));
        Assert.Null(fixture.NextTransfer());
    }

    [Fact]
    public async Task Source_growth_does_not_revoke_an_unresolved_dupe_verdict()
    {
        await using var fixture = new Fixture();
        fixture.Observe("source", 0, (Sample, 100));
        fixture.Observe("destination", 0, (Sample, 40));
        fixture.CreditDupe(Sample, 100, "destination");
        fixture.Observe("source", 100, (Sample, 200));

        Assert.True(fixture.Owns("destination", Sample));
        Assert.Equal(1, Field<Dictionary<string, int>>(fixture.Job, "_serverFileCount")["destination"]);
        fixture.Observe("destination", 101, (Sample, 40));
        Assert.True(fixture.Owns("destination", Sample));
    }

    [Fact]
    public async Task A_short_dupe_copy_is_not_a_source_for_a_third_site()
    {
        await using var fixture = new Fixture(includeThirdSite: true);
        fixture.Observe("source", 0, (Sample, 100));
        fixture.Observe("destination", 0, (Sample, 40));
        fixture.CreditDupe(Sample, 100, "destination");
        fixture.ParkOriginalSource();

        Assert.Null(fixture.NextTransfer());
        fixture.Observe("destination", 100, (Sample, 40));
        Assert.Null(fixture.NextTransfer());
    }

    [Fact]
    public async Task Only_a_fresh_full_listing_makes_a_dupe_copy_eligible_as_source()
    {
        await using var fixture = new Fixture(includeThirdSite: true);
        fixture.Observe("source", 0, (Sample, 100));
        fixture.CreditDupe(Sample, 100, "destination");
        fixture.ParkOriginalSource();

        fixture.Observe("destination", 0, (Sample, 100));
        Assert.Null(fixture.NextTransfer());
        fixture.Observe("destination", 100, (Sample, 100));
        var transfer = fixture.NextTransfer();
        Assert.NotNull(transfer);
        Assert.Equal(("destination", "third", 100L),
            (transfer.Value.srcId, transfer.Value.dstId, transfer.Value.file.Size));

        fixture.Observe("source", 101, (Sample, 200));
        Assert.False(fixture.Owns("destination", Sample));
        Assert.Null(fixture.NextTransfer());
    }

    [Fact]
    public async Task An_unverified_dupe_sfv_does_not_replace_the_source_manifest()
    {
        const string sfv = "release.sfv";
        await using var fixture = new Fixture();
        fixture.Observe("source", 0, (sfv, 100));
        var pending = Field<Dictionary<string, (string serverId, string path)>>(fixture.Job, "_pendingSfvs");
        Assert.Equal("source", pending[sfv].serverId);
        fixture.CreditDupe(sfv, 100, "destination");
        fixture.Observe("destination", 100, (sfv, 40));

        Assert.Equal("source", pending[sfv].serverId);
    }

    [Fact]
    public async Task A_dupe_verdict_survives_a_later_listing_of_the_short_copy()
    {
        await using var fixture = new Fixture();
        fixture.Observe("source", 0, (Sample, 83_380_161));
        fixture.Observe("destination", 0, (Sample, 1_741_452));
        Assert.False(fixture.Owns("destination", Sample));

        fixture.CreditDupe(Sample, 83_380_161, "destination");
        Assert.True(fixture.Owns("destination", Sample));

        // A listing taken AFTER the verdict: the short copy is still there, still refused.
        fixture.Observe("destination", 100, (Sample, 1_741_452));
        Assert.True(fixture.Owns("destination", Sample), "re-sending a file the dest refuses as a dupe loops forever");
    }

    [Fact]
    public async Task The_verdict_ends_when_the_destination_stops_listing_the_file()
    {
        await using var fixture = new Fixture();
        fixture.Observe("source", 0, (Sample, 83_380_161), ("release.r00", 100));
        fixture.Observe("destination", 0, (Sample, 1_741_452), ("release.r00", 100));
        fixture.CreditDupe(Sample, 83_380_161, "destination");

        // The short copy was deleted (zipscript / nuke / site op): the dupe no longer stands.
        fixture.Observe("destination", 100, ("release.r00", 100));
        Assert.False(fixture.Owns("destination", Sample));

        // Someone else's short copy reappearing later is NOT covered by the old verdict.
        fixture.Observe("destination", 101, (Sample, 1_741_452), ("release.r00", 100));
        Assert.False(fixture.Owns("destination", Sample));

        // …and the listing is read normally again: a complete copy is credited from it.
        fixture.Observe("destination", 102, (Sample, 83_380_161), ("release.r00", 100));
        Assert.True(fixture.Owns("destination", Sample));
    }

    [Fact]
    public async Task A_listing_that_started_before_the_verdict_cannot_end_it()
    {
        await using var fixture = new Fixture();
        fixture.Observe("source", 0, (Sample, 83_380_161), ("release.r00", 100));
        fixture.Observe("destination", 0, (Sample, 1_741_452), ("release.r00", 100));
        fixture.CreditDupe(Sample, 83_380_161, "destination");

        // Snapshot from before the dupe-skip (epoch 0) that happens not to show the file.
        fixture.Observe("destination", 0, ("release.r00", 100));
        fixture.Observe("destination", 100, (Sample, 1_741_452), ("release.r00", 100));
        Assert.True(fixture.Owns("destination", Sample));
    }

    [Fact]
    public async Task A_real_delivery_replaces_an_earlier_dupe_verdict()
    {
        await using var fixture = new Fixture();
        fixture.Observe("source", 0, ("release.r00", 100));
        fixture.CreditDupe("release.r00", 100, "destination");
        fixture.CreditDelivery("release.r00", 100, "destination");

        fixture.Observe("destination", 100, ("release.r00", 40));
        Assert.False(fixture.Owns("destination", "release.r00"));
    }

    [Fact]
    public async Task A_real_delivery_is_not_held_against_a_later_short_listing()
    {
        await using var fixture = new Fixture();
        fixture.Observe("source", 0, ("release.r00", 100));
        fixture.CreditDelivery("release.r00", 100, "destination");

        // Only dupe verdicts are sticky: a delivered file that later lists short was truncated.
        fixture.Observe("destination", 100, ("release.r00", 40));
        Assert.False(fixture.Owns("destination", "release.r00"));
    }

    [Fact]
    public void The_transfer_success_path_credits_through_the_shared_helper()
    {
        var job = Job();
        var execute = Slice(job, "var ok = await transfer.ExecuteAsync(", "Log.Information(\"FXP complete: {File}");
        Assert.Contains("CreditDeliveryNoLock(file.Name, file.Size, dstId, transfer.WasDupe)", execute);
        Assert.DoesNotContain("owners.Add(dstId)", execute);
    }

    [Fact]
    public void The_sfv_read_prefers_the_main_pool_like_the_scan()
    {
        var sfv = Slice(Job(), "private async Task ParseSfvForCount", "internal bool ApplySfvInventory");
        Assert.Contains("ResolveMainPool(serverId)", sfv);
        Assert.Contains("PoolFallback.BorrowAsync(", sfv);
        Assert.Contains("SfvMainPoolBudget, borrowCts.Token)", sfv);
        // The spread pool is the fallback, never the first choice: its logins carry FXP/relay
        // transfers that outlast the 15s read budget (204 of ~640 reads failed on 2026-10-20).
        Assert.Contains("var pool = mainPool ?? spreadPool!;", sfv);
        Assert.Contains("PoolFallback.BorrowAsync(t => pool.BorrowFor(FtpBorrowPurpose.Race, t), fallback,", sfv);
        // The lender's CPSV settings drive the read, so the fallback must re-point `pool`.
        Assert.Contains("t => { pool = spreadPool; return spreadPool.BorrowFor(FtpBorrowPurpose.Race, t); }", sfv);
        Assert.DoesNotContain("var pool = ResolveSpreadPool(serverId);", sfv);
    }

    private sealed class Fixture : IAsyncDisposable
    {
        public Dictionary<string, FtpConnectionPool> Pools { get; } = new()
        {
            ["source"] = new(null!, 1), ["destination"] = new(null!, 1)
        };
        public Dictionary<string, string> Paths { get; } = new()
        {
            ["source"] = "/source/Release", ["destination"] = "/dest/Release"
        };
        public SpreadJob Job { get; }

        public Fixture(bool includeThirdSite = false)
        {
            if (includeThirdSite)
            {
                Pools["third"] = new(null!, 1);
                Paths["third"] = "/third/Release";
            }
            Job = new("TV", "Release", SpreadMode.Race, new SpreadConfig(), Pools, Pools,
                Pools.Keys.ToDictionary(id => id, id => new ServerConfig { Id = id }),
                new SpeedTracker(), new SkiplistEvaluator());
            Field<HashSet<string>>(Job, "_sourceServersField").Add("source");
            typeof(SpreadJob).GetField("_sitePathsRef", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(Job, Paths);
        }

        public void Observe(string id, long epoch, params (string name, long size)[] files)
        {
            lock (Field<System.Threading.Lock>(Job, "_ownershipLock"))
                Invoke(Job, "ProcessFiles", id,
                    files.Select(f => new SpreadFileInfo { Name = f.name, FullPath = Paths[id] + "/" + f.name, Size = f.size }).ToList(), epoch);
        }

        public void CreditDupe(string name, long size, string dst) => Credit(name, size, dst, true);
        public void CreditDelivery(string name, long size, string dst) => Credit(name, size, dst, false);

        private void Credit(string name, long size, string dst, bool wasDupe)
        {
            lock (Field<System.Threading.Lock>(Job, "_ownershipLock"))
                Invoke(Job, "CreditDeliveryNoLock", name, size, dst, wasDupe);
        }

        public bool Owns(string id, string name) =>
            Field<Dictionary<string, HashSet<string>>>(Job, "_fileOwnership").TryGetValue(name, out var owners) && owners.Contains(id);

        public void ParkOriginalSource() => Field<HashSet<string>>(Job, "_sourceCreditDenied").Add("source");
        public (SpreadFileInfo file, string srcId, string dstId)? NextTransfer() =>
            ((SpreadFileInfo file, string srcId, string dstId)?)Invoke(Job, "FindBestTransfer", Paths, new SpreadScorer(new SpeedTracker()));

        public async ValueTask DisposeAsync()
        {
            Job.Dispose();
            foreach (var pool in Pools.Values) await pool.DisposeAsync();
        }
    }

    private static object? Invoke(SpreadJob job, string name, params object[] args) =>
        typeof(SpreadJob).GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(job, args);
    private static T Field<T>(SpreadJob job, string name) =>
        (T)typeof(SpreadJob).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(job)!;

    private static string Slice(string source, string start, string end)
    {
        var from = source.IndexOf(start, StringComparison.Ordinal);
        Assert.True(from >= 0, start);
        var to = source.IndexOf(end, from, StringComparison.Ordinal);
        Assert.True(to > from, end);
        return source[from..to];
    }

    private static string Job()
    {
        var dir = AppContext.BaseDirectory;
        for (var i = 0; i < 12 && dir != null; i++)
        {
            var path = Path.Combine(dir, "src", "GlDrive", "Spread", "SpreadJob.cs");
            if (File.Exists(path)) return File.ReadAllText(path);
            dir = Directory.GetParent(dir)?.FullName;
        }
        throw new InvalidOperationException("SpreadJob.cs not found from " + AppContext.BaseDirectory);
    }
}
