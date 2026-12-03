namespace GlDrive.AiAgent;

/// <summary>
/// Trusted local evidence for one validation batch. This is supplied by the application,
/// never deserialized from a model proposal. Snapshot counts before evaluating mutations.
/// </summary>
public sealed class ChangeValidationContext
{
    private readonly HashSet<string> _sufficientWinnerCoverage;
    public bool ExplicitUndo { get; }
    /// <summary>A person chose to apply this audit row (Agent tab or agent_audit_action).</summary>
    public bool OperatorApproved { get; }

    public ChangeValidationContext(RacesDigest? races = null, bool explicitUndo = false, bool operatorApproved = false)
    {
        ExplicitUndo = explicitUndo;
        OperatorApproved = operatorApproved;
        _sufficientWinnerCoverage = races is { WinnerEvidenceComplete: true }
            ? races.ParticipationByServer.Where(p => HasSufficientCoverage(
                races.KnownWinnerSamplesByServer.GetValueOrDefault(p.Key), p.Value))
                .Select(p => p.Key).ToHashSet(StringComparer.Ordinal)
            : [];
    }

    internal bool AllowsPriorityOrRole(string? serverId) => ExplicitUndo
        || serverId != null && _sufficientWinnerCoverage.Contains(serverId);

    /// <summary>Changes that widen automatic behaviour apply only on a person's decision.</summary>
    internal bool AllowsWidening => ExplicitUndo || OperatorApproved;

    internal static bool HasSufficientCoverage(int known, int total) => total > 0
        && known >= 0 && known <= total && (long)known * 2 >= total;

    internal const string InsufficientCoverage = "insufficient-winner-coverage";
}

/// <summary>
/// A proposal that widens automatic behaviour is recorded as a rejected audit row with this reason.
/// That row is an ordinary suggestion: the Agent tab and agent_audit_action apply it through the
/// same validator, which then re-checks the recorded before value.
/// </summary>
internal static class PendingApproval
{
    internal const string Reason = "pending-approval";
    internal const string Stale = "before-mismatch";
    internal static readonly TimeSpan MaxAge = TimeSpan.FromDays(14);
    internal const int MaxOpen = 20;

    internal static bool IsExpired(string? ts, DateTime nowUtc) =>
        !DateTime.TryParse(ts, System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.RoundtripKind, out var at)
        || nowUtc - at.ToUniversalTime() > MaxAge;

    internal static T? ReadBefore<T>(object? before) where T : class
    {
        if (before is null) return null;
        try { return ChangeValueJson.Read<T>(before); }
        catch { return null; }
    }
}
