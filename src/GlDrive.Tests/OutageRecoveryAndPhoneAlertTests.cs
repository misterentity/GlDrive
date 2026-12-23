using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Nodes;
using GlDrive.Config;
using GlDrive.Downloads;
using GlDrive.Irc;
using GlDrive.Services;
using GlDrive.Services.Alerts;
using GlDrive.Services.Automation;
using GlDrive.Services.Recovery;
using GlDrive.Tls;
using Xunit;

namespace GlDrive.Tests;

[Collection("Config mount logger")]
public sealed class HeldSiteRecoveryTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "held-site-" + Guid.NewGuid().ToString("N"));
    private readonly string? _oldRoot = ConfigManager.AppDataPathOverride;
    private readonly ServerConfig _server = new() { Id = "held-fixture", Name = "held fixture" };
    private readonly AppConfig _config;
    private readonly ServerManager _manager;
    private readonly DateTimeOffset _now = DateTimeOffset.UtcNow;
    private bool _open;
    private int _probes;

    public HeldSiteRecoveryTests()
    {
        Directory.CreateDirectory(_root);
        ConfigManager.AppDataPathOverride = _root;
        _server.Connection.Host = "held-fixture.invalid";
        _server.Irc.Enabled = false;
        _config = new() { Servers = [_server] };
        _config.Health.TcpProbesEnabled = true;
        _manager = new(_config, new CertificateManager(), new NotificationStore(persistToDisk: false));
        _manager.TcpProbe = (_, _) => { _probes++; return Task.FromResult(_open); };
    }

    public void Dispose()
    {
        _manager.Dispose();
        ConfigManager.AppDataPathOverride = _oldRoot;
        try { Directory.Delete(_root, true); } catch (IOException) { }
    }

    private SiteHealthTracker Tracker => (SiteHealthTracker)typeof(ServerManager).GetField("_siteHealth",
        System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(_manager)!;
    private string Identity => (string)typeof(ServerManager).GetMethod("EndpointIdentity",
        System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!.Invoke(null, [_server])!;

    // Four failures climb to the four-hour step.
    private DateTimeOffset Hold(SiteFailureKind kind)
    {
        foreach (var hours in new[] { -8d, -7, -6, 0 }) Tracker.Failed(_server.Id, Identity, kind, _now.AddHours(hours));
        var due = _manager.GetSiteHealth(_server.Id).NextRetryUtc!.Value;
        Assert.Equal(_now.AddHours(4), due);
        return due;
    }
    private Task Check(double minutes) => _manager.CheckHeldSite(_server, _now.AddMinutes(minutes), default);

    [Fact]
    public async Task Refused_site_is_retried_as_soon_as_its_port_opens()
    {
        var due = Hold(SiteFailureKind.Refused);
        await Check(1);
        Assert.Equal(due, _manager.GetSiteHealth(_server.Id).NextRetryUtc);
        _open = true;
        await Check(10);
        Assert.Equal(1, _probes); // 15-minute budget
        await Check(16);
        var health = _manager.GetSiteHealth(_server.Id);
        Assert.Equal(_now.AddMinutes(16), health.NextRetryUtc);
        Assert.Equal(4, health.Attempts); // only a login proves recovery
        Assert.NotNull(health.FirstFailureUtc);
        Assert.Equal(_now.AddMinutes(16), _manager.RemountRetryNotBefore(_server.Id)); // the probe budget no longer delays the login
    }

    [Theory]
    [InlineData(SiteFailureKind.Timeout)]
    [InlineData(SiteFailureKind.Unreachable)]
    public async Task Port_that_never_closed_does_not_earn_an_early_login(SiteFailureKind kind)
    {
        var due = Hold(kind);
        _open = true;
        await Check(1);
        Assert.Equal(due, _manager.GetSiteHealth(_server.Id).NextRetryUtc);
        _open = false; await Check(17);
        _open = true; await Check(33);
        Assert.Equal(_now.AddMinutes(33), _manager.GetSiteHealth(_server.Id).NextRetryUtc);
    }

    [Theory]
    [InlineData(SiteFailureKind.BncCooldown)]
    [InlineData(SiteFailureKind.Authentication)]
    [InlineData(SiteFailureKind.Unknown)]
    public async Task Account_and_cooldown_holds_are_never_probed(SiteFailureKind kind)
    {
        Tracker.Failed(_server.Id, Identity, kind, _now.AddHours(-1));
        Tracker.Failed(_server.Id, Identity, kind, _now);
        _open = true;
        await Check(1);
        Assert.Equal(0, _probes);
    }

    [Fact]
    public async Task Probes_stay_opt_in_and_a_newer_failure_wins()
    {
        var due = Hold(SiteFailureKind.Refused);
        _config.Health.TcpProbesEnabled = false;
        _open = true;
        await Check(1);
        Assert.Equal(0, _probes);
        _config.Health.TcpProbesEnabled = true;
        _manager.TcpProbe = (_, _) =>
        {
            Tracker.Failed(_server.Id, Identity, SiteFailureKind.BncCooldown, _now.AddMinutes(2));
            return Task.FromResult(true);
        };
        await Check(1);
        Assert.True(_manager.GetSiteHealth(_server.Id).NextRetryUtc > due);
    }
}

public sealed class PhoneAlertTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "phone-alert-" + Guid.NewGuid().ToString("N"));
    public PhoneAlertTests() => Directory.CreateDirectory(_root);
    public void Dispose() => Directory.Delete(_root, true);
    private static AppConfig Config(params AlertTargetConfig[] targets) => new() { Alerts = new() { Enabled = true, Targets = [.. targets] } };

    private sealed class Capture : HttpMessageHandler
    {
        public HttpRequestMessage? Request; public string Body = "";
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        { Request = request; Body = await request.Content!.ReadAsStringAsync(ct); return new(HttpStatusCode.OK); }
    }

    [Fact]
    public async Task Ntfy_receives_readable_text_and_a_link_to_the_right_screen()
    {
        var capture = new Capture();
        using var transport = new AlertTransport(capture, _ => "{\"url\":\"https://ntfy.invalid/topic\"}");
        var config = Config();
        config.Servers.Add(new() { Id = "site", Name = "Fixture" });
        var target = new AlertTargetConfig { Id = "phone" };
        await transport.SendAsync(target, AlertPayload.Build(new(AlertKind.SiteOutage, AlertSeverity.Error, "local", "local", "site"), target, config, []), default);
        Assert.Equal("Fixture", capture.Body);
        Assert.Equal("GlDrive: Site outage", capture.Request!.Headers.GetValues("Title").Single());
        Assert.Equal("gldrive://open/alerts", capture.Request.Headers.GetValues("Click").Single());
        await transport.SendAsync(target, AlertPayload.Build(new(AlertKind.ApprovalRequired, AlertSeverity.Error, "", ""), target, config, []), default);
        Assert.Equal("gldrive://open/approvals", capture.Request!.Headers.GetValues("Click").Single());
        Assert.DoesNotContain("{", capture.Body);
    }

    [Theory]
    [InlineData("not json", "GlDrive", "not json")]
    [InlineData("{\"kind\":\"General\",\"server\":\"\"}", "GlDrive: Alert", "Open GlDrive Remote for details.")]
    [InlineData("{\"kind\":\"RaceComplete\",\"server\":\"A\"}\n{\"kind\":\"OwnNuke\",\"server\":\"B\"}", "GlDrive daily summary", "Race complete · A\nRelease nuked · B")]
    public void Every_payload_shape_stays_readable(string payload, string title, string body)
    {
        var message = NtfyMessage.From(payload);
        Assert.Equal(title, message.Title); Assert.Equal(body, message.Body);
    }

    [Fact]
    public async Task Approval_alert_reaches_the_phone_once_per_burst_even_in_quiet_hours_but_not_the_tray()
    {
        var config = Config(new AlertTargetConfig { Id = "phone", Enabled = true, MinimumSeverity = 2 });
        config.Alerts.QuietHoursEnabled = true; config.Alerts.QuietStartHour = config.Alerts.QuietEndHour = 1;
        var now = DateTimeOffset.UtcNow; var trays = 0; var bodies = new System.Collections.Concurrent.ConcurrentQueue<string>();
        using var arrived = new SemaphoreSlim(0);
        await using var router = new AlertRouter(config, (_, _, _) => trays++, Path.Combine(_root, "alerts.json"),
            (_, body, _) => { bodies.Enqueue(body); arrived.Release(); return Task.CompletedTask; }, () => [], () => now);
        router.PublishApprovalRequired(); router.PublishApprovalRequired();
        Assert.True(await arrived.WaitAsync(TimeSpan.FromSeconds(10)));
        now = now.AddMinutes(1);
        router.PublishApprovalRequired();
        Assert.True(await arrived.WaitAsync(TimeSpan.FromSeconds(10)));
        config.Alerts.MutedKinds.Add("ApprovalRequired");
        now = now.AddMinutes(1);
        router.PublishApprovalRequired();
        Assert.Equal(2, bodies.Count);
        Assert.Equal(0, trays);
        using var json = JsonDocument.Parse(bodies.First());
        Assert.Equal(["kind", "server", "severity"], json.RootElement.EnumerateObject().Select(p => p.Name).Order());
    }

    [Fact]
    public async Task Test_alert_reports_each_push_target_and_skips_the_rest()
    {
        var config = Config(new AlertTargetConfig { Id = "good", Enabled = true }, new AlertTargetConfig { Id = "bad", Kind = "discord", Enabled = true },
            new AlertTargetConfig { Id = "off" }, new AlertTargetConfig { Id = "hook", Kind = "webhook", Enabled = true });
        await using var router = new AlertRouter(config, (_, _, _) => { }, Path.Combine(_root, "alerts.json"),
            (target, _, _) => target.Id == "bad" ? throw new HttpRequestException("https://private.invalid/secret") : Task.CompletedTask, () => []);
        var results = await router.SendTestAsync(default);
        Assert.Equal([new("good", "ntfy", true, null), new("bad", "discord", false, "connection")], results);
    }

    [Fact]
    public async Task Backup_carries_the_wishlist_and_import_only_adds_missing_titles()
    {
        static WishlistStore Store(params string[] titles)
        {
            var json = JsonSerializer.Serialize(titles.Select(title => new WishlistItem { Title = title }), new JsonSerializerOptions(JsonSerializerDefaults.Web));
            return new(() => json, text => json = text);
        }
        PortableBackupService Service(AppConfig config, WishlistStore store) => new(new(config, _ => { }), () => true,
            _ => new Dictionary<string, FishKeyEntry>(), _ => throw new InvalidOperationException(), new Vault(), store);
        var path = Path.Combine(_root, "wish.gldbackup");
        Assert.Equal(2, (await Service(new(), Store("One", " ", "Two")).ExportAsync(path, "fixture passphrase")).Wishlist);
        var target = Store("Two", "Three");
        var kept = target.Items[0].Id;
        var result = await Service(new(), target).ImportAsync(path, "fixture passphrase");
        Assert.Equal(1, result.WishlistAdded);
        Assert.Equal(["Two", "Three", "One"], target.Items.Select(item => item.Title));
        Assert.Equal(kept, target.Items[0].Id);
        Assert.Equal(0, (await Service(new(), target).ImportAsync(path, "fixture passphrase")).WishlistAdded);

        // A backup made before the wishlist was included still imports.
        var web = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var old = JsonSerializer.SerializeToNode(new PortableBackupPayload { Config = JsonSerializer.SerializeToNode(new AppConfig(), web)!.AsObject() }, web)!.AsObject();
        old.Remove("wishlist");
        var oldPath = Path.Combine(_root, "old.gldbackup");
        File.WriteAllBytes(oldPath, PortableBackupProtection.Encrypt(JsonSerializer.SerializeToUtf8Bytes(old), "fixture passphrase"));
        Assert.Equal(0, (await Service(new(), target).ImportAsync(oldPath, "fixture passphrase")).WishlistAdded);
    }

    private sealed class Vault : IPortableCredentialAccess
    {
        public string? Read(string target) => null;
        public void WriteVerified(string target, string user, string value) { }
    }
}
