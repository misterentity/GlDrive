using System.IO;
using FluentFTP;
using GlDrive.Config;
using GlDrive.Downloads;
using GlDrive.Ftp;
using GlDrive.Tls;
using Serilog;

namespace GlDrive.Spread;

public enum SpreadJobState { Running, Paused, Completed, Failed, Stopped, Waiting }

public class SiteProgress
{
    public string ServerId { get; set; } = "";
    public string ServerName { get; set; } = "";
    public int FilesOwned { get; set; }
    public int FilesTotal { get; set; }
    public long BytesTransferred { get; set; }
    public int ActiveTransfers { get; set; }
    public double SpeedBps { get; set; }
    public bool IsComplete { get; set; }
    public bool IsSource { get; set; }
}

public partial class SpreadJob : IDisposable
{
    private readonly SpreadConfig _spreadConfig;
    private volatile Dictionary<string, FtpConnectionPool> _pools;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, ServerConfig> _serverConfigs;
    private readonly SpeedTracker _speedTracker;
    private readonly SkiplistEvaluator _skiplist;
    private readonly SectionBlacklistStore? _blacklist;
    private readonly CancellationTokenSource _cts = new();
    private readonly BackgroundReadLifetime _migrationReads;
    private readonly Lock _migrationLock = new();
    private Task? _sourceMigrationTask;
    private bool _migrationClosed;

    // Split locks by concern to reduce contention
    private readonly Lock _ownershipLock = new();   // _fileOwnership, _fileInfos, _expectedFileCount
    private readonly Lock _progressLock = new();    // _siteProgress, _activeTransfers
    private readonly Lock _failureLock = new();     // _failureCounts

    // File tracking (OrdinalIgnoreCase: FTP servers may return different casing)
    private readonly Dictionary<string, HashSet<string>> _fileOwnership = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, SpreadFileInfo> _fileInfos = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<(string fileName, string serverId), long> _observedFileSizes =
        new(new FileDstTupleComparer());
    private readonly Dictionary<string, SkiplistAction> _fileActions = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> _serverFileCount = new(); // per-server owned file count
    private readonly Dictionary<string, SiteProgress> _siteProgress = new();
    private int _expectedFileCount;
    private readonly Dictionary<string, (string serverId, string path)> _pendingSfvs = new(StringComparer.OrdinalIgnoreCase);
    // SFVs already counted into _expectedFileCount, keyed by RELEASE-RELATIVE path
    // (file.Name), NOT the full site path: the same SFV exists at a different full
    // path on every site, and keying by full path counted it once per site after we
    // FXPed it to a dest — doubling the expected total ((17+1)*2=36 for a 20-file
    // release on 2026-06-08), which blocked completion and made cleanup SITE WIPE a
    // zipscript-complete dir. Distinct SFVs (CD1/x.sfv vs CD2/y.sfv) still sum.
    // Guarded by _ownershipLock.
    private readonly HashSet<string> _parsedSfvs = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _expectedFiles = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, HashSet<string>> _sfvInventory = new(StringComparer.OrdinalIgnoreCase);
    // Foreign files already reported, so a site that keeps listing one logs it once.
    private readonly HashSet<string> _foreignFilesLogged = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DateTime> _sfvParsedAt = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, long> _sfvSizes = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _parsingSfvs = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DateTime> _poolRetryAt = new(StringComparer.Ordinal);
    private readonly HashSet<string> _trustParkingLogged = new(StringComparer.Ordinal);
    public string? WaitReason { get; private set; }
    internal string[] CompleteSitesBeforeReconnect { get; private set; } = [];
    internal bool WaitingForIncompleteRelease { get; private set; }
    internal bool WaitingForFirstFile { get; private set; }
    private int _sourceProbeRetries;
    private Task? _sfvParseTask;

    // True once ANY source listing has completed (even with 0 files). While false,
    // the engine cannot distinguish "release has no files" from "every source scan
    // failed (pool starvation)" — 29 of 35 races died as no-activity on 2026-06-08
    // with exclusively FAILED source scans, one of them 12s before its first
    // successful listing would have found 22 files.
    private volatile bool _sourceScanSucceeded;

    // Dests whose release dir is CONFIRMED to exist (a scan saw at least one
    // entry in it). Lifts the MKD-denial gate for fill-only dests: a site that
    // may not CREATE the dir can still FILL it once another racer creates it
    // (EnsureDirectoryExists short-circuits on CWD, no MKD sent). Guarded by
    // _ownershipLock.
    private readonly HashSet<string> _destDirConfirmed = new(StringComparer.Ordinal);

    // Permanent MKD denials this job, per (dest, denied base path). Bounds the
    // _destDirConfirmed override above: a confirmation is evidence the dir existed
    // at scan time, not a standing exemption from the denial gate. Without this
    // counter a stale confirmation re-admitted the same dest forever (2026-07-27:
    // 278 MKD 550s on one release in 29 minutes). Guarded by _ownershipLock.
    private readonly Dictionary<(string DstId, string BasePath), int> _destMkdDenials = new();

    // GlDrive's OWN successful (non-dupe) deliveries per dest. Compared against
    // the scan-derived owned count in cleanup: owned > delivered means files we
    // did NOT send are present (other racers / dupe-skips), i.e. the dir is part
    // of a shared race and must not be wiped. Guarded by _ownershipLock.
    private readonly Dictionary<string, int> _destDelivered = new();

    // Last skip breakdown from a zero-candidate FindBestTransfer pass — surfaced
    // in the no-activity failure message so race history explains WHY nothing
    // moved (a section-blacklist regression zero-dispatched every race for hours
    // on 2026-06-10 with no log trace at INF level).
    private volatile string? _lastSkipSummary;
    // Destination-rule evaluations in the most recent FindBestTransfer pass. 0 means
    // every candidate died at a source-side check (pool cooldown / credit denial), so
    // that pass says NOTHING about whether the destinations are viable. The fail-fast
    // must not convert such a pass into a terminal "all destinations denied" verdict:
    // a pool cooldown is a 20s self-clearing backoff, not a property of the dest.
    // (2026-07-31: races died with "All destinations denied — mkdir filter" while the
    // attached skip summary read backoff/dirscript=0 cooldown=11 — the contradiction
    // that made this misdiagnosis visible.)
    private volatile int _lastPassDestsEvaluated = 1;
    // Written and consumed by the scheduling loop, reset on every selection pass.
    private bool _recheckTransferBeforeParking;
    private DateTime _lastSkipLogAt;

    // Dests admitted as fill-only (MKD denied; can only receive into a dir some
    // other racer creates). While their dir is UNCONFIRMED they must not count
    // as pending/missing work: on 2026-06-11 every completed sited race sat
    // idle waiting on fill-only SITEC, ran pointless recovery sweeps for its
    // "missing" files, and recorded itself partial. Guarded by _ownershipLock.
    private readonly HashSet<string> _fillOnlyDests = new(StringComparer.Ordinal);

    // Caller must hold _ownershipLock.
    private bool IsUnopenedFillOnlyNoLock(string id)
        => _fillOnlyDests.Contains(id) && !_destDirConfirmed.Contains(id);

    // Per-destination zipscript signals captured on each scan (see CompletionDetector).
    // _destSawMarker[id] = a completion marker was visible in id's release dir this scan.
    // _destHasMissingStub[id] = a -MISSING- stub was visible this scan.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> _destSawMarker = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> _destHasMissingStub = new();

    // Transfer tracking (file name component uses OrdinalIgnoreCase)
    private readonly Dictionary<(string file, string src, string dst), int> _failureCounts =
        new(new FileRouteTupleComparer());
    private readonly Dictionary<string, ActiveTransferInfo> _activeTransfers = new();
    private readonly HashSet<(string fileName, string dstId)> _inFlightFiles =
        new(new FileDstTupleComparer());
    private readonly RaceDeliveryLimit _confirmedSends = new();
    // Ownership epoch (under _ownershipLock): bumped on every confirmed transfer and
    // captured when a LIST starts, so a listing applied after a completion it could
    // not have seen doesn't revoke that completion (see FileOwnershipReconciler.Prune).
    private long _ownershipEpoch;
    private readonly Dictionary<(string fileName, string dstId), long> _transferConfirmedEpoch =
        new(new FileDstTupleComparer());
    // Files a destination's dupe checker refused, credited as owned. The copy it holds may be
    // another racer's short/partial upload, so a listing's size mismatch must not revoke the
    // credit (that re-sent the file into the same dupe every pass). Excluded as a source
    // until a fresh full-size listing verifies it. Ends on that verification or when the
    // site stops listing the file — then the dupe no longer stands.
    private readonly HashSet<(string fileName, string dstId)> _dupeHeld =
        new(new FileDstTupleComparer());
    private readonly Dictionary<(string fileName, string dstId), DateTime> _uploadRetryAt =
        new(new FileDstTupleComparer());
    private static readonly TimeSpan UploadRecheckDelay = TimeSpan.FromSeconds(30);
    private readonly Dictionary<(string src, string dst), (int Count, DateTime RetryAt)> _completionBackoff = new();
    // Latest confirmed delivery per destination, and the epoch the latest applied listing
    // of each site started at. A listing that started before a delivery cannot have seen
    // it, nor the zipscript stub/progress marker that delivery cleared.
    private readonly Dictionary<string, long> _deliveryEpoch = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _appliedListingEpoch = new(StringComparer.Ordinal);
    private DateTime _lastDeliveryAt = DateTime.MinValue;
    internal static readonly TimeSpan ParkEvidenceWait = TimeSpan.FromSeconds(30);

    // Directory cleanup: track created dirs and successful transfers per destination
    private readonly HashSet<string> _dirsCreated = new(); // serverId values that got MKD
    private readonly HashSet<string> _serversWithSuccessfulTransfer = new();

    // Per-destination failure backoff. When MKD or FXP fails to a dest, the dest
    // is parked in _destRetryAt until the backoff expires; FindBestTransfer skips
    // it until then. Successful transfer to that dest clears the failure count
    // and retry window. Backoff schedule is exponential so a momentarily-broken
    // dest (lost TLS, one-off 550) heals fast, but a persistently-broken dest
    // (wrong section path, path-filter) is eventually dropped for the race.
    // Replaces the old permanent-blacklist model which chain-mode combined with
    // meant a single early MKD fail killed the dest for the whole race.
    private static readonly TimeSpan[] BackoffLadder =
    [
        TimeSpan.FromSeconds(3),
        TimeSpan.FromSeconds(10),
        TimeSpan.FromSeconds(30),
        TimeSpan.FromMinutes(2),
    ];
    // A retry time of DateTime.MaxValue means "dropped for this race" — exceeded
    // the ladder. Checked in FindBestTransfer + the all-dests-broken fail-fast.
    private readonly Dictionary<string, int> _destFailureCount = new();

    private readonly Dictionary<string, DateTime> _destRetryAt = new();

    // Issue #6: per-dest set of base paths denied by glftpd's dirscript ("553
    // MKD Denied by dirscript"). dirscript runs at MKD time and applies a
    // per-section path filter; if it has denied a path once for this dest, it
    // will deny it every time, so re-attempting the MKD just spams the log
    // (~26 MKD-denied warnings/day in production). Per-job scope only — when
    // the SpreadJob disposes, the set vanishes. All access is guarded by
    // _ownershipLock (the main FindBestTransfer scan loop already holds it).
    private readonly Dictionary<string, HashSet<string>> _destDirscriptDenied =
        new(StringComparer.Ordinal);

    // PRD R2: server IDs we've already logged the auto-download-only flag for,
    // so the "auto-flagged download-only" line prints once per server per race.
    private readonly HashSet<string> _autoDownloadOnlyLogged = new(StringComparer.Ordinal);

    // Sources that returned "Insufficient credits" on RETR. A leeched-out source
    // can't be downloaded FROM, and credits don't replenish mid-race, so once a
    // source 550s for credits we stop selecting it as a transfer source for the
    // rest of this race instead of laddering the blameless destination toward a
    // drop. Per-job scope; NOT persisted (credits return across days, unlike a
    // permission denial). Guarded by _ownershipLock.
    private readonly HashSet<string> _sourceCreditDenied = new(StringComparer.Ordinal);

    // Sources confirmed to have LOST the release mid-race (moved/archived/deleted).
    // Purged from _fileOwnership and never reselected. Guarded by _ownershipLock.
    private readonly HashSet<string> _sourceMigratedAway = new(StringComparer.Ordinal);
    // A source whose release path is currently being re-probed after a 550 or an
    // unexpectedly empty listing. Dispatch must pause for this source until the
    // relocation decision finishes; otherwise the scheduler keeps launching RETRs
    // against the stale /incoming path and can exhaust both endpoint pools before
    // the /recent probe completes. Guarded by _ownershipLock.
    private readonly HashSet<string> _sourceMigrationPending = new(StringComparer.Ordinal);
    // Single-flight guard for the failover search (0/1 via Interlocked).
    private int _failoverInFlight;
    // The live source set (mirrors RunAsync's local sourceServers + failover additions).
    // Read under _ownershipLock. Used to exclude sources from dest-completion eval.
    private readonly HashSet<string> _sourceServersField = new(StringComparer.Ordinal);
    private string? _primarySourceServerId;
    // Extra source paths discovered by failover (serverId -> release path). Scanned by
    // ScanSites IN ADDITION to sitePaths. ConcurrentDictionary so failover can add from
    // any thread without racing the background scan's enumeration. Never mutate sitePaths.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _extraSourcePaths = new();
    // Snapshot of sitePaths set once at RunAsync start, for read-only access from the
    // failover task (sitePaths itself is never mutated, so reads are safe).
    private Dictionary<string, string>? _sitePathsRef;

    // Set to true when the race terminates due to a skiplist/blacklist denial.
    // Used by EmitRaceOutcome to emit "blacklisted" instead of "aborted".
    private bool _blacklisted = false;

    // section→folder learning: captures the SectionMapper.Resolution that picked
    // each destination's path (null when the fuzzy/substring fallback was used).
    // Lets EmitRaceOutcome attribute the chosen RemoteSection + TriggerRegex so
    // the nightly agent can tell which learned mapping actually routed the race.
    // Keyed by destination serverId. Written only on the single RunAsync setup
    // thread (Phase 2), read in EmitRaceOutcome — no concurrent mutation.
    private readonly Dictionary<string, (string remoteSection, string path, string? triggerRegex)> _resolvedDestRoutes =
        new(StringComparer.Ordinal);

    // Skiplist evaluation trace (captured in Phase 0 for history popup)
    public List<SkiplistTraceEntry>? SkiplistTrace { get; private set; }
    public string SkiplistResult { get; private set; } = "Allowed";

    // Scan debouncing
    private DateTime _lastScanTime = DateTime.MinValue;
    private Task? _backgroundScan;
    // Stops background reads from borrowing once RunAsync exits. See BackgroundReadLifetime.
    private BackgroundReadLifetime? _backgroundReads;

    // Source re-LIST throttle. The SOURCE's file set is static once discovered (it HAS
    // the release), but re-LISTing it on the fast 2s dest cadence borrows a source login
    // the FXP transfers need — on a tight BNC (siteb cap=4) the scan-vs-transfer
    // collision drives "login cap reached" -> 90s cooldown -> remaining files can't be
    // pulled and the race ends PARTIAL (543 login-cap hits / 66 cooldowns in 11h,
    // 2026-06-26). Once a source has scanned successfully, re-LIST it only this often.
    private DateTime _lastSourceScanTime = DateTime.MinValue;
    private const double SourceRescanIntervalSeconds = 20.0;
    private volatile bool _forceScan;
    private volatile bool _isNuked;
    // Consecutive completion-sweep cycles that delivered NOTHING new. Reset to 0 whenever
    // a sweep sees the missing-file count drop, so a slowly-progressing race (source
    // throttled by its login cap) keeps re-queuing + refreshing until it finishes rather
    // than declaring partial after a fixed couple of retries. Bounded by MaxNoProgressSweeps
    // and the overall hard ceiling.
    private volatile int _completionRetries;
    private int _lastInitialScanSweep;
    private int _lastSweepMissing = -1;
    private const int MaxNoProgressSweeps = 6;

    // Per-destination completion lifecycle (see CompletionDetector). Keyed by dest
    // serverId. _destAllFilesAt stamps when a dest first held the full file set, so
    // the await timer can expire it. Both written under _ownershipLock during the
    // post-scan reconcile and read in the RunAsync completion gate.
    private readonly Dictionary<string, DestState> _destStates = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTime> _destAllFilesAt = new(StringComparer.Ordinal);

    // Cooperative pause state. _pausedFlag is checked at the top of every
    // RunAsync tick — when set, the loop awaits _pauseSignal instead of
    // dispatching new transfers. In-flight transfers are NOT aborted; they
    // finish naturally. Resume clears the flag and sets the signal so the
    // waiting loop wakes up. _pauseSignal is initially set (not paused).
    private volatile bool _pausedFlag;
    private readonly System.Threading.ManualResetEventSlim _pauseSignal = new(true);

    // Pre-computed affil checks (computed once per job)

    public string Id { get; } = Guid.NewGuid().ToString("N")[..8];
    public string ReleaseName { get; }
    public string Section { get; }
    public SpreadMode Mode { get; }
    public SpreadJobState State { get; private set; } = SpreadJobState.Running;
    public DateTime StartedAt { get; } = DateTime.UtcNow;
    // Readers may keep enumerating while recovery adds a participant. Snapshot
    // the dictionary structure; existing progress objects retain their identity.
    public IReadOnlyDictionary<string, SiteProgress> Sites
    {
        get { lock (_progressLock) return new Dictionary<string, SiteProgress>(_siteProgress); }
    }

    private string[] SnapshotSiteIds()
    {
        lock (_progressLock) return _siteProgress.Keys.ToArray();
    }

    /// <summary>
    /// Wired by SpreadManager so each transfer respects the global per-server
    /// concurrency gate. Acquires src+dst slots before STOR/RETR; the returned
    /// disposable is released in ExecuteTransfer's finally block. Null when
    /// no global gating is configured (legacy callers / unit tests).
    /// </summary>
    public Func<string, string, CancellationToken, Task<IAsyncDisposable>>? AcquireTransferGates { get; set; }

    // True when this race was triggered by an auto-race (announce listener
    // or notification poll) rather than a manual New Race click. The
    // constructor flags it via the optional knownSourceServerId param —
    // auto-race always provides a source hint; manual races don't.
    public bool IsAutoRace => _knownSourceServerId != null;

    // Pred heuristic: scene "predder" sections live under /pre/ or contain
    // the "pre" segment, and the release name often has PRED tag noise.
    // Surface for the UI card chip without committing to a strict format.
    public bool IsPred =>
        Section.Contains("/pre/", StringComparison.OrdinalIgnoreCase) ||
        Section.StartsWith("/pre", StringComparison.OrdinalIgnoreCase) ||
        ReleaseName.Contains("-PRE-", StringComparison.OrdinalIgnoreCase) ||
        ReleaseName.EndsWith("-PRE", StringComparison.OrdinalIgnoreCase);

    // Race score 0-65535 derived from best destination's transfer progress.
    // Matches the design's scoreboard style (p3.png shows scores like
    // 65,536 / 58,430 / 42,160 / 38,211 per active race). The "best dest"
    // is the destination with the most files owned so far; that ratio
    // scaled to 0-65535 makes a stable, monotonically increasing number
    // for the duration of the race.
    public int Score
    {
        get
        {
            lock (_progressLock)
            {
                var sites = _siteProgress.Values;
                if (sites.Count == 0) return 0;
                int maxTotal = 0;
                int maxDestOwned = 0;
                foreach (var s in sites)
                {
                    if (s.FilesTotal > maxTotal) maxTotal = s.FilesTotal;
                    if (!s.IsSource && s.FilesOwned > maxDestOwned) maxDestOwned = s.FilesOwned;
                }
                if (maxTotal == 0) return 0;
                return (int)Math.Min(65535L, (long)maxDestOwned * 65535L / maxTotal);
            }
        }
    }
    public IReadOnlyList<ActiveTransferInfo> ActiveTransferList
    {
        get { lock (_progressLock) return _activeTransfers.Values.ToList(); }
    }

    /// <summary>
    /// Registers an in-flight transfer; disposing (idempotent) removes it. Holding the
    /// entry in a scope makes it impossible for an exception path to leak it.
    /// </summary>
    internal IDisposable TrackActiveTransfer(string key, ActiveTransferInfo info)
    {
        lock (_progressLock) _activeTransfers[key] = info;
        var released = 0;
        return new ActionDisposable(() =>
        {
            if (Interlocked.Exchange(ref released, 1) != 0) return;
            lock (_progressLock)
            {
                // Only remove OUR entry — a retry of the same key may have re-registered.
                if (_activeTransfers.TryGetValue(key, out var current) && ReferenceEquals(current, info))
                    _activeTransfers.Remove(key);
            }
        });
    }

    private sealed class ActionDisposable(Action onDispose) : IDisposable
    {
        public void Dispose() => onDispose();
    }

    public event Action<SpreadJob>? ProgressChanged;
    public event Action<SpreadJob>? Completed;
    public event Action<SpreadJob, string>? Error;

    private readonly string? _knownSourceServerId;
    private readonly string? _knownSourcePath;

    /// <summary>
    /// Request fills: serverId → the exact release directory to fill on that site.
    /// Such a site is a destination only, outside its section map and section rules.
    /// </summary>
    public IReadOnlyDictionary<string, string>? DestinationPaths { get; set; }
    private bool HasDestinationOverride(string serverId) => DestinationPaths?.ContainsKey(serverId) == true;
    private bool IsRequestFill => DestinationPaths is { Count: > 0 };

    // The site creates REQUEST-<release> when the request is made and renames or
    // removes it when it is filled. Never recreate it: only fill one that exists.
    private async Task<bool> RequestDirectoryExistsAsync(string serverId, string requestPath, CancellationToken ct)
    {
        var parent = requestPath[..requestPath.TrimEnd('/').LastIndexOf('/')];
        if (parent.Length == 0 || !_pools.TryGetValue(serverId, out var pool) || pool.IsDisposed) return false;
        try
        {
            await using var conn = await pool.BorrowFor(FtpBorrowPurpose.Race, ct);
            return await conn.Client.DirectoryExists(parent, ct);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            Log.Debug(ex, "Spread: request directory check failed for {Path}", parent);
            return false;
        }
    }
    private readonly Dictionary<string, FtpConnectionPool> _mainPools;

    public SpreadJob(string section, string releaseName, SpreadMode mode,
        SpreadConfig spreadConfig,
        Dictionary<string, FtpConnectionPool> pools,
        Dictionary<string, FtpConnectionPool> mainPools,
        Dictionary<string, ServerConfig> serverConfigs,
        SpeedTracker speedTracker, SkiplistEvaluator skiplist,
        SectionBlacklistStore? blacklist = null,
        string? knownSourceServerId = null, string? knownSourcePath = null)
    {
        Section = section;
        ReleaseName = releaseName;
        Mode = mode;
        _spreadConfig = spreadConfig;
        _pools = pools;
        _serverConfigs = new System.Collections.Concurrent.ConcurrentDictionary<string, ServerConfig>(serverConfigs);
        _speedTracker = speedTracker;
        _skiplist = skiplist;
        _blacklist = blacklist;
        _knownSourceServerId = knownSourceServerId;
        _knownSourcePath = knownSourcePath;
        _mainPools = mainPools;
        _migrationReads = new BackgroundReadLifetime(_cts.Token);

        foreach (var (serverId, pool) in pools)
        {
            var config = serverConfigs[serverId];
            _siteProgress[serverId] = new SiteProgress
            {
                ServerId = serverId,
                ServerName = config.Name
            };

        }
    }

    /// <summary>
    /// Publish a refreshed pool snapshot after reinitialization or live recovery.
    /// A previously unavailable participant may now have a pool for the first time;
    /// its slot/progress entry must exist before dispatch can see that pool.
    /// </summary>
    public void UpdatePools(Dictionary<string, FtpConnectionPool> pools)
    {
        // Validate the whole snapshot before changing either registry. Source
        // discovery must register a new participant's config before its pool.
        foreach (var serverId in pools.Keys)
            if (!_serverConfigs.ContainsKey(serverId))
                throw new ArgumentException($"No participant configuration for pool '{serverId}'", nameof(pools));

        lock (_progressLock)
        {
            foreach (var serverId in pools.Keys)
                if (!_siteProgress.ContainsKey(serverId))
                    _siteProgress[serverId] = new SiteProgress
                    {
                        ServerId = serverId,
                        ServerName = _serverConfigs[serverId].Name
                    };

            // Keep existing objects (including active slots) across removal and
            // replacement: in-flight transfers still release their original claims.
            _pools = pools;
        }
    }

    /// <summary>
    /// Resolves a spread pool from the live SpreadManager registry.
    /// Set by SpreadManager so the completion sweep reinits through _spreadPools
    /// (the authoritative registry) rather than the job's stale _pools snapshot.
    /// </summary>
    public Func<string, FtpConnectionPool?>? LivePoolResolver { get; set; }

    public Func<string, FtpConnectionPool?>? LiveMainPoolResolver { get; set; }

    // A live registry returning null means unmounted/reconnecting. Never fall back
    // to the retired snapshot in that case; snapshots support standalone jobs only.
    internal FtpConnectionPool? ResolveSpreadPool(string serverId)
    {
        var pool = LivePoolResolver != null ? LivePoolResolver(serverId) : _pools.GetValueOrDefault(serverId);
        return pool is { IsDisposed: false } ? pool : null;
    }

    internal FtpConnectionPool? ResolveMainPool(string serverId)
    {
        var pool = LiveMainPoolResolver != null ? LiveMainPoolResolver(serverId) : _mainPools.GetValueOrDefault(serverId);
        return pool is { IsDisposed: false } ? pool : null;
    }

    private void RefreshLivePools()
    {
        if (LivePoolResolver == null) return;
        var fresh = new Dictionary<string, FtpConnectionPool>();
        foreach (var id in _serverConfigs.Keys)
            if (ResolveSpreadPool(id) is { } pool) fresh[id] = pool;
        UpdatePools(fresh);
    }

    private bool IsReceivingSite(string serverId) =>
        (!IsRequestFill || HasDestinationOverride(serverId))
        && _serverConfigs.TryGetValue(serverId, out var config)
        && !config.SpreadSite.DownloadOnly && !LiveSpreadPolicy.IsAffiliated(config, ReleaseName);

    // Caller holds _ownershipLock. A source can also receive missing files, so
    // its display role must not exclude it from delivery/outcome accounting.
    private IEnumerable<string> ParticipatingReceiversNoLock() =>
        (_sitePathsRef?.Keys ?? (IEnumerable<string>)SnapshotSiteIds())
        .Where(id => IsReceivingSite(id) && !IsUnopenedFillOnlyNoLock(id));

    internal (int FilesTotal, int FilesDelivered, bool CleanComplete) DeliveryOutcome()
    {
        lock (_ownershipLock)
        {
            var total = ExpectedTotalNoLock();
            var receivers = ParticipatingReceiversNoLock().ToList();
            var delivered = receivers.Count > 0 ? receivers.Max(id => _serverFileCount.GetValueOrDefault(id)) : 0;
            var clean = State == SpreadJobState.Completed && total > 0 && receivers.Count > 0
                && receivers.All(id => _serverFileCount.GetValueOrDefault(id) >= total
                    && HasExpectedFilesNoLock(id) && !_destHasMissingStub.GetValueOrDefault(id)
                    && (!_spreadConfig.WaitForDestinationComplete
                        || _destStates.GetValueOrDefault(id) == DestState.Complete));
            return (total, delivered, clean);
        }
    }

    /// <summary>Set by SpreadManager: search connected sites (excluding given ids) for
    /// an alternate source of this release. Returns (serverId, path, category) or null.</summary>
    public Func<string, IReadOnlyCollection<string>, CancellationToken, CancellationToken, Task<(string serverId, string path, string category)?>>? SourceSearch { get; set; }

    /// <summary>Set by SpreadManager: resolve a server's config from the live registry.
    /// Needed when an alternate source (not an original participant) is spliced in —
    /// _serverConfigs only holds the original race participants. Returns null if unknown.</summary>
    public Func<string, ServerConfig?>? ServerConfigResolver { get; set; }

    public async Task RunAsync()
    {
        var ct = _cts.Token;
        var sitePaths = new Dictionary<string, string>();
        using var lifetimeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var lifetime = _cleanupOnly ? Task.CompletedTask : WatchLifetime(lifetimeCts.Token);

        try
        {
            if (_pools.Keys.Any(KnownNuked))
            {
                Stop();
                return;
            }
            if (_cleanupOnly)
            {
                await CleanupOwnedPartialAsync();
                State = SpreadJobState.Stopped;
                return;
            }
            // Phase 0: Check release name against directory-level skiplist rules
            // This prevents spreading releases that match deny patterns like *GERMAN*, *CADCAM*, etc.
            // Capture the full evaluation trace for the history detail popup.
            var allTrace = new List<SkiplistTraceEntry>();
            var parsed = SceneNameParser.Parse(ReleaseName);
            foreach (var (serverId, config) in _serverConfigs)
            {
                // A request names the exact release the site asked for. Skiplists say
                // what may be raced INTO a section; they govern neither the requests
                // directory nor the site the release is merely read from.
                if (IsRequestFill) break;
                var siteRules = config.SpreadSite.Skiplist;
                var globalRules = _spreadConfig.GlobalSkiplist;
                var (action, trace) = _skiplist.EvaluateWithTrace(ReleaseName, true, false,
                    Section, siteRules, globalRules, parsed);
                foreach (var t in trace)
                    t.Source = $"{config.Name}/{t.Source}";
                allTrace.AddRange(trace);
                if (action == SkiplistAction.Deny)
                {
                    SkiplistTrace = allTrace;
                    var matchedRule = trace.FirstOrDefault(t => t.IsMatch);
                    SkiplistResult = $"Denied by: {matchedRule?.Pattern} (on {config.Name})";
                    _blacklisted = true;
                    SetFailed($"Release denied by skiplist on {config.Name}: {ReleaseName}");
                    return;
                }
            }
            SkiplistTrace = allTrace;
            SkiplistResult = "Allowed";

            // Phase 1: Discover which servers already have the release
            var sourceServers = new HashSet<string>();

            // An owned partial is still a destination on a resumed attempt. Merely
            // finding its directory must not promote it to the source role.
            foreach (var owned in CapturePartialState().Directories)
                if (RaceLifetimePolicy.SafeRoot(owned.RemotePath, ReleaseName)
                    && _serverConfigs.TryGetValue(owned.ServerId, out var ownedConfig)
                    && RaceLifetimePolicy.SameAccount(owned, ownedConfig.Connection))
                    sitePaths[owned.ServerId] = owned.RemotePath;

            // If we have a known source (from notification/search), use it directly
            if (!string.IsNullOrEmpty(_knownSourceServerId) && !string.IsNullOrEmpty(_knownSourcePath)
                && _pools.ContainsKey(_knownSourceServerId) && !sitePaths.ContainsKey(_knownSourceServerId)
                && !_spreadConfig.MergeRaceAnnounces
                && _serverConfigs.TryGetValue(_knownSourceServerId, out var knownConfig) && !knownConfig.SpreadSite.NeverSource)
            {
                sitePaths[_knownSourceServerId] = _knownSourcePath;
                sourceServers.Add(_knownSourceServerId);
                var srcName = _serverConfigs.TryGetValue(_knownSourceServerId, out var srcCfg) ? srcCfg.Name : _knownSourceServerId;
                Log.Information("Spread: known source {Server} at {Path}", srcName, _knownSourcePath);
            }

            // Probe outcome accounting. A bare catch used to make "the site said no"
            // and "we never got an answer" indistinguishable, so a borrow timeout was
            // reported as a missing release and parked for an hour (v3.10.46).
            var pathsAnsweredCleanly = 0;
            var pathsErrored = 0;
            bool sourceLoginHeld = false;
            var probedBases = new List<string>();

            // Probe remaining servers for the release
            foreach (var (serverId, config) in _serverConfigs)
            {
                if (sitePaths.ContainsKey(serverId)) continue; // Already known
                if (HasDestinationOverride(serverId)) continue; // Request destination, never a source
                // Probe all section paths AND the notification watch path. The same
                // list drives the mid-race relocation probe (FindRelocatedSourcePath),
                // so the two never disagree about where a site may hold a release.
                var hint = _spreadConfig.MergeRaceAnnounces ? _announcedSources.GetValueOrDefault(serverId) : null;
                if (_spreadConfig.MergeRaceAnnounces && hint == null && serverId == _knownSourceServerId)
                    hint = new RaceSourceHint(serverId, Section, _knownSourcePath);
                if (hint != null && !CanApplySourceHint(config, hint))
                {
                    RemoveSourceHint(serverId, hint);
                    continue;
                }
                var pathsToProbe = SourceHintCandidatePaths(config, hint, Section, ReleaseName);
                if (!_pools.TryGetValue(serverId, out var pool) || pool.IsDisposed)
                {
                    // A pool disappearing between admission and discovery leaves
                    // these candidates unanswered, not absent.
                    pathsErrored += pathsToProbe.Count;
                    Log.Debug("Spread: source discovery pool unavailable on {Server} for {Count} candidate paths",
                        config.Name, pathsToProbe.Count);
                    continue;
                }

                foreach (var probePath in pathsToProbe)
                {
                    try
                    {
                        await using var conn = await pool.BorrowFor(FtpBorrowPurpose.Race, ct);
                        var exists = await conn.Client.DirectoryExists(probePath, ct);
                        pathsAnsweredCleanly++;
                        probedBases.Add($"{config.Name}:{probePath}");
                        if (exists)
                        {
                            sitePaths[serverId] = probePath;
                            // NeverSource sites still get their path recorded (they can
                            // receive, and a dest needs its path) but are never counted as
                            // a source, so nothing is ever pulled off them.
                            if (config.SpreadSite.NeverSource)
                            {
                                Log.Information("Spread: {Server} HAS release at {Path} but is marked never-source " +
                                                "— usable as a destination only", config.Name, probePath);
                            }
                            else
                            {
                                sourceServers.Add(serverId);
                                Log.Information("Spread: {Server} HAS release at {Path}", config.Name, probePath);
                            }
                            break;
                        }
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (FtpLoginHeldException held)
                    {
                        // A login decision applies to the account, not the path.
                        // Continue with other sites, including usable alternate sources.
                        RememberScanAdmissionHold(serverId, held);
                        if (!config.SpreadSite.NeverSource) sourceLoginHeld = true;
                        pathsErrored++;
                        break;
                    }
                    catch (Exception ex)
                    {
                        // Not evidence of absence — record it so the verdict below can
                        // tell "site said no" from "we never asked", and so the reason
                        // is visible next time instead of vanishing into a bare catch.
                        pathsErrored++;
                        Log.Debug(ex, "Spread: probe failed on {Server} at {Base} for {Release}",
                            config.Name, probePath, ReleaseName);
                    }
                }
                if (hint != null) RemoveSourceHint(serverId, hint);
            }
            // An announce can introduce another participant while the ordinary
            // discovery loop awaits FTP. Verify those buffered candidates before
            // deciding there is no source; they are not in the initial config map.
            await ApplyPendingSourceHintsAsync(ct, sitePaths, sourceServers);
            // A request destination is exactly the requested directory and never a
            // source, whatever discovery or an announce hint said about that site.
            if (DestinationPaths is { Count: > 0 } requestPaths)
            {
                foreach (var (serverId, requestPath) in requestPaths)
                {
                    if (!_serverConfigs.TryGetValue(serverId, out var requester)) continue;
                    if (!await RequestDirectoryExistsAsync(serverId, requestPath, ct))
                    {
                        SetFailed($"Request directory is gone on {requester.Name}: {requestPath}");
                        return;
                    }
                    sitePaths[serverId] = requestPath;
                    sourceServers.Remove(serverId);
                    Log.Information("Spread: {Server} is REQUEST DESTINATION at {Path}", requester.Name, requestPath);
                }
            }
            // Failed or unavailable hinted sources remain buffered for recovery.
            // A clean negative elsewhere cannot turn that uncertainty into absence.
            pathsErrored += _announcedSources.Count;
            if (sourceServers.Count == 0)
            {
                if (sourceLoginHeld)
                {
                    lock (_ownershipLock)
                    {
                        ct.ThrowIfCancellationRequested();
                        WaitReason = "Waiting for source login admission";
                        State = SpreadJobState.Waiting;
                    }
                    Log.Information("Spread queued: {Reason}: {Release}", WaitReason, ReleaseName);
                    return;
                }
                var verdict = CandidatePredicates.ClassifySourceProbe(
                    sourceServers.Count, pathsAnsweredCleanly, pathsErrored);

                if (verdict == SourceProbeVerdict.Inconclusive)
                {
                    // A clean negative on a peer cannot rule out a release on
                    // an unavailable source. Preserve the short retry class.
                    var probed = pathsAnsweredCleanly + pathsErrored;
                    Log.Warning("Spread: source probe inconclusive for {Release} — " +
                        "{Answered} of {Probed} path probes answered, {Errored} failed",
                        ReleaseName, pathsAnsweredCleanly, probed, pathsErrored);
                    SetFailed($"Source probe inconclusive — {pathsAnsweredCleanly} of {probed} path probes " +
                        $"returned an answer ({pathsErrored} failed)");
                    return;
                }

                // Absent is a real verdict, but the old message named no path, so a
                // section whose configured dir is simply wrong (siteb /incoming/tv-hd,
                // 0 hits in 190 probes on 2026-08-03 while its siblings all resolved)
                // looked identical to a release that genuinely never landed. Name the
                // section and the bases we asked about so the config error is visible.
                Log.Warning("Spread: {Release} [{Section}] absent from all {Count} probed " +
                    "base path(s): {Bases}", ReleaseName, Section, probedBases.Count,
                    string.Join(", ", probedBases));
                StopReason = RaceStopReason.SourceGone;
                SetFailed("Release not found on any server — check release name and section paths");
                return;
            }

            // Phase 2: For servers that DON'T have the release, create the destination path
            // using the section mapping (spread TO them)
            var blacklistedDests = new List<(string Name, string Reason)>();
            var unmappedDests = new List<string>();
            var downloadOnlyDests = new List<string>();
            var fillOnlyDests = new List<string>();
            foreach (var (serverId, config) in _serverConfigs)
            {
                if (sitePaths.ContainsKey(serverId)) continue; // Already has it
                if (IsRequestFill && !HasDestinationOverride(serverId)) continue;
                if (config.SpreadSite.DownloadOnly)
                {
                    downloadOnlyDests.Add(config.Name);
                    continue;
                }

                // PRD R2 — self-healing auto-download-only. A server that has
                // permanently failed uploads across >=3 distinct sections almost
                // certainly can't receive uploads at all (leech-only BNC). Stop
                // discovering this section-by-section: treat it as download-only.
                // Cleared automatically when any upload succeeds (ClearBlacklistOnSuccess
                // removes the entry, dropping the distinct count back below 3).
                if (_blacklist != null && _blacklist.DistinctActiveSectionCount(serverId) >= 3)
                {
                    if (_autoDownloadOnlyLogged.Add(serverId))
                        Log.Information("Spread: {Server} auto-flagged download-only — permanent upload " +
                            "denials across {Count} sections; excluding as a destination until an upload succeeds",
                            config.Name, _blacklist.DistinctActiveSectionCount(serverId));
                    downloadOnlyDests.Add(config.Name);
                    continue;
                }

                // Skip sites that have permanently failed MKD for this section.
                // Without this check, every race re-discovers the 550 the hard
                // way (5 retries per file * N files), burning minutes per race.
                // EXCEPTION — fill-only: an MKD *path* denial ("Not allowed to
                // make directories here") means the account can't CREATE dirs,
                // not that it can't receive files. SITEC denied every MKD yet
                // accepted 51 files into a dir another racer had created
                // (2026-06-07). Keep such dests in the race; the per-job denial
                // set (pre-seeded below) prevents MKD spam and the dir-confirmed
                // gate in FindBestTransfer opens them once the dir appears.
                if (_blacklist != null && _blacklist.IsBlacklisted(serverId, Section))
                {
                    var entry = _blacklist.Get(serverId, Section);
                    var reason = entry?.Reason ?? "unknown";
                    if (MkdFailureClassifier.IsPermanentMkdPathDenial(reason))
                    {
                        // Path/rights denial (not dirscript-dupe — those never reach the
                        // blacklist). The dest can't CREATE the dir but CAN fill it. Surface
                        // it as an actionable misconfig so Dave can grep "FIX section path".
                        Log.Information("Spread: {Server} is FILL-ONLY for [{Section}] (MKD path/rights denied: {Reason}) — " +
                            "will receive once another racer creates the dir. To let {Server} CREATE dirs here, " +
                            "FIX section path / mkd rights for [{Section}] on this site.",
                            config.Name, Section, reason);
                        fillOnlyDests.Add(serverId);
                        // fall through to normal path resolution below
                    }
                    else
                    {
                        Log.Information("Spread: {Server} blacklisted for [{Section}] — {Reason} " +
                            "(first failed {When:u}, {Count} total). Skipping. " +
                            "Delete entry from section-blacklist.json or wait {Ttl} days from {Last:u} to auto-retry.",
                            config.Name, Section, reason,
                            entry?.FirstFailedAt ?? DateTime.UtcNow, entry?.FailureCount ?? 0,
                            (int)SectionBlacklistStore.EntryTtl.TotalDays,
                            entry?.LastFailedAt ?? DateTime.UtcNow);
                        blacklistedDests.Add((config.Name, reason));
                        continue;
                    }
                }

                // section→folder learning: consult the learned SectionMappings FIRST so
                // a trigger-matched mapping routes the destination — today these mappings
                // are inert because RunAsync never calls SectionMapper.Resolve. Strictly
                // additive: only short-circuits when Resolve returns a usable path; every
                // null path (no mapping / no trigger match / empty resolved path) falls
                // through to the original exact→fuzzy→substring chain unchanged.
                var resolution = SectionMapper.Resolve(config.SpreadSite, Section, ReleaseName);
                if (resolution is { } res)
                {
                    // Prefer the mapping's explicit Path; else look up the resolved
                    // RemoteSection key in Sections (case-insensitive) like the rest of
                    // the resolver does. Empty → fall through to the legacy matching.
                    var mappedBase = res.Mapping is { Path.Length: > 0 } m
                        ? m.Path
                        : config.SpreadSite.Sections
                            .FirstOrDefault(kvp => kvp.Key.Equals(res.RemoteSection, StringComparison.OrdinalIgnoreCase))
                            .Value;

                    if (!string.IsNullOrEmpty(mappedBase))
                    {
                        var sectionBase = mappedBase.TrimEnd('/');
                        var destPath = DatedBase(sectionBase) + "/" + ReleaseName;

                        sitePaths[serverId] = destPath;
                        // Capture the route so EmitRaceOutcome can attribute it; null
                        // triggerRegex when the mapping used the catch-all default.
                        var trig = res.Mapping?.TriggerRegex;
                        _resolvedDestRoutes[serverId] = (res.RemoteSection, destPath,
                            string.IsNullOrEmpty(trig) || trig == ".*" ? null : trig);
                        Log.Information("Spread: {Server} is DESTINATION via SectionMapping [{Irc} -> {Remote}] {Path}",
                            config.Name, Section, res.RemoteSection, destPath);
                        continue;
                    }
                }

                // Find the best section path on this server
                var sectionMatch = config.SpreadSite.Sections
                    .FirstOrDefault(kvp => kvp.Key.Equals(Section, StringComparison.OrdinalIgnoreCase));

                // If no exact match, try fuzzy
                if (string.IsNullOrEmpty(sectionMatch.Value))
                {
                    var normSection = Section.ToLowerInvariant().Replace("-", "").Replace("_", "");
                    sectionMatch = config.SpreadSite.Sections
                        .FirstOrDefault(kvp => kvp.Key.ToLowerInvariant().Replace("-", "").Replace("_", "") == normSection);
                }

                // Last resort: try substring match
                if (string.IsNullOrEmpty(sectionMatch.Value))
                {
                    var normSection = Section.ToLowerInvariant().Replace("-", "").Replace("_", "");
                    sectionMatch = config.SpreadSite.Sections
                        .FirstOrDefault(kvp =>
                        {
                            var normKey = kvp.Key.ToLowerInvariant().Replace("-", "").Replace("_", "");
                            return normKey.Contains(normSection) || normSection.Contains(normKey);
                        });
                }

                if (!string.IsNullOrEmpty(sectionMatch.Value))
                {
                    var sectionBase = sectionMatch.Value.TrimEnd('/');

                    // Route mp3/0day through today's dated subdir (/mp3/MMDD/); the
                    // CWD/MKD navigation creates it if missing. Other sections flat.
                    var destPath = DatedBase(sectionBase) + "/" + ReleaseName;

                    sitePaths[serverId] = destPath;
                    Log.Information("Spread: {Server} is DESTINATION at [{Section}] {Path}",
                        config.Name, sectionMatch.Key, destPath);
                }
                else
                {
                    // Promoted from Debug to Information — the user needs to see
                    // when a server is silently being excluded from a race
                    // because it has no section mapping for the announced
                    // category. Without this, mp3 races with only one
                    // destination (and no other visible reason) look like a bug.
                    Log.Information("Spread: {Server} has no matching section for [{Section}] — " +
                        "not participating in this race (add a '{Section}' entry to its section map)",
                        config.Name, Section);
                    unmappedDests.Add(config.Name);
                }
            }

            // A blacklisted site that ALSO holds the release short-circuits the dest
            // check above (`sitePaths.ContainsKey` → continue), and FindBestTransfer's
            // dest loop consults only _destDirscriptDenied — never the blacklist. So a
            // site kept in the race for its SOURCE role could still be picked to RECEIVE
            // files it lacks, and a genuine upload denial (STOR 553 "no upload rights")
            // would poison the connection and refresh the entry's TTL, making it
            // immortal. Block the dest role explicitly for exactly those sites: the same
            // role separation this release is about, applied to the one path where being
            // a source used to smuggle a site past its own destination ban.
            if (_blacklist != null)
            {
                lock (_ownershipLock)
                {
                    foreach (var (serverId, _) in _serverConfigs)
                    {
                        if (!sitePaths.TryGetValue(serverId, out var heldPath)) continue;
                        if (!_blacklist.IsBlacklisted(serverId, Section)) continue;
                        var reason = _blacklist.Get(serverId, Section)?.Reason ?? "";
                        // Fill-only (MKD path/rights) dests are handled below and MAY
                        // still receive once a peer creates the dir — don't block those.
                        if (MkdFailureClassifier.IsPermanentMkdPathDenial(reason)) continue;
                        if (!_destDirscriptDenied.TryGetValue(serverId, out var set))
                            _destDirscriptDenied[serverId] = set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        set.Add(heldPath);
                    }
                }
            }

            // Pre-seed the per-job MKD-denial set for fill-only dests so the race
            // never attempts the doomed MKD; the dir-confirmed gate in
            // FindBestTransfer admits candidates once a scan sees the dir exist.
            if (fillOnlyDests.Count > 0)
            {
                lock (_ownershipLock)
                {
                    foreach (var id in fillOnlyDests)
                    {
                        if (!sitePaths.TryGetValue(id, out var p)) continue;
                        _fillOnlyDests.Add(id);
                        if (!_destDirscriptDenied.TryGetValue(id, out var set))
                            _destDirscriptDenied[id] = set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        set.Add(p);
                    }
                }

                // A race whose EVERY destination is fill-only can't move a single
                // byte until some other racer creates the dirs — running it just
                // burns a race slot, 1-3 min of scans, and a junk history entry
                // (190 such races in 7h on 2026-06-11, all SITEC-only music). Fail
                // fast; the dead-race TTL stops announce re-fires.
                var realDests = sitePaths.Keys
                    .Where(id => !sourceServers.Contains(id)
                              && !_serverConfigs[id].SpreadSite.DownloadOnly)
                    .ToList();
                if (realDests.Count > 0 && realDests.All(id => fillOnlyDests.Contains(id)))
                {
                    SetFailed("All destinations are fill-only (MKD denied) — no site can create the release dir");
                    return;
                }
            }

            if (sitePaths.Count < 2)
            {
                // Discovery can find the release on the sole receiving site while
                // every peer is download-only. This is the same no-op as finding it
                // on every candidate below, not a broken destination configuration.
                // Use discovery evidence, not the announce hint, and do not turn
                // blacklisted, unmapped or never-source destinations into successes.
                if (AllReceivingSitesAlreadyPresent(sourceServers, _serverConfigs))
                {
                    SetFailed("release already present on all receiving sites — remaining peers are download-only");
                    return;
                }

                // Build a specific diagnosis instead of pretending no section
                // exists — when most candidate dests are blacklisted from
                // earlier MKD failures (e.g. wrong section path → 550) the
                // user has no way to see that without this hint.
                var parts = new List<string>();
                if (blacklistedDests.Count > 0)
                    parts.Add($"{blacklistedDests.Count} blacklisted ({string.Join(", ", blacklistedDests.Select(b => $"{b.Name}: {b.Reason}"))})");
                if (unmappedDests.Count > 0)
                    parts.Add($"{unmappedDests.Count} unmapped ({string.Join(", ", unmappedDests)})");
                if (downloadOnlyDests.Count > 0)
                    parts.Add($"{downloadOnlyDests.Count} download-only ({string.Join(", ", downloadOnlyDests)})");
                var diagnosis = parts.Count > 0 ? " — " + string.Join("; ", parts) : "";
                SetFailed($"Need 2+ servers — found release on {sourceServers.Count}, no eligible destination for [{Section}]{diagnosis}");
                return;
            }

            // Directory presence only identifies a possible source. A resumed race
            // can have the directory on every site with different volumes missing.
            // Those sites must still be scanned and filled as receiving participants.
            var viableDestinations = sitePaths.Keys
                .Where(IsReceivingSite)
                .ToList();

            if (viableDestinations.Count == 0)
            {
                // Build a truthful diagnosis. viableDestinations is empty for one of
                // three reasons that the old "all targets are affil-blocked ()"
                // message conflated — most commonly the release already exists on
                // every candidate site (all sources), which printed empty parens
                // because the affil list only contains NON-source servers.
                var nonSource = sitePaths.Keys
                    .Where(id => !sourceServers.Contains(id))
                    .ToList();
                string reason;
                if (nonSource.Count == 0)
                {
                    reason = $"release already present on all {sourceServers.Count} candidate site(s) — " +
                             "no new destination to spread to";
                }
                else
                {
                    var downOnly = nonSource
                        .Where(id => _serverConfigs[id].SpreadSite.DownloadOnly)
                        .Select(id => _serverConfigs[id].Name)
                        .ToList();
                    var affilBlocked = nonSource
                        .Where(id => LiveSpreadPolicy.IsAffiliated(_serverConfigs[id], ReleaseName))
                        .Select(id => _serverConfigs[id].Name)
                        .ToList();
                    var parts = new List<string>();
                    if (downOnly.Count > 0) parts.Add($"download-only ({string.Join(", ", downOnly)})");
                    if (affilBlocked.Count > 0) parts.Add($"affil-blocked ({string.Join(", ", affilBlocked)})");
                    reason = parts.Count > 0
                        ? "all destinations excluded — " + string.Join("; ", parts)
                        : "all destinations excluded (no reason recorded)";
                }
                SetFailed($"No viable destinations for [{Section}] {ReleaseName} — {reason}");
                return;
            }

            Log.Information("Spread starting: {Release} [{Section}] — {Sources} source(s), {Total} total servers",
                ReleaseName, Section, sourceServers.Count, sitePaths.Count);

            lock (_ownershipLock)
            {
                _sourceServersField.Clear();
                foreach (var s in sourceServers) _sourceServersField.Add(s);
                _primarySourceServerId = sourceServers.Contains(_knownSourceServerId ?? "")
                    ? _knownSourceServerId : sourceServers.FirstOrDefault();
            }
            _sitePathsRef = sitePaths;

            // WatchLifetime tracks actual byte movement and a separate absolute cap.
            var token = ct;
            _backgroundReads = new BackgroundReadLifetime(token);

            var lastActivity = DateTime.UtcNow;
            var chain = RouteChainPolicy.Create(_spreadConfig, _serverConfigs.Values);
            if (chain != null)
                Log.Information("Spread: routes ranked by the fixed chain [{Chain}] for {Release}",
                    string.Join(" > ", _spreadConfig.RouteChain), ReleaseName);
            var scorer = new SpreadScorer(_speedTracker, chain);
            var consecutiveEmpty = 0;

            while (!token.IsCancellationRequested
                && (State == SpreadJobState.Running || State == SpreadJobState.Paused))
            {
                if (_pools.Keys.Any(KnownNuked)) { Stop(); break; }
                // Cooperative pause check — block dispatch (but not in-flight
                // transfers) until Resume() sets the signal or Stop() cancels.
                if (_pausedFlag)
                {
                    await Task.Run(() => _pauseSignal.Wait(token), token);
                    if (token.IsCancellationRequested) break;
                    continue;
                }

                // 1. Background scan with adaptive debounce — faster during active racing
                if (_backgroundScan == null || _backgroundScan.IsCompleted)
                {
                    ApplyPendingReset();
                    // Adaptive interval: 2s during active transfers, 5s idle, and the
                    // (slower) completion-refresh cadence while only awaiting zipscript.
                    int activeCount;
                    lock (_progressLock)
                        activeCount = _siteProgress.Values.Sum(s => s.ActiveTransfers);
                    var scanInterval = activeCount > 0 ? 2.0 : 5.0;
                    if (activeCount == 0 && _spreadConfig.WaitForDestinationComplete && AnyDestAwaiting())
                        scanInterval = Math.Max(scanInterval, _spreadConfig.CompletionRefreshIntervalSeconds);

                    if (_forceScan || (DateTime.UtcNow - _lastScanTime).TotalSeconds >= scanInterval)
                    {
                        _forceScan = false;
                        _lastScanTime = DateTime.UtcNow;
                        _backgroundScan = ScanSites(sitePaths, token);
                    }
                }

                // Check for nuked release
                if (_isNuked)
                {
                    SetFailed("Release is NUKED — aborting race");
                    return;
                }

                // All non-source destinations dropped for this race (retryAt ==
                // MaxValue, meaning they blew the backoff ladder). Fail fast
                // instead of idling to the hard timeout.
                int viableDestCount;
                lock (_ownershipLock)
                {
                    viableDestCount = sitePaths.Keys
                        .Count(id => IsReceivingSite(id)
                                  && !IsDestDroppedNoLock(id));
                }
                if (viableDestCount == 0)
                {
                    string droppedName;
                    lock (_ownershipLock)
                    {
                        droppedName = string.Join(", ", _destRetryAt
                            .Where(kv => kv.Value == DateTime.MaxValue)
                            .Select(kv => _serverConfigs.TryGetValue(kv.Key, out var c) ? c.Name : kv.Key));
                    }
                    bool hadTransfersBl;
                    lock (_ownershipLock)
                        hadTransfersBl = _serversWithSuccessfulTransfer.Count > 0;
                    if (hadTransfersBl)
                    {
                        Stop(RaceStopReason.Stall);
                        Log.Information("Spread stalled: {Release} — all remaining destinations dropped after repeated failures ({Dropped})",
                            ReleaseName, droppedName);
                    }
                    else
                    {
                        SetFailed($"All destinations dropped after repeated failures — {droppedName}");
                    }
                    return;
                }

                // 2. Parse SFV if discovered (non-blocking — fire and forget)
                (string serverId, string path, string relName)? pendingSfv;
                lock (_ownershipLock)
                {
                    pendingSfv = null;
                    if (_sfvParseTask is not { IsCompleted: false } && _pendingSfvs.Count > 0)
                    {
                        var nextSfv = _pendingSfvs.First();
                        pendingSfv = (nextSfv.Value.serverId, nextSfv.Value.path, nextSfv.Key);
                        _pendingSfvs.Remove(nextSfv.Key);
                    }
                    if (pendingSfv is { } pending) _parsingSfvs.Add(pending.relName);
                }
                if (pendingSfv is { } sfv)
                {
                    _sfvParseTask = ParseSfvForCount(sfv.serverId, sfv.path, sfv.relName);
                }

                RefreshLivePools();

                // 3. Find best transfer — pre-compute speed map outside lock
                var transfer = FindBestTransfer(sitePaths, scorer);

                if (transfer == null)
                {
                    int activeCount;
                    int trackedTransfers;
                    lock (_progressLock)
                    {
                        activeCount = _siteProgress.Values.Sum(s => s.ActiveTransfers);
                        trackedTransfers = _activeTransfers.Count;

                        // Stale slot detection: if ActiveTransfers claims slots are used
                        // but no actual transfers are tracked, the counts are leaked
                        if (activeCount > 0 && trackedTransfers == 0 &&
                            (DateTime.UtcNow - lastActivity).TotalSeconds > 120)
                        {
                            Log.Warning("Stale slots detected: {Active} claimed but {Tracked} tracked — resetting",
                                activeCount, trackedTransfers);
                            foreach (var progress in _siteProgress.Values)
                                progress.ActiveTransfers = 0;
                            activeCount = 0;
                        }
                    }

                    // Check deterministic destination rejection BEFORE terminal
                    // completion. AllDestinationsTerminal intentionally treats a
                    // mkdir-denied destination as terminal so a healthy peer can
                    // finish without waiting on it; when every destination is
                    // denied, however, that same rule previously reported the race
                    // as "complete — 1 pending" before this fail-fast was reached.
                    // _lastPassDestsEvaluated > 0: only trust this verdict if the last
                    // scheduling pass actually reached the destination rules. When every
                    // candidate was dropped source-side (pool in its 20s login-cap
                    // backoff), the pass never looked at a destination — failing the race
                    // on it turns a transient, self-clearing condition into a permanent
                    // loss and reports a cause ("mkdir filter") nothing measured.
                    if (activeCount == 0 && _sourceScanSucceeded
                        && _lastPassDestsEvaluated > 0
                        && NoViableDestinations(sitePaths))
                    {
                        var s = _lastSkipSummary is { } sm ? $" ({sm})" : "";
                        SetFailed($"All destinations denied this release — mkdir filter{s}");
                        return;
                    }

                    // Check completion before sampling inventory so a late LIST cannot
                    // introduce a missing-file marker between the two checks.
                    var scanFinished = _backgroundScan is { IsCompletedSuccessfully: true };
                    var waitingForRelease = HasPendingReleaseInventory();
                    var waitingForAnnounce = HasUnverifiedAnnounceSources();
                    var poolsUnavailable = sitePaths.Keys.Any(id => ResolveSpreadPool(id) == null || IsScanAdmissionDeferred(id));
                    if (activeCount == 0 && !waitingForRelease && !waitingForAnnounce && !poolsUnavailable
                        && scanFinished && TryDeferEmptySource(token))
                        return;

                    var done = !waitingForRelease && !waitingForAnnounce && !poolsUnavailable && (_spreadConfig.WaitForDestinationComplete
                        ? AllDestinationsTerminal(sitePaths)
                        : IsJobComplete());
                    if (done)
                    {
                        // Fire-and-forget transfers may still be in flight — let
                        // them land so their results are counted (and not wiped
                        // as "missing") before exiting. Bounded by the per-
                        // transfer hard timeout, so this cannot spin forever.
                        if (activeCount > 0)
                        {
                            await Task.Delay(1000, token);
                            continue;
                        }
                        // This exit was previously silent — the only trace of a
                        // race ending was the tray notification.
                        Log.Information("Spread race complete: {Release} — {Summary}",
                            ReleaseName, DestinationStateSummary());
                        bool ownedPartial;
                        lock (_ownershipLock) ownedPartial = _partial.Directories.Any(d =>
                            _destStates.GetValueOrDefault(d.ServerId, DestState.Transferring) != DestState.Complete);
                        if (_spreadConfig.WaitForDestinationComplete && ownedPartial)
                        {
                            Stop(RaceStopReason.Stall);
                            return;
                        }
                        State = SpreadJobState.Completed;
                        Completed?.Invoke(this);
                        return;
                    }

                    // Missing markers can remain visible while a timed-out upload
                    // is being rechecked. Parking here loses the in-memory retry
                    // and can put the owned partial behind fresh work until cleanup.
                    if (activeCount == 0 && ShouldWaitForUploadRetry(waitingForRelease, waitingForAnnounce, poolsUnavailable))
                    {
                        await Task.Delay(TimeSpan.FromSeconds(1), token);
                        continue;
                    }

                    if (activeCount == 0 && (waitingForRelease || waitingForAnnounce || poolsUnavailable))
                    {
                        // Finish our current metadata reads before returning the race
                        // slot. A queued retry must not overlap an old scan or SFV read.
                        bool sfvsPending;
                        lock (_ownershipLock) sfvsPending = _pendingSfvs.Count > 0;
                        // Nor park on listings that predate the last delivery: the stub or
                        // progress marker they show may be the one that delivery cleared.
                        if (_backgroundScan is { IsCompleted: false } || AwaitingFirstAnnounceScan() || _sfvParseTask is { IsCompleted: false } || sfvsPending || (waitingForRelease && DeliveryAwaitingListing(DateTime.UtcNow)))
                        {
                            await Task.Delay(TimeSpan.FromSeconds(1), token);
                            continue;
                        }
                        lock (_ownershipLock)
                        {
                            token.ThrowIfCancellationRequested();
                            if (poolsUnavailable && !waitingForRelease && !waitingForAnnounce && _sourceScanSucceeded)
                            {
                                var total = ExpectedTotalNoLock();
                                CompleteSitesBeforeReconnect = sitePaths.Keys.Where(id => total > 0 &&
                                    _serverFileCount.GetValueOrDefault(id) >= total && HasExpectedFilesNoLock(id)).ToArray();
                            }
                            WaitingForIncompleteRelease = waitingForRelease;
                            WaitReason = poolsUnavailable ? "Waiting for server reconnection"
                                : waitingForRelease ? "Waiting for remaining release files" : "Waiting for announced source verification";
                            State = SpreadJobState.Waiting;
                        }
                        Log.Information("Spread queued: {Reason}: {Release}", WaitReason, ReleaseName);
                        return;
                    }

                    // A dest sitting inside its backoff window is pending work,
                    // not idle — the retry is scheduled. Hard-cap the total
                    // time we'll wait on backoffs (3min, above the 2min tier
                    // of the ladder) so a permanently-dropped dest can't
                    // pin the race forever. Without this, a 30s backoff fires its retry
                    // only AFTER the 15s idle timer has killed the race.
                    var nextBackoff = NextBackoffExpiry();
                    // A server in a BNC cooldown is pending work too — its 90s
                    // window will expire and candidates resume. Treat it like an
                    // active backoff so the 60s idle timer doesn't fail the race
                    // out from under a known, self-healing cooldown. Same 180s
                    // hard cap prevents a permanently-refusing BNC pinning forever.
                    var anyCooldown = AnyPoolInCooldown();
                    // A dest still inside its completion-wait window is pending work,
                    // not idle — don't let the 60s idle timer fail the race while we
                    // legitimately wait for zipscript. Bounded by the await budget.
                    var awaitingCompletion = _spreadConfig.WaitForDestinationComplete && AnyDestAwaiting();
                    var awaitCapSeconds = _spreadConfig.DestinationCompletionWaitMinutes * 60 + 60;
                    // The 180s cap applies to the backoff/cooldown refresh ONLY; the
                    // longer awaitCap belongs to the completion-wait refresh alone.
                    // Lumping them under Math.Max(180, awaitCap) let a cooldown-cycling
                    // pool pin the race for the full await window instead of 180s — a
                    // SITEC-only flac race spun 28 min with "0 candidates (cooldown=6)"
                    // before its first MKD attempt discovered the denial (2026-07-01
                    // 17:04-17:32), holding one of the two serial race slots. Capping
                    // at 180s hands the stall to the completion sweep, whose pool
                    // reinit + forced rescan actually unblocks the transfer attempt.
                    var pendingWork = (nextBackoff is { } bAt && bAt > DateTime.UtcNow) || anyCooldown;
                    var idleSeconds = EffectiveIdleSeconds(lastActivity, DateTime.UtcNow,
                        pendingWork, awaitingCompletion, awaitCapSeconds);

                    // cbftp's race-level inactivity timeout is 60s (MAX_CHECKS_BEFORE_TIMEOUT * tick).
                    // Previous 15s killed races that were just waiting on a slow LIST,
                    // a BNC pool reinit, or a longer backoff tier to expire. cbftp also
                    // allows two timeout cycles: first one CLEARS retry state and tries
                    // again, second actually aborts — we follow that pattern below via
                    // _completionRetries (now allowed up to 2).
                    if (activeCount == 0 && idleSeconds > 60)
                    {
                        int missingFiles;
                        var sweepSiteIds = SnapshotSiteIds();
                        lock (_ownershipLock)
                        {
                            missingFiles = 0;
                            foreach (var serverId in sweepSiteIds)
                            {
                                if (_serverConfigs[serverId].SpreadSite.DownloadOnly) continue;
                                // An unopened fill-only dest isn't missing work —
                                // nothing can be sent there until someone else
                                // creates the dir. Counting it kept finished races
                                // idling and sweeping for unreachable files.
                                if (IsUnopenedFillOnlyNoLock(serverId)) continue;
                                // A dest that mkdir/dirscript-denied this release will NEVER
                                // accept it — its "missing" files are undeliverable, not
                                // pending. Counting them kept the completion sweep re-MKD'ing
                                // a doomed dest (burning the scarce login budget) and labelled
                                // an otherwise-complete race "partial".
                                if (sitePaths.TryGetValue(serverId, out var bp)
                                    && IsDestDirscriptDeniedNoLock(serverId, bp)) continue;
                                var owned = _serverFileCount.GetValueOrDefault(serverId);
                                var total = ExpectedTotalNoLock();
                                if (owned < total) missingFiles += total - owned;
                            }
                        }

                        // Keep the race ALIVE — re-queue the undelivered files and refresh
                        // the directories — as long as it's still DELIVERING, instead of
                        // declaring partial after a fixed 2 retries. Reset the no-progress
                        // counter whenever the missing-file count dropped since the last
                        // sweep, so a release crawling in behind a login-capped source
                        // finishes rather than stalling out. Only bail after
                        // MaxNoProgressSweeps CONSECUTIVE empty sweeps; the hard ceiling
                        // (HardTimeoutSeconds + completion-wait) still caps the whole race.
                        var madeProgress = _lastSweepMissing >= 0 && missingFiles < _lastSweepMissing;
                        _lastSweepMissing = missingFiles;
                        if (madeProgress) _completionRetries = 0;

                        // Also sweep when the source has NEVER been listed
                        // successfully: missingFiles is 0 only because _fileInfos
                        // is empty, and the sweep's pool reinit is exactly the
                        // remedy for the starved scans that caused that.
                        if ((missingFiles > 0 || !_sourceScanSucceeded) && _completionRetries < MaxNoProgressSweeps)
                        {
                            _completionRetries++;
                            lock (_failureLock) _failureCounts.Clear();
                            // Also clear per-dest backoff — the sweep's whole
                            // job is to undo transient failure state so the
                            // retry actually has a chance.
                            lock (_ownershipLock)
                            {
                                _destFailureCount.Clear();
                                _destRetryAt.Clear();
                                _completionBackoff.Clear();
                            }
                            _forceScan = true;
                            lastActivity = DateTime.UtcNow;
                            consecutiveEmpty = 0;

                            // Reinitialize exhausted spread pools via live registry so a
                            // pool replaced by ReinitDeadPools is not missed here.
                            var poolIds = sitePaths.Keys.ToList();
                            var freshPools = new Dictionary<string, FtpConnectionPool>();
                            foreach (var serverId in poolIds)
                            {
                                var livePool = ResolveSpreadPool(serverId);
                                if (livePool == null) continue;
                                if (ScanPoolAdmissionDeferred(serverId, livePool)) continue;
                                try
                                {
                                    await livePool.Reinitialize(token);
                                }
                                catch (Exception ex)
                                {
                                    Log.Debug(ex, "Completion sweep: pool reinit failed for {Server}", serverId);
                                }
                                freshPools[serverId] = livePool;
                            }
                            if (freshPools.Count >= 2) UpdatePools(freshPools);

                            if (_sourceScanSucceeded)
                                Log.Information("Spread completion sweep: {Missing} files still missing, " +
                                    "resetting failures and reinitializing pools — {Release}",
                                    missingFiles, ReleaseName);
                            else
                                Log.Information("Spread completion sweep: source never scanned successfully, " +
                                    "reinitializing pools for another attempt — {Release}", ReleaseName);
                            continue;
                        }

                        // If we transferred any files, this is a partial completion, not a failure
                        bool hadTransfers;
                        lock (_ownershipLock)
                            hadTransfers = _serversWithSuccessfulTransfer.Count > 0;

                        if (hadTransfers)
                        {
                            if (missingFiles > 0) Stop(RaceStopReason.Stall);
                            else { State = SpreadJobState.Completed; Completed?.Invoke(this); }
                            Log.Information("Spread completed{Partial}: {Release} — {Missing} files undelivered",
                                missingFiles > 0 ? " (partial)" : "", ReleaseName, missingFiles);
                        }
                        else if (!_sourceScanSucceeded)
                        {
                            // Distinct class: the race didn't fail for lack of work,
                            // we never managed to LIST the source at all. Gets a
                            // shorter dead-race TTL so a retry can catch the release
                            // once pool pressure clears.
                            SetFailed("Source scan never succeeded — pools unavailable (login cap?)");
                        }
                        else
                        {
                            var skips = _lastSkipSummary is { } s ? $" (last pass: {s})" : "";
                            SetFailed($"No activity for 60 seconds, no viable transfers{skips}");
                        }
                        return;
                    }

                    // Adaptive backoff when idle
                    consecutiveEmpty++;
                    var delay = Math.Min(consecutiveEmpty * 1000, 5000);
                    await Task.Delay(delay, token);
                    continue;
                }

                lastActivity = DateTime.UtcNow;
                consecutiveEmpty = 0;

                // 4. Claim slots atomically before starting transfer
                var (file, srcId, dstId) = transfer.Value;

                if (TryClaimSlots(srcId, dstId))
                {
                    // Mark file as in-flight to prevent duplicate transfers to same dest
                    lock (_ownershipLock) _inFlightFiles.Add((file.Name, dstId));

                    // Wrap with per-transfer hard timeout to prevent indefinite hangs
                    _ = Task.Run(async () =>
                    {
                        // Armed here it bounds the gate/borrow wait; ExecuteTransfer re-arms it
                        // when protocol begins so the transfer gets its full ceiling.
                        var ceiling = FxpFailurePolicy.TransferCeiling(_spreadConfig.TransferTimeoutSeconds);
                        using var xferTimeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                        xferTimeout.CancelAfter(ceiling);
                        await ExecuteTransfer(file, srcId, dstId, sitePaths[dstId], xferTimeout.Token, token, () => xferTimeout.CancelAfter(
                            FxpFailurePolicy.RaceTransferCeiling(_spreadConfig.TransferTimeoutSeconds, file.Size)));
                    }, token);
                }

                // Brief pause between scheduling — 50ms is enough for the
                // background transfer Task.Run to actually claim a slot and
                // register itself before the next iteration scores again.
                // Was 500ms which throttled parallel scheduling too hard:
                // with MaxUploadSlots=N, it took N*500ms = 1.5s just to fill
                // slots. Dropped to 50ms so the parallel-slot capacity
                // actually gets used on fast sites.
                await Task.Delay(50, token);
            }

            if (State == SpreadJobState.Running)
                State = SpreadJobState.Stopped;
        }
        catch (OperationCanceledException)
        {
            if (State == SpreadJobState.Running)
                State = SpreadJobState.Stopped;
        }
        catch (Exception ex)
        {
            SetFailedCore(ex.Message, ex);
        }
        finally
        {
            lifetimeCts.Cancel();
            await lifetime;
            // Close admission and capture the actual single-flight task atomically. A second
            // migration request must never replace an active task with a completed no-op.
            Task<bool> migrationDrain;
            lock (_migrationLock)
            {
                _migrationClosed = true;
                migrationDrain = _migrationReads.StopAndDrainAsync(
                    TimeSpan.FromSeconds(30), _sourceMigrationTask);
            }
            // The background scan / SFV read outlived the race: they kept borrowing the
            // account's logins out from under the next race and fed ProcessFiles after the
            // cleanup below had judged the dir. Refuse their new borrows and let any read
            // already on the wire finish (cancelling it mid-stream would poison the login).
            // Exchange: a re-run that exits before creating its own must not re-drain this one.
            if (Interlocked.Exchange(ref _backgroundReads, null) is { } backgroundReads)
            {
                if (!await backgroundReads.StopAndDrainAsync(TimeSpan.FromSeconds(30), _backgroundScan, _sfvParseTask))
                    Log.Information("Spread: background read still running 30s after {Release} ended — " +
                        "not waiting further", ReleaseName);
            }
            if (!await migrationDrain)
                Log.Information("Spread: source migration still draining 30s after {Release} ended — " +
                    "late results will be ignored", ReleaseName);

            // Let in-flight fire-and-forget transfers settle before the cleanup
            // decision — late deliveries used to land AFTER the wipe judged the
            // dir partial and were destroyed (200MB on 2026-06-08). On cancel
            // paths the linked transfer tokens abort quickly, so this drains
            // fast; 60s caps the wait either way.
            var drainDeadline = DateTime.UtcNow.AddSeconds(60);
            while (DateTime.UtcNow < drainDeadline)
            {
                int inFlight;
                lock (_progressLock) inFlight = _activeTransfers.Count;
                if (inFlight == 0) break;
                await Task.Delay(1000);
            }

            // A final transfer can settle after the last LIST. Completion and
            // cleanup use authoritative ownership, but history and telemetry
            // consume SiteProgress: refresh it before either records the outcome.
            // Otherwise a complete race can be persisted as 23/24 and not clean.
            ReconcileProgressFromOwnership();

            // Clean up any destination directory we created where the release
            // didn't finish (either zero files or partial). SITE WIPE -r removes
            // the directory WITHOUT deducting user credits — glftpd's whole
            // point of SITE WIPE vs plain DELE/RMD. Left-behind partial
            // releases get auto-nuked by dirscript/zipscript which costs the
            // user credits and triggers ratio penalties, so we always clean up
            // our own incomplete work before leaving.
            // User cancellation and app shutdown must preserve landed volumes for a
            // resumed race. An incomplete upstream release is also legitimate work.
            // Ownership survives stopped/waiting attempts. The manager decides
            // whether to resume or schedule cleanup, retaining failures durably.
            if (!_cleanupOnly && State == SpreadJobState.Completed
                && !HasPendingReleaseInventory())
                await CleanupOwnedPartialAsync();
            if (!_cleanupOnly && State != SpreadJobState.Waiting)
                EmitRaceOutcome(State == SpreadJobState.Completed ? "complete"
                          : _blacklisted                       ? "blacklisted"
                          :                                      "aborted");
        }
    }

    private void EmitRaceOutcome(string result)
    {
        try
        {
            var recorder = App.TelemetryRecorder;
            if (recorder is null) return;

            List<GlDrive.AiAgent.RaceParticipant> participants;
            lock (_progressLock)
            {
                participants = _siteProgress.Values.Select(s => new GlDrive.AiAgent.RaceParticipant(
                    ServerId: s.ServerId,
                    Role: s.IsSource ? "src" : "dst",  // NOTE: may misclassify in multi-source topologies; see _knownSourceServerId
                    Bytes: s.BytesTransferred,
                    Files: s.FilesOwned,
                    AvgKbps: s.SpeedBps / 1024.0,  // NOTE: instantaneous speed; often 0 at race end. Use transfers stream for avg.
                    AbortReason: null
                )).ToList();
            }

            int filesTotal;
            int filesExpected;
            lock (_ownershipLock)
            {
                filesTotal    = _fileInfos.Count;
                filesExpected = _expectedFileCount;
            }

            // section→folder learning: attribute the primary destination's resolved
            // route so the agent can correlate (announce section -> chosen folder) with
            // race success. Picks the first SectionMapping-resolved destination; null
            // for every field when only the fuzzy/substring fallback routed this race.
            (string remoteSection, string path, string? triggerRegex)? primaryRoute =
                _resolvedDestRoutes.Count > 0 ? _resolvedDestRoutes.Values.First() : null;

            recorder.Record(GlDrive.AiAgent.TelemetryStream.Races, new GlDrive.AiAgent.RaceOutcomeEvent
            {
                RaceId = Id,
                Section = Section ?? "",
                Release = ReleaseName ?? "",
                StartedAt = StartedAt.ToString("O"),
                EndedAt = DateTime.UtcNow.ToString("O"),
                Participants = participants,
                Winner = null,
                DestinationOutcomes = DestinationOutcomes(),
                QueueWaitSeconds = QueueWaitSeconds,
                StopReason = StopReason == RaceStopReason.None ? "" : StopReason.ToString(),
                ResumeCount = ResumeCount,
                FirstUploadAtUtc = FirstUploadAtUtc?.ToString("O"),
                FxpMode = Mode.ToString(),
                ScoreBreakdown = new Dictionary<string, int>(),
                Result = result,
                FilesExpected = filesExpected,
                FilesTotal = filesTotal,
                // New optional learning fields (nulls omitted on write — back-compat).
                ResolvedRemoteSection = primaryRoute?.remoteSection,
                DestFolderPath = primaryRoute?.path,
                WasAutoRaced = IsAutoRace,
                MatchedTriggerRegex = primaryRoute?.triggerRegex
            });
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "EmitRaceOutcome failed for race {RaceId}", Id);
        }
    }

    internal static double EffectiveIdleSeconds(DateTime lastActivity, DateTime now,
        bool pendingWork, bool awaitingCompletion, double awaitCapSeconds)
    {
        var elapsed = (now - lastActivity).TotalSeconds;
        // Suppress the idle verdict for this iteration only. Moving lastActivity
        // here would renew the allowance on every poll and make its cap unreachable.
        if ((pendingWork && elapsed < 180)
            || (awaitingCompletion && elapsed < awaitCapSeconds)) return 0;
        return elapsed;
    }

    private bool TryClaimSlots(string srcId, string dstId)
    {
        lock (_progressLock)
        {
            var srcProgress = _siteProgress[srcId];
            var dstProgress = _siteProgress[dstId];
            var srcConfig = _serverConfigs[srcId];
            var dstConfig = _serverConfigs[dstId];

            if (srcProgress.ActiveTransfers >= srcConfig.SpreadSite.MaxDownloadSlots) return false;
            if (dstProgress.ActiveTransfers >= dstConfig.SpreadSite.MaxUploadSlots) return false;

            srcProgress.ActiveTransfers++;
            dstProgress.ActiveTransfers++;
            return true;
        }
    }

    private async Task ScanSites(Dictionary<string, string> sitePaths, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var readStop = _backgroundReads?.StopToken ?? CancellationToken.None;
        await ApplyPendingSourceHintsAsync(ct);
        ct.ThrowIfCancellationRequested();
        if (readStop.IsCancellationRequested) return;
        // Merge in any alternate sources discovered by failover (read-only snapshot).
        // sitePaths itself is NEVER mutated (the dispatch loop enumerates it elsewhere);
        // we build a separate map for this scan only.
        Dictionary<string, string> scanTargets;
        if (_extraSourcePaths.IsEmpty)
            scanTargets = sitePaths;
        else
        {
            scanTargets = new Dictionary<string, string>(sitePaths);
            foreach (var kv in _extraSourcePaths) scanTargets[kv.Key] = kv.Value;
        }

        // Source self-contention guard: once a source has been LISTed successfully, its
        // file set is effectively static (it HAS the release), so re-LISTing it every
        // 2s just burns a source login the FXP transfers need. Drop sources from the
        // fast cycles and re-LIST them only every SourceRescanIntervalSeconds; keep
        // scanning DESTS every cycle for completion tracking. _fileInfos/_expectedFileCount
        // accumulate (never cleared), so a skipped source never loses its files or total.
        // Alternate-source failover re-probes the source directly (HandleSourceMigration),
        // not via this scan, so it is unaffected.
        if (_sourceScanSucceeded && _sourceServersField.Count > 0)
        {
            if ((DateTime.UtcNow - _lastSourceScanTime).TotalSeconds < SourceRescanIntervalSeconds)
            {
                var destOnly = scanTargets
                    .Where(kv => !_sourceServersField.Contains(kv.Key))
                    .ToDictionary(kv => kv.Key, kv => kv.Value);
                if (destOnly.Count > 0) scanTargets = destOnly; // never scan nothing
            }
            else
            {
                _lastSourceScanTime = DateTime.UtcNow; // including the source this cycle
            }
        }

        // Also stop LISTing destinations already HARD-DROPPED for this race (mkdir/dirscript
        // -denied and not fill-only). They won't receive a file, so re-LISTing them every
        // cycle just burns THEIR login budget — SITEC was LISTed 9246x in a day for releases
        // its mkdir filter denies, arming 25 of the day's BNC cooldowns (2026-06-29). Keep
        // fill-only and dir-confirmed dests (they can still receive once a peer makes the dir).
        {
            Dictionary<string, string> live;
            lock (_ownershipLock)
            {
                live = scanTargets.Where(kv =>
                    _sourceServersField.Contains(kv.Key) ||
                    !(_destDirscriptDenied.TryGetValue(kv.Key, out var denied)
                      && CandidatePredicates.DirscriptBlocked(kv.Value, denied)
                      && !_destDirConfirmed.Contains(kv.Key)
                      && !_fillOnlyDests.Contains(kv.Key)))
                    .ToDictionary(kv => kv.Key, kv => kv.Value);
            }
            if (live.Count > 0) scanTargets = live; // never scan nothing
        }

        // Per-snapshot diagnostics dominate busy race logs; keep outcomes and failures
        // at Information/Warning so normal operation preserves useful incident history.
        if (Log.IsEnabled(Serilog.Events.LogEventLevel.Debug))
        {
            Log.Debug("Spread scan starting for {Count} servers: {Paths}",
                scanTargets.Count, string.Join(", ", scanTargets.Select(kv =>
                {
                    var name = _serverConfigs.TryGetValue(kv.Key, out var c) ? c.Name : kv.Key;
                    return $"{name}:{kv.Value}";
                })));
        }

        var results = new List<(string serverId, List<SpreadFileInfo> files, ScanSignals signals, long listingEpoch, DateTime listingStartedAtUtc,
            Dictionary<string, UploadListingProgress> uploadAttempts)>();
        var scanLock = new Lock();
        var hardFailureCount = 0;
        var contentionDeferralCount = 0;
        var admissionDeferralCount = 0;

        var tasks = scanTargets.Select(async kvp =>
        {
            var (serverId, basePath) = kvp;
            NoteAnnounceScanAttempt(serverId);
            var listingStartedAtUtc = DateTime.UtcNow;
            var serverName = _serverConfigs.TryGetValue(serverId, out var cfg) ? cfg.Name : serverId;

            var mainPool = ResolveMainPool(serverId);
            var spreadPool = ResolveSpreadPool(serverId);

            if (IsScanAdmissionDeferred(serverId))
            {
                Interlocked.Increment(ref admissionDeferralCount);
                return;
            }

            if (mainPool == null && spreadPool == null)
            {
                Interlocked.Increment(ref contentionDeferralCount);
                Log.Debug("Spread scan deferred while {Server} reconnects", serverName);
                return;
            }

            // Try main pool first (has keepalive + reconnect), fall back to
            // dedicated spread pool if the main pool borrow times out. Main
            // pool is shared with filesystem/search/downloads, so during a race
            // burst its 3-4 slots can saturate and the old single-pool path
            // would abandon the scan with "OperationCanceledException". That
            // leaves _fileInfos empty, FindBestTransfer returns null, and the
            // race dies at the 60s inactivity timer with "no viable transfers"
            // — even though sited was ready to receive.
            var files = new List<SpreadFileInfo>();
            var signals = new ScanSignals();
            var scanDone = false;
            long listingEpoch;
            Dictionary<string, UploadListingProgress> uploadAttempts;
            lock (_ownershipLock)
            {
                listingEpoch = _ownershipEpoch;
                // A listing can outlive its transfer. Only the exact attempt
                // already transferring when this scan started may consume it.
                uploadAttempts = _uploadListingProgress.Where(p => p.Key.destination == serverId)
                    .ToDictionary(p => p.Key.file, p => p.Value, StringComparer.OrdinalIgnoreCase);
            }
            Exception? lastError = null;
            Exception? mainFailure = null;

            if (mainPool != null && !ScanPoolAdmissionDeferred(serverId, mainPool))
            {
                try
                {
                    Log.Debug("Spread scan: listing {Server} at {Path} (using main pool)...",
                        serverName, basePath);
                    await ScanDirectoryRecursive(mainPool, basePath, basePath, files, signals, 0, ct, readStop);
                    scanDone = true;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    // Stopping the job must not become a fallback login attempt.
                    throw;
                }
                catch (OperationCanceledException) when (readStop.IsCancellationRequested)
                {
                    // Nor must the race ending. Not a failure: there is nothing left to scan for.
                    return;
                }
                catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
                {
                    // Borrow timeout on main pool — don't blow away the whole scan,
                    // try the spread pool as a fallback. The fresh buffer must be
                    // cleared because a partial recursive scan may have appended
                    // items before hitting the timeout.
                    // INF, not WRN, and deliberately so: on a busy destination the main
                    // pool is legitimately saturated (the shared account login gate is
                    // spent on in-flight FXP), the fallback below recovers in ~13ms, and
                    // nothing is lost. Logging it at WRN produced ~1700 warnings/day of
                    // pure noise, which is what let the v3.10.42 and v3.10.43 bugs hide
                    // in WRN volume for days behind a clean 0-ERR/0-FTL record. The
                    // genuine failure — BOTH pools unavailable — stays at Warning below.
                    Log.Information("Spread scan: main pool exhausted for {Server}, falling back to spread pool",
                        serverName);
                    files.Clear();
                    lastError = ex;
                }
                catch (ScanListingFailedException ex)
                {
                    // A borrowed connection failed mid-LIST and was discarded: one spent
                    // login, not contention. Until v3.10.116 this branch was silent when the
                    // fallback then succeeded, leaving a poisoned-discard with no cause line.
                    Log.Information("Spread scan: main pool listing of {Server} failed after borrow ({Reason}) — " +
                        "connection discarded, falling back to spread pool", serverName, ex.Message);
                    files.Clear();
                    lastError = ex;
                }
                catch (FtpLoginHeldException ex)
                {
                    RememberScanAdmissionHold(serverId, ex);
                    lastError = ex;
                    files.Clear();
                }
                catch (Exception ex)
                {
                    Log.Information("Spread scan: main pool listing of {Server} failed ({Type}: {Message}) — " +
                        "falling back to spread pool", serverName, ex.GetType().Name, ex.Message);
                    lastError = ex;
                    files.Clear();
                }
                if (!scanDone && !ScanFailureClassifier.IsContention(lastError)) mainFailure = lastError;
            }

            // Routine scans reserve the last permit for transfers. A starved
            // initial source listing can queue once per idle recovery sweep.
            ct.ThrowIfCancellationRequested();
            if (readStop.IsCancellationRequested) return;
            var yieldedToTransfers = false;
            if (!scanDone && spreadPool != null && !ScanPoolAdmissionDeferred(serverId, spreadPool))
            {
                var mainUsable = mainPool != null && !mainPool.IsExhausted;
                // EffectiveMaxSize, NOT MaxSize — the account login gate, not the pool's
                // nominal size, is what bounds FXP concurrency. See v3.10.54.
                if (!CandidatePredicates.ScanMayBorrowSpreadPool(
                        spreadPool.ActiveCount, spreadPool.EffectiveMaxSize, mainUsable)
                    && !TryReserveInitialScan(serverId, lastError))
                {
                    yieldedToTransfers = true;
                    Log.Information("Spread scan: yielding {Server}'s spread pool to FXP transfers " +
                        "(active={Active}/{Usable} usable, pool max {Max}) — rescanning next cycle",
                        serverName, spreadPool.ActiveCount, spreadPool.EffectiveMaxSize, spreadPool.MaxSize);
                }
                else
                {
                    try
                    {
                        Log.Debug("Spread scan: listing {Server} at {Path} (using spread pool fallback)...",
                            serverName, basePath);
                        await ScanDirectoryRecursive(spreadPool, basePath, basePath, files, signals, 0, ct, readStop);
                        scanDone = true;
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (OperationCanceledException) when (readStop.IsCancellationRequested)
                    {
                        return;
                    }
                    catch (FtpLoginHeldException ex)
                    {
                        RememberScanAdmissionHold(serverId, ex);
                        // A fallback hold cannot erase a real failure after the main
                        // pool lent a connection. Keep the original fault evidence.
                        lastError = mainFailure ?? ex;
                    }
                    catch (Exception ex)
                    {
                        lastError = ex;
                    }
                }
            }

            if (scanDone)
            {
                Log.Debug("Spread scan: {Server} returned {Count} files", serverName, files.Count);
                lock (scanLock) results.Add((serverId, files, signals, listingEpoch, listingStartedAtUtc, uploadAttempts));
            }
            else if (!yieldedToTransfers)
            {
                // A deliberate yield is not a failure — logging it as one produced the
                // 1,464 WRN/day that buried the real signal (see the predicate's notes).
                // Nor is losing the permit race: that is the same busy-account state the
                // main-pool branch above logs at INF, it self-corrects next cycle, and at
                // ~9 lines a piece it was 8% of the log and rolled a day of history off
                // the 10 MB cap (v3.10.54). Real faults keep their WRN and their stack.
                if (lastError is FtpLoginHeldException || lastError == null && IsScanAdmissionDeferred(serverId))
                {
                    Interlocked.Increment(ref admissionDeferralCount);
                }
                else if (ScanFailureClassifier.IsContention(lastError))
                {
                    Interlocked.Increment(ref contentionDeferralCount);
                    Log.Information("Spread scan: no login available for {Server} at {Path} " +
                        "({Reason}) — rescanning next cycle",
                        serverName, basePath, lastError!.GetType().Name);
                }
                else
                {
                    Interlocked.Increment(ref hardFailureCount);
                    Log.Warning(lastError, "Spread scan FAILED for {Server} at {Path} ({Cause})",
                        serverName, basePath, ScanFailureClassifier.DescribeHardFailure(lastError));
                }
            }
            else
            {
                Interlocked.Increment(ref contentionDeferralCount);
            }
        });

        await Task.WhenAll(tasks);
        ct.ThrowIfCancellationRequested();
        // The race ended while we listed: its cleanup and history already judged the dirs.
        if (readStop.IsCancellationRequested) return;

        // A successful, completely empty listing from a source that previously owned
        // files is the earliest observable signal of glftpd moving /incoming -> /recent.
        // Queue the async relocation probe after releasing _ownershipLock.
        var suspectedSourceMigrations = new HashSet<string>(StringComparer.Ordinal);
        long observedUploadProgress = 0;

        // Process all results under lock once
        lock (_ownershipLock)
        {
            foreach (var (serverId, files, signals, listingEpoch, listingStartedAtUtc, uploadAttempts) in results)
            {
                foreach (var file in files)
                    if (_uploadListingProgress.TryGetValue((file.Name, serverId), out var progress))
                        observedUploadProgress += progress.ObserveForAttempt(file.Size, uploadAttempts.GetValueOrDefault(file.Name));
                var serverName = _serverConfigs.TryGetValue(serverId, out var cfg) ? cfg.Name : serverId;
                Log.Debug("Spread scan: {Server} found {Count} files at {Path}",
                    serverName, files.Count, scanTargets.GetValueOrDefault(serverId, "?"));
                if (ShouldProbeSourceRelocation(
                    _sourceServersField.Contains(serverId),
                    _serverFileCount.GetValueOrDefault(serverId),
                    files.Count,
                    signals.SawCompletionMarker,
                    signals.HasMissingStub))
                {
                    suspectedSourceMigrations.Add(serverId);
                }
                ProcessFiles(serverId, files, listingEpoch);
                _unverifiedAnnouncedSources.Remove(serverId);
                _destSawMarker[serverId] = signals.SawCompletionMarker;
                _destHasMissingStub[serverId] = signals.HasMissingStub;
                _sitebotListingStartedAtUtc[serverId] = listingStartedAtUtc;
                if (_sourceServersField.Contains(serverId))
                    _sourceScanSucceeded = true;
                // Any entry (real file or zipscript artifact) proves the release
                // dir exists on this site — opens fill-only dests for transfers.
                if (files.Count > 0 || signals.SawCompletionMarker || signals.HasMissingStub)
                    _destDirConfirmed.Add(serverId);
            }

            if (results.Count == 0)
            {
                if (ScanFailureClassifier.ShouldWarnEmptyBatch(results.Count, hardFailureCount))
                    Log.Warning("Spread scan: all scans failed ({HardFailures} genuine failure(s), " +
                        "{ContentionDeferrals} contention deferral(s))",
                        hardFailureCount, contentionDeferralCount);
                else if (contentionDeferralCount > 0)
                    Log.Information("Spread scan: all {Count} scan(s) deferred by login contention — " +
                        "rescanning next cycle", contentionDeferralCount);
                else if (admissionDeferralCount > 0)
                    Log.Debug("Spread scan: {Count} scan(s) waiting for account admission deadlines", admissionDeferralCount);
            }
        }

        // Direct FXP does not send byte callbacks through this process. A growing
        // current upload observed by existing destination LISTs is still progress.
        // First-payload persistence must happen outside the ownership lock.
        RecordByteProgress(observedUploadProgress);

        // Reconcile FilesTotal across ALL sites after the scan cycle. ProcessFiles
        // stamps each site with `_fileInfos.Count` as it observed it — so sites
        // processed first in the loop see a smaller count than sites processed
        // later. Without this pass, the first-processed site could flip to
        // IsComplete=true just because its own tiny file set matched the
        // partial _fileInfos snapshot.
        var finalTotal = ReconcileProgressFromOwnership();
        EvaluateDestCompletion(finalTotal);
        RememberConfirmedCompletion();
        ProgressChanged?.Invoke(this);

        foreach (var sourceId in suspectedSourceMigrations)
            _ = HandleSourceMigration(sourceId, _cts.Token);
    }

    /// <summary>
    /// Refresh display/outcome counters from the same ownership used to decide
    /// completion. Keep the snapshot and application under the ownership lock so
    /// an older scan cannot overwrite a newer terminal reconciliation.
    /// </summary>
    internal int ReconcileProgressFromOwnership()
    {
        lock (_ownershipLock)
        {
            var total = ExpectedTotalNoLock();
            lock (_progressLock)
            {
                foreach (var progress in _siteProgress.Values)
                {
                    progress.FilesOwned = _serverFileCount.GetValueOrDefault(progress.ServerId);
                    progress.FilesTotal = total;
                    progress.IsComplete = progress.FilesOwned >= total && total > 0
                        && !_destHasMissingStub.GetValueOrDefault(progress.ServerId)
                        && HasExpectedFilesNoLock(progress.ServerId);
                }
            }
            return total;
        }
    }

    /// <summary>
    /// Detects glftpd zipscript artifact files/dirs that must NEVER be treated as
    /// real release files. Counting these as "owned" makes the engine think a
    /// destination holds files the source lacks, and it tries to FXP them — often
    /// in reverse (dest→source) — which fails forever and starves the real files
    /// of transfer slots so the race never completes (observed 2026-05-20:
    /// Grand.Sumo race spent 35 failed transfers shipping pseudo-files backward).
    ///
    /// Covers:
    ///   - "-MISSING-foo.rar" / "-missing-foo.rar"          (prefix form)
    ///   - "foo.rar.missing" / "foo.rar-missing"            (suffix forms — the
    ///                                                        dash form is what
    ///                                                        glftpd actually emits)
    ///   - "[###::::] - 27% Complete - [site]"              (race progress bar)
    ///   - "[ NUKED ] ...", "[ Incomplete ] ..."            (bracketed status stubs)
    ///   - "foo.imdb.html" / "foo.imdb.nfo"                 (imdb sidecars)
    ///   - ".imdb", ".imdbinfoname", ".message", ...        (hidden site-local state)
    ///   - any 0-byte file starting with "-" or "["         (belt-and-suspenders)
    /// </summary>
    internal static bool IsZipscriptArtifact(string name, long size)
    {
        if (string.IsNullOrEmpty(name)) return false;

        if (ReleaseArtifactNames.IsMissingPlaceholderName(name)) return true;

        // Per-release metadata sidecars generated SERVER-SIDE by the destination's own
        // glftpd zipscript (PSXC-IMDB etc.). They live inside the release dir but are
        // regenerated locally on every site, so racing them ships pseudo-files — often
        // BACKWARD to a no-upload-rights source (553) — and inflates the file total
        // (observed 2026-06-26: Ryan.Hamilton .imdb.html FXP'd SITEC->siteb, 553).

        // ...and the Unix-hidden form of the same thing. The two suffix rules above
        // enumerated the sidecar names we happened to have SEEN, which missed the
        // dot-prefixed family entirely (".imdb", ".imdbinfoname", ".imdbinfo*",
        // ".message", ...). Both endpoints prove these are site-local state and must
        // never be raced (observed 2026-07-29, 86 attempts/day):
        //   source: RETR 550 "No such file or directory."   — source never had it
        //   dest:   STOR 553 ".imdb: path-filter denied permission. (Filename deny)"
        // A LEADING dot is the discriminator, not a dot anywhere: scene naming is
        // dot-separated ("Show.S01E01.1080p...mkv") but a basename always precedes
        // the first dot, so a leading dot only ever means a hidden site file.
        if (ReleaseArtifactNames.IsSiteMetadataName(name)) return true;

        // Race progress / completion-state indicators. glftpd's zipscript writes
        // 0-byte marker files (or dirs) named with bracketed status text and a
        // percentage. Real releases never contain "% Complete" or start with '['.
        if (name.Contains("% Complete", StringComparison.OrdinalIgnoreCase)) return true;
        if (name.StartsWith('[') && name.Contains(']')) return true;

        // Tiny stubs whose name starts with a marker char are almost always
        // zipscript artifacts; real release files are multi-KB.
        if (ReleaseArtifactNames.IsZeroByteMarker(name, size)) return true;

        return false;
    }

    private async Task ScanDirectoryRecursive(FtpConnectionPool pool, string basePath,
        string currentPath, List<SpreadFileInfo> files, ScanSignals signals, int depth, CancellationToken ct,
        CancellationToken readStop)
    {
        if (depth > 3) return; // Max recursion depth

        // Borrow ONLY for the duration of this directory's LIST, then release
        // before recursing. Holding the connection across the recursive call is
        // hold-and-wait: a depth-N scan would pin N+1 connections at once, but
        // the account login gate (LoginCap − LoginHeadroom) leaves the main pool
        // only ~2 usable logins. Any release with a subdirectory therefore
        // deadlocked the scan against itself — the parent could not release
        // until the child borrowed, and the child could not borrow because the
        // parents held every slot. That burned the full 20s timeout on EVERY
        // cycle (2176 fallbacks/day) and then re-ran the whole scan on the FXP
        // spread pool, stealing transfer slots. Scoping the borrow to the LIST
        // caps concurrent connections per scan at exactly 1.
        FtpListItem[] items;
        {
            // readStop gates only the BORROW: the race has ended, so take no new login.
            // The LIST below keeps ct, so a read already on the wire is never torn mid-stream.
            readStop.ThrowIfCancellationRequested();
            using var borrowCts = CancellationTokenSource.CreateLinkedTokenSource(ct, readStop);
            borrowCts.CancelAfter(TimeSpan.FromSeconds(20));
            await using var conn = await pool.BorrowFor(FtpBorrowPurpose.Race, borrowCts.Token);

            try
            {
                if (pool.UseCpsv)
                    items = await CpsvDataHelper.ListDirectory(conn.Client, currentPath, pool.ControlHost, ct);
                else
                    items = await FtpListing.GetListing(conn.Client, currentPath, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // Cancellation mid-read poisons the GnuTLS stream — discard this connection
                conn.Poison("scan LIST cancelled by caller");
                throw;
            }
            catch (OperationCanceledException ex)
            {
                // NOT our token, yet the LIST was cancelled after a login was borrowed —
                // the opposite of a borrow timeout, which the caller and
                // ScanFailureClassifier would otherwise read this as (v3.10.116).
                // CpsvDataHelper's own data-channel deadlines arrive as
                // DataChannelTimeoutException (IOException) on the branch below.
                conn.Poison($"scan LIST {currentPath}: data-channel deadline");
                throw new ScanListingFailedException(currentPath, ex);
            }
            catch (Exception ex) when (!FtpCommandRejection.IsClean(ex))
            {
                // A library/protocol failure can leave native state or replies
                // unsafe even when it is not an IOException. Never return that
                // session to the pool; clean final rejections remain reusable.
                conn.Poison($"scan LIST {currentPath}: {ex.GetType().Name}");
                throw new ScanListingFailedException(currentPath, ex);
            }
        }

        // Subdirectories are collected here and walked after the loop, so the
        // connection above is already back in the pool before any child borrows.
        List<string>? subdirs = null;

        foreach (var item in items)
        {
            if (item.Type == FtpObjectType.Directory)
            {
                // Check for nuke markers
                foreach (var marker in _spreadConfig.NukeMarkers)
                {
                    if (item.Name.Contains(marker, StringComparison.OrdinalIgnoreCase))
                    {
                        _isNuked = true;
                        return;
                    }
                }

                if (RaceLifetimePolicy.IsWholeReleaseCompletionMarker(depth == 0 ? "" : currentPath,
                        item.Name, _spreadConfig.CompletionMarkers))
                    signals.SawCompletionMarker = true;
                if (CompletionDetector.IsMissingStub(item.Name, item.Size)
                    || ReleaseSourceState.IsIncompleteMarker(item.Name))
                    signals.HasMissingStub = true;

                // Skip zipscript artifact directories — some configs render the
                // race progress bar ("[###] - NN% Complete - [site]") as a dir.
                // Recursing into it is wasted LISTs at best, and its name must
                // never become a transferable entry.
                if (IsZipscriptArtifact(item.Name, item.Size)) continue;

                // Defer recursion (Sample/, Subs/, CD1/, etc.) until the borrow
                // above has been returned — see the hold-and-wait note.
                (subdirs ??= new List<string>()).Add(item.FullName);
            }
            else if (item.Type == FtpObjectType.File)
            {
                // Check for nuke marker files
                foreach (var marker in _spreadConfig.NukeMarkers)
                {
                    if (item.Name.Contains(marker, StringComparison.OrdinalIgnoreCase))
                    {
                        _isNuked = true;
                        return;
                    }
                }

                if (RaceLifetimePolicy.IsWholeReleaseCompletionMarker(depth == 0 ? "" : currentPath,
                        item.Name, _spreadConfig.CompletionMarkers))
                    signals.SawCompletionMarker = true;
                if (CompletionDetector.IsMissingStub(item.Name, item.Size)
                    || ReleaseSourceState.IsIncompleteMarker(item.Name))
                    signals.HasMissingStub = true;

                // Skip glftpd zipscript artifacts — -MISSING placeholders, "-missing"
                // suffix stubs, and "[###] - NN% Complete - [site]" race progress
                // markers. Counting them as "owned" makes the engine ship pseudo-files
                // (often in reverse) and starves the real files of slots.
                if (IsZipscriptArtifact(item.Name, item.Size)) continue;

                // Store relative path from release root for subdir support
                var relativePath = item.FullName;
                if (relativePath.StartsWith(basePath))
                    relativePath = relativePath[basePath.Length..].TrimStart('/');
                else
                    relativePath = item.Name;

                files.Add(new SpreadFileInfo
                {
                    Name = relativePath, // e.g. "CD1/track01.mp3" or "file.rar"
                    FullPath = item.FullName,
                    Size = item.Size
                });
            }
        }

        if (subdirs == null) return;

        // Sequential on purpose: parallel children would re-create the very
        // contention this restructure removes.
        foreach (var subdir in subdirs)
        {
            // A nuke marker found in an earlier subtree aborts the rest, matching
            // the mid-loop early-return the interleaved walk used to do.
            if (_isNuked) return;
            await ScanDirectoryRecursive(pool, basePath, subdir, files, signals, depth + 1, ct, readStop);
        }
    }

    private void ProcessFiles(string serverId, List<SpreadFileInfo> files, long listingEpoch)
    {
        _appliedListingEpoch[serverId] = Math.Max(listingEpoch, _appliedListingEpoch.GetValueOrDefault(serverId, -1));
        // Called inside _ownershipLock
        bool ConfirmedAfterListing(string name) =>
            _transferConfirmedEpoch.TryGetValue((name, serverId), out var epoch) && epoch > listingEpoch;
        var serverConfig = _serverConfigs[serverId];
        var siteRules = serverConfig.SpreadSite.Skiplist;
        var globalRules = _spreadConfig.GlobalSkiplist;
        var currentInventories = CurrentSfvInventoriesNoLock();

        foreach (var file in files)
        {
            var fileName = Path.GetFileName(file.Name);
            if (IsUndeclaredBySfv(file.Name, currentInventories))
            {
                if (_foreignFilesLogged.Add(file.Name))
                    Log.Information("Spread: {Server} lists {File} in {Release}, but the release's SFV does not declare it — " +
                        "not racing a foreign file", serverConfig.Name, file.Name, ReleaseName);
                continue;
            }
            var action = _skiplist.Evaluate(fileName, false, true,
                serverId, Section, siteRules, globalRules);
            if (action == SkiplistAction.Deny) continue;

            var isNewFile = !_fileInfos.ContainsKey(file.Name);
            // A dupe refusal is permission to stop uploading, not proof of complete
            // source bytes. Only a current, full-size listing can verify that copy.
            var protectedObservation = _inFlightFiles.Contains((file.Name, serverId))
                || ConfirmedAfterListing(file.Name);
            if (!protectedObservation && _fileInfos.TryGetValue(file.Name, out var canonical)
                && file.Size >= canonical.Size)
                _dupeHeld.Remove((file.Name, serverId));
            FileOwnershipReconciler.Observe(
                serverId, file, _fileOwnership, _fileInfos, _observedFileSizes,
                _serverFileCount, protectedObservation,
                owner => _dupeHeld.Contains((file.Name, owner)));

            if (isNewFile && _fileInfos.ContainsKey(file.Name))
            {
                if (action is SkiplistAction.Unique or SkiplistAction.Similar)
                    _fileActions[file.Name] = action;
            }

            // Only arm for SFVs not already counted — re-arming for a parsed SFV
            // wasted a download every scan cycle. (Called under _ownershipLock.)
            if (fileName.EndsWith(".sfv", StringComparison.OrdinalIgnoreCase)
                && !_dupeHeld.Contains((file.Name, serverId))
                && _fileOwnership.TryGetValue(file.Name, out var observedOwners)
                && observedOwners.Contains(serverId))
            {
                // A resized manifest is unknown until re-read. An aged one is only due a
                // refresh: its inventory stays valid, because revoking it made any failed
                // re-read (a 15s borrow wait behind a busy transfer) park a finished race.
                if (_sfvSizes.TryGetValue(file.Name, out var previousSize) && previousSize != file.Size)
                    _parsedSfvs.Remove(file.Name);
                var refreshDue = _sfvParsedAt.TryGetValue(file.Name, out var parsedAt)
                    && DateTime.UtcNow - parsedAt >= TimeSpan.FromSeconds(30);
                _sfvSizes[file.Name] = file.Size;
                if ((!_parsedSfvs.Contains(file.Name) || refreshDue) && !_parsingSfvs.Contains(file.Name))
                    _pendingSfvs[file.Name] = (serverId, file.FullPath);
            }
        }

        // The listing's NEGATIVE half: anything this site owned and no longer lists
        // is gone from it. A nuke marker aborts the walk mid-directory and returns a
        // partial list, which must never be read as "the rest was deleted".
        if (!_isNuked)
        {
            var dropped = FileOwnershipReconciler.Prune(serverId, files, _fileOwnership, _fileInfos, _observedFileSizes, _serverFileCount, ConfirmedAfterListing);
            if (dropped.Count > 0)
            {
                foreach (var name in dropped) _fileActions.Remove(name);
                Log.Information("Spread: {Server} no longer lists {Count} file(s) it had before and no other site holds them — " +
                    "dropped from the race set ({Release}): {Files}",
                    serverConfig.Name, dropped.Count, ReleaseName, string.Join(", ", dropped));
            }
            // Same evidence rule as Prune: an empty listing proves nothing about one file.
            if (files.Count > 0)
            {
                var listed = files.Select(f => f.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
                _dupeHeld.RemoveWhere(k => k.dstId == serverId && !listed.Contains(k.fileName)
                    && !ConfirmedAfterListing(k.fileName));
            }
        }

        // Snapshot counts under ownership lock, then update progress outside it
        var owned = _serverFileCount.GetValueOrDefault(serverId);
        var total = ExpectedTotalNoLock();

        lock (_progressLock)
        {
            if (_siteProgress.TryGetValue(serverId, out var progress))
            {
                progress.FilesOwned = owned;
                progress.FilesTotal = total;
                // Actual race role, NOT "has files" — the old `owned > 0` test
                // reclassified every dest as a source the moment it received its
                // first file, which zeroed FilesDelivered in race history and
                // mislabeled roles in telemetry.
                progress.IsSource = _sourceServersField.Contains(serverId)
                    && (serverId == _primarySourceServerId || !IsReceivingSite(serverId) || _sitePathsRef?.ContainsKey(serverId) == false);
                progress.IsComplete = owned >= total && total > 0;
            }
        }

        ProgressChanged?.Invoke(this);
    }

    internal static readonly TimeSpan SfvMainPoolBudget = TimeSpan.FromSeconds(5);

    private async Task ParseSfvForCount(string serverId, string sfvPath, string relName)
    {
        try
        {
            using var readTimeout = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
            readTimeout.CancelAfter(TimeSpan.FromSeconds(15));
            var token = readTimeout.Token;
            // Main pool first, like the scan: the spread pool's logins carry FXP/relay transfers
            // that outlast this 15s budget (204 of ~640 SFV reads failed on 2026-10-20 waiting
            // for one while the scan, on the main pool, listed the same site fine).
            var mainPool = ResolveMainPool(serverId);
            var spreadPool = ResolveSpreadPool(serverId);
            if (mainPool == null && spreadPool == null) return;
            // Same rule as the scan: no new login once the race has ended; the read keeps token.
            var readStop = _backgroundReads?.StopToken ?? CancellationToken.None;
            using var borrowCts = CancellationTokenSource.CreateLinkedTokenSource(token, readStop);
            var pool = mainPool ?? spreadPool!;
            Func<CancellationToken, Task<PooledConnection>>? fallback = mainPool != null && spreadPool != null
                ? t => { pool = spreadPool; return spreadPool.BorrowFor(FtpBorrowPurpose.Race, t); }
                : null;
            await using var conn = await PoolFallback.BorrowAsync(t => pool.BorrowFor(FtpBorrowPurpose.Race, t), fallback,
                SfvMainPoolBudget, borrowCts.Token);

            byte[] data;
            if (pool.UseCpsv)
                data = await CpsvDataHelper.DownloadFile(conn.Client, sfvPath, pool.ControlHost, token);
            else
            {
                using var ms = new MemoryStream();
                if (!await conn.Client.DownloadStream(ms, sfvPath, token: token))
                    throw new IOException("SFV transfer did not complete");
                data = ms.ToArray();
            }

            if (!readStop.IsCancellationRequested)
                ApplySfvInventory(relName, System.Text.Encoding.UTF8.GetString(data));
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "Failed to parse SFV from {Path}", sfvPath);
        }
        finally
        {
            lock (_ownershipLock) _parsingSfvs.Remove(relName);
        }
    }

    internal bool ApplySfvInventory(string relName, string content)
    {
        var prefix = relName.Contains('/') ? relName[..(relName.LastIndexOf('/') + 1)] : "";
        var entries = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { relName };
        var valid = true;
        lock (_ownershipLock)
        {
            foreach (var line in content.Split('\n'))
            {
                var trimmed = line.Trim();
                if (trimmed.Length == 0 || trimmed.StartsWith(';')) continue;
                var split = trimmed.LastIndexOfAny([' ', '\t']);
                if (split <= 0 || trimmed.Length - split - 1 != 8
                    || !uint.TryParse(trimmed[(split + 1)..], System.Globalization.NumberStyles.HexNumber,
                        System.Globalization.CultureInfo.InvariantCulture, out _)) { valid = false; continue; }
                var name = trimmed[..split].Trim().Replace('\\', '/');
                if (name.StartsWith('/') || name.Contains(':') || name.Split('/').Any(p => p == "..")) { valid = false; continue; }
                while (name.StartsWith("./", StringComparison.Ordinal)) name = name[2..];
                if (name.Length > 0) entries.Add(prefix + name);
            }
            // An SFV still being uploaded can be empty or end halfway through a
            // line. Preserve the prior inventory and keep it pending for a retry.
            if (!valid || entries.Count <= 1) { _parsedSfvs.Remove(relName); return false; }
            _sfvInventory[relName] = entries;
            _expectedFiles.Clear();
            foreach (var inventory in _sfvInventory.Values) _expectedFiles.UnionWith(inventory);
            _parsedSfvs.Add(relName);
            _sfvParsedAt[relName] = DateTime.UtcNow;
            _expectedFileCount = _expectedFiles.Count;

            // Files listed before the manifest arrived were admitted unchecked.
            var inventories = CurrentSfvInventoriesNoLock();
            var foreign = _fileInfos.Keys.Where(name => IsUndeclaredBySfv(name, inventories)).ToList();
            foreach (var name in foreign)
            {
                FileOwnershipReconciler.Forget(name, _fileOwnership, _fileInfos, _observedFileSizes, _serverFileCount);
                _fileActions.Remove(name);
                _dupeHeld.RemoveWhere(k => string.Equals(k.fileName, name, StringComparison.OrdinalIgnoreCase));
                _foreignFilesLogged.Add(name);
            }
            if (foreign.Count > 0)
                Log.Information("Spread: {Sfv} does not declare {Count} listed file(s) — dropped from the race set as foreign ({Release}): {Files}",
                    relName, foreign.Count, ReleaseName, string.Join(", ", foreign));
            return true;
        }
    }

    // A manifest whose size changed is pending a re-read, and the old inventory may be
    // the truncated one; it gates nothing until re-read. Called under _ownershipLock.
    private Dictionary<string, HashSet<string>> CurrentSfvInventoriesNoLock() =>
        _sfvInventory.Where(kv => _parsedSfvs.Contains(kv.Key))
            .ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// True when a parsed SFV in the file's own directory does not declare it and the
    /// file is the kind of payload that SFV does declare — another release's volumes
    /// listed inside this one's dir (siteb, 2026-10-26/27, three releases). The SFV,
    /// not the file name, is the authority: groups ship short names unrelated to the
    /// dir name. An nfo, a Sample/ dir or any extra the SFV never lists still races.
    /// </summary>
    internal static bool IsUndeclaredBySfv(string relName, IReadOnlyDictionary<string, HashSet<string>> inventories)
    {
        if (inventories.Count == 0) return false;
        var dir = DirectoryPrefix(relName);
        var kind = PayloadKind(relName);
        var covered = false;
        var sameKind = false;
        foreach (var (sfv, entries) in inventories)
        {
            if (!string.Equals(DirectoryPrefix(sfv), dir, StringComparison.OrdinalIgnoreCase)) continue;
            if (entries.Contains(relName)) return false;
            covered = true;
            sameKind = sameKind || entries.Any(entry => PayloadKind(entry) == kind);
        }
        return covered && sameKind;
    }

    private static string DirectoryPrefix(string relName)
    {
        var slash = relName.LastIndexOf('/');
        return slash < 0 ? "" : relName[..(slash + 1)];
    }

    // .rar, .r00-.r99, .s00-.s99 and .001-style splits are one archive set.
    private static string PayloadKind(string name)
    {
        var ext = Path.GetExtension(name).ToLowerInvariant();
        if (ext == ".rar") return ".rar";
        if (ext.Length == 4 && char.IsAsciiDigit(ext[2]) && char.IsAsciiDigit(ext[3])
            && (ext[1] is 'r' or 's' || char.IsAsciiDigit(ext[1])))
            return ".rar";
        return ext;
    }

    private bool HasExpectedFilesNoLock(string serverId) => _expectedFiles.All(name =>
        _fileOwnership.TryGetValue(name, out var owners) && owners.Contains(serverId));

    private int ExpectedTotalNoLock() => ResolveFileTotal(_expectedFileCount,
        _fileInfos.Count + _expectedFiles.Count(name => !_fileInfos.ContainsKey(name)));

    private void CreditDeliveryNoLock(string fileName, long size, string dstId, bool wasDupe)
    {
        if (!wasDupe) _observedFileSizes[(fileName, dstId)] = size;
        RecordConfirmedDeliveryNoLock(fileName, dstId);
        if (_fileOwnership.TryGetValue(fileName, out var owners) && owners.Add(dstId))
        {
            _serverFileCount.TryGetValue(dstId, out var cnt);
            _serverFileCount[dstId] = cnt + 1;
        }
        if (wasDupe)
            _dupeHeld.Add((fileName, dstId));
        else
        {
            _dupeHeld.Remove((fileName, dstId));
            _destDelivered.TryGetValue(dstId, out var dd);
            _destDelivered[dstId] = dd + 1;
        }
        _serversWithSuccessfulTransfer.Add(dstId);
        // A single success proves the dest is working — clear any
        // accumulated failure count + backoff window so future
        // transient 550s don't immediately re-trigger the ladder.
        _destFailureCount.Remove(dstId);
        _destRetryAt.Remove(dstId);
    }

    private void RecordConfirmedDeliveryNoLock(string fileName, string dstId)
    {
        _transferConfirmedEpoch[(fileName, dstId)] = ++_ownershipEpoch;
        _deliveryEpoch[dstId] = _ownershipEpoch;
        _lastDeliveryAt = DateTime.UtcNow;
    }

    /// <summary>True while some destination's latest delivery is newer than every listing
    /// applied for it, bounded by <see cref="ParkEvidenceWait"/> so a site whose scans keep
    /// failing cannot hold the race slot.</summary>
    internal bool DeliveryAwaitingListing(DateTime now)
    {
        lock (_ownershipLock)
        {
            if (now - _lastDeliveryAt >= ParkEvidenceWait) return false;
            return _deliveryEpoch.Any(kv => _appliedListingEpoch.GetValueOrDefault(kv.Key, -1) < kv.Value);
        }
    }

    // A directory can be announced before its first file. A successful empty LIST
    // is not evidence of a partial release (which would bypass the queue TTL).
    // Use the bounded source probes, leaving owned partials to their own policy.
    internal bool TryDeferEmptySource(CancellationToken token)
    {
        lock (_ownershipLock)
        {
            if (!_sourceScanSucceeded || _fileInfos.Count != 0 || _partial.Directories.Count != 0)
                return false;
            token.ThrowIfCancellationRequested();
            if (_sourceProbeRetries < RaceLifetimePolicy.MaxSourceProbeRetries)
            {
                WaitingForFirstFile = true;
                WaitReason = $"Waiting for first release file ({_sourceProbeRetries + 1}/{RaceLifetimePolicy.MaxSourceProbeRetries})";
                State = SpreadJobState.Waiting;
            }
        }
        if (WaitingForFirstFile)
            Log.Information("Spread queued: {Reason}: {Release}", WaitReason, ReleaseName);
        else
            SetFailed("Source directory still has no eligible files after bounded retries");
        return true;
    }

    internal bool ShouldWaitForUploadRetry(bool waitingForRelease, bool waitingForAnnounce, bool poolsUnavailable) =>
        waitingForRelease && !waitingForAnnounce && !poolsUnavailable && _recheckTransferBeforeParking;

    internal bool HasPendingReleaseInventory()
    {
        lock (_ownershipLock)
        {
            // Inventory identity matters: an NFO/sample cannot stand in for a missing
            // SFV volume just because the total number of discovered files matches.
            return _expectedFiles.Any(name => !_fileOwnership.TryGetValue(name, out var owners) || owners.Count == 0)
                || _fileInfos.Count < _expectedFileCount
                || _fileInfos.Keys.Any(name => name.EndsWith(".sfv", StringComparison.OrdinalIgnoreCase)
                    && !_parsedSfvs.Contains(name))
                || _destHasMissingStub.Any(kv => kv.Value && (!IsRequestFill || HasDestinationOverride(kv.Key)));
        }
    }

    private (SpreadFileInfo file, string srcId, string dstId)? FindBestTransfer(
        Dictionary<string, string> sitePaths, SpreadScorer scorer)
    {
        _recheckTransferBeforeParking = false;
        RefreshLivePools();
        var elapsed = DateTime.UtcNow - StartedAt;

        // Read the pool registry once (volatile, replaced by UpdatePools). Used to
        // skip any server currently in a BNC cooldown: its pool has parked new
        // connections, so every Borrow routed through it throws "Server in BNC
        // cooldown" and ExecuteTransfer logs an FXP error. Pre-fix this hammered
        // 1,371 times in one day on siteb — every file of every queued race
        // re-attempted the dead route each pass. IsInCooldown auto-clears on the
        // next successful connect or when the 90s window expires, so candidates
        // resume on their own.
        var poolsSnap = _pools;

        // Pre-compute speed map OUTSIDE lock
        var maxSpeed = 1.0;
        foreach (var src in _pools.Keys)
        {
            foreach (var dst in _pools.Keys)
            {
                if (src == dst) continue;
                var speed = _speedTracker.GetAverageSpeed(src, dst);
                if (speed > maxSpeed) maxSpeed = speed;
            }
        }

        // Snapshot progress and failure data OUTSIDE ownership lock to avoid lock inversion
        Dictionary<string, int> activeTransferSnapshot;
        lock (_progressLock)
        {
            activeTransferSnapshot = _siteProgress.ToDictionary(kv => kv.Key, kv => kv.Value.ActiveTransfers);
        }

        Dictionary<(string, string, string), int> failureSnapshot;
        lock (_failureLock)
        {
            failureSnapshot = new(_failureCounts, _failureCounts.Comparer);
        }

        SpreadFileInfo? bestFile = null;
        string? bestSrc = null, bestDst = null;
        int bestScore = -1;
        var candidateCount = 0;
        var skippedDownloadOnly = 0;
        var skippedNeverSource = 0;
        var skippedAffil = 0;
        var skippedSlots = 0;
        var skippedFailures = 0;
        var skippedBackoff = 0;
        var skippedCooldown = 0;
        // How many (file, src, dst) triples actually reached the destination rules
        // this pass. Zero means every candidate was dropped at a SOURCE-side check
        // (credit-denied / pool cooldown), so the pass examined no destination and
        // proves nothing about them — see _lastPassDestsEvaluated.
        var destsEvaluated = 0;
        Dictionary<string, DateTime> retrySnapshot;
        lock (_ownershipLock) retrySnapshot = new Dictionary<string, DateTime>(_destRetryAt);
        var now = DateTime.UtcNow;
        var skippedOwned = 0;

        lock (_ownershipLock)
        {
            if (_fileInfos.Count == 0)
            {
                Log.Debug("FindBestTransfer: _fileInfos is empty — scan found no files");
                return null;
            }

            var maxFileSize = 1L;
            foreach (var fi in _fileInfos.Values)
                if (fi.Size > maxFileSize) maxFileSize = fi.Size;

            // SFV-first enforcement: find destinations that still need their SFV
            // glftpd requires the SFV before any rar/data files for zipscript tracking
            var sfvFile = _fileInfos.Keys.FirstOrDefault(f =>
                f.EndsWith(".sfv", StringComparison.OrdinalIgnoreCase));
            HashSet<string>? destsNeedingSfv = null;
            if (sfvFile != null && _fileOwnership.TryGetValue(sfvFile, out var sfvOwners))
            {
                destsNeedingSfv = new(StringComparer.Ordinal);
                foreach (var (dstId, _) in sitePaths)
                {
                    if (!sfvOwners.Contains(dstId))
                        destsNeedingSfv.Add(dstId);
                }
            }

            // Pre-build per-dest extension/basename sets for Unique/Similar checks
            Dictionary<string, HashSet<string>>? destExtensions = null;
            Dictionary<string, HashSet<string>>? destBaseNames = null;
            // Rules can change while the race is running; current dispatch decisions may
            // introduce Unique/Similar even when the original scan had no such action.
            {
                destExtensions = new(StringComparer.Ordinal);
                destBaseNames = new(StringComparer.Ordinal);
                foreach (var (fn, owners2) in _fileOwnership)
                {
                    foreach (var sid in owners2)
                    {
                        if (!destExtensions.TryGetValue(sid, out var exts))
                        {
                            exts = new(StringComparer.OrdinalIgnoreCase);
                            destExtensions[sid] = exts;
                        }
                        exts.Add(Path.GetExtension(fn));

                        if (!destBaseNames.TryGetValue(sid, out var bases))
                        {
                            bases = new(StringComparer.OrdinalIgnoreCase);
                            destBaseNames[sid] = bases;
                        }
                        bases.Add(Path.GetFileNameWithoutExtension(fn));
                    }
                }
            }

            foreach (var (fileName, owners) in _fileOwnership)
            {
                if (!_fileInfos.TryGetValue(fileName, out var fileInfo)) continue;

                foreach (var srcId in owners)
                {
                    // Dupe credit suppresses destination retries; it does not authorize
                    // relaying a possibly truncated file or reading its SFV as inventory.
                    if (_dupeHeld.Contains((fileName, srcId))) { skippedFailures++; continue; }

                    // Source parked for this race — out of credits, can't pull
                    // from it. Skip every (file, this-src, *) candidate.
                    if (_sourceCreditDenied.Contains(srcId)) { skippedFailures++; continue; }

                    // A relocation probe is resolving this source's current release
                    // directory. Launching another RETR now would use the same stale
                    // path that triggered the probe and needlessly discard two sessions.
                    if (_sourceMigrationPending.Contains(srcId)) { skippedFailures++; continue; }

                    // Source's pool is in a BNC cooldown — new connections are
                    // parked, so a Borrow would just throw. Skip every candidate
                    // pulling from it until the cooldown clears.
                    if (!poolsSnap.TryGetValue(srcId, out var srcPoolCd) || srcPoolCd.IsDisposed
                        || srcPoolCd.IsThrottled || _poolRetryAt.GetValueOrDefault(srcId) > now)
                    { skippedCooldown++; continue; }

                    foreach (var (dstId, dstBasePath) in sitePaths)
                    {
                        if (srcId == dstId) continue;
                        // Also protect old persisted fills that predate admission
                        // isolation, and extra sources discovered after admission.
                        if (IsRequestFill && !HasDestinationOverride(dstId)) continue;
                        destsEvaluated++;
                        if (owners.Contains(dstId)) { skippedOwned++; continue; }
                        if (_inFlightFiles.Contains((fileName, dstId)))
                        {
                            // It may settle and register a hold before the loop
                            // samples active slots. Select again before parking.
                            _recheckTransferBeforeParking = true;
                            skippedOwned++;
                            continue;
                        }
                        // A later non-empty listing revoked ownership. Retry once, never
                        // send the same version endlessly if the site discards uploads.
                        if (_confirmedSends.Exhausted(fileName, dstId, fileInfo.Size))
                        {
                            LastError ??= "Destination did not retain a file after two confirmed FXP transfers.";
                            skippedFailures++;
                            continue;
                        }

                        // Dest's pool is in a BNC cooldown — can't open a data/
                        // control connection to receive. Skip until it clears.
                        if (!poolsSnap.TryGetValue(dstId, out var dstPoolCd) || dstPoolCd.IsDisposed
                            || dstPoolCd.IsThrottled || _poolRetryAt.GetValueOrDefault(dstId) > now)
                        { skippedCooldown++; continue; }

                        // Per-destination backoff. The dest recently failed and
                        // is parked until retryAt; MaxValue means dropped from
                        // this race entirely (blew the backoff ladder).
                        if (retrySnapshot.TryGetValue(dstId, out var until)
                            && CandidatePredicates.DestInBackoff(until, now))
                        { skippedBackoff++; continue; }

                        // Issue #6: if dirscript already denied any prefix of
                        // this dest's base path during the current job, don't
                        // try again — dirscript is deterministic and re-MKDing
                        // just spams 553 "Denied by dirscript" warnings.
                        // Treated identically to a backoff skip — UNLESS a scan
                        // has since confirmed the dir exists (another racer
                        // created it): then CWD succeeds without any MKD and a
                        // fill-only dest can receive (SITEC accepted 51 files
                        // into a pre-existing dir while denying every MKD).
                        // ...and that confirmation is BOUNDED by the dest's own MKD
                        // denials on this path — a dir confirmed by an earlier scan can
                        // be gone by the time we transfer (nuke/cleanup), and an add-only
                        // confirmation then re-admits the dest forever. See
                        // CandidatePredicates.MaxMkdDenialsWithDirConfirmed.
                        if (_destDirscriptDenied.TryGetValue(dstId, out var deniedSet)
                            && CandidatePredicates.DirscriptBlockedAfterOverride(
                                dstBasePath, deniedSet,
                                _destDirConfirmed.Contains(dstId),
                                _destMkdDenials.GetValueOrDefault((dstId, dstBasePath))))
                        { skippedBackoff++; continue; }

                        // SFV-first: block non-SFV files until SFV is delivered to this dest
                        if (destsNeedingSfv != null
                            && CandidatePredicates.SfvFirstBlocked(fileName, destsNeedingSfv.Contains(dstId)))
                            continue;

                        var dstConfig = _serverConfigs[dstId];
                        if (dstConfig.SpreadSite.DownloadOnly) { skippedDownloadOnly++; continue; }
                        // Mirror of DownloadOnly on the source side.
                        if (_serverConfigs[srcId].SpreadSite.NeverSource) { skippedNeverSource++; continue; }
                        if (LiveSpreadPolicy.IsAffiliated(dstConfig, ReleaseName)) { skippedAffil++; continue; }
                        var srcAction = LiveSpreadPolicy.FileAction(_skiplist, _serverConfigs[srcId], _spreadConfig, Section, ReleaseName, fileName, IsRequestFill);
                        var skipAction = LiveSpreadPolicy.FileAction(_skiplist, dstConfig, _spreadConfig, Section, ReleaseName, fileName, IsRequestFill);
                        if (srcAction == SkiplistAction.Deny || skipAction == SkiplistAction.Deny) continue;

                        // Check slots from snapshot (no nested lock)
                        var dstActive = activeTransferSnapshot.GetValueOrDefault(dstId);
                        var srcActive = activeTransferSnapshot.GetValueOrDefault(srcId);
                        if (CandidatePredicates.SlotsFull(dstActive, dstConfig.SpreadSite.MaxUploadSlots,
                                srcActive, _serverConfigs[srcId].SpreadSite.MaxDownloadSlots))
                        { skippedSlots++; continue; }

                        // Check Unique/Similar skiplist actions (O(1) via pre-built sets)
                        if (skipAction is SkiplistAction.Unique or SkiplistAction.Similar)
                        {
                            if (skipAction == SkiplistAction.Unique)
                            {
                                var ext = Path.GetExtension(fileName);
                                if (destExtensions!.TryGetValue(dstId, out var exts) && exts.Contains(ext))
                                    continue;
                            }
                            else if (skipAction == SkiplistAction.Similar)
                            {
                                var baseName = Path.GetFileNameWithoutExtension(fileName);
                                if (destBaseNames!.TryGetValue(dstId, out var bases) && bases.Contains(baseName))
                                    continue;
                            }
                        }

                        // Per-pair retry cap (cbftp's MAX_SINGLE_PAIR_FILE_TRANSFER_ATTEMPTS).
                        failureSnapshot.TryGetValue((fileName, srcId, dstId), out var pairFails);
                        if (CandidatePredicates.PairRetryCapped(pairFails))
                        { skippedFailures++; continue; }

                        // Per-file global retry cap (cbftp's MAX_TRANSFER_ATTEMPTS_BEFORE_SKIP = 7).
                        // Sum failures across all src->dst pairs for this filename. Without this
                        // cap, a file that hates every route can churn forever, eating slots
                        // away from files that could succeed.
                        var fileTotalFails = 0;
                        foreach (var kv in failureSnapshot)
                        {
                            if (string.Equals(kv.Key.Item1, fileName, StringComparison.OrdinalIgnoreCase))
                                fileTotalFails += kv.Value;
                        }
                        if (CandidatePredicates.FileRetryCapped(fileTotalFails))
                        { skippedFailures++; continue; }

                        // Only a hold on an otherwise viable transfer is reason to
                        // keep the slot. A completed file, a blocked destination or
                        // a spent retry budget must still let an incomplete race yield.
                        if (_uploadRetryAt.GetValueOrDefault((fileName, dstId)) > now
                            || _completionBackoff.GetValueOrDefault((srcId, dstId)).RetryAt > now)
                        {
                            _recheckTransferBeforeParking = true;
                            skippedBackoff++;
                            continue;
                        }

                        candidateCount++;

                        var ownedPercent = _pools.Count > 0
                            ? owners.Count / (double)_pools.Count
                            : 0;

                        var score = scorer.Score(fileInfo, srcId, dstId,
                            dstConfig.SpreadSite.Priority, ownedPercent,
                            maxFileSize, maxSpeed, elapsed, Mode,
                            priorFailures: pairFails);

                        // Track best inline — no list allocation
                        if (score > bestScore || (score == bestScore && Random.Shared.Next(2) == 0))
                        {
                            bestScore = score;
                            bestFile = fileInfo;
                            bestSrc = srcId;
                            bestDst = dstId;
                        }
                    }
                }
            }
        }

        _lastPassDestsEvaluated = destsEvaluated;

        if (bestFile == null || bestSrc == null || bestDst == null)
        {
            if (_fileInfos.Count > 0 && candidateCount == 0)
            {
                var summary = $"owned={skippedOwned} downloadOnly={skippedDownloadOnly} neverSource={skippedNeverSource} affil={skippedAffil} " +
                              $"slots={skippedSlots} failures={skippedFailures} backoff/dirscript={skippedBackoff} cooldown={skippedCooldown}";
                _lastSkipSummary = summary;
                // Information (rate-limited), was Debug — invisible stalls hid a
                // zero-dispatch regression for hours.
                if ((DateTime.UtcNow - _lastSkipLogAt).TotalSeconds >= 30)
                {
                    _lastSkipLogAt = DateTime.UtcNow;
                    Log.Information("FindBestTransfer: {Files} files, 0 candidates ({Summary}) — {Release}",
                        _fileInfos.Count, summary, ReleaseName);
                }
                if (skippedSlots > 0 && skippedOwned == 0)
                    Log.Debug("FindBestTransfer slot details: {SlotInfo}",
                        string.Join(", ", activeTransferSnapshot.Select(kv =>
                        {
                            var cfg = _serverConfigs.GetValueOrDefault(kv.Key);
                            return $"{cfg?.Name ?? kv.Key}: active={kv.Value} up={cfg?.SpreadSite.MaxUploadSlots} down={cfg?.SpreadSite.MaxDownloadSlots}";
                        })));
            }
            return null;
        }
        return (bestFile, bestSrc, bestDst);
    }

    private static BorrowStarvationDiagnoser.PoolState SnapshotPool(FtpConnectionPool p) =>
        new(p.IsInCooldown, p.IsExhausted, p.TotalCreated, p.ActiveCount, p.EffectiveMaxSize,
            p.IsInLoginGateBackoff, p.IsHostUnreachable);

    // A candidate can wait behind another transfer for tens of seconds.
    // Recheck after each wait, before spending logins or sending commands.
    // This task already owns the file's in-flight slot.
    private bool CanStartQueuedTransfer(SpreadFileInfo file, string srcId, string dstId)
    {
        lock (_ownershipLock)
        {
            var now = DateTime.UtcNow;
            return !_sourceMigrationPending.Contains(srcId) && !_sourceMigratedAway.Contains(srcId)
                && !_sourceCreditDenied.Contains(srcId) && !_dupeHeld.Contains((file.Name, srcId))
                && _fileOwnership.TryGetValue(file.Name, out var owners)
                && owners.Contains(srcId) && !owners.Contains(dstId)
                && _fileInfos.TryGetValue(file.Name, out var current) && current.Size == file.Size
                && _poolRetryAt.GetValueOrDefault(srcId) <= now && _poolRetryAt.GetValueOrDefault(dstId) <= now
                && _destRetryAt.GetValueOrDefault(dstId) <= now
                && _uploadRetryAt.GetValueOrDefault((file.Name, dstId)) <= now
                && _completionBackoff.GetValueOrDefault((srcId, dstId)).RetryAt <= now;
        }
    }

    private async Task ExecuteTransfer(SpreadFileInfo file, string srcId, string dstId,
        string dstBasePath, CancellationToken ct, CancellationToken jobToken, Action? armTransferCeiling = null)
    {
        var srcPool = ResolveSpreadPool(srcId);
        var dstPool = ResolveSpreadPool(dstId);
        var mode = FxpModeDetector.RaceMode(srcPool?.UseCpsv == true, dstPool?.UseCpsv == true);

        // Slots already claimed by TryClaimSlots

        PooledConnection? srcConn = null;
        PooledConnection? dstConn = null;
        IAsyncDisposable? gates = null;
        IDisposable? tracked = null;
        ActiveTransferInfo? info = null;
        var transferProtocolStarted = false;
        var startTime = DateTime.UtcNow;

        try
        {
            if (srcPool == null || dstPool == null) return;
            if (KnownNuked(srcId) || KnownNuked(dstId)) return;
            // Check BOTH endpoints before any peer borrow (including its NOOP probe).
            srcPool.ThrowIfTrustPending();
            dstPool.ThrowIfTrustPending();
            // Acquire global per-server gates BEFORE borrowing the connection pool.
            // The gate cap is enforced across ALL concurrent jobs and auto-tightens
            // when a BNC's 530 reveals its login cap. Doing this before Borrow means
            // we don't even ask the pool until BNC has slot headroom — eliminates
            // the burst of 530s that triggered today's GnuTLS native crashes.
            if (AcquireTransferGates != null)
            {
                try
                {
                    gates = await AcquireTransferGates(srcId, dstId, ct);
                }
                catch (TimeoutException tex)
                {
                    Log.Debug("Gate timeout for {File} ({Src}->{Dst}): {Msg} — rescheduling",
                        file.Name,
                        _serverConfigs.TryGetValue(srcId, out var sc) ? sc.Name : srcId,
                        _serverConfigs.TryGetValue(dstId, out var dc) ? dc.Name : dstId,
                        tex.Message);
                    // Not a real failure — the file gets re-scored on the next pass
                    // and another (file,src,dst) wins the gate.
                    return;
                }
            }

            if (!CanStartQueuedTransfer(file, srcId, dstId)) return;

            // Borrow with timeout — if pool is exhausted (all connections poisoned,
            // server refusing new ones due to ghost connections), Borrow blocks forever
            // on ReadAsync. Without a timeout, ActiveTransfers never decrements and
            // all slots appear permanently exhausted.
            using var borrowTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            borrowTimeout.CancelAfter(TimeSpan.FromSeconds(30));
            srcPool.ThrowIfTrustPending();
            dstPool.ThrowIfTrustPending();
            var srcTask = srcPool.BorrowFor(FtpBorrowPurpose.Race, borrowTimeout.Token);
            var dstTask = dstPool.BorrowFor(FtpBorrowPurpose.Race, borrowTimeout.Token);

            // Wait for both — if either throws we still want to extract the one that
            // succeeded so the finally block can dispose it and return it to the pool.
            // Previously `srcConn = await srcTask; dstConn = await dstTask;` would
            // orphan dstConn when srcTask threw, leaking a pool slot.
            try { await Task.WhenAll(srcTask, dstTask); }
            catch { /* fall through — extract via IsCompletedSuccessfully */ }

            if (srcTask.IsCompletedSuccessfully) srcConn = srcTask.Result;
            if (dstTask.IsCompletedSuccessfully) dstConn = dstTask.Result;

            // Account/site admission can reject a new login without throttling the
            // pool itself. Carry each endpoint's deadline into scheduling before
            // rethrowing either task: otherwise one immediate denial is retried for
            // every file on every pass (370 warnings in 26 seconds on 2026-10-29).
            // Attribute both failures independently; a pristine peer remains usable
            // and alternate routes must not inherit the other endpoint's hold.
            ParkForLoginHold(srcId, srcTask.Exception);
            ParkForLoginHold(dstId, dstTask.Exception);

            // If either side failed, rethrow its exception so the catch blocks below
            // run their failure bookkeeping. The succeeded side (if any) is now held
            // on srcConn/dstConn and will be disposed by the finally block.
            if (!srcTask.IsCompletedSuccessfully) await srcTask;
            if (!dstTask.IsCompletedSuccessfully) await dstTask;
            if (!CanStartQueuedTransfer(file, srcId, dstId)) return;
            if (KnownNuked(srcId) || KnownNuked(dstId)) return;

            var dstPath = dstBasePath.TrimEnd('/') + "/" + file.Name;
            // Derive the RETR path from the SOURCE's current release dir, never from the
            // canonical FullPath: that is whichever server observed the file FIRST and
            // goes stale the moment a source relocates (/incoming -> /recent) or an
            // alternate source is spliced in (v3.10.100).
            var srcPath = ResolveSourcePath(SourceBasePath(srcId), file);

            var transfer = new FxpTransfer();
            transfer.StateChanged += state =>
            {
                lock (_ownershipLock)
                {
                    if (state == TransferState.Transferring)
                        _uploadListingProgress[(file.Name, dstId)] = new() { OnGrowth = size => info?.ObserveRemoteSize(size) };
                    else
                        _uploadListingProgress.Remove((file.Name, dstId));
                }
            };
            // Defer directory creation until just before STOR — prevents empty dirs
            // when PASV/PORT negotiation or connection setup fails
            var dstClient = dstConn!.Client;
            var fileName = file.Name;
            transfer.BeforeStore = async storeCt =>
            {
                if (KnownNuked(srcId) || KnownNuked(dstId))
                    throw new InvalidOperationException(SpreadManager.NukeHoldMessage);
                await EnsureDirectoryExists(dstClient, dstId, dstBasePath, fileName, storeCt);
                if (KnownNuked(srcId) || KnownNuked(dstId))
                    throw new InvalidOperationException(SpreadManager.NukeHoldMessage);
                RecordUploadStart(dstId, dstBasePath, fileName, file.Size);
            };
            // The ceiling clock and the elapsed clock start together. Gates (45s each) and the
            // borrow (30s) are bounded separately; charging their queue time to this file let
            // a predecessor's runtime eat its budget (2026-10-01: "after 133s ... ceiling 180s").
            startTime = DateTime.UtcNow;
            armTransferCeiling?.Invoke();
            var progressInfo = info = new ActiveTransferInfo
            {
                Transport = "Direct FXP",
                FileName = file.Name,
                FileSize = file.Size,
                SourceName = _serverConfigs[srcId].Name,
                DestName = _serverConfigs[dstId].Name
            };
            // Released in finally: a transfer that THROWS (ceiling hit, TLS fault) used to
            // leave this entry behind, so the race's end-of-job drain waited its full 60s,
            // stale-slot detection saw a phantom tracked transfer, and the dashboard showed
            // a transfer that no longer existed.
            tracked = TrackActiveTransfer($"{file.Name}|{srcId}->{dstId}", progressInfo);

            // TYPE I is sent inside FxpTransfer — don't send it here too
            // (double TYPE I causes response queue desync on BNC servers)

            transferProtocolStarted = true;
            var ok = await transfer.ExecuteAsync(srcConn!, dstConn, srcPath, dstPath, mode,
                FxpModeDetector.RaceCompletionSeconds(_spreadConfig.TransferTimeoutSeconds, file.Size), ct,
                raceId: Id, srcServerId: srcId, dstServerId: dstId,
                fileSizeBytes: file.Size);

            if (transfer.DestinationUploadPending)
            {
                lock (_ownershipLock)
                    _uploadRetryAt[(file.Name, dstId)] = DateTime.UtcNow + UploadRecheckDelay;
                _forceScan = true;
                return;
            }
            if (ok)
            {
                var duration = DateTime.UtcNow - startTime;
                // Don't pollute speed stats with dupe-skips — no bytes flowed.
                // The file IS on the destination (glftpd's dupescript rejected
                // our STOR because it already exists), so we still count it as
                // owned for race-completion bookkeeping.
                if (!transfer.WasDupe)
                {
                    _speedTracker.RecordTransfer(srcId, dstId, file.Size, duration);
                    // Direct data never crosses this PC. Count a file only after
                    // both servers confirm completion, never an in-flight estimate.
                    lock (_progressLock)
                    {
                        var site = _siteProgress[dstId];
                        site.BytesTransferred += Math.Max(0, file.Size);
                        if (duration.TotalSeconds > 0) site.SpeedBps = file.Size / duration.TotalSeconds;
                    }
                }

                lock (_ownershipLock)
                {
                    _confirmedSends.Record(file.Name, dstId, file.Size);
                    if (!transfer.WasDupe) _completionBackoff.Remove((srcId, dstId));
                    CreditDeliveryNoLock(file.Name, file.Size, dstId, transfer.WasDupe);
                }
                RecordUploadedFile(dstId, dstBasePath, file.Name, file.Size, transfer.WasDupe);
                _forceScan = true; // Rescan — new files likely appeared on source from other racers
                if (transfer.WasDupe)
                    Log.Information("FXP dupe-skip: {File} ({Src} -> {Dst}) — already on dest",
                        file.Name, _serverConfigs[srcId].Name, _serverConfigs[dstId].Name);
                else
                    Log.Information("FXP complete: {File} ({Src} -> {Dst})", file.Name,
                        _serverConfigs[srcId].Name, _serverConfigs[dstId].Name);
            }
            else
            {
                // mkdir filter denied (path-filter / dirscript). The 550 came back on the
                // control channel — no data channel opened, both connections are clean, and
                // the denial is deterministic. FAIL FAST: return now so the finally returns
                // both connections to the pool UN-poisoned, with no backoff ladder and no
                // per-file retry bump. The dest was already dropped for this release in
                // EnsureDirectoryExists, so a filter-rejected release can't hold up the race.
                // (StopRaceOnMkdDenied governs whether the section is also blacklisted.)
                if (MkdFailureClassifier.IsExpectedReleaseScopedDenial(transfer.ErrorMessage))
                {
                    Log.Information("Spread: {Dst} mkdir denied [{Section}] {File} — fast-skip, " +
                        "dropped for this release (no poison, no backoff)",
                        _serverConfigs.TryGetValue(dstId, out var cmk) ? cmk.Name : dstId, Section, file.Name);
                    return;
                }

                // Poison connections after failed transfer — FluentFTP.GnuTLS has a bug
                // where GnuTlsRecordSend error codes (-10 etc.) corrupt the session state
                // internally. The managed ArgumentOutOfRangeException is caught, but the
                // native GnuTLS session is left in an invalid state. If these connections
                // are returned to the pool, the next borrower will crash in Read() with an
                // unrecoverable native exception that kills the process.
                //
                // v3.6 Phase 3a: attribute the poison to the side that actually failed
                // (FxpTransfer.FaultSide) instead of always poisoning both. A clean
                // one-sided protocol failure (STOR 5xx ⇒ dest, RETR 5xx ⇒ source)
                // leaves the blameless peer's session intact, so poisoning it forced a
                // needless reconnect (burning a login, feeding the BNC cooldown).
                // Ambiguous/data/TLS failures stay None ⇒ Both (never under-poison a
                // possibly-corrupt session). Spread pools validate-on-borrow as a
                // safety net for any mis-narrowed connection.
                ApplyPoisonAttribution(transfer, srcConn, dstConn);
                LastError = "Direct FXP failed. Relay is disabled for races. " + transfer.ErrorMessage;

                Log.Warning("FXP failed: {File} ({Src} -> {Dst}): {Error}", file.Name,
                    _serverConfigs[srcId].Name, _serverConfigs[dstId].Name, transfer.ErrorMessage);
                if (RecordTransferFailure(transfer, file.Name, srcId, dstId, DateTime.UtcNow))
                    return;

                // Permanent UPLOAD denial (STOR 553 "no upload rights" /
                // path-filter)? The account can't write to this dest tree at all
                // — retrying is futile. Drop the dest for this race immediately
                // (in-race guard) AND blacklist (dst, section) so future races
                // skip it. Observed 2026-05-22: 119 SITEC->siteb STOR failures
                // because siteb is leech-only; each was retried to the cap.
                if (MkdFailureClassifier.IsPermanentUploadDenial(transfer.ErrorMessage))
                {
                    // In-race guard: add this dest's base path to the denied set so
                    // FindBestTransfer stops picking it for every remaining file.
                    lock (_ownershipLock)
                    {
                        if (!_destDirscriptDenied.TryGetValue(dstId, out var set))
                        {
                            set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                            _destDirscriptDenied[dstId] = set;
                        }
                        set.Add(dstBasePath);
                    }
                    // Persistent blacklist so future races skip (dst, section).
                    if (_blacklist != null)
                    {
                        var dn = _serverConfigs.TryGetValue(dstId, out var c2) ? c2.Name : dstId;
                        _blacklist.RecordPermanentFailure(dstId, dn, Section, dstBasePath,
                            transfer.ErrorMessage ?? "upload denied");
                    }
                    Log.Information("Spread: {Dst} permanently can't receive [{Section}] (upload denied) — " +
                        "dropped for this race + blacklisted",
                        _serverConfigs.TryGetValue(dstId, out var c3) ? c3.Name : dstId, Section);
                }

                // Source out of credits (RETR 550 Insufficient credits)? This is
                // a SOURCE-side condition — every file pulled from this source
                // will fail identically and credits won't return mid-race. Park
                // the source for the rest of the race so FindBestTransfer stops
                // routing through it, rather than laddering the (blameless) dest
                // toward a 5-failure drop. Not persisted: credits come back.
                if (MkdFailureClassifier.IsCreditExhaustion(transfer.ErrorMessage))
                {
                    bool firstTime;
                    lock (_ownershipLock) firstTime = _sourceCreditDenied.Add(srcId);
                    if (firstTime)
                        Log.Warning("Spread: source {Src} out of credits ([{Section}]) — parking as a " +
                            "transfer source for this race — {Error}",
                            _serverConfigs.TryGetValue(srcId, out var sc) ? sc.Name : srcId, Section,
                            transfer.ErrorMessage);
                    _forceScan = true;
                }
                else if (_spreadConfig.AlternateSourceSearch &&
                         MkdFailureClassifier.IsSourceFileMissing(transfer.ErrorMessage))
                {
                    // Source 550'd "no such file" — it may have moved the release off
                    // mid-race. Don't punish the (blameless) dest; confirm + fail over.
                    _ = HandleSourceMigration(srcId, _cts.Token, file, srcPath);
                    _forceScan = true;
                }
                else
                {
                    // Push the dest onto the backoff ladder. Both MKD and FXP
                    // failures flow through here — a destination whose data
                    // channel keeps dying (GnuTLS corruption, BNC dropouts)
                    // deserves the same adaptive pause as one that rejects MKD.
                    // _failureCounts (per file/src/dst) is the per-pair retry
                    // limit; _destFailureCount is the per-dest backoff schedule.
                    RegisterDestFailure(dstId, dstBasePath, transfer.ErrorMessage,
                        IsMkdError(transfer.ErrorMessage));
                }
            }
        }
        catch (OperationCanceledException) when (FxpFailurePolicy.ClassifyCancellation(
            jobToken.IsCancellationRequested, ct.IsCancellationRequested, transferProtocolStarted)
            == FxpCancellation.JobCancelled)
        {
            // Race stopped — don't log as error
            if (FxpFailurePolicy.ShouldPoisonPeers(transferProtocolStarted))
            {
                if (srcConn != null) srcConn.Poison("FXP job cancelled mid-transfer");
                if (dstConn != null) dstConn.Poison("FXP job cancelled mid-transfer");
            }
        }
        catch (OperationCanceledException ex) when (transferProtocolStarted)
        {
            // The transfer's OWN deadline fired mid-command (the per-transfer ceiling or
            // FxpTransfer's relay timeout) while the race kept going. A stalled data
            // channel is NOT this: CpsvDataHelper throws DataChannelTimeoutException for
            // it, which FxpTransfer reports as an ordinary failure (v3.10.141 — an 11s TLS
            // stall was logged here as hitting the 180s ceiling). Both sessions are
            // mid-command, and the file genuinely failed on this pair — count it so the
            // per-pair retry limit applies instead of re-picking it forever at two logins
            // per attempt.
            if (srcConn != null) srcConn.Poison("FXP transfer deadline hit mid-transfer");
            if (dstConn != null) dstConn.Poison("FXP transfer deadline hit mid-transfer");
            int attempts;
            lock (_failureLock)
            {
                var failKey = (file.Name, srcId, dstId);
                _failureCounts.TryGetValue(failKey, out var count);
                _failureCounts[failKey] = attempts = count + 1;
            }
            // The outer deadline can also leave STOR pending. Apply the same
            // recheck without charging the failure twice.
            if (ct.IsCancellationRequested)
                HoldUnconfirmedUpload(file.Name, srcId, dstId, DateTime.UtcNow);
            // Direct races observe growth via LIST but cannot measure bytes on the wire.
            string moved;
            long movedBytes;
            lock (_progressLock)
            {
                movedBytes = info?.BytesTransferred ?? 0;
                moved = mode == FxpMode.Relay || movedBytes > 0 ? $"{movedBytes}" : "unmeasured";
            }
            var deadline = FxpFailurePolicy.DescribeTransferDeadline(ex, ct.IsCancellationRequested,
                mode, movedBytes, _spreadConfig.TransferTimeoutSeconds,
                FxpFailurePolicy.RaceTransferCeiling(_spreadConfig.TransferTimeoutSeconds, file.Size));
            var outcome = ex is RelayDurationExceededException || ct.IsCancellationRequested
                ? "timed out" : "cancelled";
            Log.Warning("FXP transfer {Outcome}: {File} ({Src} -> {Dst}) after {Elapsed:F0}s, " +
                "bytes moved {Moved} of {Size} ({Mode}, {Deadline}, attempt {Attempt} on this pair)",
                outcome, file.Name, _serverConfigs[srcId].Name, _serverConfigs[dstId].Name,
                (DateTime.UtcNow - startTime).TotalSeconds, moved, file.Size, mode,
                deadline, attempts);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Per-transfer ceiling fired while still queued on gates/borrow. No command was
            // issued, so any borrowed peer is pristine and the file is simply rescored.
            Log.Information("FXP setup deferred: {File} ({Src} -> {Dst}) — transfer ceiling reached before the pair was ready",
                file.Name, _serverConfigs[srcId].Name, _serverConfigs[dstId].Name);
        }
        catch (OperationCanceledException)
        {
            // Borrow timeout — the pool could not hand out a connection within 30s.
            // The reason varies (cooldown / empty / at capacity / login cap) and is
            // read off the pool below rather than assumed.
            // Deliberately does NOT bump _failureCounts: the transfer never
            // started, so this is pool congestion, not a problem with the FILE.
            // Counting these burned the pair (4) / file (7) retry budgets during
            // login-cap storms and permanently blocked the last few files of a
            // race (My.Family 2026-06-10: 25 min of borrow timeouts on 5 files
            // → 19/22 partial → wipe). Mirrors the gate-timeout handling above:
            // the file simply gets re-scored on the next pass.
            // Report the cause from the pools' own counters. The message used to
            // assert "pool exhausted / ghost connections (try !username)" for every
            // one of these, which contradicted the login-cap lines printed right
            // beside it and sent 194 SITEC timeouts a day chasing the wrong subsystem.
            var srcName = _serverConfigs[srcId].Name;
            var dstName = _serverConfigs[dstId].Name;
            if (srcPool != null && dstPool != null)
                Log.Warning("FXP borrow timeout: {File} ({Src} -> {Dst}) — {Cause}",
                    file.Name, srcName, dstName,
                    BorrowStarvationDiagnoser.DescribeBorrowFailure(
                        srcName, SnapshotPool(srcPool), srcConn != null,
                        dstName, SnapshotPool(dstPool), dstConn != null));
            // Congestion (no login permit free), NOT corruption. The borrow timed
            // out DURING Borrow, before any STOR/RETR — so the surviving peer (if
            // any) never touched its GnuTLS data channel and is pristine. Do NOT
            // poison it: poisoning forced a Discard -> quarantine -> _created
            // decrement that collapsed the spread pool toward 0 -> reinit/login-cap
            // churn. On 2026-06-24 this turned 319 siteb->sited borrow timeouts
            // into 2354 poison-discards (88% of all quarantines) against only ~14
            // real transfer failures. Leaving Poisoned=false lets the finally
            // Return the live connection to the pool for the next pass. (Genuine
            // mid-transfer GnuTLS corruption is still poisoned by the generic catch
            // below and by ApplyPoisonAttribution.)
        }
        catch (Exception ex)
        {
            // BNC cooldown thrown at Borrow time (a server entered cooldown between
            // the FindBestTransfer scan that picked this route and this execute).
            // FindBestTransfer skips cooled-down servers, so this is a rare scan/
            // execute race, not a real transfer failure — no connection was even
            // borrowed (srcConn/dstConn are null, nothing to poison). Log quietly
            // so it doesn't masquerade as an FXP error. The route resumes once the
            // cooldown clears.
            if (ex is CertificateTrustPendingException && !transferProtocolStarted)
            {
                ParkForTrust(srcId, srcPool);
                ParkForTrust(dstId, dstPool);
            }
            else if (!transferProtocolStarted && FxpFailurePolicy.FindLoginHold(ex) != null)
            {
                // The failed borrow's deadline was recorded above. Admission was
                // denied before protocol began, so this is not a file/transfer fault.
                Log.Debug("FXP deferred for account admission: {File} ({Src} -> {Dst})", file.Name, srcId, dstId);
            }
            else if (ex is ObjectDisposedException && !transferProtocolStarted)
            {
                lock (_ownershipLock)
                {
                    _poolRetryAt[srcId] = DateTime.UtcNow.AddSeconds(5);
                    _poolRetryAt[dstId] = DateTime.UtcNow.AddSeconds(5);
                }
                Log.Debug("FXP deferred while a server reconnects: {File} ({Src} -> {Dst})", file.Name, srcId, dstId);
            }
            else if (ex is InvalidOperationException &&
                ex.Message.Contains("BNC cooldown", StringComparison.OrdinalIgnoreCase))
            {
                Log.Debug("FXP deferred (BNC cooldown): {File} ({Src} -> {Dst})", file.Name, srcId, dstId);
            }
            else if (!transferProtocolStarted && FxpFailurePolicy.IsExpectedSetupDeferral(ex))
            {
                // Borrow/setup never reached TYPE/PASV/CPSV/STOR/RETR. The pool already
                // recorded the exhaustion/login-pressure event and the file will be
                // rescored, so don't duplicate it as a transfer warning with another
                // full stack trace.
                Log.Information("FXP setup deferred: {File} ({Src} -> {Dst}) — {Error}; {Cause}",
                    file.Name, srcId, dstId, ex.Message,
                    BorrowStarvationDiagnoser.DescribeBorrowFailure(
                        _serverConfigs[srcId].Name, SnapshotPool(srcPool!), srcConn != null,
                        _serverConfigs[dstId].Name, SnapshotPool(dstPool!), dstConn != null));
            }
            else
            {
                Log.Warning(ex, "FXP transfer error: {File} ({Src} -> {Dst})", file.Name, srcId, dstId);
            }

            // A peer borrowed before the other pool failed has not issued a single FTP
            // command and is pristine. Poison only after transfer protocol actually
            // began; otherwise a one-sided pool exhaustion collapses the healthy pool too.
            if (FxpFailurePolicy.ShouldPoisonPeers(transferProtocolStarted))
            {
                if (srcConn != null) srcConn.Poison($"FXP transfer error after protocol began: {ex.GetType().Name}");
                if (dstConn != null) dstConn.Poison($"FXP transfer error after protocol began: {ex.GetType().Name}");
            }
        }
        finally
        {
            // Keep the drain entry until success/failure ownership bookkeeping
            // finishes; final outcome snapshots must not race that publication.
            lock (_ownershipLock) _uploadListingProgress.Remove((file.Name, dstId));
            tracked?.Dispose();
            if (srcConn != null) await srcConn.DisposeAsync();
            if (dstConn != null) await dstConn.DisposeAsync();

            // Release global gates AFTER pool connections — keeps the BNC slot
            // accounting accurate (a returned-to-pool connection still occupies
            // a BNC login until the pool actually closes it on rotation).
            if (gates != null)
            {
                try { await gates.DisposeAsync(); } catch { }
            }

            lock (_ownershipLock)
            {
                _inFlightFiles.Remove((file.Name, dstId));
            }
            lock (_progressLock)
            {
                _siteProgress[srcId].ActiveTransfers--;
                _siteProgress[dstId].ActiveTransfers--;
            }

            ProgressChanged?.Invoke(this);
        }
    }

    private void ParkForLoginHold(string serverId, Exception? exception)
    {
        if (FxpFailurePolicy.FindLoginHold(exception) is not { } held) return;
        var now = DateTime.UtcNow;
        // An unavailable admission store has no deadline; do not hot-loop or
        // permanently drop the route. The race idle allowance remains bounded.
        var retryAt = held.RetryAtUtc is { } requested && requested > now ? requested : now.AddSeconds(30);
        lock (_ownershipLock)
        {
            if (_poolRetryAt.GetValueOrDefault(serverId) >= retryAt) return;
            _poolRetryAt[serverId] = retryAt;
        }
        Log.Information("FXP account admission deferred for {ServerId} until {RetryAt}: {Reason}",
            serverId, retryAt, held.Message);
    }

    private void ParkForTrust(string serverId, FtpConnectionPool? pool)
    {
        if (pool?.IsTrustParked != true) return;
        bool log;
        lock (_ownershipLock)
        {
            _poolRetryAt[serverId] = DateTime.UtcNow.AddSeconds(30);
            log = _trustParkingLogged.Add(serverId);
        }
        if (log) Log.Information("FXP parked for a local certificate decision: {ServerId}", serverId);
    }

    /// <summary>
    /// Confirm a suspected source migration (RETR 550 not-found), purge the dead
    /// source's ownership, and — if no remaining source holds the missing files —
    /// search connected sites for an alternate source and splice it (its spread pool +
    /// scan path) into the running race. Nuke-guarded; single-flighted.
    /// </summary>
    private Task HandleSourceMigration(string srcId, CancellationToken ct, SpreadFileInfo? failedFile = null, string? failedPath = null)
    {
        lock (_migrationLock)
        {
            if (_migrationClosed || _migrationReads.IsStopped || ct.IsCancellationRequested)
                return Task.CompletedTask;
            if (_sourceMigrationTask is { IsCompleted: false }) return _sourceMigrationTask;
            return _sourceMigrationTask = HandleSourceMigrationCore(srcId, ct, _migrationReads.StopToken, failedFile, failedPath);
        }
    }

    private async Task HandleSourceMigrationCore(string srcId, CancellationToken ct, CancellationToken readStop,
        SpreadFileInfo? failedFile, string? failedPath)
    {
        if (_isNuked) return;
        if (Interlocked.CompareExchange(ref _failoverInFlight, 1, 0) != 0) return; // already running
        var markedPending = false;
        try
        {
            lock (_ownershipLock)
            {
                if (_sourceMigratedAway.Contains(srcId)) return; // already handled
                markedPending = _sourceMigrationPending.Add(srcId);
            }

            var srcPath = SourceBasePath(srcId);
            if (srcPath == null) return;
            // A concurrent transfer can finish after another probe already switched paths.
            if (failedFile != null && ResolveSourcePath(srcPath, failedFile) != failedPath) return;
            var srcName = _serverConfigs.TryGetValue(srcId, out var sc0) ? sc0.Name : srcId;

            // 1. Confirming re-probe: does the source still have its release dir?
            var oldDirPresent = await SourceStillHasRelease(srcId, srcPath, ct, readStop);
            readStop.ThrowIfCancellationRequested();

            // 1b. glftpd MOVES a finished release between sections (/incoming/x -> /recent/x)
            //     without deleting it. That is a relocation, not a loss: probe the same
            //     site's other candidate dirs before writing the source off. Without this
            //     the site was excluded from the alternate search below and the race was
            //     abandoned 0/22 with the release one directory over (v3.10.100).
            //     Probed even when the old dir still lists: a cross-filesystem move deletes
            //     the files before the dir, so RETR 550s while DirectoryExists is still true.
            //     Calling that "transient" kept RETRing vanished files until the next scan
            //     saw an empty listing (Take.Charge.of.My.Heart.S01E08, 2026-10-09: 5 dead
            //     transfers, 25s stall).
            var relocated = await FindRelocatedSourcePath(srcId, srcPath, ct, readStop, oldDirPresent ? failedFile : null);
            lock (_migrationLock)
            {
                if (_migrationClosed || readStop.IsCancellationRequested) return;
                if (relocated != null)
                {
                    _extraSourcePaths[srcId] = relocated;    // honoured by ScanSites AND ResolveSourcePath
                    _lastSourceScanTime = DateTime.MinValue; // re-LIST the source now, not in 20s
                    _forceScan = true;
                    Log.Warning("Spread: source {Src} relocated the release to {Path}{MidMove} — following ({Release})",
                        srcName, relocated, oldDirPresent ? " (mid-move: old dir still listed)" : "", ReleaseName);
                    return;
                }

                if (oldDirPresent)
                {
                    Log.Information("Spread: source {Src} 550'd but release dir still present — transient, not migrating ({Release})",
                        srcName, ReleaseName);
                    return;
                }

                // 2. Purge the dead source's ownership (keep it in _sourceServersField so it
                //    stays excluded from dest-completion eval; FindBestTransfer routes by
                //    ownership, which is now empty for it).
                lock (_ownershipLock)
                {
                    _sourceMigratedAway.Add(srcId);
                    foreach (var owners in _fileOwnership.Values) owners.Remove(srcId);
                    _serverFileCount[srcId] = 0;
                }
                Log.Warning("Spread: source {Src} migrated the release away mid-race — searching for an alternate source ({Release})",
                    _serverConfigs.TryGetValue(srcId, out var sc) ? sc.Name : srcId, ReleaseName);

                // 3. If another known source still has the missing files, just let the loop reroute.
                if (HasRemainingSourceForMissingFiles()) { _forceScan = true; return; }
            }

            // 4. Search connected sites for an alternate source.
            if (SourceSearch == null) { Stop(RaceStopReason.SourceGone); return; }
            var exclude = new HashSet<string>(StringComparer.Ordinal) { srcId };
            lock (_ownershipLock) foreach (var s in _sourceMigratedAway) exclude.Add(s);
            // Don't search the destinations as sources.
            if (_sitePathsRef != null)
                foreach (var id in _sitePathsRef.Keys)
                {
                    bool isSrc; lock (_ownershipLock) isSrc = _sourceServersField.Contains(id);
                    if (!isSrc) exclude.Add(id);
                }

            readStop.ThrowIfCancellationRequested();
            var alt = await SourceSearch(ReleaseName, exclude, ct, readStop);
            lock (_migrationLock)
            {
                if (_migrationClosed || readStop.IsCancellationRequested) return;
                if (alt is not { } a)
                {
                    Log.Information("Spread: no alternate source found for {Release} — affected dests will time out", ReleaseName);
                    Stop(RaceStopReason.SourceGone);
                    return;
                }

                // 5. Splice the alternate source in: inject its spread pool into _pools so
                //    ExecuteTransfer can RETR from it, register its scan path, mark it a source.
                var live = LivePoolResolver?.Invoke(a.serverId);
                if (live == null)
                {
                    Log.Warning("Spread: alternate source {Src} has no live spread pool — cannot use", a.serverId);
                    return;
                }
                // _serverConfigs only holds the original participants — ProcessFiles,
                // TryClaimSlots and FindBestTransfer all index it by serverId, so the alt
                // source's config MUST be registered before the next scan routes through it.
                // Added under _ownershipLock (the lock ProcessFiles/FindBestTransfer hold for
                // their reads) and BEFORE _forceScan, so the next scan sees a complete entry.
                var altConfig = ServerConfigResolver?.Invoke(a.serverId);
                if (altConfig == null)
                {
                    Log.Warning("Spread: alternate source {Src} has no resolvable config — cannot use", a.serverId);
                    return;
                }
                lock (_ownershipLock)
                {
                    if (!_serverConfigs.ContainsKey(a.serverId))
                        _serverConfigs[a.serverId] = altConfig;
                }
                var merged = new Dictionary<string, FtpConnectionPool>(_pools) { [a.serverId] = live };
                UpdatePools(merged);
                _extraSourcePaths[a.serverId] = a.path;
                lock (_ownershipLock) _sourceServersField.Add(a.serverId);
                // Ensure a progress entry exists so TryClaimSlots can route through the alt
                // source (it indexes _siteProgress[srcId] directly). Sources don't otherwise
                // get a progress entry from ProcessFiles.
                lock (_progressLock)
                {
                    _siteProgress[a.serverId].IsSource = true;
                }
                Log.Information("Spread: alternate source {Src} found at {Path} — resuming {Release}",
                    _serverConfigs.TryGetValue(a.serverId, out var sc2) ? sc2.Name : a.serverId, a.path, ReleaseName);
                _forceScan = true; // next scan populates ownership from the new source
            }
        }
        catch (OperationCanceledException) when (readStop.IsCancellationRequested || ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            Log.Debug(ex, "Spread: source-migration handling failed for {Release}", ReleaseName);
        }
        finally
        {
            if (markedPending)
            {
                lock (_ownershipLock) _sourceMigrationPending.Remove(srcId);
            }
            Interlocked.Exchange(ref _failoverInFlight, 0);
        }
    }

    /// <summary>DirectoryExists probe of a source's release dir (confirming re-probe).
    /// Probe failure is NOT treated as proof of migration (returns true = assume present).</summary>
    private async Task<bool> SourceStillHasRelease(string serverId, string path, CancellationToken ct, CancellationToken readStop)
    {
        PooledConnection? conn = null;
        var commandStarted = false;
        try
        {
            conn = await BorrowSourceProbeConnection(serverId, ct, readStop);
            readStop.ThrowIfCancellationRequested();
            commandStarted = true;
            return await conn.Client.DirectoryExists(path, ct);
        }
        catch (OperationCanceledException) when (readStop.IsCancellationRequested || ct.IsCancellationRequested)
        {
            if (commandStarted) conn?.Poison("source re-probe cancelled during a command");
            throw;
        }
        catch (Exception ex)
        {
            if (commandStarted) conn?.Poison($"source re-probe failed: {ex.GetType().Name}");
            Log.Debug(ex, "Spread: source re-probe failed for {Server} {Path} — assuming present", serverId, path);
            return true;
        }
        finally
        {
            if (conn != null) await conn.DisposeAsync();
        }
    }

    /// <summary>The release dir we currently believe a source holds: a failover /
    /// relocation override first, else the Phase-1 probe result.</summary>
    private string? SourceBasePath(string serverId)
    {
        if (_extraSourcePaths.TryGetValue(serverId, out var extra)) return extra;
        return _sitePathsRef != null && _sitePathsRef.TryGetValue(serverId, out var p) ? p : null;
    }

    /// <summary>
    /// Prefer a reusable session over waiting on a saturated pool. Migration parks
    /// new transfers from this source, so a short control probe may use its spread
    /// session while filesystem/search traffic occupies the main pool.
    /// </summary>
    private async Task<PooledConnection> BorrowSourceProbeConnection(
        string serverId, CancellationToken ct, CancellationToken readStop)
    {
        var pools = new[] { ResolveMainPool(serverId), ResolveSpreadPool(serverId) }
            .OfType<FtpConnectionPool>()
            .Distinct()
            .OrderBy(pool => pool.TotalCreated > pool.ActiveCount ? 0 : pool.IsExhausted ? 2 : 1);
        Exception? lastError = null;
        foreach (var pool in pools)
        {
            using var borrowCts = CancellationTokenSource.CreateLinkedTokenSource(ct, readStop);
            borrowCts.CancelAfter(TimeSpan.FromSeconds(15));
            try { return await pool.BorrowFor(FtpBorrowPurpose.Race, borrowCts.Token); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested || readStop.IsCancellationRequested) { throw; }
            catch (Exception ex) { lastError = ex; }
        }
        ct.ThrowIfCancellationRequested();
        readStop.ThrowIfCancellationRequested();
        throw new InvalidOperationException("Source relocation probe has no available connection", lastError);
    }

    /// <summary>Probe the same site's OTHER candidate release dirs (section paths + the
    /// notification watch path) for a release that 550'd at <paramref name="currentPath"/>.
    /// Returns the first dir that exists, or null. Probe failures are not evidence.</summary>
    private async Task<string?> FindRelocatedSourcePath(string serverId, string currentPath, CancellationToken ct,
        CancellationToken readStop, SpreadFileInfo? requiredFile)
    {
        if (!_serverConfigs.TryGetValue(serverId, out var config)) return null;
        return await FindExistingSourcePath(serverId, RelocationCandidatePaths(config, Section, ReleaseName, currentPath), ct, readStop, requiredFile);
    }

    private async Task<string?> FindExistingSourcePath(string serverId, IEnumerable<string> candidates,
        CancellationToken ct, CancellationToken readStop = default, SpreadFileInfo? requiredFile = null)
    {
        if (!_serverConfigs.TryGetValue(serverId, out var config) &&
            (config = ServerConfigResolver?.Invoke(serverId)) == null) return null;
        // One connection serves every candidate; a probe that throws poisons it and the
        // next candidate borrows a fresh one.
        PooledConnection? conn = null;
        Exception? probeFailure = null;
        try
        {
            foreach (var candidate in candidates)
            {
                // A failed borrow says nothing about ANY candidate. Stop this pass
                // instead of spending another 15s per directory on the same pool,
                // then falsely reporting that the release was not relocated.
                if (conn == null)
                    conn = await BorrowSourceProbeConnection(serverId, ct, readStop);
                var commandStarted = false;
                try
                {
                    readStop.ThrowIfCancellationRequested();
                    commandStarted = true;
                    if (!await conn.Client.DirectoryExists(candidate, ct)) continue;
                    // Both directories can survive a move. Only follow a second visible
                    // directory when it contains the payload that actually failed.
                    if (requiredFile != null && await conn.Client.GetFileSize(
                            ResolveSourcePath(candidate, requiredFile), -1, ct) < 0) continue;
                    return candidate;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested || readStop.IsCancellationRequested)
                {
                    if (commandStarted) conn.Poison("relocation probe cancelled during a command");
                    throw;
                }
                catch (Exception ex)
                {
                    probeFailure = ex;
                    Log.Debug(ex, "Spread: relocation probe failed on {Server} at {Path}", config.Name, candidate);
                    if (conn != null)
                    {
                        conn.Poison($"relocation probe failed: {ex.GetType().Name}");
                        await conn.DisposeAsync();
                        conn = null;
                    }
                }
            }
            if (probeFailure != null)
                throw new InvalidOperationException("Source relocation probe could not check every candidate", probeFailure);
            return null;
        }
        finally
        {
            if (conn != null) await conn.DisposeAsync();
        }
    }

    /// <summary>Every base dir a site may hold a release for <paramref name="section"/>:
    /// its configured section dirs plus the notification watch path joined with the
    /// normalised section name (e.g. /recent/tv-hd). Shared by the Phase-1 source probe
    /// and the mid-race relocation probe.</summary>
    internal static List<string> CandidateBasePaths(ServerConfig config, string section, string? releaseName = null)
    {
        var paths = new List<string>();
        // A dated mapping cannot establish a known source without an existence
        // check. Keep its explicit path as an advisory probe candidate even when
        // that path is absent from Sections; otherwise the source can never be found.
        if (releaseName != null && SectionMapper.Resolve(config.SpreadSite, section, releaseName) is { Mapping: { } mapping }
            && !string.IsNullOrWhiteSpace(mapping.Path) && mapping.Path.StartsWith('/')
            && !mapping.Path.Contains('\\') && !mapping.Path.Any(char.IsControl)
            && !mapping.Path.Split('/').Any(part => part is "." or ".."))
            paths.Add(SectionPath.Expand(mapping.Path).TrimEnd('/'));
        paths.AddRange(config.SpreadSite.Sections.Values.Select(v => SectionPath.Expand(v).TrimEnd('/')));
        if (!string.IsNullOrEmpty(config.Notifications.WatchPath))
        {
            // Watch path categories: /recent/tv-hd, /recent/x265, etc.
            // Try the section hint as a subdirectory of the watch path
            var watchBase = config.Notifications.WatchPath.TrimEnd('/');
            var normSection = section.ToLowerInvariant().Replace("_", "-");
            paths.Add($"{watchBase}/{normSection}");
        }
        return paths.Distinct(StringComparer.Ordinal).ToList();
    }

    /// <summary>Full release paths to probe for a relocation, excluding the dir the release
    /// 550'd at. Watch-path candidates (/recent/&lt;section&gt;) come first: that is where a
    /// mid-race move lands, and probing all 15 siteb section dirs ahead of it took
    /// ~18s per relocation (2026-10-07..09).</summary>
    internal static List<string> RelocationCandidatePaths(
        ServerConfig config, string section, string releaseName, string currentPath)
    {
        var current = currentPath.TrimEnd('/');
        var watch = config.Notifications.WatchPath?.TrimEnd('/');
        bool UnderWatch(string p) => !string.IsNullOrEmpty(watch) &&
            p.StartsWith(watch + "/", StringComparison.Ordinal);
        return CandidateBasePaths(config, section, releaseName)
            .Select(b => b + "/" + releaseName)
            .Where(p => !string.Equals(p, current, StringComparison.Ordinal))
            .OrderBy(p => UnderWatch(p) ? 0 : 1) // stable: section order kept within each group
            .ToList();
    }

    /// <summary>
    /// An empty listing is relocation evidence only after this source previously
    /// supplied real files. Completion/missing markers prove the directory still
    /// exists even when every returned entry is filtered from the transfer set.
    /// </summary>
    internal static bool ShouldProbeSourceRelocation(
        bool isSource,
        int previouslyOwnedFiles,
        int listedFiles,
        bool sawCompletionMarker,
        bool hasMissingStub)
        => isSource
           && previouslyOwnedFiles > 0
           && listedFiles == 0
           && !sawCompletionMarker
           && !hasMissingStub;

    /// <summary>RETR path for <paramref name="file"/> on a source whose release dir is
    /// <paramref name="sourceBasePath"/>. Falls back to the observed FullPath only when
    /// no dir is known for that source.</summary>
    internal static string ResolveSourcePath(string? sourceBasePath, SpreadFileInfo file)
        => string.IsNullOrEmpty(sourceBasePath)
            ? file.FullPath
            : sourceBasePath.TrimEnd('/') + "/" + file.Name;

    /// <summary>True if some non-migrated source still owns at least one file.</summary>
    private bool HasRemainingSourceForMissingFiles()
    {
        lock (_ownershipLock)
        {
            foreach (var (_, owners) in _fileOwnership)
                foreach (var o in owners)
                {
                    if (_sourceMigratedAway.Contains(o)) continue;
                    if (_sourceServersField.Contains(o)) return true;
                }
            return false;
        }
    }

    /// <summary>
    /// Heuristic: does this FXP error message look like a directory-creation
    /// failure? If so we treat it as a destination-level problem (permission,
    /// path-filter, missing section) rather than a per-file transfer glitch.
    /// </summary>
    private static bool IsMkdError(string? errorMessage)
        => MkdFailureClassifier.IsMkdError(errorMessage);

    // Both peers accepted the data commands. A missing final reply cannot tell
    // us which peer stalled, or whether STOR is still writing. Count the failure
    // but hold this file across all sources and back off only the affected route.
    internal bool RecordTransferFailure(FxpTransfer transfer, string file, string srcId, string dstId, DateTime now)
    {
        lock (_failureLock)
        {
            var key = (file, srcId, dstId);
            _failureCounts[key] = _failureCounts.GetValueOrDefault(key) + 1;
        }
        if (!transfer.DirectCompletionTimedOut) return false;
        HoldUnconfirmedUpload(file, srcId, dstId, now);
        return true;
    }

    private void HoldUnconfirmedUpload(string file, string srcId, string dstId, DateTime now)
    {
        DateTime retryAt;
        lock (_ownershipLock)
        {
            _uploadRetryAt[(file, dstId)] = now + UploadRecheckDelay;
            var route = (srcId, dstId);
            var prior = _completionBackoff.GetValueOrDefault(route);
            // Concurrent timeouts share a rung. Never drop a destination on
            // ambiguous evidence. File, pair and overall race limits still apply.
            if (prior.RetryAt <= now)
            {
                int count = Math.Min(prior.Count + 1, BackoffLadder.Length);
                _completionBackoff[route] = (count, now + BackoffLadder[count - 1]);
            }
            retryAt = _completionBackoff[route].RetryAt;
        }
        _forceScan = true;
        Log.Information("Spread: rechecking {File} after unconfirmed FXP transfer, holding upload for {Hold}s and route {Src} -> {Dst} for {Wait:F1}s",
            file, UploadRecheckDelay.TotalSeconds, srcId, dstId, (retryAt - now).TotalSeconds);
    }

    /// <summary>
    /// Record a failure for a destination and park it on the backoff ladder.
    /// Each failure picks the next step (3s → 10s → 30s → 2min); one past the
    /// end of the ladder marks the dest as dropped for the race (retryAt =
    /// MaxValue). Successful transfer to the dest clears the failure count so
    /// a later transient 550 doesn't jump straight to the end of the ladder.
    /// Caller should pass true for <paramref name="isMkd"/> on MKD-class
    /// failures so the log line reflects the root cause.
    /// </summary>
    private void RegisterDestFailure(string dstId, string dstBasePath, string? errorMessage, bool isMkd)
    {
        int newCount;
        DateTime retryAt;
        bool justDropped;
        bool coalesced;
        string dstName;
        lock (_ownershipLock)
        {
            // Coalesce concurrent failures: with SpreadPoolSize=3 and three
            // parallel transfers all hitting MKD in the same ~100ms window,
            // a naive bump-per-failure advances the ladder 3 steps at once
            // (3s → 10s → 30s) when really we only took ONE retry cycle.
            // If the dest is already inside an active backoff window, the
            // ladder has already been advanced for this cycle — log and
            // return without bumping again. Ladder only advances when a
            // NEW attempt (post-retryAt) fails.
            var now = DateTime.UtcNow;
            if (_destRetryAt.TryGetValue(dstId, out var currentRetryAt)
                && currentRetryAt != DateTime.MaxValue
                && now < currentRetryAt)
            {
                coalesced = true;
                newCount = _destFailureCount.GetValueOrDefault(dstId);
                retryAt = currentRetryAt;
                justDropped = false;
                dstName = _serverConfigs.TryGetValue(dstId, out var cfg0) ? cfg0.Name : dstId;
            }
            else
            {
                coalesced = false;
                _destFailureCount.TryGetValue(dstId, out var prev);
                // Issue #8: "forcibly closed by the remote host" signals BNC
                // throttling — repeat reconnects just deepen the throttle. Skip
                // a rung on the backoff ladder so the dest gets parked longer
                // faster than a one-off 550 would.
                var bump = !string.IsNullOrEmpty(errorMessage) &&
                    errorMessage.Contains("forcibly closed by the remote host",
                        StringComparison.OrdinalIgnoreCase)
                    ? 2 : 1;
                newCount = prev + bump;
                _destFailureCount[dstId] = newCount;
                if (newCount > BackoffLadder.Length)
                {
                    retryAt = DateTime.MaxValue;
                    justDropped = !_destRetryAt.TryGetValue(dstId, out var prevAt)
                        || prevAt != DateTime.MaxValue;
                }
                else
                {
                    retryAt = now + BackoffLadder[newCount - 1];
                    justDropped = false;
                }
                _destRetryAt[dstId] = retryAt;
                dstName = _serverConfigs.TryGetValue(dstId, out var cfg) ? cfg.Name : dstId;
            }
        }

        if (coalesced)
        {
            Log.Debug("Spread: concurrent failure on {Dst} (still backing off, ladder unchanged) — {Err}",
                dstName, errorMessage ?? "(no message)");
            return;
        }

        if (justDropped)
        {
            Log.Warning("Spread: destination {Dst} dropped after {Count} failures at {Path} " +
                "— last error: {Err}. Remaining destinations continue.",
                dstName, newCount, dstBasePath, errorMessage ?? "(no message)");
            _forceScan = true;
        }
        else if (retryAt == DateTime.MaxValue)
        {
            // Already dropped for this race (a prior failure blew the backoff
            // ladder). Don't compute (MaxValue - now) — that printed the absurd
            // "backing off 251622991756s" line. Just note the repeat failure.
            Log.Debug("Spread: destination {Dst} already dropped this race — repeat failure ({Kind}) — {Err}",
                dstName, isMkd ? "MKD" : "FXP", errorMessage ?? "(no message)");
        }
        else
        {
            var waitSeconds = (retryAt - DateTime.UtcNow).TotalSeconds;
            Log.Information("Spread: destination {Dst} backing off {Wait:F0}s (failure #{Count}, {Kind}) — {Err}",
                dstName, waitSeconds, newCount, isMkd ? "MKD" : "FXP", errorMessage ?? "(no message)");
        }
    }

    /// <summary>
    /// Return the soonest future retry among non-dropped dests and held pools,
    /// or null if none are in backoff. Used to extend the idle timer past a pending backoff —
    /// killing a race because the 15s idle timer fires 2s before a 17s backoff
    /// expires is a waste of the whole race.
    /// </summary>
    private DateTime? NextBackoffExpiry()
    {
        lock (_ownershipLock)
        {
            DateTime? earliest = null;
            var now = DateTime.UtcNow;
            foreach (var at in _destRetryAt.Values.Concat(_poolRetryAt.Values).Concat(_uploadRetryAt.Values)
                         .Concat(_completionBackoff.Values.Select(entry => entry.RetryAt)))
            {
                if (at == DateTime.MaxValue || at <= now) continue; // dropped or already eligible
                if (earliest == null || at < earliest) earliest = at;
            }
            return earliest;
        }
    }

    /// <summary>
    /// Poison the connection(s) implicated by a failed transfer. Narrows to one
    /// side only for unambiguous clean protocol failures (FxpTransfer.FaultSide);
    /// None/Both poison both — the conservative default that never leaves a
    /// possibly-corrupt GnuTLS session in the pool. Only ever SETS Poisoned (never
    /// clears), so an earlier explicit poison (e.g. the Relay fallback) is a floor.
    /// </summary>
    private static void ApplyPoisonAttribution(FxpTransfer transfer, PooledConnection? srcConn, PooledConnection? dstConn)
    {
        switch (transfer.FaultSide)
        {
            case FxpFaultSide.Source:
                if (srcConn != null) srcConn.Poison("FXP fault attributed to source");
                Log.Debug("Poison attribution: source only (FaultSide=Source)");
                break;
            case FxpFaultSide.Dest:
                if (dstConn != null) dstConn.Poison("FXP fault attributed to dest");
                Log.Debug("Poison attribution: dest only (FaultSide=Dest)");
                break;
            case FxpFaultSide.Neither:
                // Clean protocol rejection before any transfer began — both control
                // channels answered in sync. Spending a login here is pure loss.
                Log.Debug("Poison attribution: neither (clean rejection before transfer)");
                break;
            default: // None or Both — ambiguous, poison both
                if (srcConn != null) srcConn.Poison("FXP fault side ambiguous — both poisoned");
                if (dstConn != null) dstConn.Poison("FXP fault side ambiguous — both poisoned");
                break;
        }
    }

    /// <summary>
    /// True if any participating server's pool is currently in a BNC cooldown.
    /// Used by the race loop to treat a cooldown as pending work (keeps the idle
    /// timer fresh) rather than letting a self-healing 90s window fail the race.
    /// </summary>
    private bool AnyPoolInCooldown()
    {
        var pools = _pools;
        foreach (var pool in pools.Values)
            if (pool.IsThrottled) return true;
        return false;
    }

    // Caller must already hold _ownershipLock.
    private bool IsDestDroppedNoLock(string dstId)
        => _destRetryAt.TryGetValue(dstId, out var until) && until == DateTime.MaxValue;

    /// <summary>
    /// True when a dest's release dir is mkdir/dirscript-denied for THIS race and no peer
    /// has since confirmed the dir — the same "permanently filter-rejected this release"
    /// signal <see cref="NoViableDestinations"/> uses. Such a dest will never accept the
    /// release, so it must not count as a pending/"undelivered" destination: otherwise a
    /// race that fully delivered to every ACCEPTING dest gets mislabelled "completed
    /// (partial)" and the completion sweep burns the scarce login budget re-MKD'ing a
    /// doomed dest (observed: SITEC mkdir-denies every TV release → 9 false partials/day
    /// while sited got 100%). Caller must already hold _ownershipLock.
    /// </summary>
    /// <remarks>
    /// MUST use the same predicate FindBestTransfer uses to skip the dest
    /// (<see cref="CandidatePredicates.DirscriptBlockedAfterOverride"/>). It previously
    /// applied the UNBOUNDED rule (blocked &amp;&amp; !dirConfirmed) while the scheduler
    /// applied v3.10.42's BOUNDED one, so a dir-confirmed dest that had blown
    /// MaxMkdDenialsWithDirConfirmed was skipped forever by FindBestTransfer yet still
    /// counted "live and pending" by NoViableDestinations / AllDestinationsTerminal.
    /// Such a race can neither dispatch nor terminate — it idles to the timeout while
    /// re-scanning a dest that will never be picked. Two gates deciding the same
    /// question with different rules is the defect class; keep them on one predicate.
    /// </remarks>
    private bool IsDestDirscriptDeniedNoLock(string dstId, string basePath)
        => _destDirscriptDenied.TryGetValue(dstId, out var deniedSet)
           && CandidatePredicates.DirscriptBlockedAfterOverride(
               basePath, deniedSet,
               _destDirConfirmed.Contains(dstId),
               _destMkdDenials.GetValueOrDefault((dstId, basePath)));

    /// <summary>
    /// Recompute every non-download-only destination's completion state from the
    /// latest scan. Marker/heuristic -> Complete; full file set but unconfirmed ->
    /// AwaitingCompletion (stamping _destAllFilesAt); otherwise Transferring. The
    /// await->TimedOut transition is time-based and applied in the RunAsync gate.
    /// Called from ScanSites after the FilesTotal reconcile.
    /// </summary>
    private void EvaluateDestCompletion(int finalTotal)
    {
        var participants = _sitePathsRef?.Keys ?? (IEnumerable<string>)SnapshotSiteIds();
        lock (_ownershipLock)
        {
            // Only actual race participants — _siteProgress holds every pooled
            // server, so a site excluded at race start (section-blacklisted,
            // rules-denied) would otherwise haunt the race as a phantom
            // forever-"pending" destination in DestinationState and sweep
            // missing-counts (observed: SITEC reported pending in races it
            // never joined, 2026-06-08).
            foreach (var serverId in participants)
            {
                if (!_serverConfigs.TryGetValue(serverId, out var cfg)) continue;
                if (!IsReceivingSite(serverId)) continue;
                // Unopened fill-only dests get no completion state at all — they
                // never participated, and a "pending" entry here made every
                // otherwise-complete race report partial.
                if (IsUnopenedFillOnlyNoLock(serverId)) { _destStates.Remove(serverId); continue; }
                var owned = _serverFileCount.GetValueOrDefault(serverId);
                var sawMarker = _destSawMarker.GetValueOrDefault(serverId);
                var hasMissing = _destHasMissingStub.GetValueOrDefault(serverId);
                var hasInventory = HasExpectedFilesNoLock(serverId);
                var state = CompletionDetector.Evaluate(owned, finalTotal,
                    sawMarker && !hasMissing && hasInventory && owned >= finalTotal,
                    hasMissing || !hasInventory);

                // New volumes and larger source files must reopen a prior complete
                // snapshot. A terminal state is evidence from the latest listing,
                // never a permanent exemption from later inventory.

                _destStates[serverId] = state;
                if (state == DestState.AwaitingCompletion)
                    _destAllFilesAt.TryAdd(serverId, DateTime.UtcNow);
                else if (state == DestState.Transferring)
                    _destAllFilesAt.Remove(serverId);
            }
        }
    }

    /// <summary>
    /// True when EVERY (non-source, non-download-only, non-fill-only) destination has
    /// permanently denied this release — its base path is mkdir/dirscript-denied and
    /// hasn't since been confirmed by another racer. Such a release is filter-rejected
    /// everywhere: no transient backoff/cooldown will change it, so the race should
    /// fail FAST instead of pinning the single race slot through the 60s idle timer and
    /// its sweep retries (~3min) while the queue backs up. Fill-only dests are treated
    /// as pending (a peer may still create the dir), not blocked.
    /// </summary>
    private bool NoViableDestinations(Dictionary<string, string> sitePaths)
    {
        lock (_ownershipLock)
        {
            int dests = 0, blocked = 0;
            foreach (var (dstId, basePath) in sitePaths)
            {
                if (!IsReceivingSite(dstId)) continue;
                // Fill-only dest waiting on a peer to create the dir is pending, not blocked.
                if (_fillOnlyDests.Contains(dstId) && !_destDirConfirmed.Contains(dstId)) continue;
                dests++;
                if (IsDestDirscriptDeniedNoLock(dstId, basePath))
                    blocked++;
            }
            return dests > 0 && blocked == dests;
        }
    }

    /// <summary>
    /// True when every participating (non-download-only, not-dropped) destination is
    /// in a terminal state. Applies the await->TimedOut transition using the
    /// completion-wait budget. Used by the RunAsync gate when WaitForDestinationComplete.
    /// </summary>
    private bool AllDestinationsTerminal(Dictionary<string, string> sitePaths)
    {
        if (HasPendingReleaseInventory()) return false;
        lock (_ownershipLock)
        {
            var states = new List<DestState>();
            var now = DateTime.UtcNow;
            foreach (var id in sitePaths.Keys)
            {
                if (!IsReceivingSite(id)) continue;
                if (IsDestDroppedNoLock(id)) { states.Add(DestState.TimedOut); continue; }
                // Unopened fill-only dest = terminal for gating purposes (the race
                // must not wait on it), but evaluated dynamically so it revives if
                // a scan later confirms the dir appeared.
                if (IsUnopenedFillOnlyNoLock(id)) { states.Add(DestState.TimedOut); continue; }
                // A dest that filter-denied this release's mkdir is terminal for THIS
                // race — never going to accept it. Treat as TimedOut so the race
                // completes on the ACCEPTING dests instead of idling 60s → sweeping →
                // declaring a misleading "partial" (the denied dest's files are not
                // deliverable). Revives if a peer later confirms the dir.
                if (IsDestDirscriptDeniedNoLock(id, sitePaths[id])) { states.Add(DestState.TimedOut); continue; }

                var state = _destStates.GetValueOrDefault(id, DestState.Transferring);
                if (state == DestState.AwaitingCompletion &&
                    _destAllFilesAt.TryGetValue(id, out var at) &&
                    CompletionDetector.IsAwaitExpired(at, now, _spreadConfig.DestinationCompletionWaitMinutes))
                {
                    state = DestState.TimedOut;
                    _destStates[id] = state;
                    Log.Information("Spread: dest {Dst} timed out awaiting completion ({Min}min) — {Release}",
                        _serverConfigs.TryGetValue(id, out var c) ? c.Name : id,
                        _spreadConfig.DestinationCompletionWaitMinutes, ReleaseName);
                }
                states.Add(state);
            }
            return CompletionDetector.AllTerminal(states);
        }
    }

    /// <summary>True if any dest is still within its completion-wait window (so the
    /// idle timer must not fail the race — the await is legitimate pending work).</summary>
    private bool AnyDestAwaiting()
    {
        lock (_ownershipLock)
        {
            var now = DateTime.UtcNow;
            foreach (var (id, state) in _destStates)
            {
                if (!IsReceivingSite(id)) continue;
                if (state != DestState.AwaitingCompletion) continue;
                if (_destAllFilesAt.TryGetValue(id, out var at) &&
                    !CompletionDetector.IsAwaitExpired(at, now, _spreadConfig.DestinationCompletionWaitMinutes))
                    return true;
            }
            return false;
        }
    }

    /// <summary>Compact per-dest completion summary for race history, e.g. "2 complete · 1 timeout".</summary>
    internal string DestinationStateSummary()
    {
        lock (_ownershipLock)
        {
            if (_destStates.Count == 0) return "";
            int complete = 0, timeout = 0, pending = 0;
            foreach (var s in _destStates.Values)
            {
                if (s == DestState.Complete) complete++;
                else if (s == DestState.TimedOut) timeout++;
                else pending++;
            }
            var parts = new List<string>();
            if (complete > 0) parts.Add($"{complete} complete");
            if (timeout > 0) parts.Add($"{timeout} timeout");
            if (pending > 0) parts.Add($"{pending} pending");
            return string.Join(" · ", parts);
        }
    }

    private bool IsJobComplete()
    {
        if (HasPendingReleaseInventory()) return false;
        var participants = _sitePathsRef?.Keys ?? (IEnumerable<string>)SnapshotSiteIds();
        lock (_ownershipLock)
        {
            if (_fileInfos.Count == 0) return false;
            if (_expectedFileCount > 0 && _fileInfos.Count < _expectedFileCount) return false;

            foreach (var serverId in participants)
            {
                if (!IsReceivingSite(serverId)) continue;
                var owned = _serverFileCount.GetValueOrDefault(serverId);
                if (owned < _fileInfos.Count || !HasExpectedFilesNoLock(serverId)) return false;
            }
            return true;
        }
    }

    /// <summary>
    /// glftpd mp3/0day sections store releases under a dated subdirectory
    /// (e.g. /mp3/0625/Release). ALWAYS route those sections through today's date
    /// dir — the CWD/MKD navigation in EnsureDirectoryExists creates it if missing.
    /// (Previously this PROBED for the date dir and only used it when it already
    /// existed, otherwise dropping the release into the section ROOT — /mp3/Release —
    /// where glftpd denies MKD, so the first release of each day failed.) Other
    /// sections return the base unchanged. A path carrying the explicit
    /// <see cref="SectionPath.DateToken"/> is expanded instead of guessed.
    /// </summary>
    internal static string DatedBase(string sectionBase) => DatedBase(sectionBase, DateTime.UtcNow);

    internal static string DatedBase(string sectionBase, DateTime utcNow)
    {
        var trimmed = sectionBase.TrimEnd('/');
        if (SectionPath.IsDated(trimmed)) return SectionPath.Expand(trimmed, utcNow).TrimEnd('/');
        var sectionName = trimmed.TrimStart('/').Split('/', StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? "";
        if (sectionName.Equals("mp3", StringComparison.OrdinalIgnoreCase) ||
            sectionName.Equals("0day", StringComparison.OrdinalIgnoreCase))
            return trimmed + "/" + utcNow.ToString("MMdd", System.Globalization.CultureInfo.InvariantCulture);
        return trimmed;
    }

    // A busy peer can keep the spread pool full for the entire job. After a
    // minute without a source LIST, let one initial scan per idle sweep join
    // the normal bounded borrow queue. Never give routine rescans this priority.
    internal bool TryReserveInitialScan(string serverId, Exception? mainError)
    {
        if (mainError is not OperationCanceledException) return false;
        lock (_ownershipLock)
        {
            var sweep = _completionRetries;
            if (_sourceScanSucceeded || sweep <= _lastInitialScanSweep || !_sourceServersField.Contains(serverId))
                return false;
            _lastInitialScanSweep = sweep;
            return true;
        }
    }

    // Two first files can both see a missing root. A duplicate MKD can get a
    // permanent dirscript rejection even as the other session starts uploading.
    // Serialize just the walk per job and destination, including shared parents.
    // Each session must still CWD independently. Never cache success or ownership.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, SemaphoreSlim> _directoryGates = new();

    internal async Task<(bool Ok, string Code, string Message)> PrepareDestinationAsync(
        string dstId, Func<string, CancellationToken, Task<FtpReply>> execute, string path,
        CancellationToken ct, Action<string> created, string? existingParent)
    {
        var gate = _directoryGates.GetOrAdd(dstId, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            return await FtpDirectoryMaker.EnsurePath(execute, path, ct, created, existingParent);
        }
        finally { gate.Release(); }
    }

    private async Task EnsureDirectoryExists(FluentFTP.AsyncFtpClient client, string dstId,
        string basePath, string relativePath, CancellationToken ct)
    {
        // cbftp-style navigation: CWD to root, then CWD into each path component,
        // issuing a RELATIVE MKD for any that doesn't exist (incl. the dated parent
        // /mp3/MMDD/ and any release subdir like CD1/). glftpd dirscripts and
        // path-filters evaluate the new dir name relative to the CWD — an absolute
        // "MKD /a/b/c" is widely rejected ("Denied by dirscript" / "Not allowed to
        // make directories here") where the equivalent CWD-then-relative-MKD is
        // allowed. (This was the long-standing reason races delivered 0 files.)
        var dirPart = Path.GetDirectoryName(relativePath)?.Replace('\\', '/');
        var fullDir = string.IsNullOrEmpty(dirPart)
            ? basePath
            : basePath.TrimEnd('/') + "/" + dirPart.Trim('/');

        // Discovery's earlier existence check is not enough: another filler may
        // rename/remove REQUEST-* while this transfer waits for its connections.
        // The directory walker may create the release and subdirectories only.
        string? existingParent = null;
        if (DestinationPaths?.TryGetValue(dstId, out var requestPath) == true)
        {
            var requestRoot = requestPath.TrimEnd('/');
            if (!RaceLifetimePolicy.IsSafeAbsolutePath(requestRoot))
                throw new Ftp.FtpDirectoryRejectedException(basePath, "ERR", "Unsafe request destination path");
            var separator = requestRoot.LastIndexOf('/');
            existingParent = separator == 0 ? "/" : requestRoot[..separator];
        }
        var (ok, code, msg) = await PrepareDestinationAsync(dstId, client.Execute, fullDir, ct,
            created => RecordCreatedRoot(dstId, basePath, created,
                RaceLifetimePolicy.AccountIdentity(client.Host, client.Port, client.Credentials.UserName)),
            existingParent);
        if (!ok)
        {
            RecordIfPermanent(dstId, basePath, code, msg);
            RecordPermanentMkdDenialIfMatch(dstId, basePath, code, msg);
            // Carry the FTP reply text so the failure handler can classify it
            // (permanent path/rights deny vs transient hiccup).
            throw new Ftp.FtpDirectoryRejectedException(basePath, code, msg);
        }

        // Self-heal: a REAL create (not a CWD "already exists") means a prior
        // blacklist entry for this section is stale — clear it so the user doesn't
        // have to hand-edit section-blacklist.json after fixing site perms/paths.
        if (!msg.StartsWith("exists", StringComparison.Ordinal))
            ClearBlacklistOnSuccess(dstId);
    }

    /// <summary>
    /// If the MKD reply is a PERMANENT denial (dirscript, "not allowed to make
    /// directories", permission denied, path-filter, etc. — see
    /// MkdFailureClassifier), remember this base path for the rest of the job so
    /// FindBestTransfer immediately stops picking dest candidates that route
    /// through it. These denials are deterministic — once the server says NO for
    /// a path, it keeps saying NO — so retrying every file's MKD just spams 550s
    /// (observed 2026-05-21: 24 MKD failures in one race for the same path before
    /// the slow backoff ladder dropped the dest). Previously this only caught
    /// "Denied by dirscript", missing "Not allowed to make directories here",
    /// which is why MasterChef hammered siteb 24 times.
    /// </summary>
    private void RecordPermanentMkdDenialIfMatch(string dstId, string basePath, string code, string? msg)
    {
        if (string.IsNullOrEmpty(msg)) return;
        if (!MkdFailureClassifier.IsPermanent(code, msg)) return;

        lock (_ownershipLock)
        {
            if (!_destDirscriptDenied.TryGetValue(dstId, out var set))
            {
                set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                _destDirscriptDenied[dstId] = set;
            }
            set.Add(basePath);

            // Count it. FindBestTransfer's dir-confirmed override consults this so a
            // dest that keeps denying MKD can't be re-admitted indefinitely by a
            // stale scan confirmation.
            var key = (dstId, basePath);
            var denials = _destMkdDenials.GetValueOrDefault(key) + 1;
            _destMkdDenials[key] = denials;
            if (denials == CandidatePredicates.MaxMkdDenialsWithDirConfirmed
                && _destDirConfirmed.Contains(dstId))
                Log.Information("Spread: {Server} denied MKD {Path} {Count}x despite a confirmed release dir " +
                    "— treating the confirmation as stale and blocking this dest for the rest of the race",
                    _serverConfigs.TryGetValue(dstId, out var cd) ? cd.Name : dstId, basePath, denials);
        }
    }

    private void RecordIfPermanent(string dstId, string path, string code, string msg)
    {
        if (_blacklist == null) return;
        if (!MkdFailureClassifier.IsPermanent(code, msg)) return;
        // Dirscript denials are release-scoped (dupe protection on THIS dir name,
        // commonly after our own cleanup wiped it) — the in-race path block +
        // dead-race TTL handle them. Recording them per-SECTION poisoned sited
        // out of all tv races on 2026-06-10 (x72).
        if (MkdFailureClassifier.IsReleaseScopedDirscriptDenial(msg))
        {
            Log.Information("Spread: dirscript denied {Path} on {Server} — release-scoped (dupe?), not blacklisting the section",
                path, _serverConfigs.TryGetValue(dstId, out var c) ? c.Name : dstId);
            return;
        }
        // StopRaceOnMkdDenied: an mkdir-FILTER / path denial ("Not allowed to make
        // directories here", path-filter) is also release-scoped on filter-based
        // sites (SITEC et al. enforce per-release rules via mkdir filters). The
        // dest is already dropped for THIS race (RecordPermanentMkdDenialIfMatch);
        // do NOT blacklist the section so the next release can still be tried.
        if (_spreadConfig.StopRaceOnMkdDenied && MkdFailureClassifier.IsPermanentMkdPathDenial(msg))
        {
            Log.Information("Spread: {Server} mkdir filter denied {Path} ({Reason}) — release-scoped, " +
                "skipping this release; section NOT blacklisted (StopRaceOnMkdDenied)",
                _serverConfigs.TryGetValue(dstId, out var cf) ? cf.Name : dstId, path, msg.Trim());
            return;
        }
        var name = _serverConfigs.TryGetValue(dstId, out var cfg) ? cfg.Name : dstId;
        _blacklist.RecordPermanentFailure(dstId, name, Section, path, $"{code} {msg}".Trim());
    }

    /// <summary>
    /// Drop any blacklist entry for (dst, this Section) — called after a
    /// successful MKD so a previously-blocked dest gets fully re-enabled
    /// once the user fixes the site perms or section path.
    /// </summary>
    private void ClearBlacklistOnSuccess(string dstId)
    {
        if (_blacklist == null) return;
        if (!_blacklist.IsBlacklisted(dstId, Section) && !_blacklist.IsExpired(dstId, Section)) return;
        if (_blacklist.Remove(dstId, Section))
        {
            var name = _serverConfigs.TryGetValue(dstId, out var cfg) ? cfg.Name : dstId;
            Log.Information("Section blacklist: cleared {Server}/[{Section}] after successful MKD",
                name, Section);
        }
    }

    /// <summary>
    /// Full snapshot of this race: every file, every destination, and the reason each is
    /// or isn't moving. Backs the control API and the Spread tab's per-race expander.
    ///
    /// Locks are taken one at a time and copied into locals — never nested, and never held
    /// while composing the result. Ordering matches the hot paths (_ownershipLock →
    /// _progressLock → _failureLock) so this can't invert against them.
    /// </summary>
    public RaceDetail GetDetail()
    {
        Dictionary<string, SpreadFileInfo> fileInfos;
        Dictionary<string, HashSet<string>> ownership;
        Dictionary<string, SkiplistAction> fileActions;
        Dictionary<string, DateTime> retryAt;
        Dictionary<string, int> destFailures;
        Dictionary<string, HashSet<string>> dirscript;
        Dictionary<(string DstId, string BasePath), int> mkdDenials;
        Dictionary<string, (string remoteSection, string path, string? triggerRegex)> routes;
        Dictionary<string, DestState> destStates;
        HashSet<string> dirsCreated, successfulDests, fillOnly, creditDenied, sourceIds;

        lock (_ownershipLock)
        {
            fileInfos      = new(_fileInfos, StringComparer.OrdinalIgnoreCase);
            ownership      = _fileOwnership.ToDictionary(kv => kv.Key,
                                 kv => new HashSet<string>(kv.Value), StringComparer.OrdinalIgnoreCase);
            fileActions    = new(_fileActions, StringComparer.OrdinalIgnoreCase);
            retryAt        = new(_destRetryAt);
            destFailures   = new(_destFailureCount);
            dirscript      = _destDirscriptDenied.ToDictionary(kv => kv.Key, kv => new HashSet<string>(kv.Value));
            mkdDenials     = new(_destMkdDenials);
            routes         = new(_resolvedDestRoutes);
            destStates     = new(_destStates, StringComparer.Ordinal);
            dirsCreated    = new(_dirsCreated);
            successfulDests= new(_serversWithSuccessfulTransfer);
            fillOnly       = new(_fillOnlyDests, StringComparer.Ordinal);
            creditDenied   = new(_sourceCreditDenied, StringComparer.Ordinal);
            sourceIds      = new(_sourceServersField, StringComparer.Ordinal);
        }

        List<SiteProgress> sites;
        List<ActiveTransferInfo> active;
        HashSet<(string fileName, string dstId)> inFlight;
        lock (_progressLock)
        {
            sites    = _siteProgress.Values.Select(s => new SiteProgress
            {
                ServerId = s.ServerId, ServerName = s.ServerName, FilesOwned = s.FilesOwned,
                FilesTotal = s.FilesTotal, BytesTransferred = s.BytesTransferred,
                ActiveTransfers = s.ActiveTransfers, SpeedBps = s.SpeedBps,
                IsComplete = s.IsComplete, IsSource = s.IsSource
            }).ToList();
            active   = _activeTransfers.Values.Select(t => new ActiveTransferInfo
            {
                FileName = t.FileName, FileSize = t.FileSize, SourceName = t.SourceName,
                DestName = t.DestName, BytesTransferred = t.BytesTransferred, SpeedBps = t.SpeedBps,
                Transport = t.Transport
            }).ToList();
            inFlight = new HashSet<(string, string)>(_inFlightFiles, new FileDstTupleComparer());
        }

        Dictionary<(string file, string src, string dst), int> failures;
        lock (_failureLock) failures = new(_failureCounts);

        string NameOf(string id) => _serverConfigs.TryGetValue(id, out var c) ? c.Name : id;
        var participants = _serverConfigs.Keys.ToList();

        var files = new List<RaceFileDetail>();
        foreach (var (name, info) in fileInfos.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
        {
            var owners = ownership.TryGetValue(name, out var o) ? o : [];
            var routesFailed = failures.Where(kv => string.Equals(kv.Key.file, name, StringComparison.OrdinalIgnoreCase))
                                       .ToList();
            var flying = inFlight.Where(t => string.Equals(t.fileName, name, StringComparison.OrdinalIgnoreCase))
                                 .Select(t => NameOf(t.dstId)).ToList();
            var missing = participants.Where(p => !owners.Contains(p)).Select(NameOf).ToList();

            files.Add(new RaceFileDetail
            {
                Name         = name,
                Size         = info.Size,
                OwnedBy      = owners.Select(NameOf).OrderBy(n => n).ToList(),
                MissingFrom  = missing.OrderBy(n => n).ToList(),
                InFlightTo   = flying,
                Failures     = routesFailed.Sum(kv => kv.Value),
                FailedRoutes = routesFailed.Where(kv => kv.Value > 0)
                                   .Select(kv => $"{NameOf(kv.Key.src)}->{NameOf(kv.Key.dst)} x{kv.Value}")
                                   .OrderBy(s => s).ToList(),
                SkiplistAction = fileActions.TryGetValue(name, out var a) ? a.ToString() : null,
                IsSfv        = name.EndsWith(".sfv", StringComparison.OrdinalIgnoreCase),
                IsNfo        = name.EndsWith(".nfo", StringComparison.OrdinalIgnoreCase),
                Status       = flying.Count > 0 ? "In flight"
                             : missing.Count == 0 ? "Done"
                             : routesFailed.Sum(kv => kv.Value) >= CandidatePredicates.FileRetryCap ? "Retry-capped"
                             : "Pending"
            });
        }

        var now = DateTime.UtcNow;
        var destDetails = new List<RaceDestDetail>();
        foreach (var id in participants)
        {
            var sp = sites.FirstOrDefault(s => s.ServerId == id);
            routes.TryGetValue(id, out var route);
            var dropped = retryAt.TryGetValue(id, out var ra) && ra == DateTime.MaxValue;
            destDetails.Add(new RaceDestDetail
            {
                ServerId = id,
                Name = NameOf(id),
                IsSource = sourceIds.Contains(id),
                FilesOwned = sp?.FilesOwned ?? 0,
                FilesTotal = sp?.FilesTotal ?? fileInfos.Count,
                BytesTransferred = sp?.BytesTransferred ?? 0,
                ActiveTransfers = sp?.ActiveTransfers ?? 0,
                SpeedBps = sp?.SpeedBps ?? 0,
                IsComplete = sp?.IsComplete ?? false,
                RemoteSection = route.remoteSection,
                Path = route.path,
                TriggerRegex = route.triggerRegex,
                DirCreated = dirsCreated.Contains(id),
                HadSuccessfulTransfer = successfulDests.Contains(id),
                IsFillOnly = fillOnly.Contains(id),
                FailureCount = destFailures.GetValueOrDefault(id),
                DroppedForRace = dropped,
                BackoffUntil = dropped ? "dropped for this race"
                             : ra != default && retryAt.ContainsKey(id) && ra > now
                                 ? $"{(ra - now).TotalSeconds:F0}s"
                                 : null,
                DirscriptDeniedPaths = dirscript.TryGetValue(id, out var dp) ? dp.OrderBy(p => p).ToList() : [],
                MkdDenials = mkdDenials.Where(kv => kv.Key.DstId == id).Sum(kv => kv.Value),
                CreditDenied = creditDenied.Contains(id),
                State = destStates.TryGetValue(id, out var ds) ? ds.ToString() : null
            });
        }

        return new RaceDetail
        {
            Id = Id,
            Release = ReleaseName,
            Section = Section,
            Mode = Mode.ToString(),
            State = State.ToString(),
            StopReason = StopReason == RaceStopReason.None ? "" : StopReason.ToString(),
            ResumeCount = ResumeCount,
            FirstUploadAtUtc = FirstUploadAtUtc,
            IsAutoRace = IsAutoRace,
            IsPaused = State == SpreadJobState.Paused,
            StartedAt = StartedAt,
            ElapsedSeconds = (now - StartedAt).TotalSeconds,
            Score = Score,
            FilesTotal = fileInfos.Count,
            FilesComplete = files.Count(f => f.Status == "Done"),
            BytesTransferred = sites.Sum(s => s.BytesTransferred),
            SkiplistResult = SkiplistResult,
            LastError = LastError,
            SourceSites = sourceIds.Select(NameOf).OrderBy(n => n).ToList(),
            Sites = destDetails.OrderByDescending(d => d.IsSource).ThenBy(d => d.Name).ToList(),
            Files = files,
            ActiveTransfers = active
        };
    }

    public void Stop(RaceStopReason reason = RaceStopReason.UserStop)
    {
        lock (_ownershipLock)
        {
            if (State is SpreadJobState.Running or SpreadJobState.Paused or SpreadJobState.Waiting)
            {
                StopReason = reason;
                State = SpreadJobState.Stopped;
            }
        }
        _cts.Cancel();
        // Change state and cancel before waking a paused dispatcher.
        _pausedFlag = false;
        _pauseSignal.Set();
    }

    /// <summary>
    /// Cooperative pause — sets the paused flag so the main RunAsync loop
    /// waits at its next tick instead of dispatching new transfers.
    /// In-flight transfers are NOT aborted; they finish naturally.
    /// </summary>
    public void Pause()
    {
        if (State == SpreadJobState.Running)
        {
            State = SpreadJobState.Paused;
            _pauseSignal.Reset();
            _pausedFlag = true;
        }
    }

    /// <summary>
    /// Resume from a paused state — clears the paused flag and wakes up
    /// the RunAsync loop waiting on _pauseSignal.
    /// </summary>
    public void Resume()
    {
        if (State == SpreadJobState.Paused)
        {
            State = SpreadJobState.Running;
            _pausedFlag = false;
            _pauseSignal.Set();
        }
    }

    /// <summary>Last failure message (PRD R1/O3). Null if the job didn't fail.</summary>
    public string? LastError { get; private set; }

    private void SetFailed(string message) => SetFailedCore(message, null);

    private void SetFailedCore(string message, Exception? exception)
    {
        if (IsExpectedNoWorkOutcome(message))
        {
            // A queued duplicate can become obsolete while it waits behind the active
            // race. Discovery then proves the desired end state already exists. Keep the
            // log, history, and telemetry classifications consistent: this is an
            // idempotent completion, not a failed/config race.
            State = TerminalStateFor(message);
            LastError = null;
            Log.Information("Spread job ended without work: {Release} — {Reason}", ReleaseName, message);
            return;
        }

        State = TerminalStateFor(message);
        LastError = message;
        Error?.Invoke(this, message);
        Log.Warning(exception, "Spread job failed: {Release} — {Error}", ReleaseName, message);
    }

    /// <summary>
    /// The SFV is authoritative about archive members, but it does not list ancillary
    /// release files such as NFOs, samples, subtitles, or proof images. Once an SFV had
    /// been parsed, using only its count understated FilesTotal while ownership still
    /// counted every discovered file, producing impossible live/history values such as
    /// 13 delivered of 11 total. Preserve the SFV's early-landing lower bound while
    /// allowing the discovered union to raise the final total.
    /// </summary>
    internal static int ResolveFileTotal(int sfvExpected, int discovered)
        => Math.Max(sfvExpected, discovered);

    /// <summary>
    /// A duplicate announce can arrive after the first race has already populated every
    /// candidate site. Discovery is the first point where that fact is knowable; it is an
    /// idempotent no-op, not an application or transfer failure.
    /// </summary>
    internal static bool IsExpectedNoWorkOutcome(string? message)
        => message?.Contains("release already present on all", StringComparison.OrdinalIgnoreCase) == true;

    internal static bool AllReceivingSitesAlreadyPresent(IReadOnlySet<string> sources,
        IReadOnlyDictionary<string, ServerConfig> servers)
    {
        var receivers = servers.Where(s => !s.Value.SpreadSite.DownloadOnly).ToList();
        return receivers.Count > 0 && receivers.All(s => sources.Contains(s.Key));
    }

    internal static SpreadJobState TerminalStateFor(string? message)
        => IsExpectedNoWorkOutcome(message) ? SpreadJobState.Completed : SpreadJobState.Failed;

    /// <summary>
    /// PRD O3 — map a race failure message to a coarse category for metrics/UI.
    /// Pure + static so it's unit-testable without a live job.
    /// </summary>
    public static string ClassifyFailure(string? message)
    {
        if (string.IsNullOrEmpty(message)) return "";
        var m = message;
        if (m.Contains("NUKED", StringComparison.OrdinalIgnoreCase)) return "nuked";
        if (m.Contains("not found on any server", StringComparison.OrdinalIgnoreCase)) return "not-found";
        // Site-full is a distinct, useful category — it tells the user the dest
        // needs siteop intervention, not a config / perms fix.
        if (m.Contains("out of disk space", StringComparison.OrdinalIgnoreCase)
            || m.Contains("disk full", StringComparison.OrdinalIgnoreCase)
            || m.Contains("no space", StringComparison.OrdinalIgnoreCase))
            return "site-full";
        if (m.Contains("no upload rights", StringComparison.OrdinalIgnoreCase)
            || m.Contains("Denied by dirscript", StringComparison.OrdinalIgnoreCase)
            || m.Contains("Not allowed to make directories", StringComparison.OrdinalIgnoreCase)
            || m.Contains("path-filter", StringComparison.OrdinalIgnoreCase)
            || m.Contains("Permission denied", StringComparison.OrdinalIgnoreCase))
            return "upload-denied";
        if (ConnectFailureClassifier.IsLoginLimitMessage(m)
            || m.Contains("actively refused", StringComparison.OrdinalIgnoreCase)
            || m.Contains("BNC cooldown", StringComparison.OrdinalIgnoreCase))
            return "bnc-pressure";
        if (m.Contains("forcibly closed", StringComparison.OrdinalIgnoreCase)
            || m.Contains("No connection to the server", StringComparison.OrdinalIgnoreCase)
            || m.Contains("timed out", StringComparison.OrdinalIgnoreCase)
            || m.Contains("transport connection", StringComparison.OrdinalIgnoreCase))
            return "transport";
        if (m.Contains("Source directory still has no eligible files", StringComparison.OrdinalIgnoreCase)) return "source-empty";
        if (m.Contains("Source scan never succeeded", StringComparison.OrdinalIgnoreCase)) return "source-scan-failed";
        if (m.Contains("All destinations are fill-only", StringComparison.OrdinalIgnoreCase)) return "fill-only";
        if (m.Contains("No activity", StringComparison.OrdinalIgnoreCase)) return "no-activity";
        if (m.Contains("Need 2+ servers", StringComparison.OrdinalIgnoreCase)
            || m.Contains("no eligible destination", StringComparison.OrdinalIgnoreCase)
            || m.Contains("No viable destinations", StringComparison.OrdinalIgnoreCase)
            || m.Contains("affil-blocked", StringComparison.OrdinalIgnoreCase))
            return "config";
        return "other";
    }

    public void Dispose()
    {
        _cts.Cancel();
        _cts.Dispose();
        _pauseSignal.Set();
        _pauseSignal.Dispose();
        GC.SuppressFinalize(this);
    }

    /// <summary>Mutable per-site scan signals threaded through ScanDirectoryRecursive.</summary>
    private sealed class ScanSignals
    {
        public bool SawCompletionMarker;
        public bool HasMissingStub;
    }
}

public class ActiveTransferInfo
{
    public string Transport { get; set; } = "";
    private readonly long _started = System.Diagnostics.Stopwatch.GetTimestamp();
    internal void ObserveRemoteSize(long size)
    {
        if (size <= BytesTransferred || size > FileSize) return;
        BytesTransferred = size;
        var elapsed = System.Diagnostics.Stopwatch.GetElapsedTime(_started).TotalSeconds;
        if (elapsed > 0) SpeedBps = size / elapsed;
    }
    public string FileName { get; set; } = "";
    public long FileSize { get; set; }
    public string SourceName { get; set; } = "";
    public string DestName { get; set; } = "";
    public long BytesTransferred { get; set; }
    public double SpeedBps { get; set; }
    public double ProgressPercent => FileSize > 0 ? BytesTransferred * 100.0 / FileSize : 0;
}

/// <summary>One file in a race, with every reason it is or isn't moving.</summary>
public class RaceFileDetail
{
    public string Name { get; set; } = "";
    public long Size { get; set; }
    /// <summary>Site names that already hold this file.</summary>
    public List<string> OwnedBy { get; set; } = [];
    /// <summary>Site names still missing it (race participants minus OwnedBy).</summary>
    public List<string> MissingFrom { get; set; } = [];
    /// <summary>Destination names this file is being pushed to right now.</summary>
    public List<string> InFlightTo { get; set; } = [];
    /// <summary>Total failures across every (src,dst) route tried for this file.</summary>
    public int Failures { get; set; }
    /// <summary>Per-route failure breakdown, e.g. "siteb-&gt;sited x3".</summary>
    public List<string> FailedRoutes { get; set; } = [];
    /// <summary>Unique/Similar skiplist action, when one applies.</summary>
    public string? SkiplistAction { get; set; }
    public bool IsSfv { get; set; }
    public bool IsNfo { get; set; }
    /// <summary>Done / In flight / Pending / Retry-capped.</summary>
    public string Status { get; set; } = "";
}

/// <summary>Per-destination state — why a dest is or isn't receiving.</summary>
public class RaceDestDetail
{
    public string ServerId { get; set; } = "";
    public string Name { get; set; } = "";
    public bool IsSource { get; set; }
    public int FilesOwned { get; set; }
    public int FilesTotal { get; set; }
    public long BytesTransferred { get; set; }
    public int ActiveTransfers { get; set; }
    public double SpeedBps { get; set; }
    public bool IsComplete { get; set; }
    /// <summary>Resolved remote section key for this dest, when a mapping matched.</summary>
    public string? RemoteSection { get; set; }
    public string? Path { get; set; }
    public string? TriggerRegex { get; set; }
    public bool DirCreated { get; set; }
    public bool HadSuccessfulTransfer { get; set; }
    public bool IsFillOnly { get; set; }
    public int FailureCount { get; set; }
    /// <summary>Backoff expiry; "dropped for this race" when the ladder is exhausted.</summary>
    public string? BackoffUntil { get; set; }
    public bool DroppedForRace { get; set; }
    public List<string> DirscriptDeniedPaths { get; set; } = [];
    public int MkdDenials { get; set; }
    public bool CreditDenied { get; set; }
    public string? State { get; set; }
}

/// <summary>Everything known about one race — backs both the API and the UI expander.</summary>
public class RaceDetail
{
    public string StopReason { get; set; } = "";
    public int ResumeCount { get; set; }
    public DateTime? FirstUploadAtUtc { get; set; }
    public string Id { get; set; } = "";
    public string Release { get; set; } = "";
    public string Section { get; set; } = "";
    public string Mode { get; set; } = "";
    public string State { get; set; } = "";
    public bool IsAutoRace { get; set; }
    public bool IsPaused { get; set; }
    public DateTime StartedAt { get; set; }
    public double ElapsedSeconds { get; set; }
    public int Score { get; set; }
    public int FilesTotal { get; set; }
    public int FilesComplete { get; set; }
    public long BytesTransferred { get; set; }
    public string SkiplistResult { get; set; } = "";
    public string? LastError { get; set; }
    public List<string> SourceSites { get; set; } = [];
    public List<RaceDestDetail> Sites { get; set; } = [];
    public List<RaceFileDetail> Files { get; set; } = [];
    public List<ActiveTransferInfo> ActiveTransfers { get; set; } = [];
}

/// <summary>Case-insensitive comparer for (fileName, dstId) tuples.</summary>
internal sealed class FileDstTupleComparer : IEqualityComparer<(string fileName, string dstId)>
{
    public bool Equals((string fileName, string dstId) x, (string fileName, string dstId) y) =>
        string.Equals(x.fileName, y.fileName, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(x.dstId, y.dstId, StringComparison.Ordinal);

    public int GetHashCode((string fileName, string dstId) obj) =>
        HashCode.Combine(
            StringComparer.OrdinalIgnoreCase.GetHashCode(obj.fileName),
            StringComparer.Ordinal.GetHashCode(obj.dstId));
}

/// <summary>Case-insensitive comparer for (file, src, dst) tuples.</summary>
internal sealed class FileRouteTupleComparer : IEqualityComparer<(string file, string src, string dst)>
{
    public bool Equals((string file, string src, string dst) x, (string file, string src, string dst) y) =>
        string.Equals(x.file, y.file, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(x.src, y.src, StringComparison.Ordinal) &&
        string.Equals(x.dst, y.dst, StringComparison.Ordinal);

    public int GetHashCode((string file, string src, string dst) obj) =>
        HashCode.Combine(
            StringComparer.OrdinalIgnoreCase.GetHashCode(obj.file),
            StringComparer.Ordinal.GetHashCode(obj.src),
            StringComparer.Ordinal.GetHashCode(obj.dst));
}
