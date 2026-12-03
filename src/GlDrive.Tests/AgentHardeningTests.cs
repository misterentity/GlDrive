using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using GlDrive.AiAgent;
using GlDrive.Config;
using GlDrive.Services.Automation;
using GlDrive.Spread;
using Xunit;

namespace GlDrive.Tests;

/// <summary>
/// The self-tuning agent applies validated changes with nobody watching, and its prompt contains
/// text any channel member can author. These tests pin the three things that follow from that:
/// remote text is framed as data, changes that widen automatic behaviour wait for a person, and a
/// proposed regex is vetted for cost as well as syntax.
/// </summary>
public sealed class AgentHardeningTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "gldrive-harden-" + Guid.NewGuid().ToString("N"));
    private const string Loose = @"^(?<section>\S+)\s+(?<release>\S+)$";
    private const string Tight = @"^(?<section>TV)\s+(?<release>\S+)$";

    public AgentHardeningTests() => Directory.CreateDirectory(_root);
    public void Dispose() { try { Directory.Delete(_root, true); } catch { } }

    private static AppConfig Config()
    {
        var config = new AppConfig();
        config.Servers.Add(new ServerConfig
        {
            Id = "sitea",
            Irc = new() { Channels = [new() { Name = "#chan1" }] },
            SpreadSite = new() { Sections = new() { ["TV"] = "/tv" } }
        });
        return config;
    }

    private static AgentChange Change(string category, string target, object? before, object? after) => new()
    {
        Category = category, Target = target, Before = before, After = after, Confidence = 0.99,
    };

    private static ReplayMessage Message(string text) => new("sitea", "#chan1", "user0", text);
    private static readonly string[] TvReleases =
        ["First.Show.S01E01.1080p.WEB-GRP", "Second.Show.S01E01.1080p.WEB-GRP", "Third.Show.S01E01.1080p.WEB-GRP"];

    private static ReplayEvidence AnnounceEvidence() => new(
        [.. TvReleases.Select(r => new ReplayRelease("sitea", "TV", r, "wishlist", true)),
            new ReplayRelease("sitea", "MOVIES", "Other.Film.2026.1080p.WEB-GRP", "wishlist", true),
            new ReplayRelease("sitea", "MOVIES", "Extra.Film.2026.1080p.WEB-GRP", "wishlist", true),
            new ReplayRelease("sitea", "MOVIES", "Third.Film.2026.1080p.WEB-GRP", "wishlist", true)],
        [.. TvReleases.Select(r => Message("TV " + r)), Message("MOVIES Other.Film.2026.1080p.WEB-GRP"),
            Message("MOVIES Extra.Film.2026.1080p.WEB-GRP"), Message("MOVIES Third.Film.2026.1080p.WEB-GRP")]);

    private List<AuditRow> Apply(AppConfig cfg, AgentChange change, ReplayEvidence? evidence = null,
        bool approve = false, bool undo = false)
    {
        var rows = new List<AuditRow>();
        new ChangeApplier(new IChangeValidator[]
        {
            new AnnounceRuleValidator(), new SkiplistValidator(), new RequestFillerValidator(), new SectionMappingValidator(),
        }, new FreezeStore(_root), new AuditTrail(_root), replayEvidence: evidence is null ? null : _ => evidence)
            .Apply([change], cfg, cfg.Agent, "test", dryRun: false, rows.Add, configOnly: !approve && !undo,
                explicitOperator: approve, explicitUndo: undo);
        return rows;
    }

    private static AppConfig WithoutReplay(AppConfig cfg)
    {
        cfg.Agent.CounterfactualReplayEnabled = false;
        cfg.Agent.NoOpRejectionEnabled = false;
        return cfg;
    }

    // ---- regex vetting ----

    [Theory]
    [InlineData("")]
    [InlineData(".*")]
    [InlineData(@"(?i).*\.1080p\..*")]
    [InlineData(@"(?i)\.1080p\.")]
    [InlineData(Loose)]
    [InlineData(@"^(?<section>\S+)\s+(?<release>.+)$")]
    [InlineData(@"(?<section>\w[\w-]*)\s+(?<release>\S+)")]
    [InlineData(@"(?<section>\w[\w-]*)\s*::\s*(?<release>\S+)")]
    [InlineData(@"\[ NEW \] in \[ (?<section>[^\]]+?) \] (?<release>\S+)")]
    [InlineData(@"\[(?<section>[^\]]+)\]\s*(?<release>\S+)")]
    [InlineData(@"NEW in (?<section>\w+):\s*(?<release>\S+)")]
    [InlineData(@"(?<release>(?:[A-Za-z0-9]+[\._-]){2,}[A-Za-z0-9]+-[A-Za-z0-9]+)")]
    [InlineData(RequestAnnounceParser.DefaultRequestedPattern)]
    [InlineData(RequestAnnounceParser.DefaultFilledPattern)]
    [InlineData(@"^(?<section>\S+) (?<release>(?<=x).*)$")]
    public void Vetting_accepts_the_rule_shapes_already_in_use(string pattern)
    {
        Assert.Null(RegexVetting.Check(pattern));
        Assert.Null(RegexVetting.Check(pattern, RegexOptions.IgnoreCase));
    }

    [Theory]
    [InlineData(@"(a+)+$")]
    [InlineData(@"^(?<release>(a+)+)$")]
    [InlineData(@"(\.+)+x")]
    [InlineData(@"^(-+)+$")]
    [InlineData(@"^(\s+)+$")]
    [InlineData(@"(\S+\.)+(\S+\.)+(\S+\.)+(\S+\.)+(\S+\.)+!")]
    public void Vetting_rejects_patterns_that_time_out_on_a_probe(string pattern) =>
        Assert.Equal(RegexVetting.TooSlow, RegexVetting.Check(pattern));

    [Fact]
    public void Vetting_rejects_invalid_and_oversized_patterns_but_never_blocks_an_undo_on_cost()
    {
        Assert.Equal(RegexVetting.Invalid, RegexVetting.Check("("));
        Assert.Equal(RegexVetting.TooLong, RegexVetting.Check(new string('a', RegexVetting.MaxPatternChars + 1)));
        Assert.Null(RegexVetting.Check(new string('a', RegexVetting.MaxPatternChars)));
        Assert.Null(RegexVetting.Check(@"(a+)+$", compileOnly: true));
        Assert.Equal(RegexVetting.Invalid, RegexVetting.Check("(", compileOnly: true));
    }

    [Fact]
    public void Every_regex_bearing_validator_uses_the_shared_vetting()
    {
        const string slow = @"^(?<release>(a+)+)$";
        var cfg = Config();
        cfg.Servers[0].SpreadSite.SectionMappings.Add(new() { IrcSection = "TV", RemoteSection = "TV", TriggerRegex = ".*" });

        Assert.Equal(RegexVetting.TooSlow, new AnnounceRuleValidator().Validate(Change(AgentCategories.AnnounceRule,
            "/servers/sitea/irc/announceRules/-", null, new { channel = "#chan1", pattern = slow }), cfg).RejectionReason);
        Assert.Equal("pattern-bad-regex", new AnnounceRuleValidator().Validate(Change(AgentCategories.AnnounceRule,
            "/servers/sitea/irc/announceRules/-", null, new { channel = "#chan1", pattern = "(" }), cfg).RejectionReason);

        Assert.Equal(RegexVetting.TooSlow, new SkiplistValidator().Validate(Change(AgentCategories.Skiplist,
            "/servers/sitea/spread/skiplistRules/-", null, new { pattern = slow, isRegex = true, action = "Deny" }), cfg).RejectionReason);
        Assert.Equal("pattern-bad", new SkiplistValidator().Validate(Change(AgentCategories.Skiplist,
            "/servers/sitea/spread/skiplistRules/-", null, new { pattern = "(", isRegex = true, action = "Deny" }), cfg).RejectionReason);
        // A glob is not a regex: the same text is harmless there.
        Assert.True(new SkiplistValidator().Validate(Change(AgentCategories.Skiplist,
            "/servers/sitea/spread/skiplistRules/-", null, new { pattern = slow, isRegex = false, action = "Deny" }), cfg).Ok);

        Assert.Equal(RegexVetting.TooSlow, new SectionMappingValidator().Validate(Change(AgentCategories.SectionMapping,
            "/servers/sitea/spread/sectionMappings/0/triggerRegex", ".*", slow), cfg).RejectionReason);
        Assert.Equal(RegexVetting.TooSlow, new SectionMappingValidator().Validate(Change(AgentCategories.SectionMapping,
            "/servers/sitea/spread/sectionMappings/-", null,
            new { ircSection = "TV", remoteSection = "TV", triggerRegex = slow }), cfg).RejectionReason);
        Assert.Equal("trigger-bad-regex", new SectionMappingValidator().Validate(Change(AgentCategories.SectionMapping,
            "/servers/sitea/spread/sectionMappings/0/triggerRegex", ".*", "("), cfg).RejectionReason);

        Assert.Equal(RegexVetting.TooSlow, new RequestFillerValidator().Validate(Change(AgentCategories.RequestFiller,
            "/servers/sitea/irc/requestFiller/pattern", null, slow), cfg).RejectionReason);
        Assert.Equal("regex-invalid", new RequestFillerValidator().Validate(Change(AgentCategories.RequestFiller,
            "/servers/sitea/irc/requestFiller/pattern", null, "(?<release>"), cfg).RejectionReason);
    }

    // ---- announce rules ----

    [Fact]
    public void Appended_announce_rule_never_races_on_its_own_and_must_name_a_channel()
    {
        var cfg = WithoutReplay(Config());
        var row = Assert.Single(Apply(cfg, Change(AgentCategories.AnnounceRule, "/servers/sitea/irc/announceRules/-", null,
            new { channel = "#chan1", pattern = Tight, autoRace = true })));
        Assert.True(row.WasApplied, row.RejectionReason);
        var rule = Assert.Single(cfg.Servers[0].Irc.AnnounceRules);
        Assert.False(rule.AutoRace);
        Assert.Equal("#chan1", rule.Channel);
        Assert.False(JsonSerializer.SerializeToElement(row.After).GetProperty("autoRace").GetBoolean());

        foreach (var after in new object[] { new { pattern = Tight }, new { channel = "", pattern = Tight }, new { channel = " ", pattern = Tight } })
        {
            var rejected = Assert.Single(Apply(cfg, Change(AgentCategories.AnnounceRule, "/servers/sitea/irc/announceRules/-", null, after)));
            Assert.Equal("channel-required", rejected.RejectionReason);
        }
        Assert.Single(cfg.Servers[0].Irc.AnnounceRules);
        // Applying a suggestion by hand stores it the same way; racing is switched on in Settings.
        var approved = Assert.Single(Apply(cfg, Change(AgentCategories.AnnounceRule, "/servers/sitea/irc/announceRules/-", null,
            new { channel = "#chan1", pattern = Loose, autoRace = true }), approve: true));
        Assert.True(approved.WasApplied, approved.RejectionReason);
        Assert.False(cfg.Servers[0].Irc.AnnounceRules[1].AutoRace);
    }

    [Fact]
    public void First_rule_on_a_channel_that_races_the_builtin_format_cannot_switch_that_racing_off()
    {
        const string builtin = "[ NEW ] in [ TV ] First.Show.S01E01.1080p.WEB-GRP";
        var cfg = WithoutReplay(Config());
        cfg.Spread.AutoRaceOnNotification = true;
        bool BuiltinRaces() => Assert.Single(new AnnounceMatcher(cfg.Servers[0].Irc.AnnounceRules, true).Match("#chan1", builtin)).AutoRace;
        Assert.True(BuiltinRaces());

        // The built-in format takes AutoRace from the first rule covering the channel, so an
        // unattended AutoRace=false rule here would stop a channel that races today.
        var pending = Assert.Single(Apply(cfg, Change(AgentCategories.AnnounceRule, "/servers/sitea/irc/announceRules/-", null,
            new { channel = "#chan1", pattern = Tight })));
        Assert.Equal(PendingApproval.Reason, pending.RejectionReason);
        Assert.Empty(cfg.Servers[0].Irc.AnnounceRules);

        var applied = Assert.Single(Apply(cfg, AgentAutomation.ReviewedChange(pending, undo: false), approve: true));
        Assert.True(applied.WasApplied, applied.RejectionReason);
        Assert.True(BuiltinRaces());

        // A later rule on the same channel no longer decides that, so it is added unattended and quiet.
        var second = Assert.Single(Apply(cfg, Change(AgentCategories.AnnounceRule, "/servers/sitea/irc/announceRules/-", null,
            new { channel = "#CHAN1", pattern = Loose })));
        Assert.True(second.WasApplied, second.RejectionReason);
        Assert.False(cfg.Servers[0].Irc.AnnounceRules[1].AutoRace);
        Assert.True(BuiltinRaces());
    }

    [Fact]
    public void Tightening_an_existing_announce_rule_still_applies_unattended_when_replay_proves_a_subset()
    {
        var cfg = Config();
        cfg.Servers[0].Irc.AnnounceRules.Add(new() { Channel = "#chan1", Pattern = Loose, AutoRace = true });
        var row = Assert.Single(Apply(cfg, Change(AgentCategories.AnnounceRule, "/servers/sitea/irc/announceRules/0",
            new { pattern = Loose }, new { pattern = Tight }), AnnounceEvidence()));
        Assert.True(row.WasApplied, row.RejectionReason);
        Assert.Equal(0, row.Impact!.Widened);
        Assert.Equal(Tight, cfg.Servers[0].Irc.AnnounceRules[0].Pattern);
        Assert.True(cfg.Servers[0].Irc.AnnounceRules[0].AutoRace);
    }

    [Fact]
    public void Widening_an_existing_announce_rule_waits_for_approval_and_approval_rechecks_the_live_rule()
    {
        var cfg = Config();
        cfg.Servers[0].Irc.AnnounceRules.Add(new() { Channel = "#chan1", Pattern = Tight, AutoRace = true });
        // The model's claimed before is wrong on purpose: the audit must hold what was live.
        var pending = Assert.Single(Apply(cfg, Change(AgentCategories.AnnounceRule, "/servers/sitea/irc/announceRules/0",
            new { pattern = "claimed" }, new { pattern = Loose }), AnnounceEvidence()));
        Assert.Equal(PendingApproval.Reason, pending.RejectionReason);
        Assert.True(pending.IsPendingApproval);
        Assert.True(pending.IsSuggestion);
        Assert.Equal("Needs approval", pending.Status);
        Assert.Equal(3, pending.Impact!.Widened);
        Assert.Equal(Tight, cfg.Servers[0].Irc.AnnounceRules[0].Pattern);
        Assert.Equal(Tight, JsonSerializer.SerializeToElement(pending.Before).GetProperty("pattern").GetString());

        // A manual edit after the proposal makes it stale.
        var edited = Config();
        edited.Servers[0].Irc.AnnounceRules.Add(new() { Channel = "#chan1", Pattern = @"^(?<section>TV-HD)\s+(?<release>\S+)$" });
        var stale = Assert.Single(Apply(edited, AgentAutomation.ReviewedChange(pending, undo: false), AnnounceEvidence(), approve: true));
        Assert.Equal(PendingApproval.Stale, stale.RejectionReason);
        Assert.Equal(@"^(?<section>TV-HD)\s+(?<release>\S+)$", edited.Servers[0].Irc.AnnounceRules[0].Pattern);

        var applied = Assert.Single(Apply(cfg, AgentAutomation.ReviewedChange(pending, undo: false), AnnounceEvidence(), approve: true));
        Assert.True(applied.WasApplied, applied.RejectionReason);
        Assert.Equal("operator", applied.Origin);
        Assert.Equal(Loose, cfg.Servers[0].Irc.AnnounceRules[0].Pattern);
    }

    [Fact]
    public void Rewriting_an_announce_rule_without_replay_proof_is_never_unattended()
    {
        var cfg = WithoutReplay(Config());
        cfg.Servers[0].Irc.AnnounceRules.Add(new() { Channel = "#chan1", Pattern = Loose });
        var row = Assert.Single(Apply(cfg, Change(AgentCategories.AnnounceRule, "/servers/sitea/irc/announceRules/0",
            new { pattern = Loose }, new { pattern = Tight })));
        Assert.Equal(PendingApproval.Reason, row.RejectionReason);
        Assert.Equal(Loose, cfg.Servers[0].Irc.AnnounceRules[0].Pattern);

        // Undo restores what was there and is not held.
        cfg.Servers[0].Irc.AnnounceRules[0].Pattern = Tight;
        var undone = Assert.Single(Apply(cfg, Change(AgentCategories.AnnounceRule, "/servers/sitea/irc/announceRules/0",
            new { pattern = Tight }, new { pattern = Loose }), undo: true));
        Assert.True(undone.WasApplied, undone.RejectionReason);
    }

    // ---- skiplist ----

    [Fact]
    public void Adding_a_deny_and_removing_an_allow_still_apply_unattended()
    {
        var cfg = WithoutReplay(Config());
        cfg.Servers[0].SpreadSite.Skiplist.Add(new() { Pattern = "*KEEP*", Action = SkiplistAction.Allow });
        var added = Assert.Single(Apply(cfg, Change(AgentCategories.Skiplist, "/servers/sitea/spread/skiplistRules/-", null,
            new { pattern = "*DUBBED*", action = "Deny" })));
        Assert.True(added.WasApplied, added.RejectionReason);
        var removed = Assert.Single(Apply(cfg, Change(AgentCategories.Skiplist, "/servers/sitea/spread/skiplistRules/0",
            new { pattern = "*KEEP*", action = "Allow" }, null)));
        Assert.True(removed.WasApplied, removed.RejectionReason);
        Assert.Equal("*DUBBED*", Assert.Single(cfg.Servers[0].SpreadSite.Skiplist).Pattern);
    }

    [Fact]
    public void Removing_a_deny_or_introducing_an_allow_waits_for_approval()
    {
        var cfg = WithoutReplay(Config());
        cfg.Servers[0].SpreadSite.Skiplist.Add(new() { Pattern = "*DUBBED*", Action = SkiplistAction.Deny, Section = "TV" });
        const string first = "/servers/sitea/spread/skiplistRules/0";

        var remove = Assert.Single(Apply(cfg, Change(AgentCategories.Skiplist, first, new { pattern = "*DUBBED*" }, null)));
        var toAllow = Assert.Single(Apply(cfg, Change(AgentCategories.Skiplist, first, null,
            new { pattern = "*DUBBED*", action = "Allow" })));
        var addAllow = Assert.Single(Apply(cfg, Change(AgentCategories.Skiplist, "/servers/sitea/spread/skiplistRules/-", null,
            new { pattern = "*", action = "Allow" })));
        // A deny swapped for an unrelated deny drops the first one; with no replay proof it is held too.
        var swap = Assert.Single(Apply(cfg, Change(AgentCategories.Skiplist, first, null,
            new { pattern = "*NEVERMATCHES*", action = "Deny" })));

        Assert.All(new[] { remove, toAllow, addAllow, swap }, r => Assert.Equal(PendingApproval.Reason, r.RejectionReason));
        var live = Assert.Single(cfg.Servers[0].SpreadSite.Skiplist);
        Assert.Equal(("*DUBBED*", SkiplistAction.Deny), (live.Pattern, live.Action));
        Assert.Equal("TV", JsonSerializer.SerializeToElement(remove.Before).GetProperty("section").GetString());

        // Allow still needs the model's own confidence first, as before.
        var unsure = Change(AgentCategories.Skiplist, "/servers/sitea/spread/skiplistRules/-", null, new { pattern = "*", action = "Allow" });
        unsure.Confidence = 0.75;
        Assert.Equal("allow-needs-higher-confidence", Assert.Single(Apply(cfg, unsure)).RejectionReason);
    }

    [Fact]
    public void Approved_deny_removal_applies_unless_the_rule_changed_since()
    {
        var cfg = WithoutReplay(Config());
        cfg.Servers[0].SpreadSite.Skiplist.Add(new() { Pattern = "*DUBBED*", Action = SkiplistAction.Deny });
        var pending = Assert.Single(Apply(cfg, Change(AgentCategories.Skiplist, "/servers/sitea/spread/skiplistRules/0",
            new { pattern = "*DUBBED*" }, null)));
        Assert.Equal(PendingApproval.Reason, pending.RejectionReason);

        // Someone reordered the list: index 0 is now a different rule.
        var reordered = WithoutReplay(Config());
        reordered.Servers[0].SpreadSite.Skiplist.Add(new() { Pattern = "*NUKED*", Action = SkiplistAction.Deny });
        reordered.Servers[0].SpreadSite.Skiplist.Add(new() { Pattern = "*DUBBED*", Action = SkiplistAction.Deny });
        var stale = Assert.Single(Apply(reordered, AgentAutomation.ReviewedChange(pending, undo: false), approve: true));
        Assert.Equal(PendingApproval.Stale, stale.RejectionReason);
        Assert.Equal(2, reordered.Servers[0].SpreadSite.Skiplist.Count);

        var applied = Assert.Single(Apply(cfg, AgentAutomation.ReviewedChange(pending, undo: false), approve: true));
        Assert.True(applied.WasApplied, applied.RejectionReason);
        Assert.Empty(cfg.Servers[0].SpreadSite.Skiplist);
    }

    [Fact]
    public void Undo_of_an_agent_added_deny_is_not_held()
    {
        var cfg = WithoutReplay(Config());
        cfg.Servers[0].SpreadSite.Skiplist.Add(new() { Pattern = "*DUBBED*", Action = SkiplistAction.Deny });
        var row = Assert.Single(Apply(cfg, Change(AgentCategories.Skiplist, "/servers/sitea/spread/skiplistRules/0",
            new { pattern = "*DUBBED*" }, null), undo: true));
        Assert.True(row.WasApplied, row.RejectionReason);
        Assert.Empty(cfg.Servers[0].SpreadSite.Skiplist);
    }

    // ---- request filler ----

    [Theory]
    [InlineData("pattern", @"OLD (?<release>\S+)", @"NEW (?<release>\S+)")]
    [InlineData("channel", "#chan1", "#chan2")]
    [InlineData("channel", "#chan1", "")]
    public void Request_filler_pattern_and_channel_wait_for_approval(string field, string before, string after)
    {
        var cfg = WithoutReplay(Config());
        var filler = cfg.Servers[0].Irc.RequestFiller;
        filler.Pattern = @"OLD (?<release>\S+)";
        filler.Channel = "#chan1";
        string Live() => field == "pattern" ? filler.Pattern : filler.Channel;
        var target = $"/servers/sitea/irc/requestFiller/{field}";

        var pending = Assert.Single(Apply(cfg, Change(AgentCategories.RequestFiller, target, before, after)));
        Assert.Equal(PendingApproval.Reason, pending.RejectionReason);
        Assert.Equal(before, Live());
        Assert.Equal(before, JsonSerializer.SerializeToElement(pending.Before).GetString());

        var approval = AgentAutomation.ReviewedChange(pending, undo: false);
        var moved = field == "pattern" ? @"MINE (?<release>\S+)" : "#mine";
        if (field == "pattern") filler.Pattern = moved; else filler.Channel = moved;
        Assert.Equal(PendingApproval.Stale, Assert.Single(Apply(cfg, approval, approve: true)).RejectionReason);
        Assert.Equal(moved, Live());

        if (field == "pattern") filler.Pattern = before; else filler.Channel = before;
        var applied = Assert.Single(Apply(cfg, approval, approve: true));
        Assert.True(applied.WasApplied, applied.RejectionReason);
        Assert.Equal(after, Live());
    }

    [Fact]
    public void Request_filler_enabled_flag_is_not_held()
    {
        var cfg = WithoutReplay(Config());
        var row = Assert.Single(Apply(cfg, Change(AgentCategories.RequestFiller, "/servers/sitea/irc/requestFiller/enabled", false, true)));
        Assert.True(row.WasApplied, row.RejectionReason);
    }

    // ---- pending proposals: expiry, duplicates, cap ----

    private static AuditRow Pending(string target, DateTime at, object? after = null) => new()
    {
        RunId = "run", Category = AgentCategories.Skiplist, Target = target, After = after,
        RejectionReason = PendingApproval.Reason, Ts = at.ToString("O"),
    };

    [Fact]
    public void Pending_proposals_expire_after_fourteen_days()
    {
        var fresh = Pending("/servers/sitea/spread/skiplistRules/0", DateTime.UtcNow.AddDays(-13));
        var old = Pending("/servers/sitea/spread/skiplistRules/0", DateTime.UtcNow.AddDays(-15));
        Assert.True(fresh.IsSuggestion);
        Assert.False(fresh.IsExpiredPending);
        Assert.True(old.IsExpiredPending);
        Assert.False(old.IsSuggestion);
        // Ordinary rejections keep their existing lifetime.
        Assert.True(new AuditRow { RejectionReason = "low-confidence", Ts = DateTime.UtcNow.AddDays(-90).ToString("O") }.IsSuggestion);
    }

    [Fact]
    public void Prune_closes_expired_repeated_and_excess_pending_rows_and_nothing_else()
    {
        var audit = new AuditTrail(_root);
        var now = DateTime.UtcNow;
        audit.Append(new AuditRow { RunId = "other", Category = AgentCategories.Skiplist, Target = "/x", RejectionReason = "low-confidence",
            Ts = now.AddDays(-40).ToString("O") });
        audit.Append(Pending("/expired", now.AddDays(-15)));
        audit.Append(Pending("/repeat", now.AddDays(-3), new { pattern = "a" }));
        audit.Append(Pending("/repeat", now.AddDays(-2), new { pattern = "a" }));
        audit.Append(Pending("/repeat", now.AddDays(-1), new { pattern = "b" }));
        for (var i = 0; i < 4; i++) audit.Append(Pending("/cap/" + i, now.AddHours(-10 + i)));

        Assert.Equal(5, audit.PrunePending(now, cap: 3));

        var rows = audit.ReadAll().ToList();
        Assert.Equal(9, rows.Count);
        Assert.False(rows[0].Undone);
        Assert.Equal("pending-expired", rows.Single(r => r.Target == "/expired").UndoneReason);
        var repeats = rows.Where(r => r.Target == "/repeat").ToList();
        Assert.Equal(new[] { "pending-superseded", "pending-cap", "pending-cap" }, repeats.Select(r => r.UndoneReason));
        Assert.Equal(new[] { "pending-cap", null, null, null }, rows.Where(r => r.Target.StartsWith("/cap/")).Select(r => r.UndoneReason));
        Assert.Equal(3, rows.Count(r => r.IsPendingApproval));
        Assert.Equal(0, audit.PrunePending(now, cap: 3));
    }

    // ---- approval through the automation action ----

    [Fact]
    public async Task Automation_apply_is_the_approval_and_refuses_an_expired_proposal()
    {
        var config = WithoutReplay(Config());
        config.Servers[0].SpreadSite.Skiplist.Add(new() { Pattern = "*DUBBED*", Action = SkiplistAction.Deny });
        config.Servers[0].SpreadSite.Skiplist.Add(new() { Pattern = "*SUBBED*", Action = SkiplistAction.Deny });
        var json = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true };
        var path = Path.Combine(_root, "config.json");
        File.WriteAllText(path, JsonSerializer.Serialize(config, json));
        var aiRoot = Path.Combine(_root, "ai-data");
        var audit = new AuditTrail(aiRoot);
        var freeze = new FreezeStore(aiRoot);
        var applier = new ChangeApplier([new SkiplistValidator()], freeze, audit);

        const string second = "/servers/sitea/spread/skiplistRules/1";
        const string first = "/servers/sitea/spread/skiplistRules/0";
        var rows = new List<AuditRow>();
        applier.Apply([Change(AgentCategories.Skiplist, second, new { pattern = "claimed" }, null),
            Change(AgentCategories.Skiplist, first, new { pattern = "claimed" }, null)],
            config, config.Agent, "nightly", false, rows.Add, configOnly: true);
        Assert.All(rows, r => Assert.Equal(PendingApproval.Reason, r.RejectionReason));
        rows[1].Ts = DateTime.UtcNow.AddDays(-15).ToString("O");
        foreach (var row in rows) audit.Append(row);

        var service = new AgentAutomation(config, () => null, () => freeze, () => audit, () => applier, _root,
            () => { }, path, candidate => File.WriteAllText(path,
                ConfigManager.PrepareSerializedSettings(JsonSerializer.Serialize(candidate, json), File.ReadAllText(path))));
        Task<object?> Act(string target) => service.ExecuteAsync("agent_audit_action",
            JsonSerializer.SerializeToElement(new { action = "apply", runId = "nightly", target }), default);

        await Assert.ThrowsAsync<ArgumentException>(() => Act(first));
        var result = JsonSerializer.SerializeToElement(await Act(second));
        Assert.True(result.GetProperty("applied").GetBoolean());

        var saved = JsonSerializer.Deserialize<AppConfig>(File.ReadAllText(path), json)!;
        Assert.Equal("*DUBBED*", Assert.Single(saved.Servers[0].SpreadSite.Skiplist).Pattern);
        var trail = audit.ReadAll().ToList();
        Assert.Equal("operator", Assert.Single(trail, r => r.WasApplied).Origin);
        Assert.True(trail.Single(r => r.RunId == "nightly" && r.Target == second).Undone);
    }
}
