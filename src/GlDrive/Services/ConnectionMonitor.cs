using FluentFTP.Exceptions;
using GlDrive.Config;
using GlDrive.Ftp;
using Serilog;

namespace GlDrive.Services;

public class ConnectionMonitor
{
    private readonly FtpConnectionPool _pool;
    private readonly FtpClientFactory _factory;
    private readonly PoolConfig _config;
    private CancellationTokenSource? _cts;
    private Task? _monitorTask;
    private bool _wasConnected = true;
    private int _healthCheckCount;

    // Managed timeout for the keepalive probe. Kept under FluentFTP.GnuTLS's 15s
    // CommTimeout floor so the health check yields promptly without cancelling the
    // native recv (see ProbeConnectionAsync for why cancelling it is fatal).
    private static readonly TimeSpan NoopTimeout = TimeSpan.FromSeconds(10);

    public event Action? ConnectionLost;
    public event Action? ConnectionRestored;
    public event Action<string>? BncRateLimitDetected;
    public event Action<Exception, bool, DateTime>? FailureObserved;
    public Func<DateTime?>? RetryNotBeforeUtc { get; set; }
    public Action? PeriodicMetricsCallback { get; set; }

    public ConnectionMonitor(FtpConnectionPool pool, FtpClientFactory factory, PoolConfig config)
    {
        _pool = pool;
        _factory = factory;
        _config = config;
    }

    public void Start()
    {
        _cts = new CancellationTokenSource();
        _monitorTask = MonitorLoop(_cts.Token);
    }

    public async Task StopAsync(TimeSpan? timeout = null)
    {
        _cts?.Cancel();
        if (_monitorTask != null)
        {
            try
            {
                await _monitorTask.WaitAsync(timeout ?? TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                Log.Warning("ConnectionMonitor[{Server}] stop timed out — abandoning background task", _factory.Host);
            }
            catch { }
        }
        _cts?.Dispose();
        _cts = null;
    }

    public void Stop()
    {
        _cts?.Cancel();
        // Don't dispose CTS here — MonitorLoop may still be running
        // It will be disposed in StopAsync or on next Start()
    }

    private async Task MonitorLoop(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                // Mount can start on the dispatcher, which may stop pumping during shutdown.
                await Task.Delay(TimeSpan.FromSeconds(_config.KeepaliveIntervalSeconds), ct).ConfigureAwait(false);

                // Health check through an exclusively borrowed session.
                bool probed;
                Exception? failure = null;
                var checkStarted = DateTime.UtcNow;
                try
                {
                    probed = await CheckHealthAsync(ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    probed = true;
                    failure = ex;
                }
                ct.ThrowIfCancellationRequested();

                // Log periodic metrics every ~5 minutes (10 cycles at 30s interval)
                if (++_healthCheckCount % 10 == 0)
                    PeriodicMetricsCallback?.Invoke();

                if (!probed) continue;

                if (failure == null && !_wasConnected)
                {
                    _wasConnected = true;
                    Log.Information("ConnectionMonitor[{Server}]: connection restored", _factory.Host);
                    ConnectionRestored?.Invoke();
                }
                else if (failure != null && _wasConnected)
                {
                    _wasConnected = false;
                    FailureObserved?.Invoke(failure, false, checkStarted);
                    Log.Warning("ConnectionMonitor[{Server}]: connection lost ({Reason}), attempting reconnect...",
                        _factory.Host, failure.Message);
                    ConnectionLost?.Invoke();
                    await AttemptReconnect(ct);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                Log.Debug(ex, "ConnectionMonitor[{Server}]: monitor loop error", _factory.Host);
            }
        }
    }

    private Task<bool> CheckHealthAsync(CancellationToken ct) =>
        ProbeWithOneRetryAsync(ProbeFreshBorrowAsync,
            first => Log.Debug(first, "ConnectionMonitor[{Server}]: one pooled login failed its probe — re-probing on a fresh borrow before declaring the server lost", _factory.Host),
            ct);

    private async Task<Exception?> ProbeFreshBorrowAsync(CancellationToken ct)
    {
        await using var conn = await _pool.BorrowFor(FtpBorrowPurpose.ConnectionMonitor, ct);
        try
        {
            await ProbeConnectionAsync(conn, token => conn.Client.Execute(FtpConnectionPool.KeepaliveCommand, token), ct);
            return null;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            return ex; // the probe poisoned this login; disposing it frees the slot
        }
    }

    /// <summary>
    /// A failed probe proves only that ONE pooled login is dead — servers reap idle
    /// logins on their own clock. Declare the server lost only when a second, freshly
    /// borrowed login fails too. Borrow failures propagate as before (no extra login).
    /// </summary>
    internal static async Task<bool> ProbeWithOneRetryAsync(
        Func<CancellationToken, Task<Exception?>> probeFreshBorrow, Action<Exception> onFirstFailure,
        CancellationToken ct)
    {
        try
        {
            var first = await probeFreshBorrow(ct);
            if (first is null) return true;
            onFirstFailure(first);
            var second = await probeFreshBorrow(ct);
            if (second is not null)
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(second);
            return true;
        }
        catch (FtpLoginHeldException ex) when (ex.SiteHealthHold)
        {
            // Local admission deferred the borrow. Keep the last observed connection state.
            ct.ThrowIfCancellationRequested();
            return false;
        }
    }

    internal static async Task ProbeConnectionAsync(
        PooledConnection conn, Func<CancellationToken, Task<FluentFTP.FtpReply>> executeNoop,
        CancellationToken ct, TimeSpan? timeout = null)
    {
        ct.ThrowIfCancellationRequested();
        Task<FluentFTP.FtpReply>? noop = null;
        try
        {
            // Cancel only the managed wait. Cancelling the native GnuTLS recv can race
            // session teardown and crash the process. Failed/abandoned reads must use
            // the pool's deferred quarantine, including cancellation during shutdown.
            noop = executeNoop(CancellationToken.None);
            var reply = await noop.WaitAsync(timeout ?? NoopTimeout, ct);
            ct.ThrowIfCancellationRequested();
            // Execute returns negative FTP replies normally; awaiting it is not proof
            // of health. The probe requires a positive completion (not a 1xx/3xx reply).
            if (reply.Code?.StartsWith("2", StringComparison.Ordinal) != true)
                throw new FtpCommandException(reply);
        }
        catch
        {
            conn.Poison("keepalive probe failed");
            if (noop != null)
                _ = noop.ContinueWith(t => { _ = t.Exception; }, TaskScheduler.Default);
            throw;
        }
    }

    private async Task AttemptReconnect(CancellationToken ct)
    {
        var delay = _config.ReconnectInitialDelaySeconds;
        var maxDelay = _config.ReconnectMaxDelaySeconds;

        while (!ct.IsCancellationRequested)
        {
            var attemptStarted = DateTime.UtcNow;
            try
            {
                Log.Information("ConnectionMonitor[{Server}]: reconnecting in {Delay}s...", _factory.Host, delay);
                await Task.Delay(TimeSpan.FromSeconds(delay), ct);
                // Re-read on every bounded wait so live disable/manual recovery and
                // shared account failures are observed without creating a new login.
                while (RetryNotBeforeUtc?.Invoke() is { } retryAt && retryAt > DateTime.UtcNow)
                    await Task.Delay(TimeSpan.FromSeconds(Math.Clamp((retryAt - DateTime.UtcNow).TotalSeconds, 0.1, 30)), ct);

                attemptStarted = DateTime.UtcNow;
                await _pool.Initialize(ct);
                // Initialize is a no-op when another connection already exists. Verify
                // a real reply before announcing recovery, even in a nonempty pool.
                if (!await CheckHealthAsync(ct)) continue;
                ct.ThrowIfCancellationRequested();
                _wasConnected = true;
                Log.Information("ConnectionMonitor[{Server}]: reconnected successfully", _factory.Host);
                ConnectionRestored?.Invoke();
                return;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                FailureObserved?.Invoke(ex, true, attemptStarted);
                if (ex is FtpCommandException ftpEx &&
                    LoginAttemptGovernor.IsBncCooldown(ftpEx))
                {
                    var bncCooldown = 7200; // 2 hours in seconds
                    Log.Warning("ConnectionMonitor[{Server}]: BNC rate-limit detected ({Code}: {Message}) — backing off for {Cooldown}s",
                        _factory.Host, ftpEx.CompletionCode, ftpEx.Message, bncCooldown);
                    BncRateLimitDetected?.Invoke(
                        $"BNC rate-limit ({ftpEx.CompletionCode}) — cooldown ~2 hours");
                    delay = bncCooldown;
                }
                else
                {
                    Log.Warning(ex, "ConnectionMonitor[{Server}]: reconnect attempt failed", _factory.Host);
                    delay = Math.Min(delay * 2, maxDelay);
                }
            }
        }
    }
}
