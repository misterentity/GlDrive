namespace GlDrive.Spread;

internal enum FxpCancellation
{
    /// <summary>The race itself stopped (user stop, race ceiling, dispose).</summary>
    JobCancelled,
    /// <summary>A deadline fired after TYPE/PASV/CPSV/STOR/RETR began — a real transfer failure.</summary>
    TransferDeadline,
    /// <summary>The per-transfer ceiling fired while still waiting on gates/borrow.</summary>
    SetupDeadline,
    /// <summary>The 30s borrow timeout fired — pool congestion, not a file problem.</summary>
    BorrowTimeout,
}

/// <summary>Identifies the relay loop's own duration deadline without changing cancellation handling.</summary>
internal sealed class RelayDurationExceededException : OperationCanceledException
{
    internal TimeSpan Deadline { get; }

    internal RelayDurationExceededException(TimeSpan deadline, OperationCanceledException inner)
        : base($"Relay duration deadline exceeded ({deadline.TotalSeconds:F0}s)", inner, inner.CancellationToken)
        => Deadline = deadline;
}

/// <summary>
/// Failure policy for the boundary between acquiring an FXP pair and issuing FTP
/// transfer commands. A connection can only have a corrupt GnuTLS/control-channel
/// state after protocol begins; a peer borrowed before the other pool fails is clean.
/// </summary>
internal static class FxpFailurePolicy
{
    internal static GlDrive.Ftp.FtpLoginHeldException? FindLoginHold(System.Exception? exception)
    {
        if (exception == null) return null;
        if (exception is GlDrive.Ftp.FtpLoginHeldException held) return held;
        if (exception is System.AggregateException aggregate)
        {
            foreach (var inner in aggregate.InnerExceptions)
                if (FindLoginHold(inner) is { } nested) return nested;
            return null;
        }
        return FindLoginHold(exception.InnerException);
    }

    internal static bool ShouldPoisonPeers(bool transferProtocolStarted)
        => transferProtocolStarted;

    /// <summary>
    /// Hard ceiling for one file transfer. The spread loop cancels the transfer's
    /// token at this point; that is the transfer's deadline, not the job's.
    /// </summary>
    internal static TimeSpan TransferCeiling(int transferTimeoutSeconds)
        => TimeSpan.FromSeconds(transferTimeoutSeconds > 0 ? transferTimeoutSeconds * 3 : 180);

    // Gate and borrow waits keep their own original budget. Once protocol
    // starts, reserve half a timeout for negotiation above the shared reply
    // window, retaining the existing ceiling for smaller files.
    internal static TimeSpan RaceTransferCeiling(int configured, long bytes)
    {
        int baseline = configured > 0 ? configured : 60;
        int replies = FxpModeDetector.RaceCompletionSeconds(baseline, bytes);
        return TimeSpan.FromSeconds(Math.Max(3d * baseline, replies + baseline / 2d));
    }

    internal static TimeSpan RelayTransferDeadline(int transferTimeoutSeconds)
        => TimeSpan.FromSeconds(transferTimeoutSeconds > 0 ? transferTimeoutSeconds * 20 : 1200);

    /// <summary>
    /// Progress can keep the outer inactivity timer alive until the relay's independent
    /// duration deadline fires. Only the tagged exception proves that inner deadline;
    /// an arbitrary transport cancellation must not be labelled as either timer.
    /// </summary>
    internal static string DescribeTransferDeadline(OperationCanceledException exception,
        bool transferTokenCancelled, FxpMode mode, long bytesMoved, int transferTimeoutSeconds, TimeSpan? raceCeiling = null)
    {
        if (exception is RelayDurationExceededException relay)
            return $"relay duration ceiling {relay.Deadline.TotalSeconds:F0}s";
        if (transferTokenCancelled)
        {
            // A race observes remote file sizes, which never re-arm its wall clock.
            if (raceCeiling is { } limit) return $"ceiling {limit.TotalSeconds:0.#}s";
            var kind = CeilingTracksProgress(mode, bytesMoved) ? "no progress for" : "ceiling";
            return $"{kind} {TransferCeiling(transferTimeoutSeconds).TotalSeconds:F0}s";
        }
        return "unattributed cancellation";
    }

    /// <summary>
    /// Relay pipes every byte through us, so its ceiling measures INACTIVITY: progress
    /// re-arms it. As a wall clock it killed healthy relays — 13 of 13 timeouts on
    /// 2026-10-04..06 were siteb -> sited relays still streaming at ~2.4 MB/s, one at
    /// 496.9 of 500 MB; a 650 MB volume needs ~270s against a 180s ceiling. The total is
    /// still bounded by FxpTransfer's own relay deadline (20x the transfer timeout).
    /// Server-to-server modes report no progress, so their ceiling stays wall-clock. Keyed
    /// on the progress EVENT, not the detected mode: CPSV-PASV falls back to Relay mid-call.
    /// </summary>
    internal static bool CeilingTracksProgress(FxpMode mode, long bytesMoved)
        => mode == FxpMode.Relay || bytesMoved > 0;

    /// <summary>Minimum spacing between progress re-arms (progress fires every 256 KB).</summary>
    internal static readonly TimeSpan ProgressRearmInterval = TimeSpan.FromSeconds(1);

    internal static bool ShouldRearmOnProgress(DateTime lastRearmUtc, DateTime nowUtc)
        => nowUtc - lastRearmUtc >= ProgressRearmInterval;

    /// <summary>
    /// Attribute an OperationCanceledException from ExecuteTransfer. The transfer token
    /// is linked to the job token, so "transfer token cancelled" alone cannot tell a
    /// stopped race from a transfer that hit its own ceiling — that ambiguity reported
    /// every ceiling hit as "FXP job cancelled mid-transfer" and never counted it.
    /// </summary>
    internal static FxpCancellation ClassifyCancellation(
        bool jobCancelled, bool transferTokenCancelled, bool transferProtocolStarted)
    {
        if (jobCancelled) return FxpCancellation.JobCancelled;
        // After protocol start any deadline (our ceiling or FxpTransfer's own relay
        // timeout) leaves the sessions mid-command: never a pristine borrow timeout.
        if (transferProtocolStarted) return FxpCancellation.TransferDeadline;
        return transferTokenCancelled ? FxpCancellation.SetupDeadline : FxpCancellation.BorrowTimeout;
    }

    /// <summary>
    /// Setup failures already accounted for by pool/gate diagnostics. They are retried
    /// by normal scoring and should not be duplicated as transfer-level warnings.
    /// </summary>
    internal static bool IsExpectedSetupDeferral(System.Exception? ex)
    {
        if (ex == null) return false;
        if (ScanFailureClassifier.IsContention(ex)) return true;
        if (ex is System.InvalidOperationException
            && ex.Message.Contains("Pool exhausted", System.StringComparison.OrdinalIgnoreCase))
            return true;
        return IsExpectedSetupDeferral(ex.InnerException);
    }
}
