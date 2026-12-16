using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net.Security;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using FluentFTP;
using GlDrive.Ftp;
using Serilog;

namespace GlDrive.Spread;

public enum TransferState { Idle, NegotiatingPassive, NegotiatingActive, Transferring, Complete, Error }

/// <summary>
/// Which connection a failed FXP transfer should poison. Set ONLY for clean
/// negotiation-phase protocol-reply failures where the responsible side is
/// unambiguous and no data flowed (so the peer's GnuTLS session is intact). The
/// data/TLS phase, timeouts, the relay loop, and the top-level catch all leave
/// this <see cref="None"/>, which the caller conservatively maps to Both — never
/// under-poisoning a possibly-corrupt session (a native-crash risk).
/// </summary>
/// <summary>
/// Which connection a failed transfer may have left corrupt. None (the default) and
/// Both poison both connections. Neither is the explicit "clean protocol rejection
/// before any transfer began" verdict: both control channels answered in sync, so
/// neither login is spent.
/// </summary>
public enum FxpFaultSide { None, Source, Dest, Both, Neither }

/// <summary>Outcome of <see cref="FxpTransfer.RecordDirectFailure"/>. <see cref="Tolerated"/> is a
/// route that worked direct this session failing once: it stays direct.</summary>
internal enum DirectProbeFailure { NotCached, First, Reprobe, Tolerated }

internal sealed class DirectFxpCompletionException(string message) : IOException(message);

public class FxpTransfer
{
    private readonly Action<GlDrive.AiAgent.FileTransferEvent> _recordTransfer;
    private readonly HashSet<AsyncFtpClient> _sscnClientRoles = [];
    private static readonly TimeSpan SscnResetTimeout = TimeSpan.FromSeconds(3);

    public FxpTransfer() : this(evt => App.TelemetryRecorder?.Record(GlDrive.AiAgent.TelemetryStream.Transfers, evt)) { }

    internal FxpTransfer(Action<GlDrive.AiAgent.FileTransferEvent> recordTransfer) => _recordTransfer = recordTransfer;

    private static readonly Regex PasvRegex = new(@"\((\d+),(\d+),(\d+),(\d+),(\d+),(\d+)\)", RegexOptions.Compiled);

    // Route memory for Relay mode's direct-transfer probe. The CpsvPasv attempt
    // is an optimization (direct site-to-site beats piping through local memory),
    // but a FAILED attempt is not free: the GnuTLS sessions are unrecoverable
    // afterwards, so BOTH connections are poisoned and the route pays two fresh
    // logins for the file that follows. When the failure is topological (the BNC
    // backend can't reach the dest), it repeats for EVERY file: on 2026-07-01 all
    // 852 delivered files on siteb->sited ended in a double poisoned-discard
    // (~1700 extra logins, 146 BNC-cooldown mentions), and each teardown is
    // GnuTLS recv-race crash exposure. Remember a failed route and go straight
    // to Relay; re-probe direct after the TTL in case reachability changed.
    //
    // The verdict is persisted: held only in memory, every restart re-probed the route
    // and paid the two logins again — 10 failed probes on 2026-10-27/28, one per
    // auto-update restart, on a route that has never succeeded direct since 2026-07-01.
    private static readonly ConcurrentDictionary<(string Src, string Dst), DateTime> _relayOnlyRoutes = new();
    internal static readonly TimeSpan RelayRouteRetry = TimeSpan.FromHours(6);

    // Routes that completed a direct transfer this session, with the number of consecutive
    // direct failures since (0 or 1). On 2026-11-03 siteb->sited ran direct 21 for 21 at
    // ~20 MB/s, then ONE timed-out file put it on Relay (~10 MB/s) for 6 h. A topological
    // failure repeats on every file, so a proven route keeps one failure of slack and switches
    // on the second consecutive one. Memory-only on purpose: a restart must re-earn the slack,
    // so a route that has never worked still switches on its first failure.
    private static readonly ConcurrentDictionary<(string Src, string Dst), int> _provenDirectRoutes = new();
    private static readonly object _relayRouteFileLock = new();
    private static string? _relayRouteFile;

    private sealed record RelayRouteEntry(string Src, string Dst, DateTime FailedAtUtc);

    /// <summary>
    /// Loads remembered relay-only routes from <paramref name="path"/> and saves every later
    /// change there. An unreadable file starts empty: the cost is one direct probe, never a lockout.
    /// </summary>
    internal static void EnableRelayRoutePersistence(string path)
    {
        lock (_relayRouteFileLock)
        {
            _relayRouteFile = path;
            try
            {
                if (!File.Exists(path)) return;
                var entries = System.Text.Json.JsonSerializer.Deserialize<List<RelayRouteEntry>>(File.ReadAllText(path));
                foreach (var e in entries ?? [])
                {
                    if (string.IsNullOrEmpty(e.Src) || string.IsNullOrEmpty(e.Dst)) continue;
                    var failedAt = DateTime.SpecifyKind(e.FailedAtUtc, DateTimeKind.Utc);
                    _relayOnlyRoutes.AddOrUpdate((e.Src, e.Dst), failedAt, (_, current) => current > failedAt ? current : failedAt);
                }
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "FXP relay route memory unreadable at {Path} — direct routes will be re-probed", path);
            }
        }
    }

    private static void SaveRelayRoutes()
    {
        lock (_relayRouteFileLock)
        {
            if (_relayRouteFile is not { } path) return;
            try
            {
                var entries = _relayOnlyRoutes.Select(kv => new RelayRouteEntry(kv.Key.Src, kv.Key.Dst, kv.Value)).ToList();
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                var temp = path + ".tmp";
                File.WriteAllText(temp, System.Text.Json.JsonSerializer.Serialize(entries));
                File.Move(temp, path, overwrite: true);
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "FXP relay route memory could not be saved to {Path}", path);
            }
        }
    }

    internal static bool ShouldAttemptDirect(string srcServerId, string dstServerId, DateTime nowUtc)
    {
        if (string.IsNullOrEmpty(srcServerId) || string.IsNullOrEmpty(dstServerId)) return true;
        return !_relayOnlyRoutes.TryGetValue((srcServerId, dstServerId), out var failedAt)
            || nowUtc - failedAt >= RelayRouteRetry;
    }

    /// <summary>
    /// Records a failed direct probe and says which kind it was. <see cref="DirectProbeFailure.First"/>
    /// is the route's first recorded failure; <see cref="DirectProbeFailure.Reprobe"/> is a failure
    /// of the periodic re-probe after <see cref="RelayRouteRetry"/>. Both cost two logins (the probe
    /// poisons both connections) and both are logged at Information by the caller. Before
    /// v3.10.114 the re-probe outcome was a bool "not first" and logged at Debug, so the
    /// two-login spend every 6 h on a route that has failed direct since 2026-07-01 was
    /// invisible on the Information sink (2026-09-10 14:01: `FXP complete` followed by two
    /// poisoned-discards with no explaining line).
    /// </summary>
    internal static DirectProbeFailure RecordDirectFailure(string srcServerId, string dstServerId, DateTime nowUtc)
    {
        if (string.IsNullOrEmpty(srcServerId) || string.IsNullOrEmpty(dstServerId)) return DirectProbeFailure.NotCached;
        var key = (srcServerId, dstServerId);
        if (_provenDirectRoutes.TryGetValue(key, out var strikes) && strikes == 0
            && _provenDirectRoutes.TryUpdate(key, 1, 0))
            return DirectProbeFailure.Tolerated;
        var first = !_relayOnlyRoutes.ContainsKey(key);
        _relayOnlyRoutes[key] = nowUtc;
        SaveRelayRoutes();
        return first ? DirectProbeFailure.First : DirectProbeFailure.Reprobe;
    }

    /// <summary>
    /// Records a failed direct attempt and names its consequence on the Information sink. All
    /// three failure paths report here: before v3.19.11 only one logged, so a route demoted by a
    /// completion failure switched to Relay for 6 h without a line saying so.
    /// </summary>
    internal static void ReportDirectFailure(string srcServerId, string dstServerId, string error)
    {
        // A missing source cannot be retrieved over either route. The caller still
        // discards both sessions because the destination may have a pending STOR.
        if (error.StartsWith("RETR failed: 550 ", StringComparison.OrdinalIgnoreCase)
            && MkdFailureClassifier.IsSourceFileMissing(error))
            return;

        switch (RecordDirectFailure(srcServerId, dstServerId, DateTime.UtcNow))
        {
            case DirectProbeFailure.First:
                Log.Information("FXP route {Src}->{Dst}: direct source-CPSV FXP failed ({Error}) — " +
                    "using Relay for this route for the next {Hours}h (a failed direct attempt " +
                    "poisons both connections, costing two fresh logins per file)",
                    srcServerId, dstServerId, error, RelayRouteRetry.TotalHours);
                break;
            case DirectProbeFailure.Tolerated:
                Log.Information("FXP route {Src}->{Dst}: direct source-CPSV FXP failed ({Error}) on a route that has worked " +
                    "direct — staying direct; a second consecutive failure switches it to Relay for {Hours}h",
                    srcServerId, dstServerId, error, RelayRouteRetry.TotalHours);
                break;
            case DirectProbeFailure.Reprobe:
                // The two poisoned-discards that follow this file's `FXP complete`
                // are THIS probe, not a transfer fault — name it on the same sink.
                Log.Information("FXP route {Src}->{Dst}: direct source-CPSV FXP re-probe failed again ({Error}) — " +
                    "staying on Relay for another {Hours}h; both connections poisoned (two logins)",
                    srcServerId, dstServerId, error, RelayRouteRetry.TotalHours);
                break;
            default:
                Log.Debug("Direct source-CPSV FXP failed ({Error}) — connections will be poisoned", error);
                break;
        }
    }

    internal static void RecordDirectSuccess(string srcServerId, string dstServerId)
    {
        if (string.IsNullOrEmpty(srcServerId) || string.IsNullOrEmpty(dstServerId)) return;
        _provenDirectRoutes[(srcServerId, dstServerId)] = 0;
        if (_relayOnlyRoutes.TryRemove((srcServerId, dstServerId), out _))
            SaveRelayRoutes();
    }

    internal static void ResetRelayRoutesForTests()
    {
        lock (_relayRouteFileLock) _relayRouteFile = null;
        _relayOnlyRoutes.Clear();
        _provenDirectRoutes.Clear();
    }

    public event Action<TransferState>? StateChanged;
    public event Action<long>? BytesTransferred;

    public TransferState State { get; private set; } = TransferState.Idle;
    public long TotalBytes { get; private set; }
    public string? ErrorMessage { get; private set; }

    /// <summary>
    /// Which side a failed transfer implicates (None = unknown/ambiguous ⇒ caller
    /// poisons both). Set only at unambiguous negotiation-phase protocol failures.
    /// </summary>
    public FxpFaultSide FaultSide { get; private set; } = FxpFaultSide.None;

    /// <summary>Record the faulting side, then build the exception to throw. Keeps
    /// attribution co-located with each throw site so it can't drift.</summary>
    private IOException Fault(FxpFaultSide side, string message)
    {
        FaultSide = side;
        return new IOException(message);
    }

    /// <summary>
    /// Set when the destination glftpd rejected STOR because the file was
    /// already uploaded (553 dupescript). The transfer returns success — the
    /// file IS on the destination — but the caller should skip speed-tracking
    /// and log the outcome as a dupe-skip rather than a true transfer.
    /// </summary>
    public bool WasDupe { get; private set; }
    public bool DestinationUploadPending { get; private set; }
    internal bool DirectCompletionTimedOut { get; private set; }

    /// <summary>
    /// Optional callback invoked just before STOR to create destination directories.
    /// Only called after PASV/PORT negotiation succeeds, preventing empty dir creation on failure.
    /// </summary>
    public Func<CancellationToken, Task>? BeforeStore { get; set; }

    /// <summary>
    /// True if the STOR reply matches a dupe rejection — the file is already
    /// on the destination. cbftp matches the same family of substrings in
    /// ftpconn.cpp (dupematch1 = "uploaded by", dupematch2 = "ile exists",
    /// plus the X-DUPE preamble). glftpd's dupescript and ioFTPD's XDUPE
    /// surface different wordings; cover them all.
    /// Common message forms:
    ///   553 file.r01: It was uploaded by &lt;user&gt; ( 1h 2m ago).
    ///   553 tvmaze.nfo: Upload denied by pre_check script (also called dupescript).
    ///   553 File exists.
    ///   553 file.r01: File already exists.
    ///   553-X-DUPE: file.r01
    /// </summary>
    internal static bool IsDupeRejection(FtpReply reply)
    {
        // glftpd's dupescript answers 553, but a STOR racing another uploader's open of the
        // same file fails in the filesystem: "550 System Error- <file>: File exists." (sited,
        // 2026-11-03 15:07, beside 553 "File is being uploaded by" for its siblings). The
        // wording, not the code, is what marks a dupe.
        if (reply.Code is not ("553" or "550")) return false;
        var msg = reply.Message ?? "";
        return msg.Contains("uploaded by", StringComparison.OrdinalIgnoreCase)
            || msg.Contains("dupescript", StringComparison.OrdinalIgnoreCase)
            || msg.Contains("Upload denied by pre_check", StringComparison.OrdinalIgnoreCase)
            || msg.Contains("X-DUPE", StringComparison.OrdinalIgnoreCase)
            || msg.Contains("File exists", StringComparison.OrdinalIgnoreCase)
            || msg.Contains("file exist", StringComparison.OrdinalIgnoreCase)
            || msg.Contains("already exist", StringComparison.OrdinalIgnoreCase)
            || msg.Contains("ile exists", StringComparison.OrdinalIgnoreCase);
    }

    public async Task<bool> ExecuteAsync(
        PooledConnection source, PooledConnection dest,
        string srcPath, string dstPath,
        FxpMode mode, int transferTimeoutSeconds,
        CancellationToken ct,
        string raceId = "", string srcServerId = "", string dstServerId = "",
        long fileSizeBytes = 0)
    {
        var totalSw = Stopwatch.StartNew();
        // pasvLatencyMs: time from method entry until data transfer starts (negotiation phase).
        // We measure this as the time until SetState(Transferring) is called inside each mode method,
        // which captures PASV/CPSV command round-trips + PORT/connection setup.
        // ttfbMs: FluentFTP server-to-server transfers don't expose a first-byte hook — set to 0.
        // For Relay mode, we could measure the first ReadAsync, but for consistency across all
        // modes we set ttfbMs=0 and put the full negotiation cost into pasvLatencyMs.
        var pasvSw = Stopwatch.StartNew();
        var actualMode = mode;
        bool ok;
        string? abortReason = null;
        System.Runtime.ExceptionServices.ExceptionDispatchInfo? cancellation = null;

        try
        {
            // Race-only path. Neither a remembered failure nor a clean refusal
            // may open local data sockets. Preserve the direct TLS orientation.
            if (mode == FxpMode.SourceCpsvDirect)
            {
                actualMode = FxpMode.CpsvPasv;
                ok = await ExecuteSourceCpsvDirect(source.Client, dest.Client, srcPath, dstPath,
                    transferTimeoutSeconds, ct, pasvSw);
                if (_sourceOwesRetrReply)
                    source.Poison("direct FXP dupe-skip left RETR pending on source");
                if (ok && !WasDupe)
                    RecordDirectSuccess(srcServerId, dstServerId);
                if (!ok)
                {
                    source.Poison("direct FXP completion timed out");
                    dest.Poison("direct FXP completion timed out");
                }
            }
            // Standalone copy requests retain their existing fallback policy.
            else if (mode == FxpMode.Relay)
            {
                if (!ShouldAttemptDirect(srcServerId, dstServerId, DateTime.UtcNow))
                {
                    // Route already known to fail direct CPSV-PASV — go straight to
                    // Relay and keep both connections reusable.
                    actualMode = FxpMode.Relay;
                    ok = await ExecuteRelay(source.Client, dest.Client, srcPath, dstPath, transferTimeoutSeconds, fileSizeBytes, ct, pasvSw);
                }
                else
                {
                    try
                    {
                        actualMode = FxpMode.CpsvPasv;
                        ok = await ExecuteSourceCpsvDirect(source.Client, dest.Client, srcPath, dstPath, transferTimeoutSeconds, ct, pasvSw);
                        if (_sourceOwesRetrReply)
                            source.Poison("direct FXP dupe-skip left RETR pending on source");
                        if (ok)
                            RecordDirectSuccess(srcServerId, dstServerId);
                        else
                        {
                            // A timed-out native reply may still be draining. Remember the
                            // failed route, but let the next attempt obtain fresh sessions.
                            ReportDirectFailure(srcServerId, dstServerId, ErrorMessage ?? "completion timed out");
                            source.Poison("direct FXP completion timed out");
                            dest.Poison("direct FXP completion timed out");
                        }
                    }
                    catch (DirectFxpCompletionException ex)
                    {
                        // A preliminary or session-closing reply may leave transfer state
                        // unresolved. Never send relay commands on these same sessions.
                        ReportDirectFailure(srcServerId, dstServerId, ex.Message);
                        source.Poison("direct FXP completion rejected");
                        dest.Poison("direct FXP completion rejected");
                        throw;
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        // Only a clean negotiation rejection (Fault: CPSV/PORT/STOR answered with a
                        // final reply) proves both control channels are in sync. Anything else - a
                        // FluentFTP read timeout above all - leaves a command without its reply, and
                        // Relay's first TYPE I then fails with "Reconnect needed but forbidden by the
                        // client config (SelfConnectMode)" (2026-11-03 18:16: the STOR preliminary's
                        // 30 s ReadTimeout fired before the equal 30 s managed wait).
                        var sessionsInSync = FaultSide is FxpFaultSide.Source or FxpFaultSide.Dest;
                        ReportDirectFailure(srcServerId, dstServerId, ex.Message);
                        source.Poison("direct CPSV-PASV probe failed");
                        dest.Poison("direct CPSV-PASV probe failed");
                        if (!sessionsInSync) throw;
                        // Both are already poisoned (floor); clear the CpsvPasv attribution
                        // so any subsequent Relay failure attributes to the Relay outcome.
                        FaultSide = FxpFaultSide.None;
                        pasvSw.Restart();
                        actualMode = FxpMode.Relay;
                        ok = await ExecuteRelay(source.Client, dest.Client, srcPath, dstPath, transferTimeoutSeconds, fileSizeBytes, ct, pasvSw);
                    }
                }
            }
            else
            {
                ok = mode switch
                {
                    FxpMode.PasvPasv => await ExecutePasvPasv(source.Client, dest.Client, srcPath, dstPath, transferTimeoutSeconds, ct, pasvSw),
                    FxpMode.CpsvPasv => await ExecuteCpsvPasv(source.Client, dest.Client, srcPath, dstPath, transferTimeoutSeconds, ct, pasvSw),
                    FxpMode.PasvCpsv => await ExecutePasvCpsv(source.Client, dest.Client, srcPath, dstPath, transferTimeoutSeconds, ct, pasvSw),
                    _ => throw new ArgumentOutOfRangeException(nameof(mode))
                };
            }

            if (!ok) abortReason = ErrorMessage ?? "transfer failed";
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            pasvSw.Stop();   // stop here so PasvLatencyMs reflects negotiation phase, not full failed attempt
            SetState(TransferState.Error);
            ErrorMessage = ex.Message;
            abortReason = ex.Message;
            ok = false;

            // A dest that deterministically refuses MKD for this release is an EXPECTED
            // outcome, not a fault: the caller already logged the denial and will fast-skip
            // the dest (no poison, no backoff). Logging it here at Warning WITH a stack
            // trace produced 902 of the 937 daily "FXP transfer failed" warnings on
            // 2026-08-03 (SITEC was 0-for-902 across 8 sections). That noise is not
            // cosmetic: it pushed the log past its 10 MB cap and rolled mid-day, and
            // because retention counts FILES the extra roll evicted a whole day of
            // history — the diagnostics are destroyed exactly when something goes wrong.
            // It also buried the ~30 genuine transport failures that DO need attention.
            // Level only: ok/ErrorMessage/abortReason are unchanged, so the caller's
            // classification and control flow are identical.
            if (MkdFailureClassifier.IsExpectedReleaseScopedDenial(ex.Message))
                Log.Debug("FXP transfer skipped (dest denied MKD): {Src} -> {Dst}: {Error}",
                    srcPath, dstPath, ex.Message);
            else
                Log.Warning(ex, "FXP transfer failed: {Src} -> {Dst}", srcPath, dstPath);
        }
        catch (OperationCanceledException oce)
        {
            // Still emit the telemetry row below, then rethrow for the caller's
            // attribution. A cancelled/timed-out transfer used to leave no row at all,
            // so ceiling hits were invisible to the digests and the AI agent.
            cancellation = System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(oce);
            abortReason = "cancelled";
            ok = false;
        }

        // SSCN persists on the control session. A later local SFV download may
        // borrow this spread login and expects the remote endpoint to be a TLS
        // server. Restore only after synchronized success (including an early
        // dupe); on every other exit quarantine without sending more commands.
        await RestoreSscnRole(source, ok && !_sourceOwesRetrReply, ct);
        await RestoreSscnRole(dest, ok && !_sourceOwesRetrReply, ct);

        totalSw.Stop();

        try
        {
            _recordTransfer(new GlDrive.AiAgent.FileTransferEvent
            {
                RaceId        = raceId,
                SrcServer     = srcServerId,
                DstServer     = dstServerId,
                File          = srcPath,
                Bytes         = DestinationUploadPending ? 0 : TotalBytes > 0 ? TotalBytes : fileSizeBytes,  // Measured (Relay) else expected (size was passed at call site)
                ElapsedMs     = totalSw.ElapsedMilliseconds,
                TtfbMs        = 0,   // not measurable via FluentFTP server-to-server API
                PasvLatencyMs = pasvSw.ElapsedMilliseconds,
                AbortReason   = abortReason ?? (DestinationUploadPending ? ErrorMessage : null),
                TransferMode  = actualMode.ToString(),
                DuplicateSkipped = WasDupe
            });
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "FXP telemetry emit failed (non-fatal)");
        }

        cancellation?.Throw();
        return ok && !DestinationUploadPending;
    }

    /// <summary>
    /// Send TYPE I and verify the response before proceeding.
    /// FluentFTP's Execute() reads the next response from the wire — if we don't
    /// verify, a stale/delayed response can desync the entire command queue.
    /// </summary>
    private static async Task SendTypeI(AsyncFtpClient client, string label, CancellationToken ct)
    {
        var reply = await client.Execute("TYPE I", ct);
        if (!reply.Success)
            Log.Warning("TYPE I unexpected response on {Label}: {Code} {Msg}", label, reply.Code, reply.Message);
    }

    // PRET (PRE-Transfer) support cache. drftpd and some ioFTPD configs require
    // `PRET RETR &lt;path&gt;` or `PRET STOR &lt;path&gt;` BEFORE the PASV command so
    // the server can pre-route the passive listener to a slave that has the file
    // (drftpd) or pre-stage the upload target. glftpd doesn't know PRET and
    // returns 500 "Command not understood". We send PRET on first contact with a
    // site; on 500/502 we mark it not-supported and skip the round-trip on
    // subsequent transfers. cbftp does the same negotiation in
    // SiteLogic::initTransfer (sitelogic.cpp:1665-1677).
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool>
        _pretSupport = new();

    /// <summary>
    /// Best-effort PRET. <paramref name="command"/> is the FTP verb that will
    /// follow PASV/CPSV ("RETR" or "STOR"). Safe to call against any site — on
    /// sites that don't speak PRET the reply is 5xx and we cache the negative.
    /// Never throws on protocol-level rejection; only re-raises on cancellation.
    /// </summary>
    private static async Task BestEffortPret(AsyncFtpClient client, string command,
        string path, CancellationToken ct)
    {
        var key = $"{client.Host}:{client.Port}";
        if (_pretSupport.TryGetValue(key, out var supported) && !supported)
            return; // proven not-supported earlier this session — skip RTT

        try
        {
            var sanitized = Ftp.CpsvDataHelper.SanitizeFtpPath(path);
            var reply = await client.Execute($"PRET {command} {sanitized}", ct);
            // 2xx = drftpd-style ack, 5xx = not implemented.
            var notSupported = reply.Code != null
                && (reply.Code.StartsWith("500") || reply.Code.StartsWith("502")
                    || reply.Code.StartsWith("504"));
            _pretSupport[key] = !notSupported;
            if (notSupported)
                Log.Debug("PRET not supported on {Host} (code {Code}) — caching", key, reply.Code);
            else
                Log.Debug("PRET {Cmd} on {Host}: {Code} {Msg}", command, key, reply.Code, reply.Message);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            // Network-level error — don't cache the verdict; might be transient.
            Log.Debug(ex, "PRET best-effort failed on {Host} (non-fatal)", key);
        }
    }

    private async Task<bool> ExecutePasvPasv(
        AsyncFtpClient src, AsyncFtpClient dst,
        string srcPath, string dstPath,
        int timeoutSec, CancellationToken ct,
        Stopwatch pasvSw)
    {
        SetState(TransferState.NegotiatingPassive);

        await SendTypeI(src, "source", ct);
        await SendTypeI(dst, "dest", ct);

        // SSCN selects the TLS role, not encryption itself: ON on both endpoints
        // creates two TLS clients. Reset the passive side's persistent session role.
        await SetSscn(dst, on: false, "dest-passive", FxpFaultSide.Dest, ct);
        await SetSscn(src, on: true, "source-active", FxpFaultSide.Source, ct);

        // PRET STOR before PASV on the passive side (drftpd / some ioFTPD configs
        // need this to pre-route the listener; glftpd ignores with 500/cached).
        await BestEffortPret(dst, "STOR", dstPath, ct);

        // Dest enters PASV
        var pasvReply = await dst.Execute("PASV", ct);
        if (!pasvReply.Success)
            throw Fault(FxpFaultSide.Dest, $"PASV failed on dest: {pasvReply.Code} {pasvReply.Message}");

        var pasvAddr = ExtractPasvAddress(pasvReply.Message);

        SetState(TransferState.NegotiatingActive);

        // Source connects to dest's PASV address via PORT
        var portReply = await src.Execute($"PORT {pasvAddr}", ct);
        if (!portReply.Success)
            throw Fault(FxpFaultSide.Source, $"PORT failed on source: {portReply.Code} {portReply.Message}");

        // Create dest directory now that connection is established (prevents empty dirs on failure)
        if (BeforeStore != null) await BeforeStore(ct);

        // Start STOR on dest, then RETR on source
        var storReply = await dst.Execute($"STOR {Ftp.CpsvDataHelper.SanitizeFtpPath(dstPath)}", ct);
        if (IsDupeRejection(storReply))
        {
            return DupeSkip(dstPath, storReply, pasvSw);
        }
        if (storReply.Code != "150" && storReply.Code != "125")
            throw Fault(FxpFaultSide.Dest, $"STOR failed: {storReply.Code} {storReply.Message}");

        var retrReply = await src.Execute($"RETR {Ftp.CpsvDataHelper.SanitizeFtpPath(srcPath)}", ct);
        if (retrReply.Code != "150" && retrReply.Code != "125")
            throw Fault(FxpFaultSide.Source, $"RETR failed: {retrReply.Code} {retrReply.Message}");

        pasvSw.Stop(); // negotiation complete — data is now flowing
        SetState(TransferState.Transferring);

        // Wait for completion with timeout
        return await WaitForTransferComplete(src, dst, timeoutSec, ct);
    }

    private async Task<bool> ExecuteCpsvPasv(
        AsyncFtpClient src, AsyncFtpClient dst,
        string srcPath, string dstPath,
        int timeoutSec, CancellationToken ct,
        Stopwatch pasvSw)
    {
        // Source is CPSV (behind BNC, can't PASV). Dest does PASV, source PORTs to it.
        SetState(TransferState.NegotiatingPassive);

        await SendTypeI(src, "source", ct);
        await SendTypeI(dst, "dest", ct);
        await SetSscn(dst, on: false, "dest-passive", FxpFaultSide.Dest, ct);
        await SetSscn(src, on: true, "source-active", FxpFaultSide.Source, ct);

        // PRET STOR on dest before PASV (drftpd-style passive-route hint).
        await BestEffortPret(dst, "STOR", dstPath, ct);

        var pasvReply = await dst.Execute("PASV", ct);
        if (!pasvReply.Success)
            throw Fault(FxpFaultSide.Dest, $"PASV failed on dest: {pasvReply.Code} {pasvReply.Message}");

        var pasvAddr = ExtractPasvAddress(pasvReply.Message);

        SetState(TransferState.NegotiatingActive);

        var portReply = await src.Execute($"PORT {pasvAddr}", ct);
        if (!portReply.Success)
            throw Fault(FxpFaultSide.Source, $"PORT failed on source: {portReply.Code} {portReply.Message}");

        if (BeforeStore != null) await BeforeStore(ct);

        var storReply = await dst.Execute($"STOR {Ftp.CpsvDataHelper.SanitizeFtpPath(dstPath)}", ct);
        if (IsDupeRejection(storReply))
        {
            return DupeSkip(dstPath, storReply, pasvSw);
        }
        if (storReply.Code != "150" && storReply.Code != "125")
            throw Fault(FxpFaultSide.Dest, $"STOR failed: {storReply.Code} {storReply.Message}");

        var retrReply = await src.Execute($"RETR {Ftp.CpsvDataHelper.SanitizeFtpPath(srcPath)}", ct);
        if (retrReply.Code != "150" && retrReply.Code != "125")
            throw Fault(FxpFaultSide.Source, $"RETR failed: {retrReply.Code} {retrReply.Message}");

        pasvSw.Stop(); // negotiation complete — data is now flowing
        SetState(TransferState.Transferring);
        return await WaitForTransferComplete(src, dst, timeoutSec, ct);
    }

    // How long STOR gets to answer on its own before RETR is sent anyway. glftpd's
    // dupe/pre_check rejections arrive well inside this, so a dupe never costs a RETR;
    // a destination that withholds 150 until data flows gets RETR after this delay.
    internal static readonly TimeSpan StorHeadStart = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan DirectPreliminaryTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan CompletionReadMargin = TimeSpan.FromSeconds(5);

    // Set when RETR went out but STOR then answered with a dupe: the source still owes
    // a reply for a transfer that will never connect, so its session can't be reused.
    private bool _sourceOwesRetrReply;

    /// <summary>
    /// Direct FXP for a Relay-mode pair (both sides need CPSV for local data): the
    /// source CPSVs, so it listens and is the data TLS client; the destination PORTs to
    /// it with SSCN OFF, so it connects out and is the data TLS server. This is the
    /// only orientation that works when the destination sits behind NAT (sited is on a
    /// LAN): it dials out to the same CPSV address this PC already reaches for relay.
    /// The old probe (dest PASV, source PORT, SSCN ON on both, RETR only after STOR's
    /// reply) failed 14/14 with STOR 425 — two TLS clients, and a 150 that never comes.
    /// </summary>
    private async Task<bool> ExecuteSourceCpsvDirect(
        AsyncFtpClient src, AsyncFtpClient dst,
        string srcPath, string dstPath,
        int timeoutSec, CancellationToken ct,
        Stopwatch pasvSw)
    {
        SetState(TransferState.NegotiatingPassive);

        await SendTypeI(src, "source", ct);
        await SendTypeI(dst, "dest", ct);
        // Pooled sessions may carry SSCN ON from earlier transfers; exactly one side may be TLS client.
        await SetSscn(dst, on: false, "dest-active", FxpFaultSide.Dest, ct);

        await BestEffortPret(src, "RETR", srcPath, ct);

        var cpsvReply = await src.Execute("CPSV", ct);
        if (!cpsvReply.Success)
            throw Fault(FxpFaultSide.Source, $"CPSV failed on source: {cpsvReply.Code} {cpsvReply.Message}");
        var addr = ExtractPasvAddress(cpsvReply.Message);

        SetState(TransferState.NegotiatingActive);

        var portReply = await dst.Execute($"PORT {addr}", ct);
        if (!portReply.Success)
            throw Fault(FxpFaultSide.Dest, $"PORT failed on dest: {portReply.Code} {portReply.Message}");

        if (BeforeStore != null) await BeforeStore(ct);

        var storTask = dst.Execute($"STOR {Ftp.CpsvDataHelper.SanitizeFtpPath(dstPath)}", CancellationToken.None);
        await Task.WhenAny(storTask, Task.Delay(StorHeadStart, ct));
        ct.ThrowIfCancellationRequested();

        Task<FtpReply>? retrTask = null;
        if (storTask.IsCompleted)
        {
            var early = await storTask;
            if (IsDupeRejection(early)) return DupeSkip(dstPath, early, pasvSw);
            if (early.Code != "150" && early.Code != "125")
                throw Fault(FxpFaultSide.Dest, $"STOR failed: {early.Code} {early.Message}");
        }

        retrTask = src.Execute($"RETR {Ftp.CpsvDataHelper.SanitizeFtpPath(srcPath)}", CancellationToken.None);

        var storReply = await AwaitPreliminary(storTask, ct)
            ?? throw new DirectFxpCompletionException("STOR got no preliminary reply (direct data connection never opened)");
        if (IsDupeRejection(storReply))
        {
            _sourceOwesRetrReply = true;
            Observe(retrTask);
            return DupeSkip(dstPath, storReply, pasvSw);
        }
        if (storReply.Code != "150" && storReply.Code != "125")
        {
            Observe(retrTask);
            throw new DirectFxpCompletionException($"STOR failed: {storReply.Code} {storReply.Message}");
        }

        var retrReply = await AwaitPreliminary(retrTask, ct)
            ?? throw new DirectFxpCompletionException("RETR got no preliminary reply (direct data connection never opened)");
        if (retrReply.Code != "150" && retrReply.Code != "125")
            throw new DirectFxpCompletionException($"RETR failed: {retrReply.Code} {retrReply.Message}");

        pasvSw.Stop();
        SetState(TransferState.Transferring);
        return await WaitForTransferComplete(src, dst, timeoutSec, ct);
    }

    private bool DupeSkip(string dstPath, FtpReply reply, Stopwatch pasvSw)
    {
        pasvSw.Stop();
        if (reply.Message?.Contains("being uploaded by", StringComparison.OrdinalIgnoreCase) == true)
        {
            DestinationUploadPending = true;
            ErrorMessage = "Destination reports an upload in progress";
            SetState(TransferState.Error);
            Log.Information("FXP deferred: {Path} is being uploaded", dstPath);
            // The rejection was handled. Finish normal control-session cleanup.
            return true;
        }
        WasDupe = true;
        SetState(TransferState.Complete);
        Log.Information("FXP dupe-skip: {Path} already on dest — {Msg}", dstPath, reply.Message);
        return true;
    }

    /// <summary>Managed-timeout await of an in-flight Execute; never cancels the native read.</summary>
    private static async Task<FtpReply?> AwaitPreliminary(Task<FtpReply> task, CancellationToken ct)
    {
        var winner = await Task.WhenAny(task, Task.Delay(DirectPreliminaryTimeout, ct));
        if (winner == task) return await task;
        Observe(task);
        ct.ThrowIfCancellationRequested();
        return null;
    }

    private static void Observe(Task task) =>
        _ = task.ContinueWith(t => { _ = t.Exception; }, TaskScheduler.Default);

    private async Task SetSscn(AsyncFtpClient client, bool on, string label, FxpFaultSide side, CancellationToken ct)
    {
        // Mark before sending: a lost reply cannot prove SSCN ON was rejected.
        if (on) _sscnClientRoles.Add(client);
        var reply = await client.Execute(on ? "SSCN ON" : "SSCN OFF", ct);
        Log.Debug("SSCN {Mode} on {Label}: {Code} {Msg}", on ? "ON" : "OFF", label, reply.Code, reply.Message);
        // Without confirmation a reused session's role is unknown. Do not start
        // a transfer with two TLS clients/servers or downgrade data protection.
        if (reply.Code?.StartsWith("2", StringComparison.Ordinal) != true)
        {
            var message = $"SSCN {(on ? "ON" : "OFF")} failed on {label}: {reply.Code} {reply.Message}";
            // Relay may reuse sessions only after a final rejection. A closing
            // 421 or unexpected preliminary reply cannot authorize more commands.
            if (!FtpCommandRejection.LeavesChannelInSync(reply.Code))
                throw new DirectFxpCompletionException(message);
            throw Fault(side, message);
        }
        if (!on) _sscnClientRoles.Remove(client);
    }

    private async Task RestoreSscnRole(PooledConnection connection, bool synchronizedSuccess, CancellationToken ct)
    {
        var client = connection.Client;
        if (!_sscnClientRoles.Contains(client)) return;
        if (!synchronizedSuccess || connection.Poisoned || ct.IsCancellationRequested)
        {
            connection.Poison("FXP ended with SSCN client role still active");
            return;
        }

        try
        {
            // Never cancel a native receive. A managed timeout quarantines the
            // session, observes its pending read, and issues no further commands.
            var reset = client.Execute("SSCN OFF", CancellationToken.None);
            if (await Task.WhenAny(reset, Task.Delay(SscnResetTimeout, ct)) != reset)
            {
                Observe(reset);
                connection.Poison("SSCN OFF reset timed out after completed FXP");
                return;
            }
            var reply = await reset;
            if (reply.Code?.StartsWith("2", StringComparison.Ordinal) == true)
            {
                _sscnClientRoles.Remove(client);
                return;
            }
            connection.Poison($"SSCN OFF reset rejected after completed FXP: {reply.Code}");
        }
        catch (Exception ex)
        {
            // The file was delivered; cleanup failure spends the login, not a retry.
            connection.Poison($"SSCN OFF reset failed after completed FXP: {ex.GetType().Name}");
        }
    }

    private async Task<bool> ExecutePasvCpsv(
        AsyncFtpClient src, AsyncFtpClient dst,
        string srcPath, string dstPath,
        int timeoutSec, CancellationToken ct,
        Stopwatch pasvSw)
    {
        // Dest is CPSV. Source does PASV, dest PORTs to source.
        SetState(TransferState.NegotiatingPassive);

        await SendTypeI(src, "source", ct);
        await SendTypeI(dst, "dest", ct);
        await SetSscn(src, on: false, "source-passive", FxpFaultSide.Source, ct);
        await SetSscn(dst, on: true, "dest-active", FxpFaultSide.Dest, ct);

        // PRET RETR on src before PASV (drftpd routes the listener to a slave
        // that actually holds the file).
        await BestEffortPret(src, "RETR", srcPath, ct);

        var pasvReply = await src.Execute("PASV", ct);
        if (!pasvReply.Success)
            throw Fault(FxpFaultSide.Source, $"PASV failed on source: {pasvReply.Code} {pasvReply.Message}");

        var pasvAddr = ExtractPasvAddress(pasvReply.Message);

        SetState(TransferState.NegotiatingActive);

        var portReply = await dst.Execute($"PORT {pasvAddr}", ct);
        if (!portReply.Success)
            throw Fault(FxpFaultSide.Dest, $"PORT failed on dest: {portReply.Code} {portReply.Message}");

        if (BeforeStore != null) await BeforeStore(ct);

        var storReply = await dst.Execute($"STOR {Ftp.CpsvDataHelper.SanitizeFtpPath(dstPath)}", ct);
        if (IsDupeRejection(storReply))
        {
            return DupeSkip(dstPath, storReply, pasvSw);
        }
        if (storReply.Code != "150" && storReply.Code != "125")
            throw Fault(FxpFaultSide.Dest, $"STOR failed: {storReply.Code} {storReply.Message}");

        var retrReply = await src.Execute($"RETR {Ftp.CpsvDataHelper.SanitizeFtpPath(srcPath)}", ct);
        if (retrReply.Code != "150" && retrReply.Code != "125")
            throw Fault(FxpFaultSide.Source, $"RETR failed: {retrReply.Code} {retrReply.Message}");

        pasvSw.Stop(); // negotiation complete — data is now flowing
        SetState(TransferState.Transferring);
        return await WaitForTransferComplete(src, dst, timeoutSec, ct);
    }

    private async Task<bool> ExecuteRelay(
        AsyncFtpClient src, AsyncFtpClient dst,
        string srcPath, string dstPath,
        int timeoutSec, long expectedBytes, CancellationToken ct,
        Stopwatch pasvSw)
    {
        // Both CPSV — neither backend IP is routable. Relay through local memory.
        SetState(TransferState.NegotiatingPassive);

        await SendTypeI(src, "source", ct);
        await SendTypeI(dst, "dest", ct);

        // Open CPSV data connections to both
        var srcTcp = await CpsvDataHelper.OpenDataTcp(src, ct);
        TcpClient? dstTcp = null;
        SslStream? srcSsl = null;
        SslStream? dstSsl = null;

        try
        {
            dstTcp = await CpsvDataHelper.OpenDataTcp(dst, ct);

            SetState(TransferState.NegotiatingActive);

            CpsvDataHelper.SetDataSequencePhase(src, "relay directory preparation");
            CpsvDataHelper.SetDataSequencePhase(dst, "relay directory preparation");
            await PrepareRelayStoreAsync(src, dst, ct);

            CpsvDataHelper.SetDataSequencePhase(src, "RETR preliminary reply");
            var retrReply = await src.Execute($"RETR {Ftp.CpsvDataHelper.SanitizeFtpPath(srcPath)}", ct);
            AcceptRelayRetrReply(src, dst, retrReply);

            CpsvDataHelper.SetDataSequencePhase(dst, "STOR preliminary reply");
            var storReply = await dst.Execute($"STOR {Ftp.CpsvDataHelper.SanitizeFtpPath(dstPath)}", ct);
            if (IsDupeRejection(storReply))
            {
                // File is already on dest. Cancel the pending RETR on src so it
                // doesn't keep streaming into the closed data channel. ABOR is
                // best-effort — if it fails the caller will dispose the conn
                // and we'll get a fresh one from the pool.
                // The accepted RETR has the source mid data-TLS handshake, waiting on us as
                // the TLS server. Until it fails, glftpd sends neither the RETR's final reply
                // nor (sometimes) ABOR's: closing our end fails it now. Left open, every relay
                // dupe-skip held the source login ~15s for "435 Failed TLS negotiation on data
                // channel (timeout)" (28 on 2026-10-26/27, against a 1-login source cap).
                srcTcp.Close();
                try
                {
                    CpsvDataHelper.SetDataSequencePhase(src, "ABOR reply");
                    await src.Execute("ABOR", ct);
                    // Clears the mark OpenDataTcp set: the aborted RETR's reply has
                    // now been consumed, so src is back in sync and reusable. If ABOR
                    // throws, the mark deliberately stays set and the pool discards.
                    // ABOR's legitimate reply is a 426 — never validate it.
                    await CpsvDataHelper.CompleteDataSequence(src, ct, validate: false);
                }
                catch (Exception abortEx)
                {
                    // Non-fatal for the file, but it is the ONLY reason the source login is
                    // spent on a dupe-skip: 3 of 248 relay dupe-skips on 2026-09-10/11 did
                    // this and the cause was unreadable at Debug on an Information sink.
                    Log.Information("FXP dupe-skip (Relay): ABOR after dupe-detect failed for {Path} " +
                        "({Type}: {Message}) — source connection will be discarded",
                        srcPath, abortEx.GetType().Name, abortEx.Message);
                }

                // dst's STOR was rejected outright, so its data sequence never began
                // and FluentFTP already consumed the rejection reply — nothing is
                // outstanding on that control channel.
                CpsvDataHelper.EndDataSequence(dst);
                return DupeSkip(dstPath, storReply, pasvSw);
            }
            if (storReply.Code != "150" && storReply.Code != "125")
            {
                // A rejected STOR (glftpd `425 Can't build data connection`, ~1% of relay
                // transfers on 2026-09-06..08) is the FINAL reply on dest: its control
                // channel is in sync and its data sequence never began — the identical
                // state the dupe-skip branch above returns to the pool 200+ times a day.
                // Only the source is entangled (an accepted RETR streaming into a socket
                // we are about to close), so attribute Source; `Both` cost one healthy
                // dest login per event against a 4-login cap.
                CpsvDataHelper.EndDataSequence(dst);
                throw Fault(FxpFaultSide.Source, $"STOR failed: {storReply.Code} {storReply.Message}");
            }

            // Negotiate TLS as server on both (glftpd does SSL_connect)
            CpsvDataHelper.SetDataSequencePhase(src, "RETR data TLS");
            srcSsl = await CpsvDataHelper.NegotiateDataTls(srcTcp.GetStream(), ct);
            CpsvDataHelper.SetDataSequencePhase(dst, "STOR data TLS");
            dstSsl = await CpsvDataHelper.NegotiateDataTls(dstTcp.GetStream(), ct);

            pasvSw.Stop(); // TCP+TLS setup done — relay loop about to start
            SetState(TransferState.Transferring);

            // Double-buffered relay: read next chunk while writing current
            var buf1 = new byte[256 * 1024];
            var buf2 = new byte[256 * 1024];
            long totalRelayed = 0;

            CpsvDataHelper.SetDataSequencePhase(src, "RETR relay data read");
            CpsvDataHelper.SetDataSequencePhase(dst, "STOR relay data write");
            await WithRelayDeadline(async relayToken =>
            {
                var rd = await srcSsl.ReadAsync(buf1, relayToken);
                while (rd > 0)
                {
                    // Start next read into buf2 while writing buf1
                    var nextRead = srcSsl.ReadAsync(buf2, relayToken);
                    await dstSsl.WriteAsync(buf1.AsMemory(0, rd), relayToken);
                    totalRelayed += rd;
                    TotalBytes = totalRelayed;
                    BytesTransferred?.Invoke(totalRelayed);

                    rd = await nextRead;
                    // Swap buffers
                    (buf1, buf2) = (buf2, buf1);
                }
            }, FxpFailurePolicy.RelayTransferDeadline(timeoutSec), ct);

            await dstSsl.FlushAsync(CancellationToken.None);

            // Close data connections
            srcSsl.Close();
            dstSsl.Close();
            srcTcp.Close();
            dstTcp.Close();

            // EOF and a successful 226 can still describe a short file. Drain both
            // replies, then verify the relayed count against the listing before
            // crediting delivery. BNCs sometimes drop the control channel after all
            // bytes were flushed; CompleteRelayAsync preserves that forgiveness
            // only for a full delivery and never for cancellation.
            return await CompleteRelayAsync(totalRelayed, expectedBytes, async () =>
            {
                // CompleteDataSequence, not a raw GetReply: OpenDataTcp marked both
                // control channels as owing a reply, and only reading it clears the
                // mark. A raw GetReply here would leave BOTH connections flagged
                // after every SUCCESSFUL relay and the pool would discard them on
                // return — the v3.10.14 shape (~2,871 needless quarantines/day).
                // The dest is the receiver of a STOR whose bytes we already flushed;
                // glftpd answers its data-close with `426 Data Connection: Success.`
                // on every relay — validating that discarded one dest login per
                // successful file (v3.10.112 first run). Source RETR stays strict.
                var srcComplete = await CpsvDataHelper.CompleteDataSequence(src, ct);
                var dstComplete = await CpsvDataHelper.CompleteDataSequence(dst, ct, validate: false);
                Log.Debug("Relay complete: src={SrcCode}, dst={DstCode}", srcComplete.Code, dstComplete.Code);
            }, ct);
        }
        finally
        {
            srcSsl?.Dispose();
            dstSsl?.Dispose();
            srcTcp.Dispose();
            dstTcp?.Dispose();
        }
    }

    internal static async Task WithRelayDeadline(Func<CancellationToken, Task> transfer,
        TimeSpan deadline, CancellationToken ct)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(deadline);
        try
        {
            await transfer(timeoutCts.Token);
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested && timeoutCts.IsCancellationRequested)
        {
            // Keep this an OperationCanceledException so the existing caller still
            // records the failed attempt and quarantines the mid-command sessions.
            throw new RelayDurationExceededException(deadline, ex);
        }
    }

    internal async Task<bool> CompleteRelayAsync(long totalRelayed, long expectedBytes,
        Func<Task> readCompletionReplies, CancellationToken ct)
    {
        TotalBytes = totalRelayed;
        ct.ThrowIfCancellationRequested();
        try
        {
            await readCompletionReplies();
        }
        catch (Exception replyEx) when (replyEx is not OperationCanceledException)
        {
            // Some transports surface cancellation as an I/O failure. Preserve
            // the caller's cancellation before considering delivery forgiveness.
            ct.ThrowIfCancellationRequested();
            if (!RelayDeliveredInFull(totalRelayed, expectedBytes))
            {
                // Both completion replies may still be unread: FaultSide.None poisons both.
                throw new IOException(
                    $"Relay source closed after {totalRelayed} of {expectedBytes} bytes; completion reply failed ({replyEx.Message})",
                    replyEx);
            }

            Log.Information("Relay: {Bytes} bytes delivered but completion reply failed ({Err}) — " +
                "counting as delivered; next scan verifies the dest copy",
                totalRelayed, replyEx.Message);
        }

        ct.ThrowIfCancellationRequested();
        if (expectedBytes > 0 && totalRelayed < expectedBytes)
            throw new IOException($"Relay source closed after {totalRelayed} of {expectedBytes} bytes");

        SetState(TransferState.Complete);
        return true;
    }

    /// <summary>
    /// A relay that hit source EOF delivered the file only if it moved at least the listed
    /// size. Unknown size (0) keeps the byte-count-only rule.
    /// </summary>
    internal static bool RelayDeliveredInFull(long relayed, long expectedBytes) =>
        relayed > 0 && (expectedBytes <= 0 || relayed >= expectedBytes);

    internal void AcceptRelayRetrReply(AsyncFtpClient src, AsyncFtpClient dst, FtpReply retrReply)
    {
        if (retrReply.Code != "150" && retrReply.Code != "125")
        {
            // STOR has not been sent: destination CPSV completed, but no transfer
            // command owes a reply. Closing its unused data socket in finally is
            // sufficient. Transport exceptions never reach this method and retain
            // both marks.
            CpsvDataHelper.EndDataSequence(dst);

            // A FINAL negative reply to RETR (550 after the source moved the
            // release, 425, 450) is the same state on the source that the STOR
            // rejection branch below relies on for the dest: the rejection IS the
            // completion, the server closed its data socket, nothing is streaming.
            // Neither login is spent. Only a 421 (session closing) or a
            // non-negative code (a stale reply) keeps the source quarantined.
            var rejection = CpsvDataHelper.RejectDataCommand(src, "RETR", retrReply);
            throw Fault(rejection.ControlChannelInSync ? FxpFaultSide.Neither : FxpFaultSide.Source,
                rejection.Message);
        }
    }

    internal async Task PrepareRelayStoreAsync(AsyncFtpClient src, AsyncFtpClient dst, CancellationToken ct)
    {
        try
        {
            if (BeforeStore != null) await BeforeStore(ct);
        }
        catch (FtpDirectoryRejectedException ex) when (ex.ControlChannelInSync && !ct.IsCancellationRequested)
        {
            // Both CPSV sockets are open, but RETR/STOR have not been issued. The
            // directory walker consumed a final negative reply, so neither session
            // owes a transfer completion. ExecuteRelay closes the unused sockets.
            // Transport errors, cancellation, 421 and unexpected replies keep both
            // marks; clearing them in the relay's finally would hide real desync.
            CpsvDataHelper.EndDataSequence(src);
            CpsvDataHelper.EndDataSequence(dst);
            FaultSide = FxpFaultSide.Neither;
            throw;
        }
    }

    private Task<bool> WaitForTransferComplete(
        AsyncFtpClient src, AsyncFtpClient dst,
        int timeoutSec, CancellationToken ct)
        => CompleteDirectAsync(timeoutSec,
            (timeout, token) => ReadReplyManagedTimeout(src, timeout, token),
            (timeout, token) => ReadReplyManagedTimeout(dst, timeout, token), ct);

    internal async Task<bool> CompleteDirectAsync(int timeoutSec,
        Func<TimeSpan, CancellationToken, Task<FtpReply?>> readSource,
        Func<TimeSpan, CancellationToken, Task<FtpReply?>> readDestination,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var deadline = TimeSpan.FromSeconds(timeoutSec > 0 ? timeoutSec : 60);
        var sw = Stopwatch.StartNew();

        // Source sends 226 when RETR is done
        var srcReply = await readSource(deadline, ct);
        ct.ThrowIfCancellationRequested();
        if (srcReply is null) return TimedOut("source", deadline);

        // Dest sends 226 when STOR is done
        var remaining = deadline - sw.Elapsed;
        if (remaining <= TimeSpan.Zero) return TimedOut("destination", deadline);
        var dstReply = await readDestination(remaining, ct);
        ct.ThrowIfCancellationRequested();
        if (dstReply is null) return TimedOut("destination", deadline);

        // Drain both replies before judging their result. Direct FXP has no local
        // byte-count proof: a refusal or aborted transfer must not credit ownership
        // or mark a direct route healthy. The relay-only glftpd STOR 426 exception
        // belongs to CompleteRelayAsync and does not apply to server-to-server FXP.
        // Keep FaultSide.None so callers quarantine both data-phase sessions.
        if (srcReply.Value.Code != "226" && srcReply.Value.Code != "250")
            throw new DirectFxpCompletionException($"FXP source completion failed: {srcReply.Value.Code} {srcReply.Value.Message}");
        if (dstReply.Value.Code != "226" && dstReply.Value.Code != "250")
            throw new DirectFxpCompletionException($"FXP destination completion failed: {dstReply.Value.Code} {dstReply.Value.Message}");

        SetState(TransferState.Complete);
        return true;
    }

    private bool TimedOut(string pendingSide, TimeSpan deadline)
    {
        DirectCompletionTimedOut = true;
        SetState(TransferState.Error);
        ErrorMessage = $"Transfer timed out awaiting {pendingSide} completion (shared deadline {deadline.TotalSeconds:F0}s)";
        return false;
    }

    /// <summary>
    /// Read a control-channel reply with a NON-cancellable underlying read, enforcing the
    /// timeout purely at the managed level. Cancelling FluentFTP's GetReply abandons the
    /// native GnuTLS recv() mid-syscall; if the connection is then torn down (or merely
    /// misclassified as "recv-returned" and neutralized inline) while that recv is still
    /// draining, GnuTlsInternalStream.Read faults with an AccessViolationException that
    /// terminates the whole process — uncatchable, the dominant residual crash signature.
    /// On timeout we return null and deliberately leave the read task running so the recv
    /// drains naturally; the caller poisons the connection so the pool's deferred (20s)
    /// teardown reclaims it only after the recv has finished.
    /// </summary>
    private static async Task<FtpReply?> ReadReplyManagedTimeout(
        AsyncFtpClient client, TimeSpan timeout, CancellationToken ct)
    {
        // GetReply enforces Config.ReadTimeout itself (re-read on every call), and the control
        // channel is silent for the whole server-to-server transfer. At the production 30 s,
        // every direct file slower than 30 s threw TimeoutException long before this managed
        // deadline (2026-11-03 19:33/19:43: failures exactly 30 s after the file started).
        // Widen it just past the deadline for this read so the managed wait stays in charge.
        var configured = client.Config.ReadTimeout;
        var widened = (int)Math.Min(int.MaxValue, (timeout + CompletionReadMargin).TotalMilliseconds);
        if (widened > configured) client.Config.ReadTimeout = widened;
        var readTask = client.GetReply(CancellationToken.None);
        var winner = await Task.WhenAny(readTask, Task.Delay(timeout, ct));
        if (winner == readTask)
        {
            client.Config.ReadTimeout = configured;
            return await readTask;
        }

        // Timed out or outer-cancelled: never cancel the in-flight read — observe its
        // eventual exception so it isn't an unobserved-task fault, and let it drain. The
        // caller poisons this connection, so the widened timeout is restored only once the
        // read is done with it.
        _ = readTask.ContinueWith(t => { _ = t.Exception; client.Config.ReadTimeout = configured; }, TaskScheduler.Default);
        ct.ThrowIfCancellationRequested(); // propagate a genuine job cancel
        return null;                        // pure transfer timeout
    }

    private static string ExtractPasvAddress(string message)
    {
        var match = PasvRegex.Match(message);
        if (!match.Success)
            throw new IOException($"Failed to parse PASV response: {message}");
        return $"{match.Groups[1].Value},{match.Groups[2].Value},{match.Groups[3].Value},{match.Groups[4].Value},{match.Groups[5].Value},{match.Groups[6].Value}";
    }

    private void SetState(TransferState state)
    {
        State = state;
        StateChanged?.Invoke(state);
    }
}
