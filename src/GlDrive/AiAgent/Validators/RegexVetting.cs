using System.Text.RegularExpressions;

namespace GlDrive.AiAgent;

/// <summary>
/// Shared gate for regexes that arrive in a proposal. Compiling is not enough: these patterns run
/// on the IRC dispatch path and in section routing, where a catastrophically backtracking pattern
/// costs its full timeout on every line.
/// </summary>
internal static class RegexVetting
{
    internal const int MaxPatternChars = 512;
    internal const string Invalid = "regex-invalid";
    internal const string TooLong = "pattern-too-long";
    internal const string TooSlow = "pattern-too-slow";

    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromMilliseconds(50);

    // An IRC line is at most 512 bytes, so this is the worst real input. Not longer: an ordinary
    // unanchored rule such as (?<section>\w[\w-]*)\s+(?<release>\S+) is quadratic on a run and
    // measured 35 ms at 1024 chars, 9 ms here; cubic and exponential patterns still exceed the
    // timeout by orders of magnitude. A run only blows up when the overall match FAILS, hence the
    // copies with a terminator no rule expects.
    private const int RunLength = 512;
    internal static readonly string[] Probes = BuildProbes();

    private static string[] BuildProbes()
    {
        var probes = new List<string>();
        foreach (var c in "a.- ")
        {
            var run = new string(c, RunLength);
            probes.Add(run);
            probes.Add(run + "\u0001");
        }
        var line = new System.Text.StringBuilder("[ NEW ] in [ TV-1080 ] ");
        for (var i = 0; line.Length < 4096; i++)
            line.Append("Some.Show.Name.S01E").Append((i % 90 + 10).ToString(System.Globalization.CultureInfo.InvariantCulture))
                .Append(".1080p.WEB.h264-GROUP ");
        probes.Add(line.ToString());
        return probes.ToArray();
    }

    /// <summary>Null when the pattern is acceptable, otherwise one of the reason constants.</summary>
    /// <param name="compileOnly">Undo restores a value that was already live; never block it on cost.</param>
    internal static string? Check(string? pattern, RegexOptions options = RegexOptions.None, bool compileOnly = false)
    {
        pattern ??= "";
        if (!compileOnly && pattern.Length > MaxPatternChars) return TooLong;
        Regex regex;
        try { regex = new Regex(pattern, options, ProbeTimeout); }
        catch (ArgumentException) { return Invalid; }
        if (compileOnly) return null;
        foreach (var probe in Probes)
            // Twice: one slow first match on a busy machine must not reject a harmless pattern.
            if (TimesOut(regex, probe) && TimesOut(regex, probe)) return TooSlow;
        return null;
    }

    private static bool TimesOut(Regex regex, string input)
    {
        try { regex.Match(input); return false; }
        catch (RegexMatchTimeoutException) { return true; }
    }
}
