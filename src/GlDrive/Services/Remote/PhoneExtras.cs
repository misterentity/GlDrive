using System.Text.Json;
using GlDrive.Config;
using GlDrive.Downloads;
using GlDrive.Plex;
using GlDrive.Services.Automation;

namespace GlDrive.Services.Remote;

internal sealed class PhoneExtras(AppConfig config, ServerManager servers, Func<StorageHistory.Trend[]>? readStorage = null)
{
    private readonly Lock carLock = new();
    private Dictionary<DownloadItem,long> sampled = new();
    private DateTimeOffset sampleTime;
    private double? speed;
    internal CarSummary Car(long? free)
    {
        var items = servers.GetDownloadQueues().SelectMany(q=>q.Manager.Store.Items).ToArray();
        var spread = servers.Spread;
        var races = spread?.ActiveJobs.Where(j=>j.State==Spread.SpreadJobState.Running).Select(j=>j.GetDetail()).ToArray() ?? [];
        lock (carLock)
        {
            var now = DateTimeOffset.UtcNow;
            var seconds = (now-sampleTime).TotalSeconds;
            if (seconds >= 1)
            {
                var current = items.Where(i=>i.Status==DownloadStatus.Downloading).Distinct().ToDictionary(i=>i,i=>i.DownloadedBytes);
                speed = seconds <= 60 && current.Keys.Any(sampled.ContainsKey)
                    ? current.Sum(x=>Math.Max(0d,(double)x.Value-sampled.GetValueOrDefault(x.Key,x.Value)))/seconds/1048576 : null;
                sampled = current;
                sampleTime = now;
            }
            return CarSummary.From(items,races,spread?.QueuedRaces.Count() ?? 0,free,speed);
        }
    }

    private static readonly object Str = new { type = "string" };
    private static readonly object Ids = new { type = "array", items = Str };
    private static AutomationToolDefinition Tool(string name, string label, object properties, bool write = false, bool approval = false)
        => AutomationToolDefinition.Create(name, label, new { type = "object", properties,
            required = properties.GetType().GetProperties().Select(p => p.Name).ToArray(), additionalProperties = false }, !write, approval);
    internal static readonly AutomationToolDefinition[] Catalog = [
        Tool("companion.browse","List configured PC folders or one page of their contents.",new {path=Str,kind=Str,query=Str,offset=new {type="integer",minimum=0,maximum=30000}}),
        Tool("companion.overview","Drive capacity, network counters and recent site performance.",new {}),
        Tool("companion.scans","List saved cleanup scans under the current PC locations.",new {}),
        Tool("companion.save_scan","Save cleanup filters on this PC. No files are selected or removed.",
            new {name=Str,root=Str,kind=Str,days=new {type="integer"},minimum=new {type="integer"},query=Str},true),
        Tool("companion.forget_scan","Remove a saved scan from this PC. Keep the files.",new {id=Str},true),
        Tool("companion.owned","Compare release resolution to the indexed library.",new {release=Str}),
        Tool("companion.storage","Drive history and estimated days remaining.",new {}),
        Tool("companion.care","Preview a storage goal or Plex watch history.",new {root=Str,filter=Str,target=new {type="integer"}}),
        Tool("companion.hold","Quarantine reviewed media in place. No space is freed.",new {root=Str,kind=Str,files=Ids,revisions=Ids},true,true),
        Tool("companion.recovery","List quarantined files.",new {root=Str}),
        Tool("companion.restore","Restore one quarantined file.",new {root=Str,id=Str,original=Str},true,true),
        Tool("companion.purge","Permanently delete one quarantined file.",new {root=Str,id=Str,original=Str},true,true),
        Tool("companion.files","Review the largest media and possible duplicates below a configured root.",new {root=Str}),
        Tool("companion.protect","Change the list of titles protected against remote archive cleanup.",new {title=Str,enabled=new {type="boolean"}},true,true),
        Tool("companion.chat","Find text in recent channel messages. Excludes private conversations.",new {query=Str}),
        Tool("downloads.schedule","Set or clear the earliest start for a queued transfer.",new {serverId=Str,id=Str,when=Str},true),
        Tool("spread.schedule","Defer a waiting race without bypassing an existing wait.",new {requestId=Str,when=Str},true),
        Tool("downloads.order", "Read pending transfers in dispatch order.", new {}),
        Tool("downloads.reorder_queue", "Reorder a single unchanged download queue.", new { serverId = Str, expected = Ids, order = Ids }, true),
        Tool("spread.queue_batch", "Remove selected waiting races. Active jobs and cleanup records are skipped.", new { requestIds = Ids }, true, true),
        Tool("upcoming.search", "Search TMDB by title.", new { query = Str }),
        Tool("upcoming.details", "Read credits and trailer from TMDB.", new { kind = Str, tmdbId = new { type = "integer" } }),
        Tool("upcoming.trending","Look up weekly TMDB movie and television trends.",new {}),
        Tool("plex.find_titles","Find movies or series on the selected Plex server.",new {query=Str}),
        Tool("upcoming.collection", "Get related movies from a TMDB collection.", new { collectionId = new { type = "integer" } }),
        Tool("plex.activity", "Check Plex or read recent library and playback activity.", new { view = Str }),
        Tool("plex.sessions", "View streams on the configured Plex server.", new {}),
        Tool("plex.control", "Control the selected Plex playback session.", new { sessionId = Str, mediaId = Str, action = Str }, true, true)
    ];

    internal async Task<object?> Execute(string operation, JsonElement args, CancellationToken ct)
    {
        string Value(string name) => args.GetProperty(name).GetString() ?? throw new ArgumentException();
        string[] Keys(string name, int max)
        {
            var a = args.GetProperty(name);
            if (a.GetArrayLength() < 1 || a.GetArrayLength() > max) throw new ArgumentException();
            return a.EnumerateArray().Select(k => k.GetString() is { Length: > 0 and <= 128 } s ? s : throw new ArgumentException()).ToArray();
        }
        if(operation is "companion.care" or "companion.recovery" or "companion.restore" or "companion.purge" or "companion.hold")
        {
            var root=Value("root");
            if(!CompanionReport.Roots(config).Any(r=>AutomationLocalPathPolicy.WithinRoot(r,root)) || !System.IO.Directory.Exists(root))
                throw new ArgumentException("Choose an available cleanup location.");
            switch(operation)
            {
                case "companion.care":
                    return await LibraryCare.Scan(config,root,Value("filter"),args.GetProperty("target").GetInt32(),ct);
                case "companion.recovery":
                    return new { items=MediaCleanup.Held(root).Take(150).Select(r=>new {r.Id,r.Original,r.Bytes,r.HeldUtc}) };
                case "companion.hold":
                    var kind=Value("kind");
                    if(!MediaCleanup.Supports(kind)) throw new ArgumentException();
                    var files=args.GetProperty("files").EnumerateArray().Select(f=>f.GetString()??"").ToArray();
                    if(files.Any(f=>!AutomationLocalPathPolicy.WithinRoot(root,f))) throw new ArgumentException();
                    return new { held=CleanupPlan.Remove(root,kind,files,ct,Keys("revisions",100),true).Length };
                default:
                    var id=Guid.Parse(Value("id"));
                    if(!MediaCleanup.Held(root).Any(r=>r.Id==id && r.Original==Value("original"))) throw new ArgumentException("Refresh recovery.");
                    MediaCleanup.Recover(root,id,operation=="companion.purge");
                    return new { completed=true };
            }
        }
        switch (operation)
        {
            case "companion.storage":
                return new { drives = readStorage?.Invoke() ?? StorageHistory.ReadOnly() };
            case "companion.owned":
                var release=Value("release");
                if(release.Length is 0 or >1024) throw new ArgumentException();
                var parsed=SceneNameParser.Parse(release);
                var tv=parsed.Season.HasValue || parsed.Episode.HasValue || parsed.IsSeasonPack || SceneNameParser.TryEpisodeDate(release,out _);
                return new { status=ReleaseInfoLookup.LibraryStatus(servers.CurrentLibraryIndex,new ReleaseInfo(release,parsed,tv,"local"),true) };
            case "companion.browse": return CompanionReport.Browse(config,Value("path"),Value("kind"),Value("query"),args.GetProperty("offset").GetInt32(),ct);
            case "companion.overview": return CompanionReport.Overview(config,servers);
            case "companion.scans": return new { items = CleanupShortcuts.Shared.List(CompanionReport.Roots(config)) };
            case "companion.save_scan": return CleanupShortcuts.Shared.Save(Value("name"),Value("root"),Value("kind"),
                args.GetProperty("days").GetInt32(),args.GetProperty("minimum").GetInt32(),Value("query"),CompanionReport.Roots(config));
            case "companion.forget_scan": return new { removed = CleanupShortcuts.Shared.Forget(Value("id"),CompanionReport.Roots(config)) };
            case "companion.files": return CompanionReport.Files(config,Value("root"),ct);
            case "companion.protect": return CompanionReport.Protect(Value("title"),args.GetProperty("enabled").GetBoolean());
            case "companion.chat": return CompanionReport.SearchChat(config,servers,Value("query"),ct);
            case "downloads.schedule":
                return new { applied = servers.GetDownloadManager(Value("serverId"))?.ScheduleStart(Value("id"),DownloadItem.StartTime(Value("when"))) == true };
            case "spread.schedule":
                return new { applied = servers.Spread?.DeferWaiting(Value("requestId"),DownloadItem.StartTime(Value("when"))) == true };
            case "downloads.order":
                return new { queues = servers.GetDownloadQueues().Select(q => new {
                    serverId = q.Id, name = q.Name, items = q.Manager.PendingOrder()
                }).Where(q => q.items.Length > 0).ToArray() };
            case "downloads.reorder_queue":
                var manager = servers.GetDownloadManager(Value("serverId"));
                return new { applied = manager?.ApplyOrder(Keys("expected", 2000), Keys("order", 2000)) == true };
            case "spread.queue_batch":
                return servers.Spread?.RemoveQueuedRequests(Keys("requestIds",100).Distinct(), allowAbandoned:false) ?? throw new InvalidOperationException();
            case "upcoming.search":
                var query = Value("query").Trim();
                if (query.Length is < 1 or > 160) throw new ArgumentException();
                var tmdb = MetadataClients.Tmdb;
                var rows = tmdb.HasApiKey ? await tmdb.SearchMulti(query,ct) : [];
                return new { configured = tmdb.HasApiKey, items = rows.Where(r => r.Id > 0 && r.MediaType is "movie" or "tv")
                    .Take(30).Select(r => new { type = r.MediaType == "movie" ? "Movie" : "TvShow", tmdbId = r.Id, title = r.DisplayTitle,
                        year = r.YearParsed, r.PosterUrl, plot = r.Overview, releaseDate = r.DateStr,
                        rating = r.VoteAverage.ToString("F1", System.Globalization.CultureInfo.InvariantCulture) }).ToArray() };
            case "upcoming.details":
                return await MetadataClients.Tmdb.PhoneDetails(args.GetProperty("tmdbId").GetInt32(), Value("kind"), ct);
            case "upcoming.trending": return await MetadataClients.Tmdb.PhoneTrending(ct);
            case "upcoming.collection":
                return await MetadataClients.Tmdb.PhoneCollection(args.GetProperty("collectionId").GetInt32(),ct);
            case "plex.find_titles":
            case "plex.activity":
            case "plex.sessions":
            case "plex.control":
                var server = config.Plex.ServerUri;
                var token = CredentialStore.GetApiKey("plex");
                if (string.IsNullOrWhiteSpace(token) || string.IsNullOrWhiteSpace(server) || string.IsNullOrWhiteSpace(config.Plex.ServerMachineId))
                {
                    if (operation != "plex.control") return new { configured = false };
                    throw new InvalidOperationException();
                }
                using (var client = new PlexClient(config.Plex.ClientIdentifier, "GlDrive", "3", token))
                {
                    if (operation == "plex.find_titles") return await client.PhoneActivity(server,"search",ct,Value("query"));
                    if (operation == "plex.activity" && Value("view") == "search") throw new ArgumentException();
                    if (operation == "plex.activity") return await client.PhoneActivity(server,Value("view"),ct);
                    if (operation == "plex.sessions") return new { configured = true, items = await client.Streams(server, ct) };
                    await client.StreamCommand(server,Value("sessionId"),Value("mediaId"),Value("action"),ct);
                    return new { sent = true };
                }
            default: throw new KeyNotFoundException();
        }
    }
}
