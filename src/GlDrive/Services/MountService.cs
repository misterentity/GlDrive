using System.IO;
using Fsp;
using GlDrive.Config;
using GlDrive.Downloads;
using GlDrive.Downloads.Segmented;
using GlDrive.Filesystem;
using GlDrive.Ftp;
using GlDrive.Tls;
using Serilog;

namespace GlDrive.Services;

public class MountService : IDisposable
{
    private readonly ServerConfig _serverConfig;
    private readonly DownloadConfig _downloadConfig;
    private readonly CertificateManager _certManager;
    private FtpClientFactory? _factory;
    private FtpConnectionPool? _pool;
    private FtpOperations? _ftp;
    private DirectoryCache? _cache;
    private GlDriveFileSystem? _fileSystem;
    private FileSystemHost? _host;
    private ConnectionMonitor? _monitor;
    private NewReleaseMonitor? _releaseMonitor;
    public ReleaseMonitorHealth ReleaseMonitorHealth { get; } = new();
    private StreamingDownloader? _streamingDownloader;
    private DownloadManager? _downloadManager;
    // Process-wide disk reservation shared across all servers' downloads so
    // concurrent releases can't collectively overrun a drive.
    private static readonly DiskReservation _diskReservation = new();
    internal static DiskReservation SharedDownloadDiskReservation => _diskReservation;
    private FtpSearchService? _searchService;
    private WishlistMatcher? _wishlistMatcher;
    private bool _mounted;
    private volatile bool _stopping;

    public event Action<MountState>? StateChanged;
    public event Action<string, string, string>? NewReleaseDetected; // category, release, remotePath
    public event Action<string>? BncRateLimitDetected;
    public event Action? StatsChanged;
    public event Action<Exception, bool, DateTime>? ConnectionFailureObserved;
    public Func<DateTime?>? RetryNotBeforeUtc { get; set; }

    /// <summary>Latest SITE STATS scrape (credits + ratio). Null until first refresh.</summary>
    public SiteStats? Stats { get; private set; }

    // SITE STATS probe caching. On ACL-restricted sites (no access to SITE STATS/USER/
    // TRAFFIC) the full candidate chain + LIST trailer fall through every tick — observed
    // ~2,000 "You do not have access" probes/day per site, each burning a login on accounts
    // capped at ~4 logins (directly starving FXP transfers). Once we learn the working
    // command we reuse it; once we confirm NOTHING works we back off for a TTL instead of
    // re-probing every tick.
    private readonly StatsProbeCache _statsProbeCache = new();
    private static readonly TimeSpan StatsUnavailableTtl = TimeSpan.FromHours(6);

    public string ServerId => _serverConfig.Id;
    public string ServerName => _serverConfig.Name;
    public string DriveLetter => _serverConfig.Mount.DriveLetter;
    public MountState CurrentState { get; private set; } = MountState.Unmounted;
    public FtpConnectionPool? Pool
    {
        get
        {
            // Keep ownership in _pool for mount-failure cleanup, but do not let a
            // scan/invite borrow before Initialize has established pool readiness.
            // Initialized exhausted pools stay visible so callers can recover them.
            var pool = _pool;
            return pool is { IsConnected: true, IsDisposed: false } ? pool : null;
        }
    }
    public FtpClientFactory? Factory => _factory;
    internal Func<IReadOnlyList<MountService>>? DownloadSites { get; init; }
    public FtpOperations? Ftp => _ftp;
    public DirectoryCache? Cache => _cache;
    public DownloadManager? Downloads => _downloadManager;
    internal event Action? TransferChanged;
    public FtpSearchService? Search => _searchService;
    public WishlistMatcher? Matcher => _wishlistMatcher;

    private readonly GlDrive.Downloads.Segmented.IRaceLoginLender? _raceLoginLender;
    private readonly WantedAcquisitionCoordinator? _wantedCoordinator;
    private readonly Hooks.HookRunner? _hooks;
    private readonly Action? _completedDownload;

    public MountService(ServerConfig serverConfig, DownloadConfig downloadConfig, CertificateManager certManager,
        GlDrive.Downloads.Segmented.IRaceLoginLender? raceLoginLender = null,
        WantedAcquisitionCoordinator? wantedCoordinator = null, Hooks.HookRunner? hooks = null, Action? completedDownload = null)
    {
        _serverConfig = serverConfig;
        _downloadConfig = downloadConfig;
        _certManager = certManager;
        _raceLoginLender = raceLoginLender;
        _wantedCoordinator = wantedCoordinator;
        _hooks = hooks;
        _completedDownload = completedDownload;
    }

    private IReadOnlyList<DownloadMirror> FindDownloadMirrors(string release)
    {
        var mirrors = new List<DownloadMirror>();
        foreach (var site in DownloadSites?.Invoke() ?? [])
        {
            if (site.ServerId == ServerId || site._stopping || site.CurrentState != MountState.Connected ||
                site.Pool is not { IsThrottled: false } || site._streamingDownloader is not { } downloader) continue;
            var match = site.Search?.GetCachedIndexSnapshot().Entries.FirstOrDefault(e =>
                string.Equals(e.ReleaseName, release, StringComparison.OrdinalIgnoreCase) &&
                RacePullPolicy.SafeReleasePath(e.ReleaseName, e.RemotePath));
            if (match != null) mirrors.Add(new(site.ServerId, site.ServerName, match.RemotePath, downloader));
        }
        return mirrors;
    }

    public async Task Mount(CancellationToken ct = default)
    {
        if (_mounted) return;

        SetState(MountState.Connecting);

        try
        {
            // An occupied letter may belong to a local disk, an SMB share, or a
            // different server. Never disconnect it as speculative stale cleanup.
            if (_serverConfig.Mount.MountDrive)
                MountPointGuard.EnsureAvailable(_serverConfig.Mount.DriveLetter, Directory.GetLogicalDrives());

            _factory = new FtpClientFactory(_serverConfig, _certManager);
            // If spread is configured, reduce main pool to leave room for spread connections
            // within the server's login limit (typically 4 simultaneous logins)
            var mainPoolSize = _serverConfig.Pool.PoolSize;
            if (_serverConfig.SpreadSite?.Sections.Count > 0)
                mainPoolSize = Math.Min(mainPoolSize, 2);
            // Resolve the account-wide login gate (shared with the spread + download
            // pools for the same host:port:username) so total live logins across all
            // subsystems never exceed the account cap — the root-cause fix for the
            // self-inflicted 530 / BNC-cooldown storms.
            var conn = _serverConfig.Connection;
            var loginGate = ServerLoginGateRegistry.GetOrCreate(
                conn.Host, conn.Port, conn.Username,
                _serverConfig.Pool.LoginCap, _serverConfig.Pool.LoginHeadroom, _serverConfig.Id);
            // Do not give this non-priority pool a higher local ceiling than the
            // gate can ever grant it. Otherwise a second concurrent main-pool
            // borrow tries to create a login, waits for an impossible permit, and
            // emits "Account login cap reached" instead of simply waiting for the
            // existing pooled connection to return.
            mainPoolSize = Math.Min(mainPoolSize,
                Math.Max(1, loginGate.Limit - loginGate.Reserved));
            _pool = new FtpConnectionPool(_factory, mainPoolSize, loginGate);
            await _pool.Initialize(ct);

            // Warm idle main-pool connections ourselves now that FluentFTP's
            // background NoopDaemon is disabled (it raced reads against disposal
            // and crashed the process — see FtpClientFactory). This keepalive is
            // owner-exclusive: it reads each connection out of the channel before
            // NOOPing, so no read ever races a quarantine/dispose. NOOP cadence
            // tracks the configured keepalive interval (default 15s), staying well
            // under the BNC's <30s idle-drop. validateOnBorrow stays off — the
            // filesystem path already gates borrows via IsGnuTlsHealthy and a
            // per-borrow NOOP would add latency to every file operation.
            _pool.ConfigureHealth(
                validateOnBorrow: false,
                keepaliveSeconds: Math.Clamp(_serverConfig.Pool.KeepaliveIntervalSeconds, 10, 120));

            _ftp = new FtpOperations(_pool);
            _cache = new DirectoryCache(
                _serverConfig.Cache.DirectoryListingTtlSeconds,
                _serverConfig.Cache.MaxCachedDirectories);
            // Wire stale-while-revalidate: when a cached listing expires, return stale
            // data immediately and refresh in the background
            _cache.BackgroundRefresh = async remotePath =>
            {
                try
                {
                    var fetchEpoch = _cache.BeginFetch();
                    var items = await _ftp.ListDirectory(remotePath);
                    _cache.Set(remotePath, items, fetchEpoch);
                }
                catch (Exception ex)
                {
                    Log.Debug(ex, "Background refresh failed for {Path}", remotePath);
                }
            };

            // Mount WinFsp drive if enabled
            if (_serverConfig.Mount.MountDrive)
            {
                _fileSystem = new GlDriveFileSystem(
                    _ftp, _cache,
                    _serverConfig.Connection.RootPath,
                    _serverConfig.Mount.VolumeLabel,
                    _serverConfig.Cache.FileInfoTimeoutMs,
                    _serverConfig.Cache.DirectoryListTimeoutSeconds,
                    _serverConfig.Cache.ReadBufferSpillThresholdMb);

                _host = new FileSystemHost(_fileSystem);
                _host.Prefix = @$"\GlDrive\{_serverConfig.Id}";

                var mountPoint = _serverConfig.Mount.DriveLetter + ":";
                Log.Information("Mounting {MountPoint} for server {ServerName} (prefix: {Prefix})...",
                    mountPoint, _serverConfig.Name, _host.Prefix);

                var status = _host.Mount(mountPoint, null, false, 0);
                if (status < 0)
                {
                    throw new InvalidOperationException(
                        $"WinFsp Mount failed with NTSTATUS 0x{status:X8}");
                }
            }
            else
            {
                Log.Information("Drive mount disabled for server {ServerName}, connecting without drive letter", _serverConfig.Name);
            }

            _mounted = true;

            // Start connection monitor
            _monitor = new ConnectionMonitor(_pool, _factory, _serverConfig.Pool);
            _monitor.RetryNotBeforeUtc = () => RetryNotBeforeUtc?.Invoke();
            _monitor.FailureObserved += (failure, connectAttempt, started) =>
                ConnectionFailureObserved?.Invoke(failure, connectAttempt, started);
            _monitor.ConnectionLost += () => SetState(MountState.Reconnecting);
            _monitor.ConnectionRestored += () => SetState(MountState.Connected);
            _monitor.BncRateLimitDetected += msg => BncRateLimitDetected?.Invoke(msg);
            _monitor.PeriodicMetricsCallback = () =>
            {
                _cache?.LogMetrics();
                _ = RefreshStatsAsync();
            };
            _monitor.Start();

            // Start release monitor
            _releaseMonitor = new NewReleaseMonitor(_pool, _serverConfig.Notifications, () => CurrentState, ReleaseMonitorHealth);
            _releaseMonitor.NewReleaseDetected += (category, release, remotePath) => NewReleaseDetected?.Invoke(category, release, remotePath);
            _releaseMonitor.Start();

            // Initialize download subsystem
            var downloadStore = new DownloadStore(_serverConfig.Id);
            downloadStore.Load();
            var wishlistStore = new WishlistStore();
            wishlistStore.Load();

            // Downloads run on the main pool, capped by the shared account login
            // gate. (A separate download pool was evaluated but rejected: at the
            // conservative login cap its idle connection permanently holds a permit
            // and starves the spread pool's initialization.) A second stream comes only
            // from borrowing the race login while this site is not racing — see
            // RaceLoginLaneSource. The global speed limit is app-wide (shared pacer);
            // the per-server limit applies on top.
            _streamingDownloader = new StreamingDownloader(
                _pool, _serverConfig.Id, _downloadConfig, _serverConfig.SpeedLimitKbps, _raceLoginLender)
            {
                FindMirrors = FindDownloadMirrors
            };
            _downloadManager = new DownloadManager(downloadStore, _ftp, _streamingDownloader,
                _downloadConfig, _diskReservation);
            _downloadManager.DownloadStatusChanged += _ => TransferChanged?.Invoke();
            _downloadManager.DownloadProgressChanged += (_, _) => TransferChanged?.Invoke();
            if (_hooks != null) _downloadManager.DownloadSettled += _hooks.Publish;
            if (_completedDownload != null) _downloadManager.DownloadSettled += ev =>
            { if (ev.Event == "download.complete") _completedDownload(); };
            _downloadManager.BackgroundPullMayRun = () => !_stopping &&
                (_raceLoginLender?.IsRaceIdle(_serverConfig.Id) ?? true);
            if (_raceLoginLender is GlDrive.Spread.SpreadManager spread)
                _downloadManager.TransferMeasured += (bytes, elapsed) => spread.TransferSpeeds.RecordTransfer(
                    _serverConfig.Id, DownloadSourceRanker.LocalDestination, bytes, elapsed);
            _downloadManager.Relocation = new DownloadRelocation(() => _serverConfig, _ftp.DirectoryExists);
            _searchService = new FtpSearchService(_pool, _serverConfig.Search);
            _searchService.StartIndexer();
            _wishlistMatcher = new WishlistMatcher(wishlistStore, _downloadManager, _ftp, _downloadConfig,
                _serverConfig.Id, _serverConfig.Name);
            if (_hooks != null) _wishlistMatcher.MatchFound += (_, category, release) =>
                _hooks.Publish(new("wishlist.grab", release, category, SceneNameParser.Parse(release).Quality.ToString(), "Queued"));
            if (_wantedCoordinator != null) _wishlistMatcher.AttachWantedCoordinator(_wantedCoordinator);

            _releaseMonitor.NewReleaseDetected += (category, release, remotePath) =>
            {
                if (_downloadConfig.AutoDownloadWishlist)
                    _wishlistMatcher?.OnNewRelease(category, release, remotePath);
            };

            _downloadManager.Start();

            SetState(MountState.Connected);
            var driveInfo = _serverConfig.Mount.MountDrive ? $"Drive {_serverConfig.Mount.DriveLetter}:" : "No drive";
            Log.Information("{DriveInfo} connected for server {ServerName}", driveInfo, _serverConfig.Name);

            // Kick off an initial stats fetch so the status bar populates fast,
            // rather than waiting ~5 minutes for the first periodic tick.
            // Must run AFTER SetState(Connected) — RefreshStatsAsync's guard would otherwise bail.
            _ = RefreshStatsAsync();
        }
        catch (Exception ex)
        {
            // Debug, not Error: every caller of Mount (ServerManager.MountAll and
            // RemountLoop) logs this failure itself, and only the caller knows whether
            // it's the first failure or the 226th retry. Logging a second stack here
            // doubled the cost of every retry — see MountFailureLogPolicy.
            Log.Debug(ex, "Mount failed for server {ServerName}", _serverConfig.Name);
            SetState(MountState.Error);
            Cleanup();
            throw;
        }
    }

    public void OnIrcRelease(string category, string release)
    {
        if (_downloadConfig.AutoDownloadWishlist)
            _wishlistMatcher?.OnIrcRelease(_serverConfig, category, release);
    }

    public async Task UnmountAsync()
    {
        _stopping = true;
        _wishlistMatcher?.DetachWantedCoordinator();
        if (!_mounted) return;

        Log.Information("Unmounting drive for server {ServerName}...", _serverConfig.Name);

        var timeout = TimeSpan.FromSeconds(5);

        // 1. Signal all background tasks to cancel (non-blocking)
        _releaseMonitor?.Stop();
        _monitor?.Stop();
        _downloadManager?.Stop();
        _searchService?.StopIndexer();

        // 2. Wait for background tasks to finish (with timeout)
        var stopTasks = new List<Task>();
        if (_releaseMonitor != null) stopTasks.Add(_releaseMonitor.StopAsync(timeout));
        if (_monitor != null) stopTasks.Add(_monitor.StopAsync(timeout));
        if (_downloadManager != null) stopTasks.Add(_downloadManager.StopAsync(timeout));
        if (_searchService != null) stopTasks.Add(_searchService.StopIndexerAsync(timeout));

        try
        {
            await Task.WhenAll(stopTasks).WaitAsync(TimeSpan.FromSeconds(8));
        }
        catch (TimeoutException)
        {
            Log.Warning("Background tasks did not stop in time for {ServerName} — proceeding with cleanup", _serverConfig.Name);
        }
        // Best-effort: a stopping task may fault; never let it block unmount.
        catch (Exception ex) { Log.Debug(ex, "Background task stop faulted during unmount for {ServerName}", _serverConfig.Name); }

        // 3. Unmount WinFsp host
        try
        {
            _host?.Unmount();
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Unmount error");
        }

        // 4. Dispose resources with timeout
        await CleanupAsync();
        _mounted = false;
        SetState(MountState.Unmounted);
        Log.Information("Drive unmounted for server {ServerName}", _serverConfig.Name);
    }

    public void Unmount()
    {
        _stopping = true;
        _wishlistMatcher?.DetachWantedCoordinator();
        if (!_mounted) return;
        // Sync fallback for Dispose() — just signal cancellation and tear down fast
        Log.Information("Unmounting drive (sync) for server {ServerName}...", _serverConfig.Name);
        _releaseMonitor?.Stop();
        _monitor?.Stop();
        _downloadManager?.Stop();
        _searchService?.StopIndexer();

        // Best-effort WinFsp unmount on the sync teardown path; a dead host shouldn't block Dispose.
        try { _host?.Unmount(); } catch (Exception ex) { Log.Debug(ex, "Sync unmount error for {ServerName}", _serverConfig.Name); }

        Cleanup();
        _mounted = false;
        SetState(MountState.Unmounted);
    }

    public void RefreshCache()
    {
        _cache?.Clear();
    }

    internal async Task ApplyLiveConfigAsync(IReadOnlyList<string> changes)
    {
        if (_stopping) return;
        bool Changed(string prefix) => changes.Any(p => p == prefix || p.StartsWith(prefix + ".", StringComparison.Ordinal));
        if (Changed("notifications") && _pool != null)
        {
            if (_releaseMonitor != null) await _releaseMonitor.StopAndDrainAsync();
            if (_stopping) return;
            _releaseMonitor = new NewReleaseMonitor(_pool, _serverConfig.Notifications, () => CurrentState, ReleaseMonitorHealth);
            _releaseMonitor.NewReleaseDetected += (category, release, path) =>
            {
                NewReleaseDetected?.Invoke(category, release, path);
                if (_downloadConfig.AutoDownloadWishlist) _wishlistMatcher?.OnNewRelease(category, release, path);
            };
            _releaseMonitor.Start();
            Log.Information("Configuration for {Server}: restarted release monitor", ServerName);
        }
        if (Changed("search") && _searchService != null)
        {
            await _searchService.RescheduleIndexerAsync();
            if (_stopping) return;
            Log.Information("Configuration for {Server}: rescheduled search crawler", ServerName);
        }
        if (Changed("cache"))
        {
            _cache?.UpdateOptions(_serverConfig.Cache.DirectoryListingTtlSeconds, _serverConfig.Cache.MaxCachedDirectories);
            _fileSystem?.UpdateCacheOptions(_serverConfig.Cache);
            if (Changed("cache.fileInfoTimeoutMs") && _host != null)
                Log.Information("Configuration for {Server}: cache.fileInfoTimeoutMs takes effect on the next drive mount (WinFsp volume parameter)", ServerName);
        }
        if (Changed("pool.keepaliveIntervalSeconds"))
            _pool?.ConfigureHealth(false, Math.Clamp(_serverConfig.Pool.KeepaliveIntervalSeconds, 10, 120));
        if (Changed("spreadSite.sections") && _serverConfig.SpreadSite.Sections.Count > 0)
            // Removing sections keeps the conservative bound until the next connection rebuild.
            // Never increase login ownership merely because a routing rule was removed.
            _pool?.ShrinkMaxSize(2);
        if (Changed("speedLimitKbps")) _streamingDownloader?.UpdateSpeedLimit(_serverConfig.SpeedLimitKbps);
        if (Changed("siteStatsCommand"))
        {
            _statsProbeCache.Reset();
        }
        if (Changed("name")) _wishlistMatcher?.UpdateServerName(_serverConfig.Name);
        if (Changed("downloads"))
        {
            _downloadManager?.RefreshOptions();
            GlDrive.Downloads.Segmented.DownloadNetworkServices.Initialize(_downloadConfig);
        }
    }

    private async Task CleanupAsync()
    {
        _wishlistMatcher?.DetachWantedCoordinator();
        _downloadManager?.Dispose();
        _downloadManager = null;
        _wishlistMatcher = null;
        _searchService?.Dispose();
        _searchService = null;
        _streamingDownloader = null;
        _releaseMonitor = null;
        _monitor = null;
        _host?.Dispose();
        _host = null;
        _fileSystem = null;
        _cache = null;
        _ftp = null;

        if (_pool != null)
        {
            try
            {
                await _pool.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch (TimeoutException)
            {
                Log.Warning("Pool dispose timed out — abandoning connections");
            }
            // Best-effort: a non-timeout dispose fault (dead socket, GnuTLS) must not block unmount.
            catch (Exception ex) { Log.Debug(ex, "Pool dispose error during unmount for {ServerName}", _serverConfig.Name); }
            _pool = null;
        }

        _factory = null;
    }

    private void Cleanup()
    {
        _wishlistMatcher?.DetachWantedCoordinator();
        _downloadManager?.Dispose();
        _downloadManager = null;
        _wishlistMatcher = null;
        _searchService?.Dispose();
        _searchService = null;
        _streamingDownloader = null;
        _releaseMonitor = null;
        _monitor = null;
        _host?.Dispose();
        _host = null;
        _fileSystem = null;
        _cache = null;
        _ftp = null;

        // Fire-and-forget pool dispose with timeout — don't block on dead TCP connections.
        // The inner try/catch logs expected faults; the OnlyOnFaulted continuation is a
        // backstop so no dispose fault escapes as an unobserved TaskException (which can
        // crash the process on finalization) — matches the pool-lifecycle logging style.
        var pool = _pool;
        _pool = null;
        if (pool != null)
            _ = Task.Run(async () =>
            {
                try
                {
                    await pool.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
                }
                catch (TimeoutException)
                {
                    Log.Warning("Pool dispose timed out (sync cleanup) — abandoning connections");
                }
                catch (Exception ex) { Log.Debug(ex, "Pool dispose error"); }
            }).ContinueWith(
                t => Log.Debug(t.Exception, "Pool dispose task faulted (sync cleanup)"),
                TaskContinuationOptions.OnlyOnFaulted);

        _factory = null;
    }

    private void SetState(MountState state)
    {
        CurrentState = state;
        StateChanged?.Invoke(state);
    }

    public async Task RefreshStatsAsync()
    {
        var probeState = _statsProbeCache.Read();
        var workingStatsCommand = probeState.WorkingCommand;
        var statsViaListTrailer = probeState.ViaListTrailer;
        var statsUnavailableUntil = probeState.UnavailableUntil;
        if (_pool == null || _ftp == null || CurrentState != MountState.Connected)
        {
            Log.Information("RefreshStatsAsync skipped for {Server}: pool={HasPool} state={State}",
                _serverConfig.Name, _pool != null, CurrentState);
            return;
        }

        // Negative cache: if we already learned this site grants NO stats access, don't
        // re-probe the whole candidate chain (+ LIST trailer) every tick — that burns a
        // login per command on accounts capped at ~4 logins. Re-probe only after the TTL.
        if (workingStatsCommand == null && DateTime.UtcNow < statsUnavailableUntil)
            return;

        // Try the configured command first, then fall back through common glftpd variants
        // until one yields parsed credits or ratio. SITE USER <self> is the only command
        // that reliably exposes per-user credits/ratio on glftpd; the others are site totals.
        var user = _serverConfig.Connection.Username;
        var candidates = new List<string>();
        // Positive cache: once a command worked, reuse it first (and let the rest follow
        // as fallback in case the site changed).
        if (workingStatsCommand != null) candidates.Add(workingStatsCommand);
        if (!candidates.Contains(_serverConfig.SiteStatsCommand, StringComparer.OrdinalIgnoreCase))
            candidates.Add(_serverConfig.SiteStatsCommand);
        var fallbacks = new List<string>();
        if (!string.IsNullOrWhiteSpace(user))
        {
            fallbacks.Add($"SITE USER {user}");
            fallbacks.Add($"SITE STATS {user}");
        }
        fallbacks.AddRange(new[] { "SITE STATS", "SITE TRAFFIC", "SITE USER" });
        foreach (var fallback in fallbacks)
        {
            if (!candidates.Contains(fallback, StringComparer.OrdinalIgnoreCase))
                candidates.Add(fallback);
        }

        try
        {
            var timeout = TimeSpan.FromSeconds(10);
            using var borrowCts = new CancellationTokenSource(timeout);
            PooledConnection borrowed;
            try
            {
                borrowed = await _pool.BorrowFor(FtpBorrowPurpose.SiteStats, borrowCts.Token);
            }
            catch (FtpLoginHeldException ex) when (ex.SiteHealthHold && ex.RetryAtUtc > DateTime.UtcNow)
            {
                // No command ran. Keep both the snapshot and the command cache.
                Log.Information("RefreshStatsAsync deferred for {Server}: automatic logins held until {RetryAtUtc}",
                    _serverConfig.Name, ex.RetryAtUtc);
                return;
            }
            catch (OperationCanceledException) when (borrowCts.IsCancellationRequested)
            {
                // Background stats may wait behind downloads on the sole available login.
                // No command has started, so retain the last snapshot/cache and try next tick.
                // Keep this catch scoped to Borrow: a deadline during SITE or LIST can leave
                // unread replies and must still poison the lease and report the real failure.
                Log.Information("RefreshStatsAsync skipped for {Server}: no connection available within 10s",
                    _serverConfig.Name);
                return;
            }
            await using var conn = borrowed;
            using var statsCts = new CancellationTokenSource(timeout);
            SiteStats? best = null;
            bool connDied = false;
            // Trailer-only sites (e.g. SITEC): every SITE candidate is ACL-denied but the
            // 226 LIST trailer carries credits. Trailer success is neither a "clean
            // no-access" (negative cache) nor a working SITE command (positive cache),
            // so without this flag the 5-command dead chain re-ran every 5-min tick
            // (~1,170 wasted SITE probes/day observed 2026-07-01). Go straight to the
            // trailer; if it ever stops yielding, re-probe the chain next tick.
            if (!statsViaListTrailer)
            foreach (var cmd in candidates)
            {
                // If the BNC silently dropped this control connection between candidates,
                // FluentFTP's response parser throws ArgumentOutOfRangeException
                // ("sourceIndex (-10) must be >= 0") on every subsequent command. Bail out
                // immediately — the next periodic tick will borrow a fresh connection.
                if (!conn.Client.IsConnected)
                {
                    Log.Information("RefreshStatsAsync: connection dropped before '{Cmd}' for {Server}; aborting candidate loop",
                        cmd, _serverConfig.Name);
                    connDied = true;
                    break;
                }
                Log.Debug("RefreshStatsAsync running for {Server} via '{Cmd}'", _serverConfig.Name, cmd);
                try
                {
                    var stats = await SiteStatsCollector.RefreshAsync(
                        conn.Client, cmd, statsCts.Token);
                    if (stats.Credits != null || stats.Ratio != null)
                    {
                        best = stats;
                        workingStatsCommand = cmd; // positive cache: reuse next tick
                        break;
                    }
                    best ??= stats; // remember first attempt for null fallback
                }
                catch (Exception cmdEx)
                {
                    // Negative SITE replies return normally. A thrown command is
                    // inconclusive and may leave a reply pending even when IsConnected
                    // is still true. Retry with a fresh session on the next refresh;
                    // never turn a transport fault into a six-hour access denial.
                    conn.Poison($"SITE stats command '{cmd}': {cmdEx.GetType().Name}");
                    throw;
                }
            }

            // Last resort: many BNCs (Siteb, zSBNC variants) don't expose credits via any
            // SITE command — they append them to the 226 trailer of every directory listing.
            // Trigger a small LIST and parse client.LastReply, which holds that trailer.
            // Skip when the connection already died — LIST will just throw the same parser error.
            if (!connDied && (best == null || (best.Credits == null && best.Ratio == null)))
            {
                Log.Debug("RefreshStatsAsync falling back to LIST trailer for {Server}", _serverConfig.Name);
                // Honor the deadline and shared CPSV/quarantine policy. Let failures
                // leave through the outer handler BEFORE reaching the no-access cache:
                // a failed LIST is not a successful trailer with no account stats.
                // A LIST needs a passive data connection and a completion reply. Give
                // it the normal FTP read budget, independent of preceding SITE probes.
                using var listingCts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                await _ftp.ListDirectory(conn, _serverConfig.Connection.RootPath, listingCts.Token);
                var reply = conn.Client.LastReply;
                var body = (reply.InfoMessages ?? string.Empty) + "\n" + (reply.Message ?? string.Empty);
                Log.Debug("LIST trailer for {Server} bodyLen={Len}",
                    _serverConfig.Name, body.Length);
                var trailer = SiteStatsCollector.Parse(body);
                if (trailer.Credits != null || trailer.Ratio != null)
                {
                    best = trailer;
                    if (!statsViaListTrailer)
                        Log.Information("Stats available for {Server} via {Protocol} LIST trailer",
                            _serverConfig.Name, _pool.UseCpsv ? "CPSV" : "standard");
                    statsViaListTrailer = true; // positive cache: skip the dead SITE chain next tick
                }
            }

            // Negative cache: a CLEAN no-access result (every candidate fell through and
            // the LIST trailer yielded nothing, with the connection still alive) means this
            // site simply doesn't expose stats to us. Back off for the TTL so we stop
            // re-probing it every tick. A transient drop (connDied) is NOT cached — the next
            // tick borrows a fresh connection and tries again.
            bool gotStats = best?.Credits != null || best?.Ratio != null;
            if (!gotStats && !connDied)
            {
                if (statsViaListTrailer)
                {
                    // The cached trailer path stopped yielding — the SITE chain was
                    // skipped this tick, so re-probe it next tick before concluding
                    // the site grants no stats access at all.
                    statsViaListTrailer = false;
                }
                else
                {
                    workingStatsCommand = null;
                    statsUnavailableUntil = DateTime.UtcNow + StatsUnavailableTtl;
                    Log.Information("SITE STATS unavailable for {Server} (no command grants access) — " +
                        "backing off probes for {Hours}h", _serverConfig.Name, StatsUnavailableTtl.TotalHours);
                }
            }

            Stats = best;
            Log.Debug("SITE STATS result for {Server}: credits={Credits} ratio={Ratio}",
                _serverConfig.Name, best?.Credits ?? "(null)", best?.Ratio ?? "(null)");
            StatsChanged?.Invoke();
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "RefreshStatsAsync failed for {Server}", _serverConfig.Name);
        }
        finally
        {
            // A settings edit can occur while SITE/LIST is in flight. Its result may
            // still update displayed stats, but must not restore the old probe cache.
            _statsProbeCache.TryPublish(new(probeState.Generation, workingStatsCommand,
                statsViaListTrailer, statsUnavailableUntil));
        }
    }

    public void Dispose()
    {
        Unmount();
        GC.SuppressFinalize(this);
    }
}

public enum MountState
{
    Unmounted,
    Connecting,
    Connected,
    Reconnecting,
    Error
}
