using GlDrive.Config;
using GlDrive.Ftp;
using GlDrive.Tls;
using Xunit;

namespace GlDrive.Tests;

[Collection("Spread login holds")]
public sealed class PoolOutageTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Failed_handshake_does_not_spend_ghost_login_or_lose_new_health_hold(bool active)
    {
        var cfg = new ServerConfig
        {
            Connection = new() { Host = "127.0.0.1", Port = 1, Username = "outage-fixture" }
        };
        var throttle = new GhostKillThrottle();
        var factory = new FtpClientFactory(cfg, new CertificateManager("pool-outage-tests.json"), throttle);
        var deadline = DateTime.UtcNow.AddMinutes(active ? 1 : -1);
        var gate = new LoginAdmissionTestGate(false, default, new TimeoutException("Handshake timed out"));
        await using var pool = new FtpConnectionPool(factory, 1, gate);
        DateTime? Hold(FtpLoginAccount account) => account == FtpLoginAccount.From(cfg.Connection) ? deadline : null;
        GuardedFtpLogin.RetryNotBeforeRequested += Hold;
        try
        {
            if (active)
            {
                var held = await Assert.ThrowsAsync<FtpLoginHeldException>(() => pool.Borrow());
                Assert.True(held.SiteHealthHold);
                Assert.Equal(deadline, held.RetryAtUtc);
            }
            else
            {
                var fault = await Assert.ThrowsAsync<InvalidOperationException>(() => pool.Borrow());
                Assert.Contains("Pool exhausted", fault.Message);
            }
            Assert.Null(throttle.LastKillUtc);
            Assert.Equal(0, pool.TotalCreated);
            Assert.Equal(0, pool.ActiveCount);
            pool.FlushHealthCounters();
            Assert.Equal(0, pool.GhostKillsSinceFlush);
            Assert.Equal(active ? 0 : 1, pool.ExhaustCountSinceFlush);
        }
        finally { GuardedFtpLogin.RetryNotBeforeRequested -= Hold; }
    }

    [Fact]
    public async Task Explicit_login_limit_still_records_capacity_and_parks_repeated_failures()
    {
        var cfg = new ServerConfig
        {
            Connection = new() { Host = "127.0.0.1", Port = 1, Username = "cap-fixture" }
        };
        var throttle = new GhostKillThrottle(TimeSpan.FromHours(1));
        Assert.True(throttle.TryAcquire(DateTime.UtcNow));
        var factory = new FtpClientFactory(cfg, new CertificateManager("pool-cap-tests.json"), throttle);
        var gate = new LoginAdmissionTestGate(false, default,
            new InvalidOperationException("Your account is restricted to 3 simultaneous logins."));
        await using var pool = new FtpConnectionPool(factory, 1, gate);
        await Assert.ThrowsAsync<InvalidOperationException>(() => pool.Borrow());
        Assert.Equal(3, pool.ObservedLoginCap);
        Assert.False(pool.IsInCooldown);
        await Assert.ThrowsAsync<InvalidOperationException>(() => pool.Borrow());
        Assert.True(pool.IsInCooldown);

        var due = DateTime.UtcNow.AddMinutes(2);
        DateTime? Hold(FtpLoginAccount account) => account == FtpLoginAccount.From(cfg.Connection) ? due : null;
        GuardedFtpLogin.RetryNotBeforeRequested += Hold;
        try
        {
            var held = await Assert.ThrowsAsync<FtpLoginHeldException>(() => pool.Borrow());
            Assert.Equal(due, held.RetryAtUtc);
            Assert.Equal(0, pool.TotalCreated);
        }
        finally { GuardedFtpLogin.RetryNotBeforeRequested -= Hold; }
    }
}
