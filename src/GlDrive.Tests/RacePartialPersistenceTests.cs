using System.IO;
using System.Reflection;
using GlDrive.Config;
using GlDrive.Spread;
using Xunit;

namespace GlDrive.Tests;

[Collection("Config read-only mode")]
public sealed class RacePartialPersistenceTests : IDisposable
{
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task Incident_cleanup_distinguishes_held_login_from_failed_attempt(bool held, bool missingPool)
    {
        var due = _now.AddHours(4);
        var config = new ServerConfig { Id = "dest" };
        var request = Request() with { CleanupOnly = true, CleanupAttempts = 5 };
        request.Partial!.Directories[0] = request.Partial.Directories[0] with
            { AccountIdentity = RaceLifetimePolicy.AccountIdentity(config.Connection) };
        using var manager = new SpreadManager(new AppConfig(), _directory);
        if (missingPool)
            request.Partial.Directories.Add(request.Partial.Directories[0] with { ServerId = "offline" });
        await using var pool = new GlDrive.Ftp.FtpConnectionPool(null!, 1, new LoginAdmissionTestGate(held, due));
        using var job = new SpreadJob(request.Section, request.ReleaseName, request.Mode, new SpreadConfig(),
            new() { ["dest"] = pool }, new(), new() { ["dest"] = config, ["offline"] = new ServerConfig { Id = "offline" } }, new SpeedTracker(), new SkiplistEvaluator());
        job.RestorePartial(request);
        await job.RunAsync();
        var next = Assert.IsType<PersistedRace>(manager.NextRequest(request with { Partial = job.CapturePartialState() },
            job, _now, false, true));
        Assert.Equal(missingPool ? 2 : 1, next.Partial!.Directories.Count);
        var deferred = held && !missingPool;
        Assert.Equal(deferred ? 5 : 6, next.CleanupAttempts);
        Assert.Equal(!deferred, next.CleanupAbandoned);
        if (!deferred) return;
        Assert.Equal(due, next.NextProbeAtUtc);
        var restored = Assert.Single(RaceQueueStore.Restore([next], _now.AddHours(1)).Races);
        Assert.False(restored.IsDue(due.AddSeconds(-1)));
        Assert.True(restored.IsDue(due));
    }

    [Fact]
    public async Task Failed_inline_cleanup_waits_before_retrying_and_preserves_ownership()
    {
        var config = new ServerConfig { Id = "dest" };
        var request = Request();
        request.Partial!.Directories[0] = request.Partial.Directories[0] with
            { AccountIdentity = RaceLifetimePolicy.AccountIdentity(config.Connection) };
        using var manager = new SpreadManager(new AppConfig(), _directory);
        await using var pool = new GlDrive.Ftp.FtpConnectionPool(null!, 1, new LoginAdmissionTestGate(false, _now));
        using var job = new SpreadJob(request.Section, request.ReleaseName, request.Mode, new SpreadConfig(),
            new() { ["dest"] = pool }, new(), new() { ["dest"] = config }, new SpeedTracker(), new SkiplistEvaluator());
        job.RestorePartial(request);
        typeof(SpreadJob).GetProperty(nameof(SpreadJob.State))!.SetValue(job, SpreadJobState.Completed);
        await (Task)typeof(SpreadJob).GetMethod("CleanupOwnedPartialAsync", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(job, null)!;
        var retry = Assert.IsType<PersistedRace>(manager.NextRequest(request with { Partial = job.CapturePartialState() },
            job, _now, false, true));
        Assert.True(retry.CleanupOnly);
        Assert.False(retry.IsDue(_now));
        Assert.Equal(_now + RaceLifetimePolicy.CleanupRetryDelay, retry.NextProbeAtUtc);
        Assert.Equal(1, retry.CleanupAttempts);
        Assert.Equal(request.RequestId, retry.RequestId);
        Assert.Single(retry.Partial!.Directories);
        Assert.DoesNotContain("race failed", retry.WaitReason);
    }

    private readonly string _directory = Path.Combine(Path.GetTempPath(), "gldrive-partial-" + Guid.NewGuid().ToString("N"));
    private readonly bool _readOnly = ConfigManager.ReadOnly;
    private readonly DateTime _now = DateTime.UtcNow;
    public RacePartialPersistenceTests() { Directory.CreateDirectory(_directory); ConfigManager.ReadOnly = false; }
    public void Dispose() { ConfigManager.ReadOnly = _readOnly; Directory.Delete(_directory, true); }

    private PersistedRace Request(bool landed = true) => RaceLifetimePolicyTests.Request() with
    {
        QueuedAtUtc = _now,
        Partial = new RacePartialState
        {
            FirstUploadAtUtc = _now.AddHours(-1), HasLandedPayload = landed, ExpectedCount = 2,
            ExpectedFiles = new() { ["a.rar"] = 100, ["b.rar"] = 100 },
            Directories = [new()
            {
                ServerId = "dest", RemotePath = "/video/Release", AccountIdentity = "saved-digest",
                CreatedAtUtc = _now.AddHours(-1), AttemptedFiles = new() { ["a.rar"] = 100 },
                DeliveredFiles = landed ? new() { ["a.rar"] = 100 } : new()
            }]
        }
    };

    private static SpreadJob Job(PersistedRace request, RaceStopReason reason)
    {
        var job = new SpreadJob(request.Section, request.ReleaseName, request.Mode, new SpreadConfig(),
            new(), new(), new(), new SpeedTracker(), new SkiplistEvaluator());
        job.RestorePartial(request);
        job.Stop(reason);
        return job;
    }

    [Fact]
    public void State_roundtrip_keeps_provenance_inventory_deadline_and_distinct_budgets()
    {
        var store = new RaceQueueStore(Path.Combine(_directory, "state.json"));
        var request = Request() with { Resumes = 1, ResumeCount = 2, CleanupOnly = true, CleanupAttempts = 1, StopReason = "Stall" };
        Assert.True(store.Save(() => [request]));
        var loaded = Assert.Single(store.Load());
        Assert.Equal(request.FirstUploadAtUtc, loaded.FirstUploadAtUtc);
        Assert.Equal(1, loaded.Resumes);
        Assert.Equal(2, loaded.ResumeCount);
        Assert.Equal(100, Assert.Single(loaded.Partial!.Directories).DeliveredFiles["a.rar"]);
        Assert.Equal("saved-digest", loaded.Partial.Directories[0].AccountIdentity);
        Assert.Equal(2, loaded.Partial.ExpectedCount);
        Assert.Equal("Stall", loaded.StopReason);
    }

    [Fact]
    public void Snapshot_is_detached_from_later_upload_mutation()
    {
        var original = Request();
        using var job = Job(original, RaceStopReason.Stall);
        var snapshot = job.CapturePartialState();
        snapshot.Directories[0].DeliveredFiles["other.rar"] = 10;
        snapshot.ExpectedFiles["other.rar"] = 10;
        Assert.DoesNotContain("other.rar", job.CapturePartialState().Directories[0].DeliveredFiles.Keys);
        Assert.DoesNotContain("other.rar", original.Partial!.ExpectedFiles.Keys);
    }

    [Fact]
    public void Crash_budget_and_staleness_never_drop_owned_partial()
    {
        var request = Request() with { WasActive = true, Resumes = RaceQueueStore.MaxResumes, QueuedAtUtc = _now.AddDays(-3) };
        var restored = Assert.Single(RaceQueueStore.Restore([request], _now).Races);
        Assert.True(restored.CleanupOnly);
        Assert.Equal(request.FirstUploadAtUtc, restored.FirstUploadAtUtc);
        Assert.Single(restored.Partial!.Directories);
    }

    [Fact]
    public void Stall_resumes_landed_data_but_cleans_empty_attempt_and_spent_budget()
    {
        using var manager = new SpreadManager(new AppConfig(), _directory);
        var request = Request();
        using var job = Job(request, RaceStopReason.Stall);
        var resumed = manager.NextRequest(request, job, _now, false, true)!;
        Assert.Equal(1, resumed.ResumeCount);
        Assert.Equal(0, resumed.Resumes);
        Assert.False(resumed.CleanupOnly);
        Assert.Equal(_now.AddSeconds(30), resumed.NextProbeAtUtc);
        Assert.True(manager.NextRequest(request with { ResumeCount = 3 }, job, _now, false, true)!.CleanupOnly);
        var empty = Request(false);
        using var emptyJob = Job(empty, RaceStopReason.Stall);
        Assert.True(manager.NextRequest(empty, emptyJob, _now, false, true)!.CleanupOnly);
    }

    [Fact]
    public void Source_gone_and_expired_deadline_cleanup_user_stop_waits_until_deadline()
    {
        using var manager = new SpreadManager(new AppConfig(), _directory);
        var request = Request();
        using var gone = Job(request, RaceStopReason.SourceGone);
        Assert.True(manager.NextRequest(request, gone, _now, false, true)!.CleanupOnly);
        using var stopped = Job(request, RaceStopReason.UserStop);
        var cleanup = manager.NextRequest(request, stopped, _now, false, false)!;
        Assert.True(cleanup.CleanupOnly);
        Assert.Equal(request.FirstUploadAtUtc!.Value.AddHours(10), cleanup.NextProbeAtUtc);
        using var stalled = Job(request, RaceStopReason.Stall);
        Assert.True(manager.NextRequest(request, stalled, _now.AddHours(10), false, true)!.CleanupOnly);
    }

    private static SpreadJob FailedJob(PersistedRace request, string error)
    {
        var job = new SpreadJob(request.Section, request.ReleaseName, request.Mode, new SpreadConfig(),
            new(), new(), new(), new SpeedTracker(), new SkiplistEvaluator());
        typeof(SpreadJob).GetMethod("SetFailed", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(job, [error]);
        Assert.Equal(SpreadJobState.Failed, job.State);
        return job;
    }

    // 2026-11-04 00:14: siteb's pool died while Love.Island S01E13's probe ran (7 of 24
    // answered). The request had no partial, so NextRequest returned null and the episode was
    // never raced; E14-E16, queued behind it, waited for the reconnect and completed.
    [Theory]
    [InlineData("Source probe inconclusive — 7 of 24 path probes returned an answer (17 failed)")]
    [InlineData("Source scan never succeeded — pools unavailable (login cap?)")]
    public void Unanswered_source_probe_without_partial_is_retried_within_a_bound(string error)
    {
        using var manager = new SpreadManager(new AppConfig(), _directory);
        var request = RaceLifetimePolicyTests.Request() with { QueuedAtUtc = _now };
        using var job = FailedJob(request, error);

        var retry = manager.NextRequest(request, job, _now, false, true);
        Assert.NotNull(retry);
        Assert.False(retry!.CleanupOnly);
        Assert.Equal(1, retry.SourceProbeRetries);
        Assert.True(retry.NextProbeAtUtc > _now);
        Assert.False(retry.KeepUntilAvailable);

        var spent = request with { SourceProbeRetries = RaceLifetimePolicy.MaxSourceProbeRetries };
        Assert.Null(manager.NextRequest(spent, job, _now, false, true));
    }

    [Fact]
    public async Task Held_source_preserves_identity_and_probe_budget_across_restart()
    {
        using var manager = new SpreadManager(new AppConfig(), _directory);
        var request = RaceLifetimePolicyTests.Request() with
        {
            QueuedAtUtc = _now, SourceProbeRetries = RaceLifetimePolicy.MaxSourceProbeRetries
        };
        var config = new ServerConfig { Id = "source", Name = "source" };
        config.SpreadSite.Sections[request.Section] = "/incoming";
        await using var pool = new GlDrive.Ftp.FtpConnectionPool(null!, 1,
            new LoginAdmissionTestGate(true, DateTime.UtcNow.AddSeconds(20)));
        using var job = new SpreadJob(request.Section, request.ReleaseName, request.Mode, new SpreadConfig(),
            new() { ["source"] = pool }, new(), new() { ["source"] = config },
            new SpeedTracker(), new SkiplistEvaluator());
        job.RestorePartial(request);
        await job.RunAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Null(manager.NextRequest(request, job, _now, false, false));
        var retry = Assert.IsType<PersistedRace>(manager.NextRequest(request, job, _now, false, true));
        var restored = Assert.Single(RaceQueueStore.Restore([retry], _now).Races);
        Assert.Equal(request.RequestId, restored.RequestId);
        Assert.Equal(request.QueuedAtUtc, restored.QueuedAtUtc);
        Assert.Equal(request.SourceProbeRetries, restored.SourceProbeRetries);
        Assert.False(restored.KeepUntilAvailable);
        Assert.False(restored.IsDue(_now));
        Assert.True(restored.IsDue(_now.AddSeconds(30)));
    }

    private static SpreadJob EmptySourceJob(PersistedRace request)
    {
        var job = new SpreadJob(request.Section, request.ReleaseName, request.Mode, new SpreadConfig(),
            new(), new(), new(), new SpeedTracker(), new SkiplistEvaluator());
        job.RestorePartial(request);
        typeof(SpreadJob).GetField("_sourceScanSucceeded", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(job, true);
        return job;
    }

    [Fact]
    public void Empty_source_requeues_with_backoff_and_expires_after_persisted_probe_budget()
    {
        using var manager = new SpreadManager(new AppConfig(), _directory);
        var store = new RaceQueueStore(Path.Combine(_directory, "empty.json"));
        var original = RaceLifetimePolicyTests.Request() with { QueuedAtUtc = _now };
        var request = original;
        var now = _now;
        for (var attempt = 1; attempt <= RaceLifetimePolicy.MaxSourceProbeRetries; attempt++)
        {
            using var job = EmptySourceJob(request);
            Assert.True(job.TryDeferEmptySource(CancellationToken.None));
            Assert.Equal(SpreadJobState.Waiting, job.State);
            Assert.Null(job.LastError);
            Assert.False(job.WaitingForIncompleteRelease);
            Assert.Null(manager.NextRequest(request, job, now, false, false));
            var next = Assert.IsType<PersistedRace>(manager.NextRequest(request, job, now, false, true));
            Assert.True(store.Save(() => [next]));
            request = Assert.Single(store.Load());
            Assert.Equal(original.RequestId, request.RequestId);
            Assert.Equal(original.QueuedAtUtc, request.QueuedAtUtc);
            Assert.Equal(original.KnownSourcePath, request.KnownSourcePath);
            Assert.Equal(attempt, request.SourceProbeRetries);
            Assert.False(request.KeepUntilAvailable);
            Assert.Equal(now.AddSeconds(Math.Min(300, 30 * Math.Pow(2, attempt - 1))), request.NextProbeAtUtc);
            now = request.NextProbeAtUtc!.Value;
        }

        using var exhausted = EmptySourceJob(request);
        Assert.True(exhausted.TryDeferEmptySource(CancellationToken.None));
        Assert.Equal(SpreadJobState.Failed, exhausted.State);
        Assert.Equal("source-empty", SpreadJob.ClassifyFailure(exhausted.LastError));
        Assert.Null(manager.NextRequest(request, exhausted, now, false, true));
    }

    [Fact]
    public void Empty_source_does_not_override_cancellation_or_owned_partial_recovery()
    {
        using var owned = EmptySourceJob(Request());
        Assert.False(owned.TryDeferEmptySource(CancellationToken.None));
        using var job = EmptySourceJob(RaceLifetimePolicyTests.Request());
        Assert.Throws<OperationCanceledException>(() => job.TryDeferEmptySource(new CancellationToken(true)));
        Assert.False(job.WaitingForFirstFile);
    }

    [Fact]
    public void Source_probe_retry_budget_survives_the_queue_store()
    {
        var store = new RaceQueueStore(Path.Combine(_directory, "retries.json"));
        var request = RaceLifetimePolicyTests.Request() with { QueuedAtUtc = _now, SourceProbeRetries = 2 };
        Assert.True(store.Save(() => [request]));
        Assert.Equal(2, Assert.Single(store.Load()).SourceProbeRetries);
    }

    [Fact]
    public void Release_absent_without_partial_is_still_dropped()
    {
        using var manager = new SpreadManager(new AppConfig(), _directory);
        var request = RaceLifetimePolicyTests.Request() with { QueuedAtUtc = _now };
        using var job = FailedJob(request, "Release not found on any server — check release name and section paths");
        Assert.Null(manager.NextRequest(request, job, _now, false, true));
    }

    [Fact]
    public void Failed_store_reports_failure_instead_of_claiming_durable_ownership()
    {
        var path = Path.Combine(_directory, "blocked.json");
        Directory.CreateDirectory(path);
        Assert.False(new RaceQueueStore(path).Save(() => [Request()]));
    }

    [Fact]
    public void Cancelling_admission_keeps_durable_cleanup_provenance()
    {
        using var manager = new SpreadManager(new AppConfig(), _directory);
        var request = Request() with { ResumeCount = 1 };
        Field<List<PersistedRace>>(manager, "_startingRequests").Add(request);
        Assert.True(manager.CancelRaceRequest(request.Section, request.ReleaseName));
        Assert.Empty(Field<List<PersistedRace>>(manager, "_startingRequests"));
        var saved = Assert.Single(new RaceQueueStore(Path.Combine(_directory, "race-queue.json")).Load());
        Assert.True(saved.CleanupOnly);
        Assert.Equal(request.FirstUploadAtUtc, saved.FirstUploadAtUtc);
        Assert.Single(saved.Partial!.Directories);
    }

    [Fact]
    public void Cancelling_active_race_saves_cleanup_before_worker_finally()
    {
        using var manager = new SpreadManager(new AppConfig(), _directory);
        var request = Request();
        using var job = Job(request, RaceStopReason.Stall);
        Field<List<SpreadJob>>(manager, "_activeJobs").Add(job);
        Field<Dictionary<SpreadJob, PersistedRace>>(manager, "_activeRequests")[job] = request;
        Assert.True(manager.CancelRaceRequest(request.Section, request.ReleaseName));
        var saved = Assert.Single(new RaceQueueStore(Path.Combine(_directory, "race-queue.json")).Load());
        Assert.True(saved.CleanupOnly);
        Assert.Single(saved.Partial!.Directories);
        Assert.Empty(Field<Dictionary<SpreadJob, PersistedRace>>(manager, "_activeRequests"));
        Field<List<SpreadJob>>(manager, "_activeJobs").Remove(job);
    }

    private static T Field<T>(object value, string name) => (T)value.GetType()
        .GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(value)!;
}
