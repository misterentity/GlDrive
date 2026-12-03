using System.Text.Json;
using System.Text.RegularExpressions;
using GlDrive.Config;

namespace GlDrive.AiAgent;

public sealed class SkiplistValidator : IChangeValidator
{
    public string Category => AgentCategories.Skiplist;

    public ValidationResult Validate(AgentChange change, AppConfig config)
        => Validate(change, config, new ChangeValidationContext());

    public ValidationResult Validate(AgentChange change, AppConfig config, ChangeValidationContext context)
    {
        if (!TryMatchServer(change.Target, "/spread/skiplistRules", out var resolver, out var trailing))
            return new(false, "target-shape-unsupported", null);
        if (change.After is null && change.Before is null)
            return new(false, "empty-change", null);

        SkiplistRule? newRule = null;
        if (change.After is not null)
        {
            try { newRule = ChangeValueJson.Read<SkiplistRule>(change.After); }
            catch { return new(false, "after-parse-failed", null); }
            if (newRule is null) return new(false, "after-null", null);
            if (PatternProblem(newRule.Pattern ?? "", newRule.IsRegex, context.ExplicitUndo) is { } bad)
                return new(false, bad, null);
            if (newRule.Action == SkiplistAction.Allow && change.Confidence < 0.8)
                return new(false, "allow-needs-higher-confidence", null);
        }

        if (trailing == "-")
        {
            if (newRule is null) return new(false, "after-null", null);
            if (newRule.Action == SkiplistAction.Allow && !context.AllowsWidening)
                return new(false, PendingApproval.Reason, null);
            return new(true, null, cfg => { var s = resolver(cfg); s?.SpreadSite.Skiplist.Add(newRule!); });
        }

        if (int.TryParse(trailing, out var idx))
        {
            var rules = resolver(config)?.SpreadSite.Skiplist;
            var live = rules != null && idx >= 0 && idx < rules.Count ? rules[idx] : null;
            var replacesRestriction = false;
            if (live != null)
            {
                var restrictive = live.Action != SkiplistAction.Allow;
                var widens = newRule is null ? restrictive : newRule.Action == SkiplistAction.Allow;
                if (widens && !context.AllowsWidening) return new(false, PendingApproval.Reason, null);
                replacesRestriction = restrictive && newRule != null && !widens && !SameRule(live, newRule);
                // The rule may have been edited by hand since the proposal was recorded.
                if ((widens || replacesRestriction) && context.OperatorApproved
                    && (PendingApproval.ReadBefore<SkiplistRule>(change.Before) is not { } stated || !SameRule(stated, live)))
                    return new(false, PendingApproval.Stale, null);
            }
            return new(true, null, cfg =>
            {
                var s = resolver(cfg); if (s is null) return;
                if (idx < 0 || idx >= s.SpreadSite.Skiplist.Count) return;
                if (change.After is null) s.SpreadSite.Skiplist.RemoveAt(idx);
                else s.SpreadSite.Skiplist[idx] = newRule!;
            })
            // Swapping one restriction for another can quietly drop the first.
            { NeedsApprovalUnlessNarrowing = replacesRestriction && !context.AllowsWidening };
        }

        return new(false, "target-shape-unsupported", null);
    }

    private static bool SameRule(SkiplistRule a, SkiplistRule b) =>
        a.Pattern == b.Pattern && a.IsRegex == b.IsRegex && a.Action == b.Action && a.Scope == b.Scope
        && a.MatchDirectories == b.MatchDirectories && a.MatchFiles == b.MatchFiles
        && (a.Section ?? "") == (b.Section ?? "") && (a.Expression ?? "") == (b.Expression ?? "");

    private static string? PatternProblem(string p, bool isRegex, bool compileOnly)
    {
        if (string.IsNullOrWhiteSpace(p)) return "pattern-bad";
        if (!isRegex) return null;  // glob — accept
        var problem = RegexVetting.Check(p, compileOnly: compileOnly);
        return problem == RegexVetting.Invalid ? "pattern-bad" : problem;
    }

    // Shared helper used by other validators in this namespace.
    // Parses "/servers/{id}{expectedSuffix}[/{trailing}]" and returns a server resolver + trailing segment.
    internal static bool TryMatchServer(string pointer, string expectedSuffix,
        out Func<AppConfig, ServerConfig?> serverResolver, out string trailing)
    {
        trailing = "";
        serverResolver = _ => null;
        if (!pointer.StartsWith("/servers/")) return false;
        var rest = pointer["/servers/".Length..];
        var slash = rest.IndexOf('/');
        if (slash <= 0) return false;
        var serverId = rest[..slash];
        var afterId = rest[slash..];  // e.g. "/spread/skiplistRules/-"
        if (afterId != expectedSuffix && !afterId.StartsWith(expectedSuffix + "/", StringComparison.Ordinal)) return false;
        trailing = afterId.Length == expectedSuffix.Length ? "" : afterId[(expectedSuffix.Length + 1)..];
        serverResolver = cfg => cfg.Servers.FirstOrDefault(s => s.Id == serverId);
        return true;
    }
}
