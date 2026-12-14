using System.IO;
using System.Text.Json;
using GlDrive.Services.Automation;
using Xunit;

namespace GlDrive.Tests;

public sealed class ApplicationAutomationTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "gldrive-cleanup-test-" + Guid.NewGuid().ToString("N"));
    public ApplicationAutomationTests() => Directory.CreateDirectory(_root);

    [Fact]
    public void Alternate_editions_are_manual_and_keep_the_reviewed_other_copy()
    {
        var first = MediaFile("feature.2001.1080p.mkv",[1,2]);
        var second = MediaFile("Feature (2001) 2160p.mkv",[3,4,5]);
        MediaFile("Feature.2011.1080p.mkv",[7,8,9,10]);
        var variants = CleanupPlan.Scan(_root,"versions",default);
        Assert.Equal(2,variants.Count);
        var row = variants.Single(x=>x.FolderPath==first);
        Assert.Equal(second,row.ComparePath);
        Assert.Null(row.KeepPath);
        Assert.Empty(CleanupPlan.Scan(_root,"duplicates",default));
        Assert.Throws<ArgumentException>(()=>CleanupPlan.Remove(_root,"versions",[first,second],default,variants.Select(r=>r.Revision).ToArray()));
        Assert.True(File.Exists(first) && File.Exists(second));
        CleanupPlan.Remove(_root,"versions",[first],default,[row.Revision]);
        Assert.False(File.Exists(first));
        Assert.True(File.Exists(second));
    }

    [Fact]
    public void Series_year_never_merges_different_episodes()
    {
        var e1 = MediaCleanup.EditionKey("Show.Name.2026.S01E01.1080p.mkv");
        Assert.NotNull(e1);
        Assert.Equal(e1,MediaCleanup.EditionKey("show name 2026 s01e01 2160p.mp4"));
        Assert.NotEqual(e1,MediaCleanup.EditionKey("Show.Name.2026.S01E02.1080p.mkv"));
        Assert.NotEqual(e1,MediaCleanup.EditionKey("Show.Name.2026.S01E01E02.1080p.mkv"));
        Assert.Null(MediaCleanup.EditionKey("feature.1080p.mkv"));
    }

    private string MediaFile(string name,byte[] content,int days=0)
    {
        var path = Path.Combine(_root,name);
        File.WriteAllBytes(path,content);
        File.SetLastWriteTimeUtc(path,DateTime.UtcNow.AddDays(-days));
        return path;
    }

    [Fact]
    public void Media_scan_requires_a_fresh_review_and_never_selects_the_last_copy()
    {
        var old = MediaFile("older.mkv",[1,2,3],160);
        var retained = MediaFile("renamed.mkv",[1,2,3],140);
        var row = Assert.Single(CleanupPlan.Scan(_root,"duplicates",default));
        Assert.Equal(old,row.FolderPath);
        Assert.Equal(retained,row.KeepPath);
        Assert.Equal(old,Assert.Single(CleanupPlan.Scan(_root,"suggested",default)).FolderPath);
        Assert.Throws<ArgumentException>(()=>CleanupPlan.Remove(_root,"duplicates",[old],default));
        Assert.Throws<ArgumentException>(()=>CleanupPlan.Remove(_root,"duplicates",[retained],default,[row.Revision]));
        Assert.Throws<ArgumentException>(()=>CleanupPlan.Remove(_root,"old",[old],default,[row.Revision]));
        CleanupPlan.Remove(_root,"duplicates",[old],default,[row.Revision]);
        Assert.False(File.Exists(old));
        Assert.True(File.Exists(retained));
        Assert.Empty(CleanupPlan.Scan(_root,"duplicates",default));
    }

    [Fact]
    public void Media_samples_never_substitute_for_full_verification()
    {
        byte[] bytes = new byte[200000];
        var first = MediaFile("first.mp4",bytes,80);
        bytes[40000]=1;
        var second = MediaFile("second.mp4",bytes);
        var row = Assert.Single(CleanupPlan.Scan(_root,"duplicates",default));
        Assert.Throws<IOException>(()=>CleanupPlan.Remove(_root,"duplicates",[first],default,[row.Revision]));
        Assert.True(File.Exists(first) && File.Exists(second));
        File.Delete(second);
        Assert.Throws<ArgumentException>(()=>CleanupPlan.Remove(_root,"duplicates",[first],default,[row.Revision]));
        Assert.True(File.Exists(first));
    }

    [Fact]
    public void Media_scan_includes_old_files_and_samples_but_excludes_unrelated_files()
    {
        var old = MediaFile("feature.mkv",[1],110);
        var clip = MediaFile("title.sample.mp4",[2,3]);
        var newer = MediaFile("recent.mp4",[3,2]);
        var iso = MediaFile("disc.iso",[3],120);
        var doc = MediaFile("notes.txt",[4],365);
        Assert.Equal(2,CleanupPlan.Scan(_root,"suggested",default).Count);
        Assert.Equal(clip,Assert.Single(CleanupPlan.Scan(_root,"samples",default)).FolderPath);
        Assert.Equal(3,CleanupPlan.Scan(_root,"largest",default).Count);
        var item = Assert.Single(CleanupPlan.Scan(_root,"old",default));
        Assert.Equal(old,item.FolderPath);
        File.SetLastWriteTimeUtc(old,DateTime.UtcNow.AddDays(-100));
        Assert.Throws<ArgumentException>(()=>CleanupPlan.Remove(_root,"old",[old],default,[item.Revision]));
        var fresh = Assert.Single(CleanupPlan.Scan(_root,"old",default));
        CleanupPlan.Remove(_root,"old",[old],default,[fresh.Revision]);
        Assert.False(File.Exists(old));
        Assert.All(new[]{clip,newer,iso,doc},p=>Assert.True(File.Exists(p)));
    }

    [Fact]
    public void Media_cleanup_stops_before_any_removal_if_a_target_is_busy()
    {
        var a = MediaFile("a.mkv",[1],150);
        var b = MediaFile("b.mkv",[2,3],150);
        var rows=CleanupPlan.Scan(_root,"old",default);
        using var locked=File.OpenRead(b);
        Assert.Throws<IOException>(()=>CleanupPlan.Remove(_root,"old",[a,b],default,rows.Select(r=>r.Revision).ToArray()));
        Assert.True(File.Exists(a) && File.Exists(b));
    }

    [Fact]
    public async Task Cleanup_only_removes_selected_archives_next_to_media()
    {
        var archive = Path.Combine(_root, "movie.rar");
        var media = Path.Combine(_root, "movie.mkv");
        var unrelated = Path.Combine(_root, "keep.txt");
        File.WriteAllText(archive, "synthetic archive");
        File.WriteAllText(media, "synthetic media");
        File.WriteAllText(unrelated, "keep");
        var module = new ApplicationAutomation(() => throw new InvalidOperationException());
        await Assert.ThrowsAsync<ArgumentException>(() => module.ExecuteAsync("cleanup.delete",
            JsonSerializer.SerializeToElement(new { root = _root, files = new[] { media } }), default));
        Assert.True(File.Exists(media)); Assert.True(File.Exists(archive));
        var result = JsonSerializer.SerializeToElement(await module.ExecuteAsync("cleanup.delete",
            JsonSerializer.SerializeToElement(new { root = _root, files = new[] { archive } }), default));
        Assert.Single(result.GetProperty("deleted").EnumerateArray());
        Assert.False(File.Exists(archive)); Assert.True(File.Exists(media)); Assert.True(File.Exists(unrelated));
    }

    [Fact]
    public void Cleanup_categories_recheck_changed_items_and_preserve_media()
    {
        var empty = Directory.CreateDirectory(Path.Combine(_root,"empty")).FullName;
        var cache = Path.Combine(_root,"Thumbs.db");
        var image = Path.Combine(_root,"disc.iso");
        var keep = Path.Combine(_root,"other.db");
        foreach (var p in new[] {cache,image,keep,Path.Combine(_root,"movie.mp4")}) File.WriteAllText(p,"test");
        Assert.Empty(CleanupPlan.Scan(_root,"archives",default));
        Assert.Equal(cache,Assert.Single(CleanupPlan.Scan(_root,"cache",default)).ArchiveFiles.Single());
        Assert.Equal(empty,Assert.Single(CleanupPlan.Scan(_root,"empty",default)).FolderPath);
        var late = Path.Combine(empty,"late.txt");
        File.WriteAllText(late,"keep");
        Assert.Throws<ArgumentException>(()=>CleanupPlan.Remove(_root,"empty",[empty],default));
        Assert.Throws<ArgumentException>(()=>CleanupPlan.Remove(_root,"empty",[_root],default));
        Assert.Throws<ArgumentException>(()=>CleanupPlan.Remove(_root,"cache",[cache,keep],default));
        Assert.True(File.Exists(cache));
        CleanupPlan.Remove(_root,"cache",[cache],default);
        Assert.False(File.Exists(cache));
        File.Delete(late);
        CleanupPlan.Remove(_root,"empty",[empty],default);
        Assert.False(Directory.Exists(empty));
        Assert.True(File.Exists(keep) && File.Exists(image));
        Assert.Throws<ArgumentException>(()=>CleanupPlan.Scan(_root,"all",default));
    }

    [Fact]
    public void Shortcuts_restore_only_filters_and_respect_the_current_folder_scope()
    {
        var shortcuts = new GlDrive.Services.Remote.CleanupShortcuts(Path.Combine(_root,"views.json"));
        var folder = Directory.CreateDirectory(Path.Combine(_root,"allowed")).FullName;
        var item = shortcuts.Save("Weekly",folder,"archives",7,1024,"movies",[_root]);
        Assert.Equal(item,Assert.Single(shortcuts.List([folder])));
        Assert.Empty(shortcuts.List([]));
        Assert.Throws<ArgumentException>(()=>shortcuts.Save("weekly",folder,"archives",0,0,""));
        Assert.Throws<ArgumentException>(()=>shortcuts.Save("Other",_root,"empty",0,0,"",[folder]));
        Assert.Throws<ArgumentException>(()=>shortcuts.Save("Bad",folder,"empty",0,1024,""));
        Assert.False(shortcuts.Forget(item.Id,[]));
        Assert.True(shortcuts.Forget(item.Id,[folder]));
        Assert.Empty(shortcuts.List());
        Assert.True(Directory.Exists(folder));
    }

    [Fact]
    public void Cleanup_rejects_changes_between_review_and_removal()
    {
        var cache = Path.Combine(_root,"Thumbs.db");
        File.WriteAllText(cache,"test");
        var row = Assert.Single(CleanupPlan.Scan(_root,"cache",default));
        File.AppendAllText(cache,"newer");
        Assert.Throws<ArgumentException>(()=>CleanupPlan.Remove(_root,"cache",[cache],default,[row.Revision]));
        Assert.True(File.Exists(cache));
        var fresh = Assert.Single(CleanupPlan.Scan(_root,"cache",default));
        CleanupPlan.Remove(_root,"cache",[cache],default,[fresh.Revision]);
        Assert.False(File.Exists(cache));
    }

    [Fact]
    public void Cleanup_rejects_sibling_with_matching_prefix()
    {
        var outside = _root + "-outside.rar";
        File.WriteAllText(outside, "keep");
        try { Assert.False(ApplicationAutomation.IsContainedRegularFile(_root, outside)); }
        finally { File.Delete(outside); }
    }

    [Fact]
    public async Task Cleanup_requires_media_before_an_archive_is_eligible()
    {
        var archive = Path.Combine(_root, "movie.rar"); File.WriteAllText(archive, "keep");
        var module = new ApplicationAutomation(() => throw new InvalidOperationException());
        await Assert.ThrowsAsync<ArgumentException>(() => module.ExecuteAsync("cleanup.delete",
            JsonSerializer.SerializeToElement(new { root = _root, files = new[] { archive } }), default));
        Assert.True(File.Exists(archive));
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
