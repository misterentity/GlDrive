using System.Diagnostics;
using System.Windows;
using System.Windows.Media.Imaging;
using GlDrive.Config;
using GlDrive.Downloads;
using GlDrive.Library;
using Serilog;

namespace GlDrive.UI;

/// <summary>What a release from IRC is: TMDB movie/show (and episode) details, the scene
/// name broken down, and whether it is already in Plex or on disk.</summary>
public partial class ReleaseInfoWindow : Window
{
    private readonly string _release;
    private readonly CancellationTokenSource _cts = new();
    private ReleaseInfo? _info;
    private readonly Func<LibraryIndexSnapshot> _library;
    private bool _busy;
    private TmdbSearchResult[] _matches = [];

    public ReleaseInfoWindow(string release, AppConfig config, Func<LibraryIndexSnapshot> library)
    {
        _release = release;
        _library = library;
        InitializeComponent();
        Title = $"Release info — {release}";
        ReleaseText.Text = ">> " + release;
        Closed += (_, _) => _cts.Cancel();
        Query.Text = SceneNameParser.Parse(release).Title;
        Loaded += async (_, _) => await LoadAsync();
    }

    private async void Search_Click(object sender, RoutedEventArgs e) => await LoadAsync();
    private async void Query_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == System.Windows.Input.Key.Return) { e.Handled=true; await LoadAsync(); }
    }
    private async void Match_Changed(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (!_busy && Matches.SelectedIndex is int i && i >= 0 && i < _matches.Length) await LoadAsync(_matches[i]);
    }
    private void PosterFailed(object sender, ExceptionRoutedEventArgs e) => NoPoster.Visibility = Visibility.Visible;

    private async Task LoadAsync(TmdbSearchResult? choice = null)
    {
        if (_busy) return;
        if (string.IsNullOrWhiteSpace(Query.Text)) { StatusText.Text="Enter a movie or series title."; return; }
        _busy=true;
        CastText.Visibility=Trailer.Visibility=Visibility.Collapsed;
        Trailer.Tag=null;
        SearchButton.IsEnabled=Matches.IsEnabled=Query.IsEnabled=TmdbButton.IsEnabled=ImdbButton.IsEnabled=false;
        if (choice == null) { Matches.Visibility=Visibility.Collapsed; Matches.ItemsSource=null; _matches=[]; }
        PosterImage.Source=null;
        NoPoster.Visibility=Visibility.Visible;
        EpisodeText.Visibility=Visibility.Collapsed;
        StatusText.Text = "Looking up on TMDB…";
        try
        {
            var tmdb = MetadataClients.Tmdb;
            _info = choice != null
                ? await ReleaseInfoLookup.DetailsAsync(_release,SceneNameParser.Parse(_release) with { Title=choice.DisplayTitle },choice,tmdb,_cts.Token)
                : await ReleaseInfoLookup.LookupAsync(_release,tmdb,_cts.Token,Query.Text,(options,best) =>
                {
                    _matches=options;
                    Matches.ItemsSource=options.Select(r=>$"{r.DisplayTitle}  ·  {(r.MediaType=="tv"?"TV":"Movie")}  {r.YearParsed}").ToArray();
                    Matches.SelectedIndex=Array.IndexOf(options,best);
                    Matches.Visibility=Visibility.Visible;
                });
        }
        catch (OperationCanceledException) { return; }
        catch (Exception ex)
        {
            Log.Warning(ex, "Release info lookup failed for {Release}", _release);
            _info = new ReleaseInfo(_release, SceneNameParser.Parse(_release), false, "error");
        }
        finally
        {
            _busy=false;
            SearchButton.IsEnabled=Matches.IsEnabled=Query.IsEnabled=TmdbButton.IsEnabled=ImdbButton.IsEnabled=true;
        }
        if (_cts.IsCancellationRequested) return;
        Render(_info, _library);
        var current=_info;
        if(current.TmdbId is not int id) return;
        try
        {
            var data=System.Text.Json.JsonSerializer.SerializeToElement(
                await MetadataClients.Tmdb.PhoneDetails(id,current.IsTv?"tv":"movie",_cts.Token));
            if(_cts.IsCancellationRequested || !ReferenceEquals(_info,current)) return;
            var names=data.GetProperty("cast").EnumerateArray().Select(row=>row.GetProperty("name").GetString()).Where(n=>!string.IsNullOrWhiteSpace(n)).ToArray();
            CastText.Text="Cast · "+string.Join(", ",names);
            CastText.Visibility=names.Length>0?Visibility.Visible:Visibility.Collapsed;
            if(data.GetProperty("trailer").GetString() is {Length:11} key)
            {
                Trailer.Tag="https://www.youtube.com/watch?v="+Uri.EscapeDataString(key);
                Trailer.Visibility=Visibility.Visible;
            }
        }
        catch(Exception) { /* Optional credits must not block the release details. */ }
    }

    private void Render(ReleaseInfo info, Func<LibraryIndexSnapshot> library)
    {
        var p = info.Parsed;
        StatusText.Text = info.Status switch
        {
            "found" => _matches.Length > 1 ? "From TMDB. Choose another match above if needed." : "From TMDB.",
            "no-key" => "No TMDB API key — add one in Settings to look releases up.",
            "not-found" => "TMDB has no movie or TV match for this name.",
            _ => "The TMDB lookup failed. Try again later."
        };

        TitleText.Text = info.Title != null
            ? info.Year is { } y && !info.IsTv ? $"{info.Title} ({y})" : info.Title
            : Query.Text;

        var meta = new List<string> { info.IsTv ? "TV" : "Movie" };
        if (info.IsTv && info.Year is { } first) meta.Add($"since {first}");
        if (info.Genres != null) meta.Add(info.Genres);
        if (info.RuntimeMinutes is { } runtime) meta.Add($"{runtime / 60}h {runtime % 60:00}m");
        if (info.Rating is { } rating) meta.Add($"★ {rating:0.0}/10");
        if (info.ShowStatus != null) meta.Add(info.ShowStatus);
        MetaText.Text = string.Join("  ·  ", meta);

        if (info.IsTv && p.Season is { } season)
        {
            var label = p.Episode is { } ep ? $"S{season:00}E{ep:00}" : $"Season {season}";
            var episode = info.EpisodeTitle != null ? $"{label} — {info.EpisodeTitle}" : label;
            if (info.EpisodeAirDate != null) episode += $"  (aired {info.EpisodeAirDate})";
            EpisodeText.Text = episode;
            EpisodeText.Visibility = Visibility.Visible;
        }
        OverviewText.Text = info.EpisodeOverview ?? info.Overview ?? "";

        var release = new List<string>();
        if (p.Quality != QualityProfile.Any) release.Add(ReleaseInfoLookup.QualityLabel(p.Quality));
        if (p.Source != null) release.Add(p.Source);
        if (p.IsSeasonPack) release.Add("season pack");
        if (p.Group != null) release.Add($"group {p.Group}");
        ReleaseDetailText.Text = release.Count > 0 ? string.Join("  ·  ", release) : "Nothing recognised in the name.";

        try { LibraryText.Text = ReleaseInfoLookup.LibraryStatus(library(), info,true); }
        catch { LibraryText.Text = "Library unavailable."; }

        TmdbButton.Visibility = ImdbButton.Visibility = Visibility.Visible;
        TmdbButton.Content = info.TmdbUrl == null ? "Search TMDB" : "TMDB";
        ImdbButton.Content = info.ImdbUrl == null ? "Search IMDb" : "IMDb";

        if (info.PosterUrl != null && Uri.TryCreate(info.PosterUrl, UriKind.Absolute, out var poster) && poster.Scheme == Uri.UriSchemeHttps && poster.Host=="image.tmdb.org")
        {
            try
            {
                var image = new BitmapImage();
                image.BeginInit();
                image.UriSource = poster;
                image.CacheOption = BitmapCacheOption.OnLoad;
                image.EndInit();
                NoPoster.Visibility=Visibility.Collapsed;
                PosterImage.Source = image;
            }
            catch (Exception ex) { Log.Debug(ex, "Poster load failed for {Release}", _release); }
        }
    }

    private static void Open(string? url)
    {
        if (url == null) return;
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
        catch (Exception ex) { Log.Warning(ex, "Could not open {Url}", url); }
    }

    private void Tmdb_Click(object sender, RoutedEventArgs e) => Open(_info?.TmdbUrl ?? ReleaseInfoLookup.SearchUrl(Query.Text,false));
    private void Trailer_Click(object sender,RoutedEventArgs e)=>Open(Trailer.Tag as string);
    private void Imdb_Click(object sender, RoutedEventArgs e) => Open(_info?.ImdbUrl ?? ReleaseInfoLookup.SearchUrl(_info?.Title ?? Query.Text,true));
    private void CopyName_Click(object sender, RoutedEventArgs e) => ClipboardHelper.TrySetText(_release);
    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}
