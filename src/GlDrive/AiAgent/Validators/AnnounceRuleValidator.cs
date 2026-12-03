using System.Text.Json;
using System.Text.RegularExpressions;
using GlDrive.Config;

namespace GlDrive.AiAgent;

public sealed class AnnounceRuleValidator : IChangeValidator
{
    public string Category => AgentCategories.AnnounceRule;

    public ValidationResult Validate(AgentChange change, AppConfig config)
        => Validate(change, config, new ChangeValidationContext());

    public ValidationResult Validate(AgentChange change, AppConfig config, ChangeValidationContext context)
    {
        if (!SkiplistValidator.TryMatchServer(change.Target, "/irc/announceRules", out var resolver, out var trailing))
            return new(false, "target-shape-unsupported", null);
        if (change.After is null) return new(false, "after-null", null);

        IrcAnnounceRule? after;
        try { after = ChangeValueJson.Read<IrcAnnounceRule>(change.After); }
        catch { return new(false, "after-parse-failed", null); }
        if (after is null || string.IsNullOrWhiteSpace(after.Pattern))
            return new(false, "after-null-or-empty-pattern", null);
        if (RegexVetting.Check(after.Pattern, RegexOptions.IgnoreCase, context.ExplicitUndo) is { } bad)
            return new(false, bad == RegexVetting.Invalid ? "pattern-bad-regex" : bad, null);

        if (trailing == "-")
        {
            // An empty channel means every channel, and AutoRace defaults to true: a proposed
            // rule must never start racing on its own or listen wider than one named channel.
            if (string.IsNullOrWhiteSpace(after.Channel)) return new(false, "channel-required", null);
            after.AutoRace = false;
            // The built-in "[ NEW ] in [ section ]" format takes its AutoRace from the first enabled
            // rule covering the channel. Where there is none and the global default races, a new
            // AutoRace=false rule would silently stop that channel racing: a person decides, and
            // approval keeps the channel racing as it does today.
            if (after.Enabled && config.Spread.AutoRaceOnNotification && resolver(config) is { } site
                && !site.Irc.AnnounceRules.Any(r => r.Enabled && (string.IsNullOrEmpty(r.Channel)
                    || r.Channel.Equals(after.Channel, StringComparison.OrdinalIgnoreCase))))
            {
                if (!context.OperatorApproved) return new(false, PendingApproval.Reason, null);
                after.AutoRace = true;
            }
            return new(true, null, cfg => { var s = resolver(cfg); s?.Irc.AnnounceRules.Add(after); });
        }

        if (int.TryParse(trailing, out var idx))
        {
            var rules = resolver(config)?.Irc.AnnounceRules;
            var live = rules != null && idx >= 0 && idx < rules.Count ? rules[idx] : null;
            // The rule may have been edited by hand since the proposal was recorded.
            if (live != null && context.OperatorApproved
                && (PendingApproval.ReadBefore<IrcAnnounceRule>(change.Before) is not { } stated
                    || stated.Pattern != live.Pattern
                    || (stated.Channel.Length > 0
                        && !string.Equals(stated.Channel, live.Channel, StringComparison.OrdinalIgnoreCase))))
                return new(false, PendingApproval.Stale, null);

            return new(true, null, cfg =>
            {
                var s = resolver(cfg); if (s is null) return;
                if (idx < 0 || idx >= s.Irc.AnnounceRules.Count) return;
                s.Irc.AnnounceRules[idx].Pattern = after.Pattern;
                if (!string.IsNullOrEmpty(after.Channel)) s.Irc.AnnounceRules[idx].Channel = after.Channel;
            })
            // Rewriting an existing rule can widen what races automatically.
            { NeedsApprovalUnlessNarrowing = !context.AllowsWidening };
        }

        return new(false, "target-shape-unsupported", null);
    }
}
