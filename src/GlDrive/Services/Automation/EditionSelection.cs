using System.IO;
using System.Text.RegularExpressions;
using GlDrive.UI;

namespace GlDrive.Services.Automation;

// A choice can only narrow the scanned batch. Never synthesize a revision or
// infer an edition match from a filename. ComparePath comes from MediaCleanup.
internal sealed record EditionPreferences(int Resolution=0,string Range="Any",string Audio="Any",bool PreferRemux=true)
{
    private static string Location=>Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),"GlDrive","edition-preferences.json");
    internal static EditionPreferences Load()
    {
        try { return File.Exists(Location)?System.Text.Json.JsonSerializer.Deserialize<EditionPreferences>(File.ReadAllBytes(Location))??new():new(); }
        catch(Exception e) when(e is IOException or UnauthorizedAccessException or System.Text.Json.JsonException) { return new(); }
    }
    internal void Save()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Location)!);
        File.WriteAllBytes(Location,System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(this));
    }
}

internal sealed class EditionSelection
{
    private static readonly StringComparer Paths = StringComparer.OrdinalIgnoreCase;
    private readonly HashSet<CleanupItem> _kept = [];
    public CleanupItem[] Rows { get; }
    public List<Group> Groups { get; } = [];
    public CleanupItem[] Other { get; }
    public CleanupItem[] Deleting => Rows.Where(r => !_kept.Contains(r)).ToArray();
    public bool Keeping(CleanupItem item) => _kept.Contains(item);
    public bool Pending(Group group) => !group.Files.Any(Keeping);
    public bool Ready => Deleting is { Length: > 0 and <= 100 } files &&
        files.All(Valid) && !CleanupItem.HasConflict(files);

    private static bool Valid(CleanupItem row) =>
        row.Eligible && row.ArchiveCount == 1 && row.ArchiveFiles.Count == 1 &&
        Paths.Equals(row.FolderPath, row.ArchiveFiles[0]);

    public EditionSelection(IEnumerable<CleanupItem> source,EditionPreferences? prefs=null)
    {
        prefs??=EditionPreferences.Load();
        Rows = source.Where(Valid).DistinctBy(r => r.FolderPath,Paths).ToArray();
        var byPath = Rows.ToDictionary(r => r.FolderPath, Paths);
        var links = new Dictionary<CleanupItem,List<CleanupItem>>();
        foreach (var item in Rows)
        {
            if (item.ComparePath is not { } target || !byPath.TryGetValue(target,out var other) || other==item) continue;
            if (!links.ContainsKey(item)) links.Add(item,[]);
            if (!links.ContainsKey(other)) links.Add(other,[]);
            links[item].Add(other);
            links[other].Add(item);
        }

        var seen = new HashSet<CleanupItem>();
        foreach (var first in links.Keys.OrderBy(r=>r.FolderPath, Paths))
        {
            if (!seen.Add(first)) continue;
            var group = new List<CleanupItem> { first };
            for (int i=0; i<group.Count; i++)
                foreach (var next in links[group[i]])
                    if (seen.Add(next)) group.Add(next);
            Groups.Add(new Group(group,prefs));
        }
        Other = Rows.Where(r=>!seen.Contains(r)).ToArray();
    }

    public CleanupItem[] MatchedBatch()
    {
        var batch = new List<CleanupItem>();
        foreach (var group in Groups)
            if (batch.Count + group.Files.Length <= 100) batch.AddRange(group.Files);
        return batch.ToArray();
    }

    public sealed class Group
    {
        public CleanupItem[] Files { get; }
        public CleanupItem? Preferred { get; }
        public string Reason { get; }

        internal Group(IEnumerable<CleanupItem> items,EditionPreferences prefs)
        {
            var ranked = items.Select(row=>(row, rank:Rank(row,prefs)))
                .OrderByDescending(x=>x.rank).ThenBy(x=>x.row.FolderPath, Paths).ToArray();
            Files = ranked.Select(x=>x.row).ToArray();
            var (a,b) = (ranked[0].rank,ranked[1].rank);
            if (a == b)
            {
                Reason="Same rank and size. Keep all unless you choose.";
                return;
            }
            Preferred = Files[0];
            Reason = a.match!=b.match ? "Preferred resolution" :
                a.range!=b.range ? $"Preferred range · {prefs.Range}" :
                a.audio!=b.audio ? $"Preferred audio · {prefs.Audio}" :
                a.height != b.height ? $"Higher resolution · {a.height}p" :
                a.remux != b.remux ? "Remux at the same resolution" : "Larger file · size breaks the tie";
        }

        // Keep in sync with EditionBatch.Quality in MediaCleanup.swift.
        private static (bool match,bool range,bool audio,int height,bool remux,long bytes) Rank(CleanupItem row,EditionPreferences prefs)
        {
            var parts = new[] { Path.GetFileName(row.FolderPath),Path.GetFileName(Path.GetDirectoryName(row.FolderPath)) };
            int height = 0;
            bool remux = false;
            HashSet<string> tags=[];
            foreach (var part in parts)
            {
                var tokens=Regex.Split(part?.ToLowerInvariant() ?? "", @"[^\p{L}\p{N}]+");
                tags.UnionWith(tokens);
                remux |= tokens.Contains("remux");
                if (height>0) continue;
                height = new[]{4320,2160,1440,1080,720,576,480}.FirstOrDefault(n=>tokens.Contains($"{n}p"));
                if (height==0 && (tokens.Contains("4k") || tokens.Contains("uhd"))) height=2160;
            }
            bool range=prefs.Range switch {
                "Dolby Vision"=>tags.Overlaps(["dv","dovi","dolbyvision"]) || tags.Contains("dolby") && tags.Contains("vision"),
                "HDR"=>tags.Overlaps(["hdr","hdr10","hdr10plus"]),
                "SDR"=>tags.Contains("sdr"),_=>false };
            return (prefs.Resolution!=0 && height==prefs.Resolution,range,
                prefs.Audio!="Any" && tags.Contains(prefs.Audio.ToLowerInvariant()),height,prefs.PreferRemux && remux,row.ArchiveSize);
        }
    }

    public void Choose(Group group,CleanupItem? keeper)
    {
        if (!Groups.Contains(group) || keeper != null && !group.Files.Contains(keeper))
            throw new ArgumentException("Choose an edition from the reviewed group.");
        foreach (var file in group.Files)
        {
            // For three or more versions only remove direct matches of the
            // retained file. The PC independently rechecks these same links.
            if (keeper != null && file!=keeper && Paths.Equals(file.ComparePath,keeper.FolderPath))
                _kept.Remove(file);
            else _kept.Add(file);
        }
    }

    public void ResolvePending(bool preferBest)
    {
        foreach (var group in Groups.Where(Pending)) Choose(group,preferBest ? group.Preferred : null);
    }

    public void KeepOther(CleanupItem row, bool keep)
    {
        if (!Other.Contains(row)) throw new ArgumentException("Review editions as a group.");
        if (keep) _kept.Add(row);
        else _kept.Remove(row);
    }
}
