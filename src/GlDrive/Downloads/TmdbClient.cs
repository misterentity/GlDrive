using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Serialization;
using Serilog;

namespace GlDrive.Downloads;

public partial class TmdbClient : IDisposable
{
    private readonly HttpClient _http;
    private readonly Func<string> _apiKeySource;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private static readonly Dictionary<int, string> GenreNames = new()
    {
        [28] = "Action", [12] = "Adventure", [16] = "Animation",
        [35] = "Comedy", [80] = "Crime", [99] = "Documentary",
        [18] = "Drama", [10751] = "Family", [14] = "Fantasy",
        [36] = "History", [27] = "Horror", [10402] = "Music",
        [9648] = "Mystery", [10749] = "Romance", [878] = "Sci-Fi",
        [10770] = "TV Movie", [53] = "Thriller", [10752] = "War",
        [37] = "Western"
    };

    private static readonly Dictionary<int, string> TvGenreNames = new()
    {
        [10759] = "Action & Adventure", [16] = "Animation", [35] = "Comedy",
        [80] = "Crime", [99] = "Documentary", [18] = "Drama",
        [10751] = "Family", [10762] = "Kids", [9648] = "Mystery",
        [10763] = "News", [10764] = "Reality", [10765] = "Sci-Fi & Fantasy",
        [10766] = "Soap", [10767] = "Talk", [10768] = "War & Politics",
        [37] = "Western"
    };

    public TmdbClient(string apiKey) : this(() => apiKey, null) { }

    internal TmdbClient(string apiKey, HttpMessageHandler? handler) : this(() => apiKey, handler) { }

    /// <summary>Reads the key on every request, so one long-lived client follows Settings changes.</summary>
    internal TmdbClient(Func<string> apiKey, HttpMessageHandler? handler = null)
    {
        _apiKeySource = apiKey;
        _http = new HttpClient(handler ?? new HttpClientHandler { AllowAutoRedirect = false });
        _http.BaseAddress = new Uri("https://api.themoviedb.org/");
        _http.Timeout = TimeSpan.FromSeconds(15);
        _http.DefaultRequestHeaders.Add("User-Agent", "GlDrive/1.0");
    }

    private string ApiKey => _apiKeySource() ?? "";
    public bool HasApiKey => !string.IsNullOrEmpty(ApiKey);
    internal TimeSpan CalendarRequestTimeout { get; set; } = TimeSpan.FromSeconds(15);

    public async Task<MovieReleaseDates> GetReleaseDates(int tmdbId, string region = "US", CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        region = NormalizeRegion(region);
        if (!HasApiKey || tmdbId <= 0) return new(Region: region, Status: "unavailable", CheckedAtUtc: DateTimeOffset.UtcNow);
        try
        {
            var json = await ReadCalendarJson($"3/movie/{tmdbId}/release_dates?api_key={Uri.EscapeDataString(ApiKey)}", ct).ConfigureAwait(false);
            return MovieReleaseDates.ParseTmdb(json, region, DateTimeOffset.UtcNow);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch { Log.Warning("TMDB release dates lookup failed; saved dates are retained"); return new(Region: region, Status: "unavailable", CheckedAtUtc: DateTimeOffset.UtcNow); }
    }

    public async Task<int?> FindMovieByImdbId(string? imdbId, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (!HasApiKey || imdbId is not { Length: >= 3 and <= 20 } || !imdbId.StartsWith("tt", StringComparison.Ordinal) ||
            !imdbId[2..].All(char.IsAsciiDigit)) return null;
        try
        {
            var json = await ReadCalendarJson($"3/find/{imdbId}?external_source=imdb_id&api_key={Uri.EscapeDataString(ApiKey)}", ct).ConfigureAwait(false);
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Object ||
                !document.RootElement.TryGetProperty("movie_results", out var results) || results.ValueKind != JsonValueKind.Array) return null;
            var ids = new HashSet<int>();
            foreach (var result in results.EnumerateArray())
                if (result.ValueKind == JsonValueKind.Object && result.TryGetProperty("id", out var id) &&
                    id.ValueKind == JsonValueKind.Number && id.TryGetInt32(out var value) && value > 0) ids.Add(value);
            return ids.Count == 1 ? ids.Single() : null;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch { Log.Warning("TMDB movie identity unavailable; availability remains unknown"); return null; }
    }

    internal static string NormalizeRegion(string? region) => region is { Length: 2 } && region.All(char.IsAsciiLetter)
        ? region.ToUpperInvariant() : "US";

    private async Task<string> ReadCalendarJson(string path, CancellationToken ct, TimeSpan? requestTimeout = null)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(requestTimeout ?? CalendarRequestTimeout);
        ct = deadline.Token;
        using var response = await _http.GetAsync(path, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        const int maximumBytes = 2 * 1024 * 1024;
        if (response.Content.Headers.ContentLength is > maximumBytes) throw new System.IO.InvalidDataException("Calendar response too large");
        await using var input = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var output = new System.IO.MemoryStream();
        var buffer = new byte[8192];
        int read;
        while ((read = await input.ReadAsync(buffer, ct).ConfigureAwait(false)) != 0)
        {
            if (output.Length + read > maximumBytes) throw new System.IO.InvalidDataException("Calendar response too large");
            output.Write(buffer, 0, read);
        }
        return System.Text.Encoding.UTF8.GetString(output.GetBuffer(), 0, (int)output.Length);
    }

    public async Task<TmdbMovie[]> GetUpcomingReleases(DateOnly from, DateOnly to, CancellationToken ct = default)
    {
        if (!HasApiKey) return [];
        try
        {
            var baseUrl = $"3/discover/movie?api_key={ApiKey}" +
                          $"&with_release_type=2|3|4" +
                          $"&release_date.gte={from:yyyy-MM-dd}" +
                          $"&release_date.lte={to:yyyy-MM-dd}" +
                          "&sort_by=popularity.desc&region=US";
            var movies = new List<TmdbMovie>();
            for (var page = 1; page <= 2; page++)
            {
                var response = await _http.GetStringAsync($"{baseUrl}&page={page}", ct);
                var result = JsonSerializer.Deserialize<TmdbDiscoverResponse>(response, JsonOptions);
                if (result?.Results != null) movies.AddRange(result.Results);
                if (result == null || result.TotalResults <= page * 20) break;
            }
            foreach (var movie in movies) movie.GenreText = ResolveGenres(movie.GenreIds);
            return movies.ToArray();
        }
        catch (Exception ex) { Log.Warning(ex, "TMDb discover failed"); return []; }
    }

    public async Task<TmdbMovie[]> GetTrendingMovies(CancellationToken ct = default)
    {
        if (!HasApiKey) return [];
        try
        {
            var movies = new List<TmdbMovie>();
            for (var page = 1; page <= 2; page++)
            {
                var url = $"3/trending/movie/week?api_key={ApiKey}&page={page}";
                var response = await _http.GetStringAsync(url, ct);
                var result = JsonSerializer.Deserialize<TmdbDiscoverResponse>(response, JsonOptions);
                if (result?.Results != null) movies.AddRange(result.Results);
                if (result == null || result.TotalResults <= page * 20) break;
            }
            foreach (var movie in movies) movie.GenreText = ResolveGenres(movie.GenreIds);
            return movies.ToArray();
        }
        catch (Exception ex) { Log.Warning(ex, "TMDb trending movies failed"); return []; }
    }

    public async Task<TmdbTvShow[]> GetTrendingTvShows(CancellationToken ct = default)
    {
        if (!HasApiKey) return [];
        try
        {
            var shows = new List<TmdbTvShow>();
            for (var page = 1; page <= 2; page++)
            {
                var url = $"3/trending/tv/week?api_key={ApiKey}&page={page}";
                var response = await _http.GetStringAsync(url, ct);
                var result = JsonSerializer.Deserialize<TmdbTvResponse>(response, JsonOptions);
                if (result?.Results != null) shows.AddRange(result.Results);
                if (result == null || result.TotalResults <= page * 20) break;
            }
            foreach (var show in shows) show.GenreText = ResolveTvGenres(show.GenreIds);
            return shows.ToArray();
        }
        catch (Exception ex) { Log.Warning(ex, "TMDb trending TV failed"); return []; }
    }

    public async Task<TmdbMovieDetail?> GetMovieDetail(int tmdbId, CancellationToken ct = default)
    {
        if (!HasApiKey) return null;
        try
        {
            var url = $"3/movie/{tmdbId}?api_key={ApiKey}";
            var response = await _http.GetStringAsync(url, ct);
            return JsonSerializer.Deserialize<TmdbMovieDetail>(response, JsonOptions);
        }
        catch (Exception ex) { Log.Warning(ex, "TMDb movie detail failed for id: {Id}", tmdbId); return null; }
    }

    private static string ResolveGenres(int[]? ids)
    {
        if (ids == null || ids.Length == 0) return "";
        return string.Join(", ", ids.Select(id => GenreNames.GetValueOrDefault(id, "Unknown")).Take(3));
    }

    private static string ResolveTvGenres(int[]? ids)
    {
        if (ids == null || ids.Length == 0) return "";
        return string.Join(", ", ids.Select(id => TvGenreNames.GetValueOrDefault(id, GenreNames.GetValueOrDefault(id, "Unknown"))).Take(3));
    }


    private static object[] PhoneTitles(IEnumerable<JsonElement> rows, string kind)
    {
        var output = new List<object>();
        foreach (var row in rows.Take(100))
        {
            if (row.ValueKind != JsonValueKind.Object || !row.TryGetProperty("id",out var key) ||
                key.ValueKind != JsonValueKind.Number || !key.TryGetInt32(out var id) || id < 1) continue;
            string Text(string field) => row.TryGetProperty(field,out var value) && value.ValueKind == JsonValueKind.String ? value.GetString()! : "";
            var title = Text(kind == "tv" ? "name" : "title");
            if (string.IsNullOrWhiteSpace(title)) continue;
            var date = Text(kind == "tv" ? "first_air_date" : "release_date");
            var poster = Text("poster_path");
            output.Add(new {
                type = kind == "tv" ? "TvShow" : "Movie", tmdbId = id, title, releaseDate = date,
                year = date.Length >= 4 && int.TryParse(date[..4],out int year) ? (int?)year : null,
                plot = Text("overview"), posterUrl = poster.StartsWith('/') ? "https://image.tmdb.org/t/p/w342"+poster : null
            });
        }
        return output.ToArray();
    }

    internal async Task<object> PhoneTrending(CancellationToken ct)
    {
        if (!HasApiKey) return new { configured = false };
        using var response = await _http.GetAsync($"3/trending/all/week?api_key={ApiKey}",ct);
        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        var entries = doc.RootElement.GetProperty("results").EnumerateArray().ToArray();
        object[] Media(string kind) => PhoneTitles(entries.Where(x =>
            x.TryGetProperty("media_type",out var type) && type.GetString()==kind),kind);
        return new { configured = true, movies = Media("movie"), shows = Media("tv") };
    }

    internal async Task<object> PhoneCollection(int id, CancellationToken ct)
    {
        if (!HasApiKey || id < 1) throw new ArgumentException();
        using var response = await _http.GetAsync($"3/collection/{id}?api_key={ApiKey}", ct);
        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        return new { items = PhoneTitles(doc.RootElement.GetProperty("parts").EnumerateArray(),"movie") };
    }

    internal async Task<object> PhoneDetails(int id, string kind, CancellationToken ct)
    {
        if (!HasApiKey || id <= 0 || kind is not ("movie" or "tv")) throw new ArgumentException();
        using var response = await _http.GetAsync($"3/{kind}/{id}?api_key={ApiKey}&append_to_response=credits,videos,recommendations,external_ids", ct);
        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        IEnumerable<JsonElement> Rows(string name, string field) =>
            doc.RootElement.TryGetProperty(name, out var container) && container.ValueKind == JsonValueKind.Object &&
            container.TryGetProperty(field, out var rows) && rows.ValueKind == JsonValueKind.Array ? rows.EnumerateArray() : [];
        static string Text(JsonElement row, string key) =>
            row.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString()! : "";
        var detail = doc.RootElement;
        var imdb = Text(detail,"imdb_id");
        if (string.IsNullOrEmpty(imdb) && detail.TryGetProperty("external_ids",out var ids) && ids.ValueKind == JsonValueKind.Object)
            imdb = Text(ids,"imdb_id");
        return new {
            imdbId = ReleaseInfoLookup.ValidImdb(imdb),
            genres = detail.TryGetProperty("genres",out var genres) && genres.ValueKind == JsonValueKind.Array
                ? string.Join(", ", genres.EnumerateArray().Where(g=>g.ValueKind == JsonValueKind.Object).Take(8).Select(g=>Text(g,"name"))) : "",
            runtime = detail.TryGetProperty("runtime",out var duration) && duration.ValueKind == JsonValueKind.Number && duration.TryGetInt32(out var minutes) ? minutes : 0,
            status = Text(detail,"status"),
            collectionId = doc.RootElement.TryGetProperty("belongs_to_collection",out var group) && group.ValueKind == JsonValueKind.Object &&
                group.TryGetProperty("id",out var key) && key.ValueKind == JsonValueKind.Number && key.TryGetInt32(out var groupId) ? groupId : 0,
            recommendations = PhoneTitles(Rows("recommendations","results"),kind),
            cast = Rows("credits","cast").Take(10).Select(r => new { name = Text(r,"name"), role = Text(r,"character") }).ToArray(),
            trailer = Rows("videos","results").Where(r => Text(r,"site") == "YouTube" && Text(r,"type") == "Trailer")
                .Select(r => Text(r,"key")).FirstOrDefault(k => k.Length == 11 && k.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-')),
            plot = Text(doc.RootElement,"overview")
        };
    }

    public async Task<TmdbSearchResult[]> SearchMulti(string query, CancellationToken ct = default)
    {
        if (!HasApiKey || string.IsNullOrWhiteSpace(query)) return [];
        try
        {
            var url = $"3/search/multi?api_key={ApiKey}&query={Uri.EscapeDataString(query)}&page=1";
            var response = await _http.GetStringAsync(url, ct);
            var result = JsonSerializer.Deserialize<TmdbSearchMultiResponse>(response, JsonOptions);
            return result?.Results?.Where(r => r.MediaType is "movie" or "tv").ToArray() ?? [];
        }
        catch (Exception ex) { Log.Warning(ex, "TMDb search failed"); return []; }
    }

    public async Task<TmdbTvDetail?> GetTvDetail(int tvId, CancellationToken ct = default)
    {
        if (!HasApiKey) return null;
        try
        {
            var url = $"3/tv/{tvId}?api_key={ApiKey}&append_to_response=external_ids";
            var response = await _http.GetStringAsync(url, ct);
            return JsonSerializer.Deserialize<TmdbTvDetail>(response, JsonOptions);
        }
        catch (Exception ex) { Log.Warning(ex, "TMDb TV detail failed for id: {Id}", tvId); return null; }
    }

    public async Task<TmdbSeason?> GetTvSeason(int tvId, int seasonNumber, CancellationToken ct = default)
    {
        if (!HasApiKey) return null;
        try
        {
            var url = $"3/tv/{tvId}/season/{seasonNumber}?api_key={ApiKey}";
            var response = await _http.GetStringAsync(url, ct);
            return JsonSerializer.Deserialize<TmdbSeason>(response, JsonOptions);
        }
        catch (Exception ex) { Log.Warning(ex, "TMDb season failed for tv:{TvId} s:{Season}", tvId, seasonNumber); return null; }
    }

    public void Dispose() => _http.Dispose();
}

public class TmdbDiscoverResponse
{
    public TmdbMovie[]? Results { get; set; }
    [JsonPropertyName("total_results")]
    public int TotalResults { get; set; }
}

public class TmdbTvResponse
{
    public TmdbTvShow[]? Results { get; set; }
    [JsonPropertyName("total_results")]
    public int TotalResults { get; set; }
}

public class TmdbMovie
{
    public int Id { get; set; }
    public string Title { get; set; } = "";
    [JsonPropertyName("release_date")]
    public string? ReleaseDate { get; set; }
    [JsonPropertyName("poster_path")]
    public string? PosterPath { get; set; }
    public string? Overview { get; set; }
    [JsonPropertyName("vote_average")]
    public double VoteAverage { get; set; }
    [JsonPropertyName("genre_ids")]
    public int[]? GenreIds { get; set; }

    [JsonIgnore] public string GenreText { get; set; } = "";
    [JsonIgnore] public string? PosterUrl => PosterPath != null ? $"https://image.tmdb.org/t/p/w342{PosterPath}" : null;
    [JsonIgnore] public int? YearParsed => ReleaseDate is { Length: >= 4 } ? int.TryParse(ReleaseDate[..4], out var y) ? y : null : null;
}

public class TmdbTvShow
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    [JsonPropertyName("first_air_date")]
    public string? FirstAirDate { get; set; }
    [JsonPropertyName("poster_path")]
    public string? PosterPath { get; set; }
    public string? Overview { get; set; }
    [JsonPropertyName("vote_average")]
    public double VoteAverage { get; set; }
    [JsonPropertyName("genre_ids")]
    public int[]? GenreIds { get; set; }

    [JsonIgnore] public string GenreText { get; set; } = "";
    [JsonIgnore] public string? PosterUrl => PosterPath != null ? $"https://image.tmdb.org/t/p/w342{PosterPath}" : null;
    [JsonIgnore] public int? YearParsed => FirstAirDate is { Length: >= 4 } ? int.TryParse(FirstAirDate[..4], out var y) ? y : null : null;
}

public class TmdbMovieDetail
{
    public int Id { get; set; }
    public string Title { get; set; } = "";
    [JsonPropertyName("imdb_id")]
    public string? ImdbId { get; set; }
    [JsonPropertyName("release_date")]
    public string? ReleaseDate { get; set; }
    [JsonPropertyName("poster_path")]
    public string? PosterPath { get; set; }
    public string? Overview { get; set; }
    [JsonPropertyName("vote_average")]
    public double VoteAverage { get; set; }
    public TmdbGenre[]? Genres { get; set; }
    public int? Runtime { get; set; }
    // Provider optional fields may be absent, null or malformed without invalidating
    // the usable movie detail. Collection lookup validates its own required evidence.
    [JsonPropertyName("belongs_to_collection")]
    public JsonElement? BelongsToCollection { get; set; }
    [JsonIgnore] public int? CollectionId => TmdbCollectionParser.CollectionId(BelongsToCollection);

    [JsonIgnore] public string? PosterUrl => PosterPath != null ? $"https://image.tmdb.org/t/p/w185{PosterPath}" : null;
    [JsonIgnore] public string GenreText => Genres != null ? string.Join(", ", Genres.Select(g => g.Name)) : "";
}

public class TmdbGenre
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
}

public class TmdbSearchMultiResponse
{
    public TmdbSearchResult[]? Results { get; set; }
    [JsonPropertyName("total_results")]
    public int TotalResults { get; set; }
}

public class TmdbSearchResult
{
    public int Id { get; set; }
    public string Title { get; set; } = "";
    public string Name { get; set; } = "";
    [JsonPropertyName("media_type")]
    public string MediaType { get; set; } = "";
    [JsonPropertyName("release_date")]
    public string? ReleaseDate { get; set; }
    [JsonPropertyName("first_air_date")]
    public string? FirstAirDate { get; set; }
    [JsonPropertyName("poster_path")]
    public string? PosterPath { get; set; }
    public string? Overview { get; set; }
    [JsonPropertyName("vote_average")]
    public double VoteAverage { get; set; }
    [JsonPropertyName("genre_ids")]
    public int[]? GenreIds { get; set; }

    [JsonIgnore] public string DisplayTitle => !string.IsNullOrEmpty(Title) ? Title : Name;
    [JsonIgnore] public string? PosterUrl => PosterPath != null ? $"https://image.tmdb.org/t/p/w342{PosterPath}" : null;
    [JsonIgnore] public string? DateStr => ReleaseDate ?? FirstAirDate;
    [JsonIgnore] public int? YearParsed => DateStr is { Length: >= 4 } ? int.TryParse(DateStr[..4], out var y) ? y : null : null;
}

public class TmdbExternalIds
{
    [JsonPropertyName("imdb_id")]
    public string? ImdbId { get; set; }
}

public class TmdbTvDetail
{
    [JsonPropertyName("external_ids")]
    public TmdbExternalIds? ExternalIds { get; set; }
    public int Id { get; set; }
    public string Name { get; set; } = "";
    [JsonPropertyName("number_of_seasons")]
    public int NumberOfSeasons { get; set; }
    public TmdbSeasonSummary[]? Seasons { get; set; }
    [JsonPropertyName("poster_path")]
    public string? PosterPath { get; set; }
    public string? Overview { get; set; }
    [JsonPropertyName("vote_average")]
    public double VoteAverage { get; set; }
    [JsonPropertyName("first_air_date")]
    public string? FirstAirDate { get; set; }
    public string? Status { get; set; }
    public TmdbGenre[]? Genres { get; set; }
}

public class TmdbSeasonSummary
{
    public int Id { get; set; }
    [JsonPropertyName("season_number")]
    public int SeasonNumber { get; set; }
    public string Name { get; set; } = "";
    [JsonPropertyName("episode_count")]
    public int EpisodeCount { get; set; }
    [JsonPropertyName("air_date")]
    public string? AirDate { get; set; }
}

public class TmdbSeason
{
    public int Id { get; set; }
    [JsonPropertyName("season_number")]
    public int SeasonNumber { get; set; }
    public string Name { get; set; } = "";
    public TmdbEpisode[]? Episodes { get; set; }
}

public class TmdbEpisode
{
    public int Id { get; set; }
    [JsonPropertyName("episode_number")]
    public int EpisodeNumber { get; set; }
    public string Name { get; set; } = "";
    public string? Overview { get; set; }
    [JsonPropertyName("air_date")]
    public string? AirDate { get; set; }
    [JsonPropertyName("still_path")]
    public string? StillPath { get; set; }
    [JsonPropertyName("vote_average")]
    public double VoteAverage { get; set; }
    public int? Runtime { get; set; }

    [JsonIgnore] public string DisplayName => $"E{EpisodeNumber:D2} - {Name}";
    public string SearchQuery(string showName, int season) =>
        $"{showName} S{season:D2}E{EpisodeNumber:D2}";
}

