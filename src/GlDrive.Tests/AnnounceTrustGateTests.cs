using GlDrive.Config;
using GlDrive.Downloads;
using GlDrive.Irc;
using GlDrive.Spread;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using Xunit;

namespace GlDrive.Tests;

[Collection("FiSH diagnostic logger")]
public sealed class AnnounceTrustGateTests : IDisposable
{
    private const string Release = "Synthetic.Show.S01E01.1080p.WEB-TEST";
    private const string New = $"[ NEW ] in [ TV ] {Release}";
    private const string Requested = $"REQUESTED by user0 : [ 3:] {Release} : Please try to help user0 out.";
    private const string Filled = $"{Release} was REQFILLED thanks to user1!";

    private readonly ILogger _previousLogger = Log.Logger;
    private readonly CaptureSink _sink = new();
    private readonly Logger _logger;
    private DateTime _now = new(2026, 1, 5, 12, 0, 0, DateTimeKind.Utc);
    private bool _require;
    private readonly List<string> _alerts = [];

    public AnnounceTrustGateTests()
    {
        _logger = new LoggerConfiguration().MinimumLevel.Verbose().WriteTo.Sink(_sink).CreateLogger();
        Log.Logger = _logger;
    }

    private AnnounceTrustGate Gate(params string[] keyed) => new("sitea",
        channel => keyed.Contains(channel, StringComparer.OrdinalIgnoreCase), () => _require, _alerts.Add, () => _now);

    private static IrcMessageItem Message(string text, bool encrypted, string nick = "bot0") => new()
    {
        Timestamp = new DateTime(2026, 1, 5, 12, 0, 0, DateTimeKind.Utc),
        Nick = nick, UserHost = "bot@host.example", Type = IrcMessageType.Normal, Text = text, WasEncrypted = encrypted
    };

    private int Warnings(string fragment) =>
        _sink.Events.Count(e => e.Level == LogEventLevel.Warning && e.RenderMessage().Contains(fragment));

    [Fact]
    public void EnforcingGateDropsPlaintextOnAKeyedChannelAndAdmitsEncrypted()
    {
        _require = true;
        var gate = Gate("#chan1");
        Assert.False(gate.Admit("#chan1", wasEncrypted: false, senderConfigured: false));
        Assert.False(gate.Admit("#CHAN1", wasEncrypted: false, senderConfigured: true));
        Assert.True(gate.Admit("#chan1", wasEncrypted: true, senderConfigured: false));
        Assert.Equal(2, gate.PlaintextOnKeyedChannels);
        Assert.Equal(1, Warnings("dropped plaintext announce on keyed channel"));
    }

    [Fact]
    public void ObservingGateAdmitsPlaintextAndWarnsOncePerChannelPerDay()
    {
        var gate = Gate("#chan1", "#chan2");
        for (var i = 0; i < 5; i++) Assert.True(gate.Admit("#chan1", false, false));
        Assert.True(gate.Admit("#chan2", false, false));
        Assert.Equal(2, Warnings("would have dropped plaintext announce on keyed channel"));
        Assert.Equal(6, gate.PlaintextOnKeyedChannels);

        _now = _now.AddDays(1);
        Assert.True(gate.Admit("#chan1", false, false));
        Assert.Equal(3, Warnings("would have dropped plaintext announce on keyed channel"));
    }

    [Fact]
    public void UnkeyedChannelWithoutATrustedSenderWarnsOnceAndKeepsWorking()
    {
        var gate = Gate();
        for (var i = 0; i < 3; i++) Assert.True(gate.Admit("#chan1", false, false));
        Assert.True(gate.Admit("#chan2", false, false));
        Assert.True(gate.Admit("#chan3", false, senderConfigured: true));
        Assert.Equal(2, Warnings("are unauthenticated"));
        Assert.Single(_alerts);
        Assert.DoesNotContain("#chan", _alerts[0]);
    }

    [Fact]
    public void AFailingKeyLookupAdmitsTheLine()
    {
        var gate = new AnnounceTrustGate("sitea", _ => throw new InvalidOperationException(), () => true);
        Assert.True(gate.Admit("#chan1", false, false));
    }

    [Theory]
    [InlineData(true, false, 0)]
    [InlineData(true, true, 1)]
    [InlineData(false, false, 1)]
    public void ListenerAppliesTheGateToEveryAnnounceConsumer(bool require, bool encrypted, int expected)
    {
        _require = require;
        using var listener = new IrcAnnounceListener("sitea", [], true, recordMatchedAnnounce: _ => { }) { Trust = Gate("#chan1") };
        var announced = 0;
        var activity = 0;
        listener.ReleaseAnnounced += (_, _, _, _) => announced++;
        listener.ChannelAnnounceObserved += (_, _, _) => activity++;
        listener.OnMessage("#chan1", Message(New, encrypted));
        Assert.Equal(expected, announced);
        Assert.Equal(expected, activity);
    }

    [Fact]
    public void ListenerDropsPlaintextSitebotEventsFromTheTrustedNickOnAKeyedChannel()
    {
        _require = true;
        using var listener = new IrcAnnounceListener("sitea", [], true,
            [new IrcChannelConfig { Name = "#chan1", Sitebot = new() { BotNick = "bot0" } }], _ => { }) { Trust = Gate("#chan1") };
        var events = 0;
        var announced = 0;
        listener.SitebotEventReceived += _ => events++;
        listener.ReleaseAnnounced += (_, _, _, _) => announced++;
        listener.OnMessage("#chan1", Message(New, encrypted: false));
        Assert.Equal(0, events + announced);
        listener.OnMessage("#chan1", Message(New, encrypted: true));
        Assert.Equal(1, announced);
    }

    [Fact]
    public void ChatThatIsNotAnAnnounceIsNeverCounted()
    {
        _require = true;
        var gate = Gate("#chan1");
        using var listener = new IrcAnnounceListener("sitea", [], true, recordMatchedAnnounce: _ => { }) { Trust = gate };
        listener.OnMessage("#chan1", Message("anyone seen the new episode?", encrypted: false));
        Assert.Equal(0, gate.PlaintextOnKeyedChannels);
    }

    private sealed class FillerFixture
    {
        public readonly List<string> Fills = [];
        public readonly List<string> Cancelled = [];
        // The requests directory opens requests by itself; empty isolates the IRC line.
        public List<string> Listing = [$"REQUEST-{Release}"];

        public RequestFiller Create(RequestFillerConfig? config = null) => new("sitea",
            config ?? new RequestFillerConfig { Enabled = true }, new RequestFillerHost
            {
                FindSource = (_, _) => Task.FromResult<SearchResult?>(new SearchResult
                    { ReleaseName = Release, Category = "TV", RemotePath = $"/TV/{Release}", ServerId = "siteb" }),
                ListDirectories = (_, _) => Task.FromResult<IReadOnlyList<string>?>(Listing),
                StartFill = (section, release, _, _, _) =>
                {
                    Fills.Add(release);
                    return new RaceStartResult(RaceStartOutcome.Started, section, release);
                },
                IsFillPending = _ => true,
                CancelFill = (_, release) => Cancelled.Add(release),
                SendIrc = (_, _) => Task.FromResult(true),
                SendSiteCommand = (_, _) => Task.FromResult(true),
                UtcNow = () => new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc)
            }, startTimer: false);
    }

    private static async Task Observe(RequestFiller filler, IrcMessageItem message)
    {
        filler.OnMessage("#chan1", message);
        for (var i = 0; i < 200 && filler.Requests.Any(r => r.State == RequestState.Open && r.SearchAttempts == 0); i++)
            await Task.Delay(5);
        await filler.PumpAsync();
    }

    [Fact]
    public async Task ForgedPlaintextReqfilledCannotCancelAFillOnAKeyedChannel()
    {
        _require = true;
        var f = new FillerFixture();
        using var filler = f.Create();
        filler.Trust = Gate("#chan1");
        await Observe(filler, Message(Requested, encrypted: true));
        Assert.Single(f.Fills);

        filler.OnMessage("#chan1", Message(Filled, encrypted: false, nick: "user9"));
        Assert.Empty(f.Cancelled);
        Assert.Equal(RequestState.Filling, Assert.Single(filler.Requests).State);

        filler.OnMessage("#chan1", Message(Filled, encrypted: true));
        Assert.Equal([Release], f.Cancelled);
    }

    [Fact]
    public async Task ForgedPlaintextRequestIsIgnoredOnAKeyedChannel()
    {
        _require = true;
        var f = new FillerFixture { Listing = [] };
        using var filler = f.Create();
        filler.Trust = Gate("#chan1");
        await Observe(filler, Message(Requested, encrypted: false));
        Assert.Empty(filler.Requests);
        Assert.Empty(f.Fills);
    }

    [Fact]
    public async Task ObserveModeKeepsPlaintextRequestTrafficWorking()
    {
        var f = new FillerFixture();
        using var filler = f.Create();
        filler.Trust = Gate("#chan1");
        await Observe(filler, Message(Requested, encrypted: false));
        Assert.Single(f.Fills);
        Assert.Equal(1, Warnings("would have dropped plaintext announce on keyed channel"));
    }

    [Fact]
    public async Task ChannelSitebotTrustCoversRequestTrafficWhenTheFillerHasNoBotNick()
    {
        static SitebotChannelConfig Sitebot(string _) => new() { BotNick = "bot0", UserHostPattern = "bot@*.example" };

        var forged = new FillerFixture { Listing = [] };
        using (var filler = forged.Create())
        {
            filler.Trust = Gate();
            filler.ChannelSitebot = Sitebot;
            await Observe(filler, Message(Requested, encrypted: false, nick: "user9"));
            Assert.Empty(filler.Requests);
        }

        var f = new FillerFixture();
        using (var filler = f.Create())
        {
            filler.Trust = Gate();
            filler.ChannelSitebot = Sitebot;
            await Observe(filler, Message(Requested, encrypted: false));
            Assert.Single(f.Fills);
            filler.OnMessage("#chan1", Message(Filled, encrypted: false, nick: "user9"));
            Assert.Empty(f.Cancelled);
        }
        Assert.Equal(0, Warnings("are unauthenticated"));
    }

    [Fact]
    public async Task TheFillersOwnBotNickStillWinsOverTheChannelSitebot()
    {
        var f = new FillerFixture();
        using var filler = f.Create(new RequestFillerConfig { Enabled = true, BotNick = "reqbot" });
        filler.ChannelSitebot = _ => new SitebotChannelConfig { BotNick = "bot0" };
        await Observe(filler, Message(Requested, encrypted: false, nick: "reqbot"));
        Assert.Single(f.Fills);
    }

    public void Dispose()
    {
        Log.Logger = _previousLogger;
        _logger.Dispose();
    }

    private sealed class CaptureSink : ILogEventSink
    {
        private readonly List<LogEvent> _events = [];
        public LogEvent[] Events { get { lock (_events) return _events.ToArray(); } }
        public void Emit(LogEvent logEvent) { lock (_events) _events.Add(logEvent); }
    }
}
