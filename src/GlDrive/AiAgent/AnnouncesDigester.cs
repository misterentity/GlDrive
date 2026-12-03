using System.Text.RegularExpressions;

namespace GlDrive.AiAgent;

public sealed class AnnouncesDigester
{
    /// <summary>Per-sample ceilings for text that anyone in a channel can author.</summary>
    internal const int MaxSampleChars = 300;
    internal const int MaxNameChars = 64;

    private static readonly Regex _relSqueeze = new(@"[A-Z0-9][A-Za-z0-9\.\-_]{3,}", RegexOptions.Compiled);

    public AnnouncesDigest Build(IEnumerable<AnnounceNoMatchEvent> events)
    {
        var d = new AnnouncesDigest();
        string Normalize(string m) => _relSqueeze.Replace(m ?? "", "<rel>");
        static string Cap(string? s, int max) => s is null ? "" : s.Length <= max ? s : s[..max];
        // Lines from an unauthenticated nick are not evidence of what the sitebot announces.
        var clusters = events.Where(e => e.TrustedSender).GroupBy(e => (e.Channel, e.BotNick, Normalize(e.Message)));
        foreach (var g in clusters.OrderByDescending(g => g.Count()).Take(30))
        {
            var rep = g.First();
            d.Clusters.Add(new AnnouncesDigest.AnnounceCluster
            {
                Representative = Cap(rep.Message, MaxSampleChars),
                Count = g.Count(),
                Channel = Cap(rep.Channel, MaxNameChars),
                BotNick = Cap(rep.BotNick, MaxNameChars),
                NearestRule = rep.NearestRulePattern,
                NearestRuleDistance = rep.NearestRuleDistance
            });
        }
        return d;
    }
}
