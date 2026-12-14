using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using GlDrive.Config;
using GlDrive.Services.Automation;
using GlDrive.Services.Remote;
using Microsoft.Win32;
using Serilog;
using GlDrive.Util;

namespace GlDrive.UI;

public partial class CleanupWindow : Window
{
    public ObservableCollection<CleanupItem> Items { get; } = new();

    private string Kind => Category.SelectedIndex switch
    {
        1 => "empty", 2 => "cache", 3 => "largest", 4 => "duplicates", 5 => "lower", 6 => "suggested", 7 => "old", 8 => "samples", 9 => "versions", _ => "archives"
    };
    private bool Reviewing => Kind == "lower";
    private bool Media => MediaCleanup.Supports(Kind);
    private int BatchLimit => Media ? 100 : 1000;
    private bool _partial;
    private string _reviewNote = "";
    private string _root = "";
    private bool _busy;

    public CleanupWindow() : this(readLocalState: true) { }

    internal CleanupWindow(bool readLocalState)
    {
        InitializeComponent();
        ResultsGrid.ItemsSource = Items;
        if (readLocalState)
        {
            try { ScanPath.ItemsSource = CompanionReport.Roots(ConfigManager.Load()); }
            catch (Exception ex) { Log.Warning(ex, "Cannot load cleanup locations"); }
            try { ProtectedNames.ItemsSource = CompanionReport.Protected(); }
            catch (Exception ex) { Log.Warning(ex,"Could not load protection list"); }
            LoadSaved();
        }
        InvalidateScan();
        ScanPath.AddHandler(System.Windows.Controls.Primitives.TextBoxBase.TextChangedEvent,
            new TextChangedEventHandler((_,_) => InvalidateScan()));
        ScanPath.SelectionChanged += (_,_) => InvalidateScan();
        Category.SelectionChanged += (_,_) => InvalidateScan();
        Search.TextChanged += (_,_) => Filter();
        Age.SelectionChanged += (_,_) => Filter();
        Minimum.SelectionChanged += (_,_) => Filter();
    }

    private void LoadSaved(string? selected = null)
    {
        try
        {
            selected ??= (SavedScans.SelectedItem as CleanupShortcut)?.Id;
            var items = CleanupShortcuts.Shared.List();
            SavedScans.ItemsSource = items;
            SavedScans.SelectedItem = items.FirstOrDefault(s=>s.Id==selected) ?? items.FirstOrDefault();
        }
        catch (Exception ex) { Log.Warning(ex,"Cannot load saved cleanup scans"); }
    }

    private void SavedScans_Opened(object sender,EventArgs e) => LoadSaved();
    private void SaveScan_Click(object sender,RoutedEventArgs e)
    {
        if (Reviewing || _busy) return;
        try
        {
            var saved = CleanupShortcuts.Shared.Save(ScanName.Text,ScanPath.Text.Trim(),Kind,
                new[] {0,1,7,30,90,180,365}[Age.SelectedIndex],Kind == "empty" ? 0 : new[] {0,100,1024,5120}[Minimum.SelectedIndex],Search.Text);
            LoadSaved(saved.Id);
            ScanName.Clear();
        }
        catch (Exception ex) { MessageBox.Show(ex.Message,"Save cleanup scan"); }
    }
    private void RunSaved_Click(object sender,RoutedEventArgs e)
    {
        if (SavedScans.SelectedItem is not CleanupShortcut saved || _busy) return;
        InvalidateScan();
        Category.SelectedIndex = saved.Kind switch { "empty" => 1, "cache" => 2, "largest" => 3, "duplicates" => 4, "suggested" => 6, "old" => 7, "samples" => 8, "versions" => 9, _ => 0 };
        ScanPath.Text = saved.Root;
        Minimum.SelectedIndex = Array.IndexOf(new[] {0,100,1024,5120},saved.Minimum);
        Age.SelectedIndex = Array.IndexOf(new[] {0,1,7,30,90,180,365},saved.Days);
        Search.Text = saved.Query;
        Scan_Click(sender,e);
    }
    private void Forget_Click(object sender,RoutedEventArgs e)
    {
        if (SavedScans.SelectedItem is not CleanupShortcut saved || _busy) return;
        if (MessageBox.Show($"Forget the scan “{saved.Name}” on the PC and paired phones? Files stay in place.",
            "Saved scans", MessageBoxButton.YesNo,MessageBoxImage.Question,MessageBoxResult.No) != MessageBoxResult.Yes) return;
        try { CleanupShortcuts.Shared.Forget(saved.Id); LoadSaved(); }
        catch (Exception ex) { MessageBox.Show(ex.Message,"Saved scans"); }
    }

    private void Protect_Click(object sender,RoutedEventArgs e) => SetProtected(true);
    private void Unprotect_Click(object sender,RoutedEventArgs e) => SetProtected(false);
    private void SetProtected(bool enabled)
    {
        var text = ProtectedNames.Text.Trim();
        if (!enabled && MessageBox.Show($"Remove protection for {text} on this PC and paired phones?",
            "Protected titles",MessageBoxButton.YesNo,MessageBoxImage.Warning,MessageBoxResult.No) != MessageBoxResult.Yes) return;
        try
        {
            CompanionReport.Protect(text,enabled);
            ProtectedNames.ItemsSource = CompanionReport.Protected();
            ProtectedNames.Text = "";
            InvalidateScan();
        }
        catch (Exception ex) { MessageBox.Show("Could not save title. Use 2 to 160 characters. "+ex.Message,"Protected titles"); }
    }

    private void InvalidateScan()
    {
        if (_busy) return;
        _root = "";
        Items.Clear();
        SummaryText.Text = "";
        Minimum.IsEnabled = Kind != "empty";
        SaveScan.IsEnabled = Age.IsEnabled = !Reviewing;
        if (Reviewing) Age.SelectedIndex = 0;
        ResultsGrid.Columns[0].Visibility = Reviewing ? Visibility.Collapsed : Visibility.Visible;
        ResultsGrid.Columns[1].Header = Reviewing || Media ? "File" : "Folder";
        foreach (int index in new[] {2,4}) ResultsGrid.Columns[index].Visibility = Reviewing || Media ? Visibility.Collapsed : Visibility.Visible;
        ResultsGrid.Columns[5].Visibility = Reviewing ? Visibility.Collapsed : Visibility.Visible;
        ResultsGrid.Columns[6].Visibility = Media ? Visibility.Visible : Visibility.Collapsed;
        CleanAllButton.Content = "Add duplicates";
        CleanAllButton.Visibility = Media ? Visibility.Visible : Visibility.Collapsed;
        ScanHint.Text = "Scan to review items. Protected titles are excluded from removal.";
        ScanHint.Visibility = Visibility.Visible;
        UpdateSelectedAction();
    }

    private void SetBusy(bool busy)
    {
        _busy = busy;
        ScanButton.IsEnabled = BrowseButton.IsEnabled = ScanPath.IsEnabled = Category.IsEnabled = !busy;
        SavedTools.IsEnabled = Protection.IsEnabled = Filters.IsEnabled = ResultsGrid.IsEnabled = !busy;
        UpdateSelectedAction();
    }

    private void Filter()
    {
        ResultsGrid.UnselectAll();
        var query = Search.Text.Trim();
        var days = new[] {0,1,7,30,90,180,365}[Math.Max(0,Age.SelectedIndex)];
        var min = Kind == "empty" ? 0L : Minimum.SelectedIndex switch { 1 => 100L<<20, 2 => 1L<<30, 3 => 5L<<30, _ => 0L };
        var before = DateTime.UtcNow.AddDays(-days);
        ResultsGrid.Items.Filter = obj => obj is CleanupItem row && row.ArchiveSize >= min &&
            (days == 0 || row.NewestUtc <= before) && (row.FolderPath.Contains(query,StringComparison.OrdinalIgnoreCase) ||
                row.ArchiveFiles.Any(p => p.Contains(query,StringComparison.OrdinalIgnoreCase)));
        UpdateSelectedAction();
    }

    private void Browse_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = "Select root folder to scan (e.g. Movies, TV)" };
        if (dlg.ShowDialog() == true)
            ScanPath.Text = dlg.FolderName;
    }

    private async void Scan_Click(object sender, RoutedEventArgs e)
    {
        var root = ScanPath.Text.Trim();
        if (string.IsNullOrEmpty(root) || !Directory.Exists(root))
        {
            MessageBox.Show("Select a valid folder first.", "Scan", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        SetBusy(true);
        Items.Clear();
        ScanHint.Visibility = Visibility.Collapsed;
        SummaryText.Text = "Scanning…";
        var kind = Kind;
        _root = root;
        _partial = false;
        try
        {
            List<CleanupItem> results;
            if (Reviewing)
            {
                var report = await Task.Run(() => CompanionReport.ReviewMedia(root,default));
                _reviewNote = $"Review only · {report.items.Length} sampled of {report.count} media files" +
                    (report.partial ? " · partial scan" : "") + " · Check editions before deciding what to keep.";
                results = report.items.Where(r => kind == "largest" || (kind == "lower" ? r.lower : r.duplicate))
                    .Select(r => new CleanupItem
                    {
                        FolderName = r.name, FolderPath = Path.Combine(root,r.relative), ArchiveSize = r.bytes,
                        SizeText = EditionReviewWindow.FormatSize(r.bytes), ProtectedTitle = r.protectedTitle,
                        Status = r.protectedTitle ? "Protected" : (r.quality.Length > 0 ? r.quality+"p " : "") + (r.lower ? "Lower" : r.duplicate ? "Match" : "Review"),
                        ArchiveFiles = [Path.Combine(root,r.relative)]
                    }).ToList();
            }
            else results = await Task.Run(() => CleanupPlan.Scan(root,kind,default,out _partial));
            foreach (var item in results) Items.Add(item);
            Filter();
            if (results.Count == 0)
            {
                ScanHint.Text = _partial ? "Partial scan. Try a smaller folder." : "No matches here. Try Largest media or choose another location.";
                ScanHint.Visibility = Visibility.Visible;
            }
        }
        catch (Exception ex)
        {
            Log.Warning(ex,"Cleanup scan failed");
            _root = "";
            SummaryText.Text = "Scan failed. Check the path and folder permissions.";
        }
        finally { SetBusy(false); }
    }

    private void ResultsGrid_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateSelectedAction();

    private List<CleanupItem> Selected => Items.Where(r=>r.Eligible && r.Picked).ToList();

    private void Pick_Click(object sender, RoutedEventArgs e)
    {
        if (sender is CheckBox { DataContext: CleanupItem row } box && row.Eligible)
        {
            row.Picked = box.IsChecked == true;
            UpdateSelectedAction();
        }
    }

    private void UpdateSelectedAction()
    {
        if (CleanSelectedButton == null) return;
        var rows = ResultsGrid.Items.Cast<CleanupItem>().Where(r=>r.Eligible).ToList();
        var selected = Selected;
        int count = selected.Sum(r=>r.ArchiveCount);
        bool active = !_busy && !Reviewing && _root.Length>0;
        var hidden = selected.Count - rows.Count(r=>r.Picked);
        bool conflict = CleanupItem.HasConflict(selected);
        CleanSelectedButton.IsEnabled = active && count > 0 && count <= BatchLimit && (Media || !conflict);
        BestVersions.Visibility = Media && Kind!="duplicates" && Kind!="samples" ? Visibility.Visible : Visibility.Collapsed;
        BestVersions.IsEnabled = active && count==0 && Media && EditionReviewWindow.CanCompare(rows);
        CleanSelectedButton.Content = conflict && Media ? "Compare checked" : "Review checked";
        CleanAllButton.IsEnabled = active && count < BatchLimit && rows.Any(r=>!r.Picked && r.KeepPath!=null);
        CheckShown.IsEnabled = active && count < BatchLimit && rows.Any(r=>!r.Picked);
        CheckRange.IsEnabled = active && count < BatchLimit && ResultsGrid.SelectedItems.Count>0;
        ClearPicks.IsEnabled = !_busy && count>0;
        if (!_busy && _root.Length>0)
            SummaryText.Text = Reviewing ? $"{ResultsGrid.Items.Count} shown · " + _reviewNote :
                (_partial ? "Partial scan · " : "") + $"{rows.Count} eligible shown · {count} items checked · {EditionReviewWindow.FormatSize(selected.Sum(r=>r.ArchiveSize))}" +
                (hidden>0 ? $" · {hidden} checked rows hidden by filters" : "") +
                (conflict ? " · Use Compare checked to choose which versions to keep." :
                 count>BatchLimit ? $" · Choose at most {BatchLimit} items." :
                 count==0 ? (BestVersions.IsEnabled ? " · Keep best version reviews matched editions only." : " · Use checkboxes to build a batch.") : "");
    }

    private void AddRows(IEnumerable<CleanupItem> rows)
    {
        var batch=Selected;
        var left=BatchLimit-batch.Sum(r=>r.ArchiveCount);
        int skipped=0;
        var candidates=rows.Where(r=>r.Eligible && !r.Picked).ToList();
        var shown=candidates.Select(r=>r.FolderPath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var row in candidates)
        {
            if (row.ArchiveCount>left || (row.ComparePath is string otherPath && shown.Contains(otherPath)) || batch.Any(other=>row.ConflictsWith(other))) { skipped++; continue; }
            row.Picked=true;
            left-=row.ArchiveCount;
            batch.Add(row);
        }
        UpdateSelectedAction();
        if (skipped>0) SummaryText.Text+=$" · Skipped {skipped} rows. Clear checks to use Keep best version or select editions individually.";
    }

    private void AddShown_Click(object sender,RoutedEventArgs e) => AddRows(ResultsGrid.Items.Cast<CleanupItem>());
    private void AddRange_Click(object sender,RoutedEventArgs e) => AddRows(ResultsGrid.SelectedItems.Cast<CleanupItem>());
    private void CleanAll_Click(object sender,RoutedEventArgs e) => AddRows(ResultsGrid.Items.Cast<CleanupItem>().Where(r=>r.KeepPath!=null));
    private void ClearPicks_Click(object sender,RoutedEventArgs e)
    {
        foreach (var row in Selected) row.Picked=false;
        UpdateSelectedAction();
    }

    private bool ReviewBatch(List<CleanupItem> rows)
    {
        var dialog=new Window { Title="Review permanent deletion",Owner=this,Width=780,Height=590,
            MinWidth=520,MinHeight=360,WindowStartupLocation=WindowStartupLocation.CenterOwner,
            Background=Background, Foreground=Foreground };
        var panel=new DockPanel { Margin=new Thickness(16) };
        var header=new TextBlock { TextWrapping=TextWrapping.Wrap, Margin=new Thickness(0,0,0,12) };
        DockPanel.SetDock(header,Dock.Top); panel.Children.Add(header);
        var actions=new StackPanel { Orientation=Orientation.Horizontal,HorizontalAlignment=HorizontalAlignment.Right,Margin=new Thickness(0,12,0,0) };
        DockPanel.SetDock(actions,Dock.Bottom);panel.Children.Add(actions);
        var back=new Button { Content="Back",IsCancel=true,Padding=new Thickness(14,6,14,6) };
        var remove=new Button { Content="Permanently delete",Margin=new Thickness(10,0,0,0),Padding=new Thickness(14,6,14,6) };
        remove.Click+=(_,_)=>dialog.DialogResult=true;
        actions.Children.Add(back);actions.Children.Add(remove);
        var list=new StackPanel();
        panel.Children.Add(new ScrollViewer { Content=list,VerticalScrollBarVisibility=ScrollBarVisibility.Auto });
        void Refresh()
        {
            var batch=Selected;
            header.Text=$"{Category.Text} · {batch.Sum(x=>x.ArchiveCount)} checked · {EditionReviewWindow.FormatSize(batch.Sum(x=>x.ArchiveSize))}\n" +
                "All checked items, including those hidden by filters. This cannot be undone. " +
                (Kind=="archives" ? "Verify playback first." : Media ? "Only duplicate candidates get a byte-for-byte check." : "");
            remove.IsEnabled=batch.Count>0 && !CleanupItem.HasConflict(batch);
        }
        foreach (var row in rows)
        {
            var check=new CheckBox { IsChecked=true, Margin=new Thickness(0,5,8,10),
                Content=new TextBlock { TextWrapping=TextWrapping.Wrap, Text=string.Join("\n",row.ArchiveFiles.Select(p=>"Delete   "+p))+
                    ((row.KeepPath ?? row.ComparePath) is string keep ? "\nKeep     "+keep : "") } };
            check.Click+=(_,_)=>{ row.Picked=check.IsChecked==true; Refresh(); };
            list.Children.Add(check);
        }
        Refresh();dialog.Content=panel;
        var accepted=dialog.ShowDialog()==true;
        UpdateSelectedAction();
        return accepted;
    }

    private void StorageClick(object sender,RoutedEventArgs args)
    {
        if(!_busy) new StorageCareWindow(ScanPath.Text.Trim()){Owner=this}.ShowDialog();
    }

    private async void CleanSelected_Click(object sender, RoutedEventArgs e)
    {
        bool best = sender==BestVersions;
        if (_busy || !(best ? BestVersions.IsEnabled : CleanSelectedButton.IsEnabled) || ScanPath.Text.Trim()!=_root) return;
        var root = _root;
        var kind = Kind;
        bool quarantine=false;
        List<CleanupItem> selected;
        if (Media)
        {
            var scope = best ? ResultsGrid.Items.Cast<CleanupItem>().ToList() : Selected;
            var approved = EditionReviewWindow.Review(this,scope,best,out quarantine);
            if (approved==null) return;
            selected=approved.ToList();
        }
        else
        {
            if (!ReviewBatch(Selected) || !CleanSelectedButton.IsEnabled) return;
            selected=Selected;
        }
        if (ScanPath.Text.Trim()!=root || _root!=root || Kind!=kind || selected.Count==0 || CleanupItem.HasConflict(selected)) return;
        var paths=selected.SelectMany(r=>r.ArchiveFiles).ToArray();
        SetBusy(true);
        SummaryText.Text = "Checking selection…";
        try
        {
            await Task.Run(() => CleanupPlan.Remove(root,kind,paths,default,selected.Select(x=>x.Revision).ToArray(),quarantine));
            ResultsGrid.UnselectAll();
            _root = "";
            SummaryText.Text = quarantine ? "Quarantined. No space freed. Open Storage & recovery to restore." : $"Deleted {paths.Length} items · {EditionReviewWindow.FormatSize(selected.Sum(i=>i.ArchiveSize))}. Scan again to refresh.";
            Items.Clear();
            ScanHint.Text = "Cleanup complete. Scan again for updated suggestions.";
            ScanHint.Visibility = Visibility.Visible;
        }
        catch (Exception ex)
        {
            _root = "";
            SummaryText.Text = (ex is IOException or ArgumentException ? ex.Message : "Cleanup stopped. Check permissions.")+" Scan again to check what remains.";
            Log.Warning(ex,"Cleanup stopped");
        }
        finally { SetBusy(false); }
    }
}

public class CleanupItem : INotifyPropertyChanged
{
    private string _status = "Pending";
    private bool _picked;
    [System.Text.Json.Serialization.JsonIgnore]
    public bool Eligible => !ProtectedTitle && Status=="Pending" && ArchiveCount is > 0 and <= 1000 && Revision.Length==64;
    [System.Text.Json.Serialization.JsonIgnore]
    public bool Picked { get=>_picked; set { _picked=value && Eligible; OnPropertyChanged(); } }
    internal bool ConflictsWith(CleanupItem other) =>
        string.Equals(ComparePath ?? KeepPath, other.FolderPath, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(other.ComparePath ?? other.KeepPath, FolderPath, StringComparison.OrdinalIgnoreCase);
    internal static bool HasConflict(IEnumerable<CleanupItem> rows)
    {
        var paths=rows.Select(r=>r.FolderPath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return rows.Any(r=>(r.ComparePath ?? r.KeepPath) is string keep && paths.Contains(keep));
    }

    public string FolderPath { get; init; } = "";
    public string FolderName { get; init; } = "";
    public int ArchiveCount { get; init; }
    public long ArchiveSize { get; init; }
    public string SizeText { get; init; } = "";
    [System.Text.Json.Serialization.JsonIgnore]
    public string DisplaySize => EditionReviewWindow.FormatSize(ArchiveSize);
    public string Revision { get; init; } = "";
    public DateTime? NewestUtc { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public DateTime CreatedUtc { get; init; }
    public string? ComparePath { get; init; }
    public long? CompareSize { get; init; }
    public string? KeepPath { get; init; }
    public string? Reason { get; init; }
    public bool ProtectedTitle { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public string Details => (ComparePath == null ? "" : "Other edition  "+ComparePath+" · "+EditionReviewWindow.FormatSize(CompareSize ?? 0)+"\n") + (Reason == null ? "" : Reason+"\n") + (KeepPath == null ? "" : "Keep  "+KeepPath+"\nRemove  ") + string.Join("\n",ArchiveFiles.Take(80)) + (ArchiveFiles.Count > 80 ? $"\n… {ArchiveFiles.Count - 80} more" : "");
    public int MediaCount { get; init; }
    public List<string> ArchiveFiles { get; init; } = [];

    public string Status
    {
        get => _status;
        set { _status = value; OnPropertyChanged(); }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
