using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text.Json;
using GlDrive.Config;
using GlDrive.Services.Automation;
using GlDrive.Services.Remote;
using Xunit;

namespace GlDrive.Tests;

public sealed class RemoteAccessTests : IDisposable
{
    [Fact]
    public void DownloadReorderRequiresAnExactCurrentPermutation()
    {
        List<Downloads.DownloadItem> queue = [new(){Id="a"}, new(){Id="b"}];
        Assert.False(Downloads.DownloadManager.TryReorder(queue, ["b","a"], ["a","b"]));
        Assert.False(Downloads.DownloadManager.TryReorder(queue, ["a","b"], ["a","a"]));
        Assert.False(Downloads.DownloadManager.TryReorder(queue, ["a","b"], ["a","c"]));
        Assert.Equal("a", queue[0].Id);
        Assert.True(Downloads.DownloadManager.TryReorder(queue, ["a","b"], ["b","a"]));
        Assert.Equal("b", queue[0].Id);
    }

    [Fact]
    public async Task PhonePlexActivityOnlyReadsFixedViewsWithoutClientOrTokenFields()
    {
        var handler = new StreamReply();
        using var client = new Plex.PlexClient("test","test","1","fixture-token",handler);
        const string server = "http://127.0.0.1:32400";
        await Assert.ThrowsAsync<ArgumentException>(() => client.PhoneActivity(server,"../invalid",default));
        Assert.Empty(handler.Paths);
        var data = JsonSerializer.Serialize(await client.PhoneActivity(server,"history",default));
        Assert.StartsWith("/status/sessions/history/all?",handler.Paths.Single());
        Assert.Contains("Episode",data);
        Assert.DoesNotContain("hidden-id",data);
        Assert.DoesNotContain("fixture-token",data);
        await client.PhoneActivity(server,"recent",default);
        Assert.StartsWith("/library/recentlyAdded?",handler.Paths.Last());
        await client.PhoneActivity(server,"health",default);
        Assert.Equal("/library/sections",handler.Paths.Last());
        await client.PhoneActivity(server,"search",default,"Test&token");
        Assert.Contains("&query=Test%26token",handler.Paths.Last());
        await Assert.ThrowsAsync<ArgumentException>(()=>client.PhoneActivity(server,"search",default,""));
    }

    private sealed class StreamReply : System.Net.Http.HttpMessageHandler
    {
        public List<string> Paths = [];
        protected override Task<System.Net.Http.HttpResponseMessage> SendAsync(System.Net.Http.HttpRequestMessage request,CancellationToken token)
        {
            Paths.Add(request.RequestUri!.PathAndQuery);
            return Task.FromResult(new System.Net.Http.HttpResponseMessage(HttpStatusCode.OK) {
                Content = new System.Net.Http.StringContent("""
                    {"MediaContainer":{"Metadata":[{"title":"Episode","ratingKey":"9","Session":{"id":"x","bandwidth":234},"Player":{"machineIdentifier":"hidden-id","state":"playing","address":"internal-address"},"TranscodeSession":{"audioDecision":"transcode"}}]}}
                    """)
            });
        }
    }
    [Fact]
    public async Task PlexProjectsOnlyDisplayDataAndRechecksTheMediaBeforeControl()
    {
        var handler = new StreamReply();
        using var client = new Plex.PlexClient("test","test","1","fixture-token",handler);
        const string server = "http://127.0.0.1:32400";
        var sessions = await client.Streams(server, default);
        Assert.Equal(234,Assert.Single(sessions).Kbps);
        Assert.Equal("Transcoding",sessions[0].Mode);
        var data = JsonSerializer.Serialize(sessions);
        Assert.DoesNotContain("hidden-id",data);
        Assert.DoesNotContain("internal-address",data);
        Assert.DoesNotContain("fixture-token",data);
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.StreamCommand(server,"x","8","stop",default));
        Assert.All(handler.Paths,p => Assert.Equal("/status/sessions",p));
        await client.StreamCommand(server,"x","9","stop",default);
        Assert.StartsWith("/status/sessions/terminate?sessionId=x&",handler.Paths.Last());
    }

    [Fact]
    public void DeferredEntriesDoNotBlockReadyTransfers()
    {
        var now = DateTime.UtcNow;
        var deferred = new Downloads.DownloadItem { Status = Downloads.DownloadStatus.Queued, NotBeforeUtc = now.AddMinutes(5) };
        var normal = new Downloads.DownloadItem { Status = Downloads.DownloadStatus.Queued };
        Assert.Equal(1, Downloads.DownloadManager.NextDue([deferred,normal],now));
        Assert.Equal(-1, Downloads.DownloadManager.NextDue([deferred],now));
        Assert.Equal(0, Downloads.DownloadManager.NextDue([deferred],now.AddMinutes(5)));
        Assert.Null(Downloads.DownloadItem.StartTime(""));
        Assert.Throws<ArgumentException>(()=>Downloads.DownloadItem.StartTime("bad"));
        Assert.Throws<ArgumentException>(()=>Downloads.DownloadItem.StartTime(now.AddDays(40).ToString("O")));
    }

    [Fact]
    public void PhoneBrowserIsScopedAndFiltersFiles()
    {
        var folder = Directory.CreateTempSubdirectory("GlDrive-places-");
        try
        {
            var config = new AppConfig();
            config.Downloads.LocalPath = folder.FullName;
            config.Downloads.CategoryPaths.Clear();
            Directory.CreateDirectory(Path.Combine(folder.FullName,"Films"));
            File.WriteAllText(Path.Combine(folder.FullName,"sample.rar"),"");
            File.WriteAllText(Path.Combine(folder.FullName,"skip.txt"),"");
            JsonElement List(string path,string kind,string filter="",int start=0) =>
                JsonSerializer.SerializeToElement(CompanionReport.Browse(config,path,kind,filter,start,default)).GetProperty("items");
            Assert.Contains(List("","folder").EnumerateArray(),x=>x.GetProperty("path").GetString()==folder.FullName);
            Assert.Equal(1,List(folder.FullName,"folder").GetArrayLength());
            Assert.Equal(2,List(folder.FullName,"archive").GetArrayLength());
            Assert.Equal("sample.rar",List(folder.FullName,"archive","SAMPLE")[0].GetProperty("name").GetString());
            Assert.Equal(0,List(folder.FullName,"folder","",1).GetArrayLength());
            Assert.Throws<ArgumentException>(()=>List(Path.Combine(folder.FullName,".."),"folder"));
        }
        finally { folder.Delete(true); }
    }

    [Fact]
    public void ProtectedTitlesMatchPunctuationAndCase()
    {
        Assert.True(CompanionReport.Matches(@"D:\Library\The.Sample-Film.2022\part.rar",["sample film"]));
        Assert.False(CompanionReport.Matches(@"D:\Library\Other\part.rar",["sample film"]));
    }

    [Theory]
    [InlineData("companion.storage","{}")]
    [InlineData("companion.overview","{}")]
    [InlineData("companion.browse","""{"path":"","kind":"folder","offset":0,"query":""}""")]
    [InlineData("companion.chat","""{"query":"Test"}""")]
    [InlineData("downloads.schedule","""{"serverId":"a","id":"one","when":""}""")]
    [InlineData("spread.schedule","""{"requestId":"one","when":""}""")]
    [InlineData("downloads.order", "{}")]
    [InlineData("downloads.reorder_queue", """{"serverId":"a","expected":["1","2"],"order":["2","1"]}""")]
    [InlineData("spread.queue_batch", """{"requestIds":["a"]}""")]
    [InlineData("upcoming.search", """{"query":"Test"}""")]
    [InlineData("upcoming.details", """{"kind":"movie","tmdbId":9}""")]
    [InlineData("upcoming.collection", """{"collectionId":3}""")]
    [InlineData("plex.activity", """{"view":"history"}""")]
    [InlineData("plex.sessions", "{}")]
    [InlineData("plex.control", """{"sessionId":"x","mediaId":"9","action":"pause"}""")]
    public void PhoneSchemasAcceptClientPayloadsAndRejectUnknownParameters(string name, string json)
    {
        var definition = PhoneRequests.Catalog.Single(t => t.Name == name);
        using var doc = JsonDocument.Parse(json);
        AutomationSchema.Validate(definition.InputSchema,doc.RootElement);
        var extra = doc.RootElement.EnumerateObject().ToDictionary(x => x.Name,x => x.Value);
        extra["serverUri"] = JsonSerializer.SerializeToElement("untrusted");
        Assert.ThrowsAny<ArgumentException>(() => AutomationSchema.Validate(definition.InputSchema,JsonSerializer.SerializeToElement(extra)));
    }

    [Fact]
    public async Task CreditsUseOnlyMovieOrTvAndReturnSafeTrailerIds()
    {
        var handler = new MovieReply();
        using var client = new Downloads.TmdbClient("fixture-key",handler);
        await Assert.ThrowsAsync<ArgumentException>(() => client.PhoneDetails(9,"../bad",default));
        Assert.Null(handler.Seen);
        var result = JsonSerializer.SerializeToElement(await client.PhoneDetails(9,"tv",default));
        Assert.Equal("/3/tv/9",handler.Seen!.AbsolutePath);
        Assert.Equal("tt1234567",result.GetProperty("imdbId").GetString());
        Assert.Equal("Drama",result.GetProperty("genres").GetString());
        Assert.Equal(93,result.GetProperty("runtime").GetInt32());
        Assert.Equal("Related",result.GetProperty("recommendations")[0].GetProperty("title").GetString());
        Assert.Equal(7,result.GetProperty("collectionId").GetInt32());
        var group = JsonSerializer.SerializeToElement(await client.PhoneCollection(7,default));
        Assert.Equal("/3/collection/7",handler.Seen!.AbsolutePath);
        Assert.Equal("Part One",group.GetProperty("items")[0].GetProperty("title").GetString());
        Assert.Equal("abcdefghijk",result.GetProperty("trailer").GetString());
        Assert.Equal("Guest",result.GetProperty("cast")[0].GetProperty("name").GetString());
        Assert.DoesNotContain("fixture-key",result.GetRawText());
    }

    private sealed class MovieReply : System.Net.Http.HttpMessageHandler
    {
        public Uri? Seen { get; private set; }
        protected override Task<System.Net.Http.HttpResponseMessage> SendAsync(System.Net.Http.HttpRequestMessage request, CancellationToken token)
        {
            Seen = request.RequestUri;
            return Task.FromResult(new System.Net.Http.HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new System.Net.Http.StringContent("""
                    {"external_ids":{"imdb_id":"tt1234567"},"genres":[{"name":"Drama"}],"runtime":93,"recommendations":{"results":[{"id":21,"name":"Related"}]},"belongs_to_collection":{"id":7},"parts":[{"id":18,"title":"Part One"}],"credits":{"cast":[{"name":"Guest","character":"Pilot"}]},"videos":{"results":[{"type":"Trailer","site":"YouTube","key":"../unsafe"},{"type":"Trailer","site":"YouTube","key":"abcdefghijk"}]},"results":[{"id":9,"title":"Test","release_date":"2026-12-16","poster_path":"/poster.jpg","vote_average":7.8,"genre_ids":[28],"overview":"Summary"},{"id":9,"title":"Duplicate"}]}
                    """)
            });
        }
    }

    [Fact]
    public async Task PhoneMovieDiscoveryReturnsMetadataWithoutAccountDetails()
    {
        var date = new DateOnly(2026,12,12);
        var handler = new MovieReply();
        using var missing = new GlDrive.Downloads.TmdbClient("",handler);
        var empty = await PhoneRequests.Movies(missing,date,default);
        Assert.Null(handler.Seen);
        Assert.False(JsonSerializer.SerializeToElement(empty).GetProperty("configured").GetBoolean());
        using var client = new GlDrive.Downloads.TmdbClient("fixture-key",handler);
        var result = JsonSerializer.SerializeToElement(await PhoneRequests.Movies(client,date,default), JsonSerializerOptions.Web);
        Assert.Contains("2027-01-11",handler.Seen!.Query);
        Assert.DoesNotContain("fixture-key",result.GetRawText());
        var movie = Assert.Single(result.GetProperty("items").EnumerateArray());
        Assert.Equal("https://image.tmdb.org/t/p/w342/poster.jpg",movie.GetProperty("posterUrl").GetString());
        Assert.Equal("7.8",movie.GetProperty("rating").GetString());
        Assert.Equal("Summary",movie.GetProperty("plot").GetString());
        Assert.Equal("Action",movie.GetProperty("genres").GetString());
    }
    private readonly string folder = Path.Combine(Path.GetTempPath(),"gldrive-phone-" + Guid.NewGuid().ToString("N"));
    private string PathName => Path.Combine(folder,"access.dat");
    private readonly ECDsa login = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private readonly ECDsa unlock = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private static JsonElement OfferData(string link)
    {
        var data = link.Split('=')[1].Replace('-','+').Replace('_','/');
        return JsonSerializer.Deserialize<JsonElement>(Convert.FromBase64String(data.PadRight((data.Length+3)/4*4,'=')));
    }
    private JsonElement Auth(string link,byte[] digest) {
        var offer = OfferData(link);
        return JsonSerializer.SerializeToElement(new {
            type="auth",id=offer.GetProperty("pairedDeviceId"),name="Test phone",enrolCode=offer.GetProperty("enrolCode"),
            key=Wire.Point(login.ExportParameters(false)),unlockKey=Wire.Point(unlock.ExportParameters(false)),signature=login.SignHash(digest)
        });
    }
    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }
    [Theory]
    [InlineData("0.0.0.0 10.0.0.0/8")]
    [InlineData("127.0.0.1 10.0.0.0/8")]
    [InlineData("10.1.2.3 0.0.0.0/0")]
    [InlineData("8.8.8.8 192.168.0.0/16")]
    [InlineData("fd01::1 ::/0")]
    [InlineData("10.1.1.1 10.0.0.0/7")]
    public void RejectsNonPrivateBindings(string endpoint) =>
        Assert.Throws<ArgumentException>(()=>BindingAddress.Custom(endpoint));

    [Fact]
    public void PairingExpiresRotatesAndSurvivesRestart()
    {
        var clock = new Clock();
        var state = new RemoteState(PathName,clock);
        Assert.False(state.Options.Enabled);
        state.Configure(new(true));
        var hash = RandomNumberGenerator.GetBytes(32);
        JsonElement Offer() => Auth(state.CreateOffer(["ws://10.0.0.1:8757/remote"],false).Link,hash);
        var old = Offer();
        var expired = Offer();
        Assert.Throws<UnauthorizedAccessException>(()=>state.Authenticate(old,hash,"addr"));
        clock.Now += TimeSpan.FromMinutes(10);
        Assert.Throws<UnauthorizedAccessException>(()=>state.Authenticate(expired,hash,"addr"));
        var auth = Offer();
        Assert.Throws<UnauthorizedAccessException>(()=>state.Authenticate(auth,new byte[32],"addr"));
        var phone = state.Authenticate(auth,hash,"addr");
        Assert.Throws<UnauthorizedAccessException>(()=>state.Authenticate(auth,hash,"addr"));
        using var stranger = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var impostor = JsonSerializer.SerializeToElement(new { id=phone.Id,signature=stranger.SignHash(hash) });
        Assert.Throws<UnauthorizedAccessException>(()=>state.Authenticate(impostor,hash,"addr"));
        var reconnect = JsonSerializer.SerializeToElement(new { id=phone.Id,signature=login.SignHash(hash) });
        Assert.Throws<UnauthorizedAccessException>(()=>state.Authenticate(reconnect,RandomNumberGenerator.GetBytes(32),"addr"));
        state.Authenticate(reconnect,hash,"addr");
        var loaded = new RemoteState(PathName);
        loaded.Load();
        Assert.Equal(phone.Id, Assert.Single(loaded.Devices).Id);
        using var before = state.SigningKey();
        using var after = loaded.SigningKey();
        Assert.Equal(before.ExportSubjectPublicKeyInfo(),after.ExportSubjectPublicKeyInfo());
        loaded.Edit(phone.Id,null);
        Assert.Throws<UnauthorizedAccessException>(()=>loaded.Authenticate(auth,hash,"addr"));
        loaded.Configure(new(true),true);
        using var reset = loaded.SigningKey();
        Assert.NotEqual(before.ExportSubjectPublicKeyInfo(),reset.ExportSubjectPublicKeyInfo());
    }
    [Fact]
    public void ScopesAndLocalOnlyPathsAreEnforcedAtExecution()
    {
        var state = new RemoteState(PathName);
        state.Configure(new(true));
        var hash = new byte[32];
        var d = state.Authenticate(Auth(state.CreateOffer(["test"],false).Link,hash),hash,"addr");
        var config = new AppConfig();
        using var broker = new AutomationApprovalBroker();
        var controller = new AutomationAccessController(config.ControlApi,broker);
        PhoneGrant Grant(Phone device) => new(device,state,[],default,(_,_,_,_)=>Task.FromResult(true));
        var grant = Grant(d);
        var patch = AutomationToolDefinition.Create("config_patch","",new {});
        foreach (var path in new[]{"/remoteAccess","/controlApi/security","/ControlApi/token",""})
        {
            var args = JsonSerializer.SerializeToElement(new {operations=new[]{new {op="replace",path,value=true}}});
            Assert.Throws<AutomationDeniedException>(()=>controller.Authorize(grant.Principal,patch,args));
        }
        Assert.False(grant.Visible(AutomationToolDefinition.Create("irc.key_get","",new {},true)));
        state.Edit(d.Id,true);
        Assert.Throws<AutomationDeniedException>(()=>controller.Authorize(grant.Principal,patch,JsonSerializer.SerializeToElement(new {})));
        var limited = Grant(state.Devices.Single());
        Assert.False(limited.Visible(patch));
        Assert.False(limited.Visible(PhoneRequests.Catalog.Single(t => t.Name == "approvals.list")));
        Assert.True(limited.Visible(PhoneRequests.Catalog.Single(t => t.Name == "upcoming.movies")));
        Assert.False(limited.Visible(PhoneRequests.Catalog.Single(t => t.Name == "spread.queue_batch")));
        Assert.False(limited.Visible(PhoneRequests.Catalog.Single(t => t.Name == "plex.control")));
        Assert.False(limited.Visible(PhoneRequests.Catalog.Single(t => t.Name == "plex.activity")));
        Assert.All(PhoneRequests.Catalog.Where(t=>t.Name.StartsWith("companion.",StringComparison.Ordinal)),t=>Assert.False(limited.Visible(t)));
        Assert.True(limited.Visible(AutomationToolDefinition.Create("servers.list","",new {},true)));
        using var registry = new AutomationRegistry();
        using var host = new RemoteHost(state,config,registry);
        for (int i=0;i<4;i++) Assert.False(host.Blocked(IPAddress.Loopback,true));
        Assert.True(host.Blocked(IPAddress.Loopback,true));
        Assert.True(host.Blocked(IPAddress.Loopback,false));
    }
    private sealed class Demo : IAutomationModule
    {
        public IReadOnlyList<AutomationToolDefinition> Tools { get; } =
            new AutomationService(new(),null!,null!).Tools.Concat(new ApplicationAutomation(()=>null!).Tools)
            .Concat(new ConfigurationAutomation(new AppConfig()).Tools).Concat(new[] {
                AutomationToolDefinition.Create("problems.list","Problems",new {type="object",properties=new {}},true),
                AutomationToolDefinition.Create("alerts.list","Alerts",new {type="object",properties=new {}},true)
            }).DistinctBy(t=>t.Name).ToArray();
        public int Calls;
        public Task<object?> ExecuteAsync(string operation,JsonElement args,CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            return Task.FromResult<object?>(operation switch {
                "servers.list" => new[]{new {id="demo",name="Integration fixture",state="Connected",ircState="Connected",pool=new { activeCount=2,maxSize=6 }}},
                "spread.status" => new {jobs=new[]{new {id="demo",releaseName="Demo transfer",state="Racing",section="TEST"}},queued=Array.Empty<string>()},
                "downloads.list" => new {items=new[]{new {id="1",releaseName="Integration test",status="Downloading",totalBytes=100,downloadedBytes=64,serverId="demo"}}},
                "app.status" => new {version="3.20.50",startedAt=DateTime.UtcNow},
                _ => new {items=Array.Empty<string>(),ok=true}
            });
        }
    }
    [Fact]
    public async Task PhoneStorageReturnsDriveGrowthThroughTheAuthorizedDispatcher()
    {
        using var broker = new AutomationApprovalBroker();
        using var registry = new AutomationRegistry { Access = new(new(), broker), PhoneExtras = new(new(), null!,
            () => [new StorageHistory.Trend("T:", 1000, 200, 20, 10, 48, "about 10 days to full")]) };
        var state = new RemoteState(PathName);
        state.Configure(new(true));
        var hash = new byte[32];
        var device = state.Authenticate(Auth(state.CreateOffer(["test"], false).Link, hash), hash, "addr");
        var grant = new PhoneGrant(device, state, [], default, (_, _, _, _) => Task.FromResult(false));
        var args = JsonSerializer.SerializeToElement(new { });
        await Assert.ThrowsAsync<KeyNotFoundException>(() => registry.CallAsync("companion.storage", args, default));
        var result = Assert.IsType<JsonElement>(await registry.CallAsync("companion.storage", args, default, grant.Principal));
        var drives = result.GetProperty("drives");
        Assert.Equal(JsonValueKind.Array, drives.ValueKind);
        Assert.Equal(1, drives.GetArrayLength());
        Assert.Equal(10, drives[0].GetProperty("daysLeft").GetDouble());
        foreach (var drive in drives.EnumerateArray())
        {
            Assert.False(string.IsNullOrEmpty(drive.GetProperty("name").GetString()));
            Assert.True(drive.GetProperty("total").GetInt64() >= drive.GetProperty("free").GetInt64());
            Assert.False(string.IsNullOrEmpty(drive.GetProperty("summary").GetString()));
        }
    }

    [Fact]
    public async Task Phone_catalog_offers_automatic_lookup_only_after_explicit_inventory_refresh()
    {
        var library = new LibraryAutomation(new(), _ => null);
        using var registry = new AutomationRegistry(library);
        var state = new RemoteState(PathName);
        state.Configure(new(true));
        var hash = new byte[32];
        var device = state.Authenticate(Auth(state.CreateOffer(["test"], false).Link, hash), hash, "addr");
        var grant = new PhoneGrant(device, state, [], default, (_, _, _, _) => Task.FromResult(false));
        Assert.Contains(registry.Tools, t => t.Name == "library.lookup");
        Assert.DoesNotContain(registry.PhoneTools(grant), t => t.Name == "library.lookup");
        Assert.Contains(registry.PhoneTools(grant), t => t.Name == "library.index_refresh");
        await library.ExecuteAsync("library.index_refresh", JsonSerializer.SerializeToElement(new { }), default);
        Assert.Contains(registry.PhoneTools(grant), t => t.Name == "library.lookup");
        Assert.NotNull(await library.ExecuteAsync("library.lookup",
            JsonSerializer.SerializeToElement(new { releaseName = "Example.Movie.2026.1080p" }), default));
    }

    [Fact]
    public async Task ApprovalInboxIsPhoneOnlyAndDecisionsRequireStepUp()
    {
        using var broker = new AutomationApprovalBroker();
        using var registry = new AutomationRegistry { Access = new(new(),broker) };
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var ct = deadline.Token;
        var state = new RemoteState(PathName);
        state.Configure(new(true));
        var hash = new byte[32];
        var device = state.Authenticate(Auth(state.CreateOffer(["test"],false).Link,hash),hash,"addr");
        var signed = 0;
        var grant = new PhoneGrant(device,state,[],ct,(_,_,_,_)=>{signed++; return Task.FromResult(true);});
        var empty = JsonSerializer.SerializeToElement(new {});
        var waiting = broker.RequestAsync(AutomationPrincipal.Legacy,"ftp.delete","Review a test action",
            TimeSpan.FromMinutes(1),ct,mobileReview:true);
        Assert.DoesNotContain(registry.Tools,t=>t.Name.StartsWith("approvals."));
        await Assert.ThrowsAsync<KeyNotFoundException>(()=>registry.CallAsync("approvals.list",empty,ct));
        var list = Assert.IsType<JsonElement>(await registry.CallAsync("approvals.list",empty,ct,grant.Principal));
        var id = list[0].GetProperty("id").GetString();
        var decision = JsonSerializer.SerializeToElement(new {id,approved=true});
        await registry.CallAsync("approvals.decide",decision,ct,grant.Principal);
        Assert.True(await waiting);
        Assert.Equal(1,signed);
        Assert.False(broker.Decide(id!,true));
    }
    [Fact]
    public void DisabledListenerDoesNotCreateIdentityOrOpenSockets()
    {
        using var registry = new AutomationRegistry();
        using var host = new RemoteHost(new RemoteState(PathName),new(),registry);
        host.Start();
        Assert.Empty(host.Endpoints);
        Assert.False(File.Exists(PathName));
        Assert.Throws<InvalidOperationException>(()=>host.State.CreateOffer(["test"],false));
    }
    [Fact]
    public async Task EncryptedSessionWithStepUpAndRevocation()
    {
        using var listener = new TcpListener(IPAddress.Loopback,0);
        listener.Start();
        var state = new RemoteState(PathName);
        state.Configure(new(true));
        var demo = new Demo();
        using var broker = new AutomationApprovalBroker();
        using var registry = new AutomationRegistry(demo) { Access = new(new(),broker) };
        using var host = new RemoteHost(state,new(),registry);
        var url = $"ws://{listener.LocalEndpoint}/remote";
        var offer = state.CreateOffer([url],false);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = deadline.Token;
        using var client = new ClientWebSocket();
        var connect = client.ConnectAsync(new Uri(url),ct);
        var server = host.Accept(await listener.AcceptTcpClientAsync(ct),ct);
        await connect;
        using var own = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var point = Wire.Point(own.ExportParameters(false));
        await client.SendAsync(JsonSerializer.SerializeToUtf8Bytes(new {type="hello",v=1,key=point}).AsMemory(),WebSocketMessageType.Binary,true,ct);
        var ack = JsonSerializer.Deserialize<JsonElement>(await Wire.ReadFrame(client,2048,ct));
        var other = ack.GetProperty("key").GetBytesFromBase64();
        var hash = SHA256.HashData((byte[])[.."GlDrive Remote v1"u8,..point,..other]);
        using var desktop = ECDsa.Create(Wire.Import(OfferData(offer.Link).GetProperty("publicKeyB64").GetBytesFromBase64()));
        Assert.True(desktop.VerifyHash(hash,ack.GetProperty("signature").GetBytesFromBase64()));
        using var peer = ECDiffieHellman.Create(Wire.Import(other));
        using var wire = new Wire(client,own.DeriveRawSecretAgreement(peer.PublicKey),hash,false);
        await wire.Send(Auth(offer.Link,hash),ct);
        Assert.Equal("ready",(await wire.Receive(ct)).GetProperty("type").GetString());
        await wire.Send(new { type="tools",id=Guid.NewGuid() },ct);
        Assert.Contains((await wire.Receive(ct,4194304)).GetProperty("result").EnumerateArray(),t=>t.GetProperty("name").GetString()=="servers.list");
        await wire.Send(new { type="call",id=Guid.NewGuid(),name="spread.stop",arguments=new {id="demo"} },ct);
        var review = await wire.Receive(ct);
        Assert.True(review.GetProperty("fresh").GetBoolean());
        Assert.Equal(0,demo.Calls);
        await wire.Send(new {type="proof",ticket=review.GetProperty("ticket"),signature=unlock.SignData(review.GetProperty("digest").GetBytesFromBase64(),HashAlgorithmName.SHA256)},ct);
        Assert.Equal("unlocked",(await wire.Receive(ct)).GetProperty("type").GetString());
        Assert.True((await wire.Receive(ct)).GetProperty("result").GetProperty("ok").GetBoolean());
        Assert.Equal(1,demo.Calls);
        async Task<JsonElement> ReceiveReply()
        {
            while (true) {
                var message = await wire.Receive(ct);
                if (!message.TryGetProperty("type",out var kind) || kind.GetString() != "changed") return message;
            }
        }
        async Task<JsonElement> Sensitive()
        {
            await wire.Send(new { type="call",id=Guid.NewGuid(),name="spread.stop",arguments=new {id="second"} },ct);
            return await ReceiveReply();
        }
        var second = await Sensitive();
        Assert.False(second.GetProperty("fresh").GetBoolean());
        var proof = login.SignData(second.GetProperty("digest").GetBytesFromBase64(),HashAlgorithmName.SHA256);
        await wire.Send(new {type="proof",ticket=second.GetProperty("ticket"),signature=proof},ct);
        Assert.Equal("unlocked",(await ReceiveReply()).GetProperty("type").GetString());
        Assert.True((await ReceiveReply()).GetProperty("result").GetProperty("ok").GetBoolean());
        var third = await Sensitive();
        await wire.Send(new {type="proof",ticket=third.GetProperty("ticket"),signature=proof},ct);
        Assert.Equal("denied",(await ReceiveReply()).GetProperty("result").GetProperty("status").GetString());
        await wire.Send(new {type="lock"},ct);
        var fourth = await Sensitive();
        Assert.True(fourth.GetProperty("fresh").GetBoolean());
        await wire.Send(new {type="proof",ticket=fourth.GetProperty("ticket")},ct);
        Assert.Equal("denied",(await ReceiveReply()).GetProperty("result").GetProperty("status").GetString());
        Assert.Equal(2,demo.Calls);
        host.Edit(offer.Id,null);
        await server.WaitAsync(ct);
        Assert.Empty(state.Devices);
    }

    [Fact]
    public async Task SimulatorFixtureWhenRequested()
    {
        var file = Environment.GetEnvironmentVariable("GLDRIVE_SIM_FIXTURE");
        if (string.IsNullOrWhiteSpace(file)) return;
        using var listener = new TcpListener(IPAddress.Loopback,0);
        listener.Start();
        var state = new RemoteState(PathName);
        state.Configure(new(true));
        using var broker = new AutomationApprovalBroker();
        var demo = new Demo();
        using var registry = new AutomationRegistry(demo) { Access = new(new(),broker) };
        using var host = new RemoteHost(state,new(),registry);
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var link = state.CreateOffer(["ws://127.0.0.1:18757/remote"],false).Link;
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(9));
        await File.WriteAllLinesAsync(file,[port.ToString(),link]);
        try {
            while (File.Exists(file) && !deadline.IsCancellationRequested) {
                if (listener.Pending()) _ = host.Accept(await listener.AcceptTcpClientAsync(deadline.Token),deadline.Token);
                await Task.Delay(100);
            }
        } finally { File.Delete(file); }
        Assert.True(demo.Calls>0);
    }
    public void Dispose()
    {
        login.Dispose(); unlock.Dispose();
        if (Directory.Exists(folder)) Directory.Delete(folder,true);
    }
}
