using System.Text.RegularExpressions;
using GlDrive.Spread;
using Xunit;

namespace GlDrive.Tests;

/// <summary>
/// Announce rules run on the linear-time engine where the pattern allows it. That is only safe if
/// every rule shape in use captures the same section and release as the backtracking engine did.
/// </summary>
public sealed class AnnounceMatcherEngineTests
{
    public static TheoryData<string> RuleShapes() => new()
    {
        @"\[(?<section> TV )\] (?<release>\S+)", @"(?<release>Synthetic\S+)", @"^(?<section>\w+) (?<release>\S+)$",
        @"^(?<section>\S+)\s+(?<release>\S+)$", @"^(?<section>\S+)\s+(?<release>.+)$", @"(?<section>\S+) (?<release>\S+)",
        @"(?<section>\w[\w-]*)\s+(?<release>\S+)", @"(?<section>\w[\w-]*)\s*::\s*(?<release>\S+)",
        @"(?<section>\w[\w-]*)\s*:\s*(?<release>\S+)", @"(?<section>\w[\w-]*)\s+-\s+(?<release>\S+)",
        @"(?<section>-\w+-)\s*(?<release>\S+)", @"(?<section>-TV-)\s+(?<release>\S+)",
        @"\[(?<section>[^\]]+)\]\s*(?<release>\S+)", @"\[(?<section>[^\]]+)\] (?<release>\S+)", @"\[(?<section>\w+)\] (?<release>\S+)",
        @"\[ NEW \] in \[ (?<section>[^\]]+?) \] (?<release>\S+)", @"NEW in (?<section>\w+):\s*(?<release>\S+)",
        @"NEW (?<section>\S+) (?<release>\S+)", @"NEW RELEASE: (?<section>\S+) (?<release>\S+)", @"NEW (?<release>\S+)",
        @"(?<section>\w+) :: (?<release>\S+)", @"fallback:(?<section>\w+) (?<release>\S+)", @"ANNOUNCE (?<release>\S+)",
        @"^SAFE|DONE (?<section>\S+) (?<release>\S+)", @"(?<release>\S+)", @"^(?<release>\S+)$", @"^(?<release>[\s\S]*)$",
        @"(?<release>(?:[A-Za-z0-9]+[\._-]){2,}[A-Za-z0-9]+-[A-Za-z0-9]+)",
        @"(?<release>(?:[A-Za-z0-9]+[\._-]){2,}[A-Za-z0-9]+(?:-[A-Za-z0-9]+)?)",
        @"^DONE (?<section>\S+) (?<release>\S+) bytes=(?<bytes>\d+) files=(?<files>\d+) winner=(?<winner>\S+)$",
    };

    private static readonly string[] Lines =
    [
        "[ NEW ] in [ TV ] Synthetic.Show.S01E01.1080p.WEB-TEST", "[ TV ] Synthetic.Show.S01E01.1080p.WEB-TEST",
        "TV Synthetic.Show.S01E01.1080p.WEB-TEST", "tv-hd  Synthetic.Show.S01E01.1080p.WEB-TEST by user0",
        "TV :: Synthetic.Show.S01E01.1080p.WEB-TEST", "TV-HD: Synthetic.Show.S01E01.1080p.WEB-TEST",
        "TV - Synthetic.Show.S01E01.1080p.WEB-TEST", "-TV- Synthetic.Show.S01E01.1080p.WEB-TEST",
        "[TV-1080] Synthetic.Show.S01E01.1080p.WEB-TEST [x264] [user0]", "[TV]Synthetic.Show.S01E01.1080p.WEB-TEST",
        "NEW in TV: Synthetic.Show.S01E01.1080p.WEB-TEST", "new TV Synthetic.Show.S01E01.1080p.WEB-TEST",
        "NEW RELEASE: TV Synthetic.Show.S01E01.1080p.WEB-TEST", "fallback:ALT Synthetic.Show.S01E01.1080p.WEB-TEST",
        "ANNOUNCE Synthetic.Show.S01E01.1080p.WEB-TEST", "DONE TV Synthetic.Show.S01E01.1080p.WEB-TEST bytes=10 files=2 winner=user0",
        "SAFE TV Synthetic.Show.S01E01.1080p.WEB-TEST", "Synthetic.Show.S01E01.1080p.WEB-TEST",
        "two releases First.Show.S01E01.720p.WEB-GRP and Second_Show-2026-GRP end", "hello everyone", "", "   ",
        "TV father-to-be", "a b c d e f", "[ a ] [ b ] c",
    ];

    [Theory]
    [MemberData(nameof(RuleShapes))]
    public void Linear_engine_captures_exactly_what_the_backtracking_engine_did(string pattern)
    {
        var linear = AnnounceMatcher.Compile(pattern);
        Assert.True(linear.Options.HasFlag(RegexOptions.NonBacktracking));
        var backtracking = new Regex(pattern, RegexOptions.IgnoreCase | RegexOptions.Compiled);
        foreach (var line in Lines)
        {
            var expected = backtracking.Match(line);
            var actual = linear.Match(line);
            Assert.Equal(expected.Success, actual.Success);
            if (!expected.Success) continue;
            Assert.Equal((expected.Index, expected.Value), (actual.Index, actual.Value));
            foreach (var group in new[] { "section", "release" })
            {
                Assert.Equal(expected.Groups[group].Success, actual.Groups[group].Success);
                Assert.Equal(expected.Groups[group].Value, actual.Groups[group].Value);
            }
        }
    }

    [Theory]
    [InlineData(@"^(?<section>\S+) (?<release>(?<=x).*)$")]
    [InlineData(@"^(?<section>\S+) (?<release>\S+)\1$")]
    [InlineData(@"(?<section>\w+) (?<release>(?>\S+))")]
    public void Patterns_the_linear_engine_cannot_run_keep_backtracking_with_a_timeout(string pattern)
    {
        var regex = AnnounceMatcher.Compile(pattern);
        Assert.False(regex.Options.HasFlag(RegexOptions.NonBacktracking));
        Assert.Equal(TimeSpan.FromMilliseconds(200), regex.MatchTimeout);
    }

    [Fact]
    public void A_catastrophic_rule_no_longer_costs_its_timeout_on_every_line()
    {
        var matcher = new AnnounceMatcher([new() { Pattern = @"^(?<release>(\S+)+)!$" }], true);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        for (var i = 0; i < 20; i++) Assert.Empty(matcher.Match("#chan1", new string('a', 400)));
        // Backtracking would spend the full 200 ms timeout on each of the 20 lines.
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(2), clock.Elapsed.ToString());
    }
}
