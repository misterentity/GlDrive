using System.IO;
using GlDrive.Config;
using GlDrive.Plex;
using GlDrive.UI;
using GlDrive.Services.Automation;

namespace GlDrive.Services.Remote;

internal static class LibraryCare
{
    internal record Row(CleanupItem File,string Note)
    {
        public override string ToString() => $"{Note}   ·   {EditionReviewWindow.FormatSize(File.ArchiveSize)}   ·   {File.FolderPath}";
    }
    internal record Report(Row[] Items,string Summary);

    internal static async Task<Report> Scan(AppConfig config,string root,string filter,int target,CancellationToken ct)
    {
        if(filter is not ("watched" or "unwatched" or "season" or "target") || target is <1 or >100000)
            throw new ArgumentException("Choose a filter and a goal between 1 and 100000 GB.");
        var files=CleanupPlan.Scan(root,"largest",ct,out bool partial);
        List<PlexLibraryItem> library=[];
        HashSet<string> unseen=[];
        bool available=false;
        try
        {
            var uri=config.Plex.ServerUri;
            if(!string.IsNullOrWhiteSpace(uri) && CredentialStore.GetApiKey("plex") is {Length:>0} token)
            {
                using var client=new PlexClient(config.Plex.ClientIdentifier,"GlDrive","3",token);
                var sections=await client.GetLibrarySectionsAsync(uri,ct).ConfigureAwait(false);
                foreach(var section in sections.Where(s=>s.Type is "movie" or "show"))
                {
                    library.AddRange(await client.GetLibraryItemsAsync(uri,section,ct).ConfigureAwait(false));
                    if(filter=="unwatched")
                        foreach(var item in await client.GetLibraryItemsAsync(uri,section,ct,true).ConfigureAwait(false))
                            unseen.Add(item.RatingKey);
                }
                available=library.Count>0;
            }
        }
        catch(Exception) when (!ct.IsCancellationRequested) { library.Clear(); unseen.Clear(); }
        ct.ThrowIfCancellationRequested();
        return Plan(files,filter,target,library,unseen,available,partial);
    }

    internal static Report Plan(IEnumerable<CleanupItem> files,string filter,int target,List<PlexLibraryItem> library,
        HashSet<string> unseen,bool available,bool partial)
    {
        // A last-viewed timestamp alone can represent a partially played title.
        static bool Watched(PlexLibraryItem i)=>i.ViewCount>0 && !(i.ResumeOffset>0);
        static string Key(string path)=>path.Replace('/','\\');
        var completed=library.Where(i=>i.Season>0 && !string.IsNullOrWhiteSpace(i.PlexSeriesId))
            .GroupBy(i=>(i.PlexSeriesId,i.Season)).Where(g=>g.All(Watched)).Select(g=>g.Key).ToHashSet();
        var entries=library.SelectMany(item=>item.Files.Select(f=>(path:Key(f.Path),item))).ToArray();
        var exact=entries.ToLookup(x=>x.path,StringComparer.OrdinalIgnoreCase);
        var paths=files.Where(f=>f.Eligible && !f.ProtectedTitle).ToArray();
        var choices=new List<(int priority,Row row)>();
        int unknown=0;
        foreach(var f in paths)
        {
            var matches=exact[Key(f.FolderPath)].Select(x=>x.item).Distinct().Take(2).ToArray();
            var item=matches.Length==1?matches[0]:null;
            bool watched=item!=null && Watched(item);
            bool unwatched=item!=null && !(item.ViewCount>0) && !(item.LastViewedAt>0) && !(item.ResumeOffset>0) && (item.ViewCount==0 || unseen.Contains(item.RatingKey));
            bool season=watched && completed.Contains((item!.PlexSeriesId,item.Season));
            if(!watched && !unwatched) unknown++;
            if(filter=="target" && f.KeepPath!=null) choices.Add((0,new(f,"Possible duplicate · byte check required")));
            else if(filter=="target" && f.Reason?.StartsWith("Sample")==true) choices.Add((1,new(f,"Sample clip")));
            else if(filter=="unwatched" && unwatched) choices.Add((2,new(f,"Unwatched in Plex")));
            else if(watched && (filter=="watched" || filter=="season" && season || filter=="target" && f.ComparePath==null))
                choices.Add((2,new(f,season?$"Season {item!.Season} watched in Plex":"Watched in Plex")));
        }
        List<Row> picked=[];
        long total=0;
        foreach(var (_,row) in choices.OrderBy(x=>x.priority).ThenByDescending(x=>x.row.File.ArchiveSize))
        {
            if(filter=="target" && CleanupItem.HasConflict(picked.Select(x=>x.File).Append(row.File).ToArray())) continue;
            picked.Add(row);
            total+=row.File.ArchiveSize;
            if(picked.Count==100 || filter=="target" && total>=target*1_000_000_000L) break;
        }
        var goal=filter=="target"?$" of {target} GB goal":"";
        return new(picked.ToArray(),$"{picked.Count} files · {EditionReviewWindow.FormatSize(total)}{goal} if deleted. "+
            (available?$"Plex account · {unknown} unknown or in progress. ":"Plex unavailable or empty. Watch history unknown. ")+
            (partial?"Partial scan. ":"")+(picked.Count<choices.Count?"Showing a subset. ":"")+
            (filter=="season"?"All episodes currently listed in Plex watched.":""));
    }
}
