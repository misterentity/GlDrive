using System.Text.RegularExpressions;
using GlDrive.Config;

namespace GlDrive.AiAgent;

/// <summary>
/// Validates AI-suggested changes to a server's IRC request-filler config.
/// Three sub-paths supported:
///   /irc/requestFiller/enabled  — bool
///   /irc/requestFiller/pattern  — regex (must compile; must contain ?&lt;release&gt; capture)
///   /irc/requestFiller/channel  — string (channel name, may be empty)
/// </summary>
public sealed class RequestFillerValidator : IChangeValidator
{
    public string Category => AgentCategories.RequestFiller;

    public ValidationResult Validate(AgentChange change, AppConfig config)
        => Validate(change, config, new ChangeValidationContext());

    public ValidationResult Validate(AgentChange change, AppConfig config, ChangeValidationContext context)
    {
        if (!SkiplistValidator.TryMatchServer(change.Target, "/irc/requestFiller", out var resolver, out var trailing))
            return new(false, "target-shape-unsupported", null);

        return trailing switch
        {
            "enabled" => ValidateEnabled(change, resolver),
            "pattern" => ValidatePattern(change, resolver, config, context),
            "channel" => ValidateChannel(change, resolver, config, context),
            _ => new(false, "target-shape-unsupported", null),
        };
    }

    private static ValidationResult ValidateEnabled(AgentChange change, Func<AppConfig, ServerConfig?> resolver)
    {
        var afterStr = change.After?.ToString()?.Trim('"').ToLowerInvariant() ?? "";
        if (afterStr != "true" && afterStr != "false")
            return new(false, "after-not-bool", null);
        var newValue = afterStr == "true";
        return new(true, null, cfg =>
        {
            var s = resolver(cfg);
            if (s is null) return;
            s.Irc.RequestFiller.Enabled = newValue;
        });
    }

    // The pattern decides which lines start a fill and the channel where they are heard and
    // answered, so neither changes without a person. An unchanged value falls through to the
    // Applier's no-effect check.
    private static ValidationResult? Gate(AgentChange change, string? live, string proposed, ChangeValidationContext context)
    {
        if (live is null || live == proposed) return null;
        if (!context.AllowsWidening) return new(false, PendingApproval.Reason, null);
        if (context.OperatorApproved && (change.Before?.ToString()?.Trim('"') ?? "") != live)
            return new(false, PendingApproval.Stale, null);
        return null;
    }

    private static ValidationResult ValidatePattern(AgentChange change, Func<AppConfig, ServerConfig?> resolver,
        AppConfig config, ChangeValidationContext context)
    {
        var pattern = change.After?.ToString()?.Trim('"') ?? "";
        if (string.IsNullOrWhiteSpace(pattern))
            return new(false, "after-empty", null);

        if (RegexVetting.Check(pattern, RegexOptions.IgnoreCase, context.ExplicitUndo) is { } bad)
            return new(false, bad, null);

        // Pattern must contain a named "release" capture group — the runtime
        // request-filler reads match.Groups["release"].Value.
        if (!pattern.Contains("(?<release>", StringComparison.OrdinalIgnoreCase) &&
            !pattern.Contains("(?'release'", StringComparison.OrdinalIgnoreCase))
            return new(false, "missing-release-capture", null);
        if (Gate(change, resolver(config)?.Irc.RequestFiller.Pattern, pattern, context) is { } gated) return gated;

        return new(true, null, cfg =>
        {
            var s = resolver(cfg);
            if (s is null) return;
            s.Irc.RequestFiller.Pattern = pattern;
        });
    }

    private static ValidationResult ValidateChannel(AgentChange change, Func<AppConfig, ServerConfig?> resolver,
        AppConfig config, ChangeValidationContext context)
    {
        // Channel can be empty (= all channels) but must not contain whitespace
        // or shell-y characters. IRC channels typically start with # or &.
        var chan = change.After?.ToString()?.Trim('"') ?? "";
        if (chan.Length > 64 || chan.IndexOfAny([' ', '\t', '\n', '\r']) >= 0)
            return new(false, "channel-malformed", null);
        if (Gate(change, resolver(config)?.Irc.RequestFiller.Channel, chan, context) is { } gated) return gated;

        return new(true, null, cfg =>
        {
            var s = resolver(cfg);
            if (s is null) return;
            s.Irc.RequestFiller.Channel = chan;
        });
    }
}
