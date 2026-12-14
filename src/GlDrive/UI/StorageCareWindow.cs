using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using GlDrive.Config;
using GlDrive.Services.Automation;
using GlDrive.Services.Remote;
using static GlDrive.UI.EditionReviewWindow;

namespace GlDrive.UI;

public sealed class StorageCareWindow:Window
{
    private readonly string _root;
    private readonly ListBox _results=new(){SelectionMode=SelectionMode.Extended,MinHeight=150};
    private readonly ListBox _held=new(){MinHeight=150};
    private readonly TextBlock _note=Line("Select a filter and preview the results. Use Ctrl or Shift to select multiple rows.");
    private readonly TextBlock _drives=Line("");
    private readonly ComboBox _mode=Pick(["Free up space","Watched","Unwatched","Watched seasons"],0);
    private readonly TextBox _goal=new(){Text="100",Width=78,Padding=new(6),Margin=new(4)};
    private readonly CancellationTokenSource _life=new();
    private readonly StackPanel _panel=new(){Margin=new(20)};
    public StorageCareWindow(string root)
    {
        _root=root;
        Title="Storage & recovery"; Width=940; Height=740; MinWidth=620; MinHeight=420;
        WindowStartupLocation=WindowStartupLocation.CenterOwner;
        Background=Brushes.White; Foreground=Brushes.Black;
        Closed+=(_,_)=>_life.Cancel();
        Content=new ScrollViewer{Content=_panel,VerticalScrollBarVisibility=ScrollBarVisibility.Auto};
        _panel.Children.Add(Line("Drive usage",20));
        _panel.Children.Add(_drives);
        _panel.Children.Add(Line(root.Length>0?root:"Choose a folder in Cleanup to preview or restore files.",15));
        var tabs=new TabControl{Margin=new(0,10,0,8)};
        _panel.Children.Add(tabs);
        StackPanel Page(string name)
        {
            var page=new StackPanel{Margin=new(12)};
            tabs.Items.Add(new TabItem{Header=name,Content=page,Padding=new(14,8,14,8)});
            return page;
        }
        var planner=Page("Smart cleanup");
        planner.Children.Add(Line("Space goals prioritize possible duplicates, samples, then watched files. Watch history uses exact Plex paths. Up to 100 items per preview."));
        planner.Children.Add(Row(_mode,Line("Goal (GB)"),_goal,ButtonFor("Preview",Preview)));
        planner.Children.Add(_results);
        _results.Height=250;
        planner.Children.Add(Row(ButtonFor("Select all",_results.SelectAll),ButtonFor("Clear",_results.UnselectAll),ButtonFor("Review selection",ReviewSelected)));
        var recovery=Page("Quarantine");
        recovery.Children.Add(Line("Files stay on this drive and take up space until permanently deleted. Restore returns a file to its original path without overwriting anything."));
        _held.Height=250;
        recovery.Children.Add(_held);
        recovery.Children.Add(Row(ButtonFor("Refresh",Refresh),ButtonFor("Restore",()=>Recover(false)),ButtonFor("Delete permanently…",()=>Recover(true))));
        var prefs=Page("Keep best version");
        var p=EditionPreferences.Load();
        int[] sizes=[0,2160,1080,720];
        string[] ranges=["Any","Dolby Vision","HDR","SDR"], sounds=["Any","Atmos","TrueHD","DTS","AAC"];
        var size=Pick(["Highest","2160p","1080p","720p"],Array.IndexOf(sizes,p.Resolution));
        var range=Pick(ranges,Array.IndexOf(ranges,p.Range));
        var audio=Pick(sounds,Array.IndexOf(sounds,p.Audio));
        var remux=new CheckBox{Content="Prefer remux at the same resolution",IsChecked=p.PreferRemux,Margin=new(6,12,6,12)};
        prefs.Children.Add(Line("Match the selected resolution, range and audio in that order, then prefer higher resolution, remux if enabled and larger size. Based on file and folder names. Exact ties are kept."));
        prefs.Children.Add(Row(Line("Resolution"),size,Line("Range"),range,Line("Audio"),audio));
        prefs.Children.Add(remux);
        prefs.Children.Add(Row(ButtonFor("Save on this PC",()=>Run(async ()=>
        {
            var value=new EditionPreferences(sizes[size.SelectedIndex],ranges[range.SelectedIndex],sounds[audio.SelectedIndex],remux.IsChecked==true);
            await Task.Run(value.Save);
            _note.Text="Saved. Reopen the version review to use these preferences.";
        }))));
        _panel.Children.Add(_note);
        Loaded+=(_,_)=>Refresh();
    }
    private static TextBlock Line(string text,int size=14)=>new(){Text=text,TextWrapping=TextWrapping.Wrap,FontSize=size,Margin=new(5,7,5,7)};
    private static ComboBox Pick(string[] options,int index)=>new(){ItemsSource=options,SelectedIndex=Math.Max(0,index),Margin=new(4),Padding=new(7),MinWidth=105};
    private static WrapPanel Row(params UIElement[] controls)
    {
        var row=new WrapPanel();
        foreach(var c in controls) row.Children.Add(c);
        return row;
    }
    private static Button ButtonFor(string title,Action action)
    {
        var b=new Button{Content=title,Padding=new(12,7,12,7),Margin=new(4)};
        b.Click+=(_,_)=>action();
        return b;
    }
    private async void Run(Func<Task> action)
    {
        if(!_panel.IsEnabled) return;
        _panel.IsEnabled=false;
        try { await action(); }
        catch(Exception ex) { _note.Text=ex is IOException or ArgumentException ? ex.Message : "Operation stopped. Check the folder and permissions, then refresh."; }
        finally { _panel.IsEnabled=true; }
    }
    private void Refresh()=>Run(Update);
    private async Task Update()
    {
        var drives=await Task.Run(StorageHistory.Read);
        _drives.Text=string.Join("\n",drives.Select(d=>$"{d.Name}   {FormatSize(d.Total-d.Free)} used · {FormatSize(d.Free)} free   |   {d.Summary}"));
        var items=await Task.Run(()=>Directory.Exists(_root)?MediaCleanup.Held(_root):[]);
        _held.ItemsSource=items.Select(r=>new ListBoxItem{Tag=r,Content=$"{r.HeldUtc.ToLocalTime():g}   ·   {FormatSize(r.Bytes)}   ·   {r.Original}"}).ToList();
    }
    private void Preview()=>Run(async ()=>
    {
        _results.ItemsSource=null;
        if(!Directory.Exists(_root)) throw new ArgumentException("Choose an available cleanup folder.");
        var mode=new[]{"target","watched","unwatched","season"}[_mode.SelectedIndex];
        if(!int.TryParse(mode=="target"?_goal.Text:"100",out int target)) throw new ArgumentException("Enter a whole number of GB.");
        _note.Text="Checking files and Plex history…";
        var report=await Task.Run(()=>LibraryCare.Scan(ConfigManager.Load(),_root,mode,target,_life.Token));
        _results.ItemsSource=report.Items;
        _note.Text=report.Summary;
    });
    private void ReviewSelected()
    {
        if(_results.SelectedItems.Count==0) { _note.Text="Select at least one file first."; return; }
        var items=EditionReviewWindow.Review(this,_results.SelectedItems.Cast<LibraryCare.Row>().Select(x=>x.File),false,out bool quarantine);
        if(items==null) return;
        Run(async ()=>
        {
            _results.ItemsSource=null;
            await Task.Run(()=>CleanupPlan.Remove(_root,"largest",items.Select(i=>i.FolderPath),_life.Token,items.Select(i=>i.Revision).ToArray(),quarantine));
            _note.Text=quarantine?"Quarantined. No space freed.":$"Deleted {items.Length} files.";
            await Update();
        });
    }
    private void Recover(bool purge)
    {
        if(_held.SelectedItem is not ListBoxItem {Tag:MediaCleanup.Receipt r}) { _note.Text="Select one quarantined file."; return; }
        if(MessageBox.Show(this,(purge?"Permanently delete this file? This cannot be undone.":"Restore this file?")+"\n\n"+r.Original,
            "Quarantine",MessageBoxButton.YesNo,MessageBoxImage.Warning,MessageBoxResult.No)!=MessageBoxResult.Yes) return;
        Run(async ()=>
        {
            await Task.Run(()=>MediaCleanup.Recover(_root,r.Id,purge));
            _results.ItemsSource=null;
            _note.Text=purge?"Permanently deleted.":"Restored.";
            await Update();
        });
    }
}
