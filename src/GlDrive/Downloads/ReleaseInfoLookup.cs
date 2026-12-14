using GlDrive.Library;

namespace GlDrive.Downloads;

public sealed record ReleaseInfo(
    string Release,
    ParsedRelease Parsed,
    bool IsTv,
    string Status,
    int? TmdbId = null,
    string? Title = null,
    int? Year = null,
    string? Overview = null,
    double? Rating = null,
    string? Genres = null,
    int? RuntimeMinutes = null,
    string? PosterUrl = null,
    string? ImdbId = null,
    string? ShowStatus = null,
    string? EpisodeTitle = null,
    string? EpisodeAirDate = null,
    string? EpisodeOverview = null)
{
    public string? TmdbUrl => TmdbId is { } id ? $"https://www.themoviedb.org/{(IsTv ? "tv" : "movie")}/{id}" : null;
    public string? ImdbUrl => ReleaseInfoLookup.ValidImdb(ImdbId) is { } id ? $"https://www.imdb.com/title/{id}/" : null;
}

/// <summary>
/// Looks up what a scene release is (movie or TV, with the episode when the name has one) on
/// TMDB. One search plus one or two detail calls, only when the user asks.
/// </summary>
public static class ReleaseInfoLookup
{
    internal static string? ValidImdb(string? value) =>
        value is { Length: >= 9 and <= 14 } && value.StartsWith("tt",StringComparison.Ordinal)
        && value.AsSpan(2).IndexOfAnyExceptInRange('0','9') < 0 ? value : null;

    internal static string SearchUrl(string title, bool imdb) =>
        (imdb ? "https://www.imdb.com/find/?q=" : "https://www.themoviedb.org/search?query=") + Uri.EscapeDataString(title.Trim());

    public static async Task<ReleaseInfo> LookupAsync(string release, TmdbClient tmdb, CancellationToken ct,
        string? search = null, Action<TmdbSearchResult[],TmdbSearchResult>? choices = null)
    {
        var parsed = SceneNameParser.Parse(release);
        if (!string.IsNullOrWhiteSpace(search)) parsed = parsed with { Title = search.Trim() };
        var isTv = parsed.Season.HasValue || parsed.Episode.HasValue || parsed.IsSeasonPack
                   || SceneNameParser.TryEpisodeDate(release, out _);
        if (!tmdb.HasApiKey) return new(release, parsed, isTv, "no-key");
        if (string.IsNullOrWhiteSpace(parsed.Title)) return new(release, parsed, isTv, "not-found");

        TmdbSearchResult? match = null;
        foreach (var query in SearchQueries(parsed.Title))
        {
            var options = (await tmdb.SearchMulti(query, ct)).Where(x=>x.Id>0).ToArray();
            match = PickMatch(options, parsed with { Title = query }, isTv);
            if (choices != null && match == null && options.Length > 0) match = options[0];
            if (match != null) choices?.Invoke(options,match);
            ct.ThrowIfCancellationRequested();
            if (match != null) break;
        }
        if (match == null) return new(release, parsed, isTv, "not-found");
        return await DetailsAsync(release,parsed,match,tmdb,ct);
    }

    internal static async Task<ReleaseInfo> DetailsAsync(string release, ParsedRelease parsed, TmdbSearchResult match,
        TmdbClient tmdb, CancellationToken ct)
    {
        var isTv = match.MediaType == "tv";

        if (!isTv)
        {
            var movie = await tmdb.GetMovieDetail(match.Id, ct);
            return new(release, parsed, false, "found", match.Id,
                movie?.Title ?? match.DisplayTitle, match.YearParsed,
                Blank(movie?.Overview) ?? Blank(match.Overview), Rating(movie?.VoteAverage ?? match.VoteAverage),
                Blank(movie?.GenreText), movie?.Runtime is > 0 ? movie.Runtime : null,
                movie?.PosterUrl ?? match.PosterUrl, Blank(movie?.ImdbId));
        }

        var show = await tmdb.GetTvDetail(match.Id, ct);
        TmdbEpisode? episode = null;
        if (parsed is { Season: { } season, Episode: { } number })
            episode = (await tmdb.GetTvSeason(match.Id, season, ct))?.Episodes?.FirstOrDefault(e => e.EpisodeNumber == number);
        return new(release, parsed, true, "found", match.Id,
            Blank(show?.Name) ?? match.DisplayTitle, match.YearParsed,
            Blank(show?.Overview) ?? Blank(match.Overview), Rating(show?.VoteAverage ?? match.VoteAverage),
            show?.Genres is { Length: > 0 } g ? string.Join(", ", g.Select(x => x.Name)) : null, null,
            show?.PosterPath is { Length: > 0 } poster ? $"https://image.tmdb.org/t/p/w342{poster}" : match.PosterUrl,
            ValidImdb(show?.ExternalIds?.ImdbId), Blank(show?.Status),
            Blank(episode?.Name), Blank(episode?.AirDate), Blank(episode?.Overview));
    }

    /// <summary>
    /// The result that is this release: the right kind (an episode name is never a movie), then
    /// an exact title, then the release year. Falls back to TMDB's own ranking within the kind.
    /// </summary>
    internal static TmdbSearchResult? PickMatch(IReadOnlyList<TmdbSearchResult> results, ParsedRelease parsed, bool isTv)
    {
        var wantedKind = isTv ? "tv" : "movie";
        var title = TitleKey.Normalize(parsed.Title);
        TmdbSearchResult? Best(IEnumerable<TmdbSearchResult> pool) => pool
            .Select((r, index) => (r, index, score:
                (TitleKey.Normalize(r.DisplayTitle) == title ? 2 : 0) + (parsed.Year is { } y && r.YearParsed == y ? 1 : 0)))
            .OrderByDescending(x => x.score).ThenBy(x => x.index)
            .Select(x => x.r).FirstOrDefault();
        var usable = results.Where(r => r.Id > 0).ToList();
        return Best(usable.Where(r => r.MediaType == wantedKind))
               // The parser can misread a kind (a dated talk show, a movie with a number); accept
               // the other kind only on an exact title, never a loose cross-kind hit.
               ?? Best(usable.Where(r => r.MediaType != wantedKind && TitleKey.Normalize(r.DisplayTitle) == title));
    }

    /// <summary>The parsed title, then without a scene country tag (MasterChef.US → MasterChef).</summary>
    internal static IEnumerable<string> SearchQueries(string title)
    {
        var trimmed = title.Trim();
        yield return trimmed;
        var words = trimmed.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length > 1 && words[^1].ToUpperInvariant() is "US" or "UK" or "AU" or "NZ" or "CA" or "IE")
            yield return string.Join(' ', words[..^1]);
    }

    /// <summary>Where the release's movie or episode already is: Plex, disk, both, or unknown.</summary>
    public static string LibraryStatus(LibraryIndexSnapshot index, ReleaseInfo info,bool compare=false)
    {
        if (index.RefreshedAtUtc == DateTime.MinValue) return "Library not indexed yet (refresh it from Collection gaps).";
        var title = info.Title ?? info.Parsed.Title;
        var year = info.IsTv ? null : info.Year ?? info.Parsed.Year;
        bool Matches(LibraryIndexEntry e)
        {
            if (info.TmdbId is { } id && !info.IsTv && e.Guids.Contains($"tmdb://{id}", StringComparer.OrdinalIgnoreCase)) return true;
            if (TitleKey.Normalize(e.Identity.Title) != TitleKey.Normalize(title) && TitleKey.Normalize(e.Identity.Title) != TitleKey.Normalize(info.Parsed.Title)) return false;
            if (info.IsTv)
                return e.Identity.Kind == "episode" && (info.Parsed.Season == null || e.Identity.Season == info.Parsed.Season)
                       && (info.Parsed.Episode == null || e.Identity.Episode == info.Parsed.Episode);
            return e.Identity.Kind == "movie" && (year == null || e.Identity.Year == null || e.Identity.Year == year);
        }
        var matches = index.Entries.Where(Matches).ToArray();
        var what = info.IsTv ? info.Parsed.Episode != null ? "This episode" : info.Parsed.Season != null ? "This season" : "This show" : "This movie";
        if (matches.Length == 0)
            return index.Complete || index.PlexComplete ? $"{what} is not in your library." : $"{what} was not found in the part of your library that was read.";
        var plex = matches.Any(e => e.PlexRatingKey != null);
        var disk = matches.Any(e => e.VerifiedOnDisk);
        var best = (QualityProfile)matches.Max(e => (int)e.Identity.Quality);
        var where = plex && disk ? "in Plex and on disk" : plex ? "in Plex" : "on disk";
        var suffix=compare && best!=QualityProfile.Any && info.Parsed.Quality!=QualityProfile.Any &&
            (!info.IsTv || info.Parsed.Episode!=null) ? (best>info.Parsed.Quality ? " A higher-resolution copy is indexed." :
            best<info.Parsed.Quality ? " This release has higher resolution." : " Same resolution.") : "";
        return $"{what} is already {where}{(best == QualityProfile.Any ? "" : $" ({QualityLabel(best)})")}."+suffix;
    }

    public static string QualityLabel(QualityProfile quality) => quality switch
    {
        QualityProfile.Q2160p => "2160p",
        QualityProfile.Q1080p => "1080p",
        QualityProfile.Q720p => "720p",
        QualityProfile.SD => "SD",
        _ => "unknown quality"
    };

    private static double? Rating(double value) => value > 0 ? Math.Round(value, 1) : null;
    private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
