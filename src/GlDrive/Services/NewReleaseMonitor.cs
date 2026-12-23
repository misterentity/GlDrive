using FluentFTP;
using System.IO;
using GlDrive.Config;
using GlDrive.Ftp;
using Serilog;

namespace GlDrive.Services;

public class NewReleaseMonitor
{
    private readonly Func<string, CancellationToken, Task<FtpListItem[]>> _listDirectory;
    private readonly Func<int> _activeCount;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly string _server;
    private readonly NotificationConfig _config;
    private readonly Func<MountState> _getState;
    private readonly Dictionary<string, HashSet<string>> _snapshot = new();
    private CancellationTokenSource? _cts;
    private Task? _pollTask;
    private bool _seeded;
    private int _consecutiveErrors;
    public ReleaseMonitorHealth Health { get; }

    public event Action<string, string, string>? NewReleaseDetected; // category, release, remotePath

    public NewReleaseMonitor(FtpConnectionPool pool, NotificationConfig config, Func<MountState> getState,
        ReleaseMonitorHealth? health = null)
        : this(config, getState, new FtpOperations(pool).ListDirectory,
            () => pool.ActiveCount, pool.ControlHost, health: health)
    {
    }

    internal NewReleaseMonitor(NotificationConfig config, Func<MountState> getState,
        Func<string, CancellationToken, Task<FtpListItem[]>> listDirectory,
        Func<int> activeCount, string server,
        Func<TimeSpan, CancellationToken, Task>? delay = null, ReleaseMonitorHealth? health = null)
    {
        _listDirectory = listDirectory;
        _activeCount = activeCount;
        _server = server;
        _delay = delay ?? Task.Delay;
        _config = config;
        _getState = getState;
        Health = health ?? new ReleaseMonitorHealth();
    }

    public void Start()
    {
        if (!_config.Enabled) return;
        _cts = new CancellationTokenSource();
        _pollTask = PollLoop(_cts.Token);
        Log.Information("NewReleaseMonitor started — watching {Path} every {Interval}s",
            _config.WatchPath, _config.PollIntervalSeconds);
    }

    public async Task StopAsync(TimeSpan? timeout = null)
    {
        _cts?.Cancel();
        if (_pollTask != null)
        {
            try
            {
                await _pollTask.WaitAsync(timeout ?? TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                Log.Warning("NewReleaseMonitor stop timed out — abandoning background task");
            }
            catch { }
        }
        _cts?.Dispose();
        _cts = null;
    }

    public void Stop()
    {
        _cts?.Cancel();
        _cts?.Dispose();
        _cts = null;
    }

    internal async Task StopAndDrainAsync()
    {
        _cts?.Cancel();
        if (_pollTask != null)
        {
            try { await _pollTask; }
            catch (OperationCanceledException) { }
        }
        _cts?.Dispose();
        _cts = null;
    }

    internal async Task PollLoop(CancellationToken ct)
    {
        DateTime? heldUntil = null;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var delay = _consecutiveErrors >= 3
                    ? Math.Min(_config.PollIntervalSeconds * 2, 300)
                    : _config.PollIntervalSeconds;
                // Check for early recovery within five minutes without shortening
                // a longer configured interval or bypassing login admission.
                if (heldUntil is { } due)
                {
                    delay = Math.Max(delay, (int)Math.Clamp(Math.Ceiling((due - DateTime.UtcNow).TotalSeconds), 0, 300));
                    heldUntil = null;
                }
                // Mount can start on the dispatcher, which may stop pumping during shutdown.
                await _delay(TimeSpan.FromSeconds(delay), ct).ConfigureAwait(false);

                if (_getState() != MountState.Connected)
                    continue;

                await PollCycle(ct);
                _consecutiveErrors = 0;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (FtpLoginHeldException ex) when (ex.RetryAtUtc > DateTime.UtcNow)
            {
                heldUntil = ex.RetryAtUtc;
                Log.Information("NewReleaseMonitor[{Server}] poll deferred by login admission until {RetryAtUtc}", _server, heldUntil);
            }
            catch (Exception ex)
            {
                _consecutiveErrors++;
                if (_consecutiveErrors <= 3)
                    Log.Warning(ex, "NewReleaseMonitor[{Server}] poll error ({Count} consecutive)", _server, _consecutiveErrors);
                else
                    Log.Debug(ex, "NewReleaseMonitor[{Server}] poll error ({Count} consecutive, backing off)", _server, _consecutiveErrors);
            }
        }
    }

    internal async Task PollCycle(CancellationToken ct)
    {
        // A 426 interrupted the data transfer. Retry one read per cycle, even
        // across many categories, without multiplying work on a failing site.
        var interruptedRetryAvailable = true;
        async Task<FtpListItem[]> ListForPoll(string path, CancellationToken token)
        {
            try { return await _listDirectory(path, token); }
            catch (DataCommandRejectedException ex) when (ex.Code == "421" ||
                (ex.Code == "426" && interruptedRetryAvailable))
            {
                if (ex.Code == "426") interruptedRetryAvailable = false;
                token.ThrowIfCancellationRequested();
                return await _listDirectory(path, token);
            }
        }

        // FtpOperations owns borrow/disposal and quarantines unclean LIST failures,
        // while preserving connections after clean final rejections (425 / 550).
        var categories = await ListForPoll(_config.WatchPath, ct);
        if (Health.Observe(_config.WatchPath,
            categories.Count(i => i.Type is FtpObjectType.Directory or FtpObjectType.Link), DateTime.UtcNow))
            Log.Warning("NewReleaseMonitor[{Server}] found no categories under {WatchPath}; wishlist polling has no categories to watch",
                _server, _config.WatchPath);

        var excluded = _config.ExcludedCategories;
        var categoryDirs = categories
            .Where(i => i.Type is FtpObjectType.Directory or FtpObjectType.Link)
            .Select(i => i.Name)
            .Where(name => !excluded.Any(ex => string.Equals(ex, name, StringComparison.OrdinalIgnoreCase)))
            .ToList();

        Exception? firstFailure = null;
        string? firstFailedPath = null;
        var failedCategories = 0;
        foreach (var category in categoryDirs)
        {
            ct.ThrowIfCancellationRequested();

            // Throttle without holding a pool slot — sleep, then borrow per category.
            if (_activeCount() > 0)
                await _delay(TimeSpan.FromSeconds(2), ct);
            else
                await _delay(TimeSpan.FromMilliseconds(200), ct);

            var categoryPath = _config.WatchPath.TrimEnd('/') + "/" + category;
            FtpListItem[] releases;
            try
            {
                releases = await ListForPoll(categoryPath, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (FtpLoginHeldException)
            {
                // No further category can bypass account admission. Keep the
                // remaining snapshots intact for the next scheduled poll.
                throw;
            }
            catch (Exception ex)
            {
                firstFailure ??= ex;
                firstFailedPath ??= categoryPath;
                failedCategories++;
                continue;
            }

            // Zipscript status links sit beside the release they describe; reporting them
            // duplicated every notification, feed row, auto-race and wishlist pass.
            var currentNames = releases
                .Where(i => i.Type is FtpObjectType.Directory or FtpObjectType.Link)
                .Select(i => i.Name)
                .Where(name => !GlDrive.Downloads.ReleaseArtifactNames.IsSectionIndicatorName(name))
                .Where(name => !IsCalendarBucket(name))
                .ToHashSet();

            if (_snapshot.TryGetValue(category, out var previous))
            {
                if (_seeded)
                {
                    foreach (var name in currentNames)
                    {
                        if (!previous.Contains(name))
                        {
                            var remotePath = categoryPath + "/" + name;
                            Log.Information("New release: [{Category}] {Release}", category, name);
                            NewReleaseDetected?.Invoke(category, name, remotePath);
                        }
                    }
                }
            }

            _snapshot[category] = currentNames;
        }

        // Prune categories that no longer exist on the server
        var staleCategories = _snapshot.Keys.Except(categoryDirs).ToList();
        foreach (var stale in staleCategories)
            _snapshot.Remove(stale);

        if (!_seeded)
        {
            _seeded = true;
            Log.Information("NewReleaseMonitor seeded with {Count} categories", categoryDirs.Count);
        }

        // Keep successful categories current and retain failed categories' snapshots,
        // but let the loop report and back off an incomplete poll instead of resetting
        // its error counter. One summary per cycle avoids a warning per category.
        if (firstFailure != null)
            throw new IOException($"{failedCategories} category listing(s) failed; first {firstFailedPath}", firstFailure);
    }

    // Dated sections contain MMDD containers at the level normally occupied by
    // releases. Passing one to release consumers races the container itself and
    // can recursively download its contents. Do not impose IRC's scene-name
    // heuristic here: ordinary short FTP directory names remain valid releases.
    private static bool IsCalendarBucket(string name)
    {
        if (name.Length != 4 || !name.All(char.IsAsciiDigit)) return false;
        var month = (name[0] - '0') * 10 + name[1] - '0';
        var day = (name[2] - '0') * 10 + name[3] - '0';
        // Leap-day containers may remain in an archive in a non-leap year.
        return month is >= 1 and <= 12 && day >= 1 && day <= DateTime.DaysInMonth(2000, month);
    }
}
