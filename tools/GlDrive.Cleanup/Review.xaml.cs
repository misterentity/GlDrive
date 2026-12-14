using System.ComponentModel;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using GlDrive.Services.Automation;
using GlDrive.UI;
using Microsoft.Win32;

namespace GlDrive.Cleanup;

internal static class Program
{
    [STAThread] public static int Main(string[] args)
    {
        var app = new Application();
#if DEBUG
        if (args.Length == 2 && args[0] == "--test")
            return Check.Run(args[1]);
#endif
        return app.Run(new Review());
    }
}

public partial class Review : Window
{
    internal sealed record Mode(string Key,string Label,string Hint);
    internal static readonly Mode[] Modes = [
        new("suggested","Suggested cleanup","Start with other editions, duplicates and samples. Age and size are clues only. Check the highlighted file below before selecting it."),
        new("versions","Other editions","Filename matches can differ in cut, audio, resolution and HDR. Check both paths and tick only the edition you want to remove."),
        new("duplicates","Possible duplicates","Size and matching samples identify candidates. The PC compares every byte before deleting and retains the matching copy."),
        new("samples","Sample clips","Check that the complete release exists. A sample name by itself may be misleading."),
        new("old","Old media","Modified at least 30 days ago. This date does not indicate when a file was watched."),
        new("largest","Largest media","Sort by size and review individual files. Some may be your only copy."),
        new("archives","Archives beside media","Verify playback first. A video in the same folder does not prove extraction succeeded."),
        new("empty","Empty subfolders","Only empty subfolders qualify. The selected root stays in place."),
        new("cache","Thumbnail caches","Windows and macOS can rebuild Thumbs.db and .DS_Store.")
    ];
    internal static string Human(long bytes) => bytes switch {
        >= 1L<<40 => $"{bytes / (double)(1L<<40):N2} TiB",
        >= 1L<<30 => $"{bytes / (double)(1L<<30):N2} GiB",
        >= 1L<<20 => $"{bytes / (double)(1L<<20):N1} MiB",
        _ => $"{bytes:N0} B"
    };
    internal sealed class Candidate(CleanupItem file,string kind):INotifyPropertyChanged
    {
        public CleanupItem File => file;
        public string Name => file.FolderName;
        public long Bytes => file.ArchiveSize;
        public string Size => EditionReviewWindow.FormatSize(Bytes);
        public DateTime? When => file.NewestUtc;
        public string Date => When?.ToLocalTime().ToString("yyyy-MM-dd") ?? "—";
        public string? Keep => file.KeepPath ?? file.ComparePath;
        public string Reason => file.ProtectedTitle ? "Protected" :
            file.KeepPath != null ? "Possible duplicate" :
            file.ComparePath != null ? "Other edition" :
            file.Reason ?? (kind switch { "archives" => $"{file.ArchiveCount} archive items", "empty" => "Empty folder", _ => "Thumbnail cache" });
        public bool Eligible => !file.ProtectedTitle && file.ArchiveCount is > 0 and <=1000 && file.Revision.Length==64;
        public bool Pick
        {
            get => _pick;
            set { _pick = value && Eligible; PropertyChanged?.Invoke(this,new(nameof(Pick))); }
        }
        private bool _pick;
        public event PropertyChangedEventHandler? PropertyChanged;
    }
    private readonly ApplicationAutomation _service = new(()=>throw new NotSupportedException());
    private readonly JsonSerializerOptions _web = new(JsonSerializerDefaults.Web);
    private readonly List<string> _locations = [];
    private static readonly int[] Days = [0,7,30,90,180,365];
    private static readonly long[] Sizes = [0,100L<<20,1L<<30,5L<<30,20L<<30];
    private bool _busy, _partial;
    private string? _scanned;
    private string _kind = "suggested";
    private List<Candidate> _all = [], _visible = [];
    private Mode Current => (Mode)Category.SelectedItem;
    private readonly CancellationTokenSource _lifetime = new();

    public Review() : this(null) {}
    internal Review(string? fixture)
    {
        InitializeComponent();
        if (fixture != null) _locations.Add(fixture);
        else ReadLocations();
        Root.ItemsSource = _locations;
        Root.SelectedIndex = _locations.Count>0 ? 0 : -1;
        Category.ItemsSource = Modes;
        Category.SelectedIndex = 0;
        Age.ItemsSource = Days.Select(n=>n==0?"Any age":$"{n}+ days old").ToArray();
        Minimum.ItemsSource = Sizes.Select(n=>n==0?"Any size":Human(n)+"+").ToArray();
        Age.SelectedIndex = Minimum.SelectedIndex = 0;
        Root.SelectionChanged += (_,_)=>Invalidate();
        Category.SelectionChanged += (_,_)=>Invalidate();
        Table.SelectionChanged += (_,_)=>ShowDetails();
        Search.TextChanged += (_,_)=>Filter();
        Age.SelectionChanged += (_,_)=>Filter();
        Minimum.SelectionChanged += (_,_)=>Filter();
        Closed += (_,_)=>_lifetime.Cancel();
        Invalidate();
        if (fixture == null && Root.SelectedItem != null) Loaded += async (_,_) => await Scan();
    }
    private void ReadLocations()
    {
        try
        {
            var config = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),"GlDrive","appsettings.json");
            using var doc = JsonDocument.Parse(System.IO.File.ReadAllBytes(config));
            void Add(JsonElement value)
            {
                if (value.ValueKind != JsonValueKind.String || value.GetString() is not { } path ||
                    !Path.IsPathFullyQualified(path) || path.StartsWith(@"\\") || !Directory.Exists(path)) return;
                path=Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
                if (path != Path.GetPathRoot(path) && !_locations.Contains(path,StringComparer.OrdinalIgnoreCase)) _locations.Add(path);
            }
            if (doc.RootElement.TryGetProperty("library",out var library))
                foreach (var key in new[]{"movieRoot","tvRoot","stagingRoot"})
                    if (library.TryGetProperty(key,out var folder)) Add(folder);
            if (doc.RootElement.TryGetProperty("downloads",out var downloads))
            {
                if (downloads.TryGetProperty("localPath",out var local)) Add(local);
                if (downloads.TryGetProperty("categoryPaths",out var categories) && categories.ValueKind==JsonValueKind.Object)
                    foreach (var category in categories.EnumerateObject()) Add(category.Value);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or ArgumentException) { }
    }
    private void BrowseClick(object sender,RoutedEventArgs args)
    {
        var dialog = new OpenFolderDialog { Title="Choose a folder to review" };
        if (dialog.ShowDialog(this)!=true) return;
        string path=Path.TrimEndingDirectorySeparator(Path.GetFullPath(dialog.FolderName));
        if (path==Path.GetPathRoot(path) || path.StartsWith(@"\\"))
        { MessageBox.Show(this,"Choose a local subfolder.","Choose folder");return; }
        if (!_locations.Contains(path)) { _locations.Add(path);Root.Items.Refresh(); }
        Root.SelectedItem = path;
    }
    private void Invalidate()
    {
        PickedOnly.IsChecked=false;
        _scanned=null; _all.Clear(); _partial=false;
        Age.SelectedIndex=Minimum.SelectedIndex=0;
        Search.Clear();
        Hint.Text=Current.Hint;
        Space.Text="";
        try
        {
            if (Root.SelectedItem is string path && Path.GetPathRoot(path) is { } drive)
                Space.Text=Human(new DriveInfo(drive).AvailableFreeSpace)+" free on "+drive;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) {}
        Filter();
    }
    private void Filter()
    {
        string query=Search.Text.Trim();
        var age=Days[Math.Max(0,Age.SelectedIndex)];
        var size=Sizes[Math.Max(0,Minimum.SelectedIndex)];
        var cutoff=DateTime.UtcNow.AddDays(-age);
        _visible=PickedOnly.IsChecked==true ? Chosen : _all.Where(r=>(age==0 || r.When<=cutoff) && r.Bytes>=size &&
            (r.File.FolderPath.Contains(query,StringComparison.OrdinalIgnoreCase) ||
             r.File.Details.Contains(query,StringComparison.OrdinalIgnoreCase))).ToList();
        Table.ItemsSource=_visible;
        Table.SelectedIndex=_visible.Count>0 ? 0 : -1;
        ShowDetails();
        SummaryUpdate();
    }
    private void ShowDetails()
    {
        var c=Table.SelectedItem as Candidate;
        DetailTitle.Text=c==null ? "Review" : c.File.ProtectedTitle ? "Protected · excluded" :
            c.File.Reason ?? c.Reason;
        Detail.Text=c==null ? "Select a row to see the path. Use its checkbox to include it in your review." : c.File.FolderPath;
        Other.Text=c?.Keep is { } keep ? "Keep   "+keep+"   ·   "+EditionReviewWindow.FormatSize(c.File.CompareSize ?? c.Bytes) :
            c?.File.ArchiveCount>1 ? $"{c.File.ArchiveCount} paths will be listed for confirmation." : "";
        Other.Visibility=Other.Text.Length>0 ? Visibility.Visible : Visibility.Collapsed;
        Detail.ToolTip=Detail.Text; Other.ToolTip=Other.Text;
    }
    private List<Candidate> Chosen => _all.Where(x=>x.Pick && x.Eligible).ToList();
    private bool Folders => _kind is "archives" or "empty" or "cache";
    private void Busy(bool value)
    {
        _busy=value;
        Inputs.IsEnabled=Filters.IsEnabled=Table.IsEnabled=!value;
        SummaryUpdate();
    }
    internal void SummaryUpdate()
    {
        var picked=Chosen;
        int count=picked.Sum(x=>x.File.ArchiveCount);
        bool conflict=picked.Any(x=>x.Keep!=null && picked.Any(y=>string.Equals(x.Keep,y.File.FolderPath,StringComparison.OrdinalIgnoreCase)));
        int limit=Folders?1000:100;
        ScanButton.IsEnabled=!_busy && Root.SelectedItem!=null;
        ReviewButton.IsEnabled=!_busy && count>0 && count<=limit && _scanned!=null && (!Folders || !conflict);
        ReviewButton.Content=conflict ? "Compare checked" : "Review selection";
        BestVersions.Visibility=Folders || _kind is "duplicates" or "samples" ? Visibility.Collapsed : Visibility.Visible;
        BestVersions.IsEnabled=!_busy && _scanned!=null && count==0 && !Folders && EditionReviewWindow.CanCompare(_visible.Select(c=>c.File));
        int hidden=picked.Count-_visible.Count(c=>c.Pick);
        AddShown.IsEnabled=!_busy && count<limit && _visible.Any(c=>c.Eligible && !c.Pick);
        PickedOnly.IsEnabled=!_busy && (count>0 || PickedOnly.IsChecked==true);
        SelectCopies.IsEnabled=!_busy && count<limit && _visible.Any(c=>c.Eligible && !c.Pick && c.File.KeepPath!=null);
        Clear.IsEnabled=!_busy && picked.Count>0;
        Blank.Text=_visible.Count>0 ? "" : _busy ? "Scanning…" : _scanned==null ? "Choose a folder and category, then select Scan." :
            _all.Count>0 ? "No matches. Clear the filters or search." : "No matches. Try Other editions, Largest media or another location.";
        Summary.Text=conflict ? "Both editions checked. Use Compare checked to choose." :
            count>limit ? $"Select at most {limit} items per review." :
            (_partial?"Partial scan · ":"")+$"{_visible.Count} shown · {count} selected · {EditionReviewWindow.FormatSize(picked.Sum(c=>c.Bytes))}"+(hidden>0 ? $" · {hidden} hidden" : "");
    }
    private async void ScanClick(object sender,RoutedEventArgs args) => await Scan();
    internal async Task Scan()
    {
        if (_busy || Root.SelectedItem is not string root) return;
        PickedOnly.IsChecked=false;
        _scanned=null;
        _kind=Current.Key;
        _all.Clear();
        Filter();Busy(true);
        try
        {
            int offset=0;_partial=false;
            do
            {
                var args=JsonSerializer.SerializeToElement(new {root,kind=_kind,offset,limit=250});
                var result=JsonSerializer.SerializeToElement(await _service.ExecuteAsync("cleanup.scan",args,_lifetime.Token),_web);
                var rows=result.GetProperty("folders").Deserialize<CleanupItem[]>(_web) ?? [];
                _partial|=result.GetProperty("partial").GetBoolean();
                _all.AddRange(rows.Select(x=>new Candidate(x,_kind)));
                offset+=rows.Length;
                if (offset>=result.GetProperty("total").GetInt32() || rows.Length==0) break;
                if (offset>=1000) { _partial=true;break; }
            } while(true);
            _all=_all.DistinctBy(x=>x.File.FolderPath,StringComparer.OrdinalIgnoreCase).ToList();
            _scanned=root;
            Filter();
        }
        catch (Exception e)
        {
            _all.Clear();Filter();
            if (IsVisible) MessageBox.Show(this,e.Message,"Unable to scan");
            else throw;
        }
        finally { Busy(false); }
    }
    private void ClearClick(object sender,RoutedEventArgs args)
    {
        foreach(var r in _all) r.Pick=false;
        PickedOnly.IsChecked=false; Filter();
    }
    private void PickedOnlyClick(object sender,RoutedEventArgs args) => Filter();
    private void AddShownClick(object sender,RoutedEventArgs args) => AddBatch(false);
    private void AddBatch(bool copiesOnly)
    {
        var chosen=Chosen;
        int left=(Folders?1000:100)-chosen.Sum(x=>x.File.ArchiveCount);
        var candidates=_visible.Where(c=>c.Eligible && !c.Pick && (!copiesOnly || c.File.KeepPath!=null)).ToList();
        var paths=candidates.Select(c=>c.File.FolderPath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        int skipped=0;
        foreach (var row in candidates)
        {
            if (row.File.ArchiveCount>left || (row.Keep!=null && paths.Contains(row.Keep)) ||
                chosen.Any(x=>string.Equals(x.Keep,row.File.FolderPath,StringComparison.OrdinalIgnoreCase) ||
                              string.Equals(row.Keep,x.File.FolderPath,StringComparison.OrdinalIgnoreCase))) { skipped++; continue; }
            row.Pick=true; chosen.Add(row); left-=row.File.ArchiveCount;
        }
        SummaryUpdate();
        if (skipped>0) Summary.Text+=$" · {skipped} skipped (editions or limit)";
    }
    private void CopiesClick(object sender,RoutedEventArgs args)
    {
        AddBatch(true);
    }
    private void CheckClick(object sender,RoutedEventArgs args)
    {
        if (sender is CheckBox { DataContext:Candidate c } box)
        {
            c.Pick=box.IsChecked==true;
            Table.SelectedItem=c;
        }
        SummaryUpdate();
    }
    private void StorageClick(object sender,RoutedEventArgs args)
    {
        if(!_busy) new StorageCareWindow(Root.SelectedItem as string ?? ""){Owner=this}.ShowDialog();
    }
    private async void ReviewClick(object sender,RoutedEventArgs args)
    {
        bool quarantine=false;
        bool best=sender==BestVersions;
        if (_busy || !(best?BestVersions.IsEnabled:ReviewButton.IsEnabled) || _scanned is not string root || Current.Key!=_kind) return;
        var chosen=Chosen;
        if (!Folders)
        {
            var scope=(best?_visible:chosen).Select(x=>x.File);
            var approved=EditionReviewWindow.Review(this,scope,best,out quarantine);
            if (approved==null) return;
            var allowed=approved.ToHashSet();
            chosen=_all.Where(c=>allowed.Contains(c.File)).ToList();
            if (chosen.Count!=approved.Length || chosen.Count==0 || _scanned!=root || Current.Key!=_kind) return;
        }
        var files=chosen.SelectMany(x=>x.File.ArchiveFiles).ToArray();
        var revisions=chosen.Select(x=>x.File.Revision).ToArray();
        if (Folders)
        {
            var plan=string.Join("\r\n\r\n",chosen.Select(row=>string.Join("\r\n",row.File.ArchiveFiles.Select(file=>"DELETE   "+file))+
                (row.Keep==null?"":"\r\nKEEP       "+row.Keep)));
            var confirm=new Window { Owner=this,Title="Review permanent deletion",Width=760,Height=510,
                WindowStartupLocation=WindowStartupLocation.CenterOwner,Background=Brushes.White };
            var panel=new DockPanel { Margin=new Thickness(20) };
            var caption=new TextBlock { Text=$"Permanently delete {files.Length} items · {EditionReviewWindow.FormatSize(chosen.Sum(x=>x.Bytes))}?\nThis cannot be undone. Only possible duplicates are verified byte for byte.",
                FontSize=16,TextWrapping=TextWrapping.Wrap,Margin=new Thickness(0,0,0,15) };
            DockPanel.SetDock(caption,Dock.Top); panel.Children.Add(caption);
            var buttons=new StackPanel { Orientation=Orientation.Horizontal,HorizontalAlignment=HorizontalAlignment.Right,Margin=new Thickness(0,15,0,0) };
            DockPanel.SetDock(buttons,Dock.Bottom);panel.Children.Add(buttons);
            var cancel=new Button { Content="Cancel",IsCancel=true,IsDefault=true,Padding=new Thickness(16,8,16,8) };
            var remove=new Button { Content="Permanently delete",Margin=new Thickness(12,0,0,0),Background=Brushes.Firebrick,Foreground=Brushes.White,Padding=new Thickness(15,8,15,8) };
            remove.Click+=(_,_)=>confirm.DialogResult=true;
            buttons.Children.Add(cancel);buttons.Children.Add(remove);
            panel.Children.Add(new TextBox { Text=plan,TextWrapping=TextWrapping.Wrap,IsReadOnly=true,VerticalScrollBarVisibility=ScrollBarVisibility.Auto,Padding=new Thickness(10) });
            confirm.Content=panel;
            if (confirm.ShowDialog()!=true) return;
        }
        Busy(true);Summary.Text="Checking files before removal…";
        string message;
        try
        {
            if(quarantine)
            {
                await EditionReviewWindow.QuarantineBatch(root,_kind,files,revisions,_lifetime.Token);
                message="Quarantined. No space freed. Open Storage & recovery to restore.";
            }
            else
            {
            var request=JsonSerializer.SerializeToElement(new {root,kind=_kind,files,revisions});
            var result=JsonSerializer.SerializeToElement(await _service.ExecuteAsync("cleanup.delete",request,_lifetime.Token),_web);
            message=$"Deleted {result.GetProperty("deleted").GetArrayLength()} items · {EditionReviewWindow.FormatSize(chosen.Sum(x=>x.Bytes))}.";
            }
        }
        catch(Exception e) { message=e.Message+" Review the rescan before retrying."; }
        finally { Busy(false); }
        if (_lifetime.IsCancellationRequested) return;
        Invalidate();await Scan();Summary.Text=message;
    }
}
