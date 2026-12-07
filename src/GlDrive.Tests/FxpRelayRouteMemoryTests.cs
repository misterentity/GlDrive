using System.IO;
using GlDrive.Spread;
using Xunit;

namespace GlDrive.Tests;

/// <summary>
/// Relay mode probes direct CPSV-PASV before falling back to piping through
/// local memory. A failed probe poisons BOTH connections (two fresh logins per
/// file) — on 2026-07-01 every one of the 852 delivered files on the
/// siteb->sited route paid that price because the probe re-ran per file.
/// The route memory must (a) stop probing a route that just failed, (b) allow
/// a re-probe after the TTL, and (c) never cache routes without server ids.
/// </summary>
public class FxpRelayRouteMemoryTests : IDisposable
{
    public FxpRelayRouteMemoryTests() => FxpTransfer.ResetRelayRoutesForTests();
    public void Dispose() => FxpTransfer.ResetRelayRoutesForTests();

    private static readonly DateTime Now = new(2026, 7, 1, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void Fresh_route_attempts_direct()
    {
        Assert.True(FxpTransfer.ShouldAttemptDirect("src", "dst", Now));
    }

    [Fact]
    public void Failed_route_skips_direct_within_ttl()
    {
        FxpTransfer.RecordDirectFailure("src", "dst", Now);
        Assert.False(FxpTransfer.ShouldAttemptDirect("src", "dst", Now));
        Assert.False(FxpTransfer.ShouldAttemptDirect("src", "dst",
            Now + FxpTransfer.RelayRouteRetry - TimeSpan.FromSeconds(1)));
    }

    [Fact]
    public void Failed_route_reprobes_after_ttl()
    {
        FxpTransfer.RecordDirectFailure("src", "dst", Now);
        Assert.True(FxpTransfer.ShouldAttemptDirect("src", "dst", Now + FxpTransfer.RelayRouteRetry));
    }

    [Fact]
    public void Route_memory_is_directional()
    {
        FxpTransfer.RecordDirectFailure("src", "dst", Now);
        Assert.True(FxpTransfer.ShouldAttemptDirect("dst", "src", Now));
    }

    [Fact]
    public void Success_clears_the_route()
    {
        FxpTransfer.RecordDirectFailure("src", "dst", Now);
        FxpTransfer.RecordDirectSuccess("src", "dst");
        Assert.True(FxpTransfer.ShouldAttemptDirect("src", "dst", Now));
    }

    [Fact]
    public void First_failure_is_reported_as_first()
    {
        Assert.Equal(DirectProbeFailure.First, FxpTransfer.RecordDirectFailure("src", "dst", Now));
    }

    /// <summary>
    /// A failed re-probe after the TTL spends two logins exactly like the first
    /// failure did. It must be distinguishable from "not cached" so the caller can
    /// log it on the Information sink — before v3.10.114 it came back as a bare
    /// <c>false</c> and was logged at Debug, invisible in production.
    /// </summary>
    [Fact]
    public void Failed_reprobe_after_ttl_is_reported_as_reprobe()
    {
        FxpTransfer.RecordDirectFailure("src", "dst", Now);
        var later = Now + FxpTransfer.RelayRouteRetry + TimeSpan.FromMinutes(1);
        Assert.True(FxpTransfer.ShouldAttemptDirect("src", "dst", later));
        Assert.Equal(DirectProbeFailure.Reprobe, FxpTransfer.RecordDirectFailure("src", "dst", later));
        // The re-probe failure re-arms the TTL from its own timestamp.
        Assert.False(FxpTransfer.ShouldAttemptDirect("src", "dst", later + TimeSpan.FromHours(1)));
    }

    [Fact]
    public void Reprobe_outcome_is_never_confused_with_not_cached()
    {
        FxpTransfer.RecordDirectFailure("src", "dst", Now);
        Assert.NotEqual(DirectProbeFailure.NotCached, FxpTransfer.RecordDirectFailure("src", "dst", Now.AddHours(7)));
    }

    /// <summary>
    /// 2026-11-03: siteb->sited ran direct 21 for 21 at ~20 MB/s, then one timed-out file
    /// moved the route to Relay (~10 MB/s) for 6 h. A route that has worked direct this session
    /// keeps one failure of slack; a second consecutive failure is a pattern.
    /// </summary>
    [Fact]
    public void Proven_route_tolerates_one_failure_then_switches_to_relay()
    {
        FxpTransfer.RecordDirectSuccess("src", "dst");
        Assert.Equal(DirectProbeFailure.Tolerated, FxpTransfer.RecordDirectFailure("src", "dst", Now));
        Assert.True(FxpTransfer.ShouldAttemptDirect("src", "dst", Now));
        Assert.Equal(DirectProbeFailure.First, FxpTransfer.RecordDirectFailure("src", "dst", Now));
        Assert.False(FxpTransfer.ShouldAttemptDirect("src", "dst", Now));
    }

    [Fact]
    public void A_success_between_failures_rearms_the_slack()
    {
        FxpTransfer.RecordDirectSuccess("src", "dst");
        Assert.Equal(DirectProbeFailure.Tolerated, FxpTransfer.RecordDirectFailure("src", "dst", Now));
        FxpTransfer.RecordDirectSuccess("src", "dst");
        Assert.Equal(DirectProbeFailure.Tolerated, FxpTransfer.RecordDirectFailure("src", "dst", Now));
    }

    [Fact]
    public void A_demoted_route_must_succeed_again_before_it_earns_slack()
    {
        FxpTransfer.RecordDirectSuccess("src", "dst");
        FxpTransfer.RecordDirectFailure("src", "dst", Now);
        FxpTransfer.RecordDirectFailure("src", "dst", Now);
        var later = Now + FxpTransfer.RelayRouteRetry;
        Assert.True(FxpTransfer.ShouldAttemptDirect("src", "dst", later));
        Assert.Equal(DirectProbeFailure.Reprobe, FxpTransfer.RecordDirectFailure("src", "dst", later));
    }

    [Fact]
    public void An_unproven_route_switches_on_its_first_failure()
    {
        Assert.Equal(DirectProbeFailure.First, FxpTransfer.RecordDirectFailure("src", "dst", Now));
        Assert.False(FxpTransfer.ShouldAttemptDirect("src", "dst", Now));
    }

    [Fact]
    public void Missing_server_ids_never_cache()
    {
        Assert.Equal(DirectProbeFailure.NotCached, FxpTransfer.RecordDirectFailure("", "dst", Now));
        Assert.Equal(DirectProbeFailure.NotCached, FxpTransfer.RecordDirectFailure("src", "", Now));
        Assert.True(FxpTransfer.ShouldAttemptDirect("", "dst", Now));
        Assert.True(FxpTransfer.ShouldAttemptDirect("src", "", Now));
    }

    [Fact]
    public void Missing_source_preserves_the_direct_route_and_its_failure_allowance()
    {
        const string missing = "RETR failed: 550 /example.bin: No such file or directory.";
        FxpTransfer.ReportDirectFailure("src", "dst", missing);
        Assert.True(FxpTransfer.ShouldAttemptDirect("src", "dst", DateTime.UtcNow));
        FxpTransfer.RecordDirectSuccess("src", "dst");
        FxpTransfer.ReportDirectFailure("src", "dst", missing);
        FxpTransfer.ReportDirectFailure("src", "dst", "Transfer timed out");
        Assert.True(FxpTransfer.ShouldAttemptDirect("src", "dst", DateTime.UtcNow));
        FxpTransfer.ReportDirectFailure("src", "dst", "Transfer timed out");
        Assert.False(FxpTransfer.ShouldAttemptDirect("src", "dst", DateTime.UtcNow));
    }

    private static string TempRouteFile() =>
        Path.Combine(Path.GetTempPath(), "gldrive-relay-routes-" + Guid.NewGuid().ToString("N"), "fxp-relay-routes.json");

    private static void Restart(string path)
    {
        FxpTransfer.ResetRelayRoutesForTests();
        FxpTransfer.EnableRelayRoutePersistence(path);
    }

    [Fact]
    public void Failed_route_survives_a_restart_until_its_ttl()
    {
        var path = TempRouteFile();
        try
        {
            FxpTransfer.EnableRelayRoutePersistence(path);
            FxpTransfer.RecordDirectFailure("src", "dst", Now);
            Restart(path);
            Assert.False(FxpTransfer.ShouldAttemptDirect("src", "dst", Now.AddHours(1)));
            Assert.True(FxpTransfer.ShouldAttemptDirect("src", "dst", Now + FxpTransfer.RelayRouteRetry));
            Assert.True(FxpTransfer.ShouldAttemptDirect("dst", "src", Now.AddHours(1)));
        }
        finally { Directory.Delete(Path.GetDirectoryName(path)!, true); }
    }

    [Fact]
    public void Direct_success_is_persisted_as_forgetting_the_route()
    {
        var path = TempRouteFile();
        try
        {
            FxpTransfer.EnableRelayRoutePersistence(path);
            FxpTransfer.RecordDirectFailure("src", "dst", Now);
            FxpTransfer.RecordDirectSuccess("src", "dst");
            Restart(path);
            Assert.True(FxpTransfer.ShouldAttemptDirect("src", "dst", Now.AddHours(1)));
        }
        finally { Directory.Delete(Path.GetDirectoryName(path)!, true); }
    }

    [Fact]
    public void Unreadable_route_file_starts_empty_instead_of_blocking_direct()
    {
        var path = TempRouteFile();
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, "{ torn");
            FxpTransfer.EnableRelayRoutePersistence(path);
            Assert.True(FxpTransfer.ShouldAttemptDirect("src", "dst", Now));
            Assert.Equal(DirectProbeFailure.First, FxpTransfer.RecordDirectFailure("src", "dst", Now));
            Restart(path);
            Assert.False(FxpTransfer.ShouldAttemptDirect("src", "dst", Now.AddHours(1)));
        }
        finally { Directory.Delete(Path.GetDirectoryName(path)!, true); }
    }
}
