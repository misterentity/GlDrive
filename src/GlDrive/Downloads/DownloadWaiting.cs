using GlDrive.Services;

namespace GlDrive.Downloads;

public static class DownloadWaiting
{
    internal static string RetryReason(Exception error) => error switch
    {
        GlDrive.Ftp.FtpLoginHeldException { AuthenticationHold: true } => "authentication-hold",
        GlDrive.Ftp.FtpLoginHeldException { SiteHealthHold: true } => "site-health-backoff",
        GlDrive.Ftp.FtpLoginHeldException { LoginRateHold: true } => "login-budget-hold",
        GlDrive.Services.SiteRetryDeferredException => "site-health-backoff",
        _ => "download-retry"
    };

    public static WaitingState? Describe(DownloadItem item) => item.Status switch
    {
        DownloadStatus.Queued => DescribeQueued(item),
        DownloadStatus.Paused => new("user-paused", "Resume is required"),
        _ => null
    };

    internal static WaitingState DescribeQueued(DownloadItem item) => item switch
    {
        _ when item.ExtractionCheckpoint?.WaitingDirectory != null => item.RuntimeWait ??
            new("extraction-space", item.ErrorMessage ?? "Waiting for free extraction space"),
        _ when item.SpaceCheckpoint != null => item.RuntimeWait ??
            new("download-space", item.ErrorMessage ?? "Waiting for free download space"),
        _ => item.RuntimeWait ?? new WaitingState(
            item.SourceCompletionPending ? "source-incomplete" : "download-queue",
            (!string.IsNullOrWhiteSpace(item.ErrorMessage) ? item.ErrorMessage : item.StatusDetail) ?? (item.SourceCompletionPending
                ? "Source completion has not yet been verified" : "Awaiting a download slot and normal admission"))
    };
}
