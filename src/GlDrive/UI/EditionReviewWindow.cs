using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using GlDrive.Services.Automation;

namespace GlDrive.UI;

/// <summary>Shared review for the dashboard and the standalone cleaner. This window never deletes files.</summary>
public sealed class EditionReviewWindow : Window
{
    private readonly EditionSelection _selection;
    private readonly StackPanel _cards = new();
    private readonly TextBlock _summary = Label("",15,true);
    private readonly TextBlock _hint = Label("",13);
    private readonly WrapPanel _actions = new() { HorizontalAlignment=HorizontalAlignment.Right };
    private readonly ScrollViewer _scroll = new() { VerticalScrollBarVisibility=ScrollBarVisibility.Auto };
    private readonly Brush _surface, _edge, _good, _bad;
    private readonly int _omitted;

    // Match the decimal file sizes in the companion's review.
    public static string FormatSize(long bytes) => bytes switch
    {
        >= 1_000_000_000_000 => $"{bytes/1e12:0.##} TB",
        >= 1_000_000_000 => $"{bytes/1e9:0.##} GB",
        >= 1_000_000 => $"{bytes/1e6:0.#} MB",
        >= 1_000 => $"{bytes/1e3:0.#} KB",
        _ => $"{bytes} B"
    };

    public static bool CanCompare(IEnumerable<CleanupItem> items)
    {
        var eligible = items.Where(x=>x.Eligible && x.ComparePath!=null).ToList();
        var paths = eligible.Select(x=>x.FolderPath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return eligible.Any(x=>paths.Contains(x.ComparePath!));
    }

    public EditionReviewWindow(Window owner, IEnumerable<CleanupItem> rows, bool preferBest)
    {
        var plan = new EditionSelection(rows);
        if (preferBest)
        {
            _selection = new EditionSelection(plan.MatchedBatch());
            _omitted = plan.Groups.Count - _selection.Groups.Count;
            _selection.ResolvePending(true);
        }
        else _selection=plan;

        Title="Review cleanup";
        Width=850; Height=720; MinWidth=600; MinHeight=420;
        WindowStartupLocation=WindowStartupLocation.CenterOwner;
        Background=owner.Background;
        Foreground=owner.Foreground;
        FontSize=14;
        _surface=owner.TryFindResource("SurfaceBrush") as Brush ?? Brushes.White;
        _edge=owner.TryFindResource("BorderBrush") as Brush ?? Brushes.LightGray;
        _good=owner.TryFindResource("GoodBrush") as Brush ?? Brushes.SeaGreen;
        _bad=owner.TryFindResource("BadBrush") as Brush ?? Brushes.Firebrick;
        var panel=new DockPanel { Margin=new Thickness(18), Background=Background };
        var header = new StackPanel { Margin=new Thickness(0,0,0,12) };
        header.Children.Add(Label(_selection.Groups.Count>0 ? "Compare versions" : "Review media",21,true));
        header.Children.Add(Label(_selection.Groups.Count>0 ?
            "Best uses your preferences, resolution, remux if enabled, then size. Check cuts and tracks before deleting." :
            "Only duplicate candidates are verified byte for byte. Other files may be unique.",13));
        if (_omitted>0) header.Children.Add(Label($"{_omitted} groups left for another scan. Review up to 100 files at a time.",13,true));
        DockPanel.SetDock(header,Dock.Top); panel.Children.Add(header);

        var footer=new StackPanel { Margin=new Thickness(0,10,0,0) };
        _summary.SetValue(System.Windows.Automation.AutomationProperties.LiveSettingProperty,System.Windows.Automation.AutomationLiveSetting.Polite);
        footer.Children.Add(_summary); footer.Children.Add(_hint); footer.Children.Add(_actions);
        DockPanel.SetDock(footer,Dock.Bottom); panel.Children.Add(footer);
        _scroll.Content=_cards;
        panel.Children.Add(_scroll);
        Content=panel;
        RenderCards();
    }

    private bool _quarantine;
    public static Task QuarantineBatch(string root,string kind,string[] files,string[] revisions,CancellationToken ct)
    {
        if(!MediaCleanup.Supports(kind)) throw new ArgumentException();
        return Task.Run(()=>CleanupPlan.Remove(root,kind,files,ct,revisions,true),ct);
    }

    public static CleanupItem[]? Review(Window owner,IEnumerable<CleanupItem> rows,bool preferBest,out bool quarantine)
    {
        var window = new EditionReviewWindow(owner,rows,preferBest) { Owner=owner };
        var confirmed=window.ShowDialog()==true;
        quarantine=window._quarantine;
        return confirmed && window._selection.Ready ? window._selection.Deleting : null;
    }

    private static TextBlock Label(string text,double size,bool bold=false) => new()
    {
        Text=text, FontSize=size,FontWeight=bold ? FontWeights.SemiBold : FontWeights.Normal,
        TextWrapping=TextWrapping.Wrap,VerticalAlignment=VerticalAlignment.Center,Margin=new Thickness(0,2,0,2)
    };

    private Button Action(string text,Action click,bool primary=false)
    {
        var button=new Button { Content=text, Padding=new Thickness(12,6,12,6),Margin=new Thickness(6,3,0,3) };
        if (TryFindResource(primary?"PrimaryButton":"SecondaryButton") is Style style) button.Style=style;
        else if (primary) { button.Background=Brushes.RoyalBlue; button.Foreground=Brushes.White; }
        button.Click+=(_,_)=>click();
        return button;
    }

    private void Card(StackPanel panel) => _cards.Children.Add(new Border
    {
        Child=panel,Background=_surface,BorderBrush=_edge,BorderThickness=new Thickness(1),
        CornerRadius=new CornerRadius(7),Padding=new Thickness(14,10,14,10),Margin=new Thickness(0,0,8,10)
    });

    private void FileLine(StackPanel card,CleanupItem file,string status,Brush color,Button? action)
    {
        var line=new DockPanel { Margin=new Thickness(0,4,0,4) };
        if (action!=null) { DockPanel.SetDock(action,Dock.Right); line.Children.Add(action); }
        var state=Label(status,13,true);
        state.Foreground=color; state.Width=108;
        line.Children.Add(state);
        var size=Label(FormatSize(file.ArchiveSize),13,true);
        size.Width=88; DockPanel.SetDock(size,Dock.Right); line.Children.Add(size);
        var name=Label(file.FolderName,14);
        name.ToolTip=file.FolderPath; name.Margin=new Thickness(0,0,12,0);
        line.Children.Add(name); card.Children.Add(line);
    }

    private void RenderCards()
    {
        _cards.Children.Clear();
        foreach (var group in _selection.Groups)
        {
            var card=new StackPanel();
            bool pending=_selection.Pending(group);
            var kept=group.Files.Where(_selection.Keeping).ToList();
            string title = pending ? "Choose a version to keep" :
                kept.Count==group.Files.Length ? (group.Preferred==null ? group.Reason : "Keeping all versions") :
                kept.Count==1 && kept[0]==group.Preferred ? group.Reason : $"Your selection · keeping {kept.Count}";
            var top=new DockPanel();
            if (kept.Count<group.Files.Length)
            {
                var all=Action(group.Files.Length==2 ? "Keep both" : "Keep all",()=>Choose(group,null));
                DockPanel.SetDock(all,Dock.Right); top.Children.Add(all);
            }
            top.Children.Add(Label(title,15,true)); card.Children.Add(top);
            foreach (var file in group.Files)
            {
                bool saved=_selection.Keeping(file);
                string state=pending ? (file==group.Preferred ? "Suggested" : "Alternative") : saved ? "Keep" : "Delete";
                FileLine(card,file,state,pending ? Foreground : saved ? _good : _bad,
                    saved && kept.Count==1 ? null : Action("Keep this version",()=>Choose(group,file)));
            }
            card.Children.Add(new Expander { Header="File paths",Foreground=Foreground,Content=Label(string.Join("\n",group.Files.Select(r=>r.FolderPath)),12) });
            Card(card);
        }
        if (_selection.Other.Length>0 && _selection.Groups.Count>0)
            _cards.Children.Add(Label("Other files",17,true));
        foreach (var file in _selection.Other)
        {
            var card=new StackPanel();
            bool keep=_selection.Keeping(file);
            FileLine(card,file,keep?"Keep":"Delete",keep?_good:_bad,Action(keep?"Reselect":"Keep",()=>
            {
                _selection.KeepOther(file,!keep); RenderCards();
            }));
            card.Children.Add(Label(file.FolderPath,12));
            if (!keep && (file.ComparePath ?? file.KeepPath) is string other)
            {
                var kept=Label("Keep   "+other,12); kept.Foreground=_good; card.Children.Add(kept);
            }
            Card(card);
        }
        RefreshBar();
    }

    private void Choose(EditionSelection.Group group,CleanupItem? file)
    {
        _selection.Choose(group,file);
        RenderCards();
    }

    private void RefreshBar()
    {
        _actions.Children.Clear();
        var pending=_selection.Groups.Count(_selection.Pending);
        var deleting=_selection.Deleting;
        int other=_selection.Other.Count(r=>!_selection.Keeping(r));
        var back=Action("Back",()=>DialogResult=false);
        back.IsCancel=true;
        _actions.Children.Add(back);
        if (other>0 && _selection.Groups.Count>0)
            _actions.Children.Add(Action($"Exclude other files ({other})",()=>
            {
                foreach (var file in _selection.Other) _selection.KeepOther(file,true);
                RenderCards();
            }));
        if (pending>0)
        {
            _summary.Text=pending==1 ? "1 group needs a choice" : $"{pending} groups need a choice";
            _hint.Text="Resolve the remaining groups together or choose individual files above.";
            _actions.Children.Add(Action("Keep all unresolved",()=>Resolve(false)));
            _actions.Children.Add(Action("Keep best version",()=>Resolve(true),true));
            return;
        }
        _summary.Text=deleting.Length==0 ? "All files kept. Nothing to delete." :
            $"Delete {deleting.Length} · {FormatSize(deleting.Sum(r=>r.ArchiveSize))}   |   Keep {_selection.Rows.Length-deleting.Length}";
        _hint.Text=other>0 && _selection.Groups.Count>0 ? $"Includes {other} outside the version choices." :
            "Only duplicate candidates are checked byte for byte. Review the paths before continuing.";
        if (_selection.Ready)
        {
            _actions.Children.Add(Action("Quarantine",()=>
            {
                if(MessageBox.Show(this,$"Quarantine {_selection.Deleting.Length} files in place? They become unavailable until restored. No space is freed. Open Storage & recovery to restore or permanently remove them.",
                    "Confirm quarantine",MessageBoxButton.YesNo,MessageBoxImage.Question,MessageBoxResult.No)!=MessageBoxResult.Yes) return;
                _quarantine=true;
                DialogResult=true;
            },true));
            _actions.Children.Add(Action("Delete permanently…",Confirm));
        }
        else if (deleting.Length>0) _hint.Text="A retained file is checked or the batch exceeds 100 files. Reduce the selection.";
    }

    private void Resolve(bool best)
    {
        _selection.ResolvePending(best);
        RenderCards();
        _scroll.ScrollToTop();
    }

    private void Confirm()
    {
        if (!_selection.Ready) return;
        var files=_selection.Deleting;
        var message=$"Permanently delete {files.Length} selected media item{(files.Length==1?"":"s")} ({FormatSize(files.Sum(x=>x.ArchiveSize))})?\n\nThis cannot be undone.";
        if (MessageBox.Show(this,message,"Confirm permanent deletion",MessageBoxButton.YesNo,
            MessageBoxImage.Warning,MessageBoxResult.No)==MessageBoxResult.Yes) DialogResult=true;
    }
}
