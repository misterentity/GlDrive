using System.IO;
using System.IO.Compression;
using GlDrive.Services.Remote;
using GlDrive.Services.Automation;
using GlDrive.Downloads.ArchiveExtraction;
using GlDrive.Plex;
using GlDrive.UI;
using Xunit;

namespace GlDrive.Tests;

public sealed class StorageCareTests:IDisposable
{
    readonly string root=Directory.CreateTempSubdirectory("StorageCare-").FullName;
    public void Dispose()=>Directory.Delete(root,true);
    [Fact]
    public void HoldRestorePurgeHonorsExistingFilesAndRevisions()
    {
        var path=Path.Combine(root,"Test.sample.mkv");
        File.WriteAllText(path,"Sample");
        var row=CleanupPlan.Scan(root,"largest",default).Single();
        void Hold(string revision)=>CleanupPlan.Remove(root,"largest",[path],default,[revision],true);
        Assert.Throws<ArgumentException>(()=>Hold(new string('0',64)));
        Hold(row.Revision);
        var receipt=Assert.Single(MediaCleanup.Held(root));
        Assert.False(File.Exists(path));
        Assert.Empty(CleanupPlan.Scan(root,"largest",default));
        File.WriteAllText(path,"Do not replace");
        Assert.Throws<IOException>(()=>MediaCleanup.Recover(root,receipt.Id,false));
        Assert.Equal("Do not replace",File.ReadAllText(path));
        File.Delete(path);
        MediaCleanup.Recover(root,receipt.Id,false);
        Assert.Equal("Sample",File.ReadAllText(path));
        Assert.Empty(MediaCleanup.Held(root));
        Hold(CleanupPlan.Scan(root,"largest",default).Single().Revision);
        MediaCleanup.Recover(root,MediaCleanup.Held(root).Single().Id,true);
        Assert.Empty(Directory.GetFiles(root));
        Assert.Empty(MediaCleanup.Held(root));
    }
    [Fact]
    public void VerifyBeforeCleanup()
    {
        var source=Path.Combine(root,"archive.zip");
        var target=Path.Combine(root,"result.txt");
        using(var zip=ZipFile.Open(source,ZipArchiveMode.Create))
        using(var file=zip.CreateEntry("result.txt").Open()) file.Write("ABCD"u8);
        var verification=new VerifiedArchive(source,default);
        Assert.False(verification.Cleanup(root,"",default));
        File.WriteAllText(target,"XXXX");
        Assert.False(verification.Cleanup(root,"",default));
        Assert.True(File.Exists(source));
        File.WriteAllText(target,"ABCD");
        Assert.True(verification.Cleanup(root,"",default));
        Assert.False(File.Exists(source));
        Assert.Equal("ABCD",File.ReadAllText(target));
    }
    [Fact]
    public void RejectIncompleteOrChangingArchive()
    {
        var path=Path.Combine(root,"empty.zip");
        File.WriteAllBytes(path,[]);
        Assert.Throws<InvalidDataException>(()=>new VerifiedArchive(path,default));
        File.WriteAllText(path,"broken");
        var v=new VerifiedArchive(path,default);
        File.AppendAllText(path,"changed");
        Assert.False(v.Cleanup(root,"",default));
        Assert.True(File.Exists(path));
    }
    [Fact]
    public void PredictionsRequireADay()
    {
        var now=new StorageHistory.Point("D",1000,100,DateTime.UtcNow);
        Assert.Null(StorageHistory.Estimate(now,[now]).DaysLeft);
        Assert.Equal(10d,StorageHistory.Estimate(now,[now with { Free=120,Utc=now.Utc.AddDays(-2) }]).DaysLeft);
        Assert.Null(StorageHistory.Estimate(now,[now with {Free=90,Utc=now.Utc.AddDays(-2)}]).DaysLeft);
    }
    static CleanupItem Item(string path,string? compare=null)=>new() { FolderName=path,FolderPath=path,ArchiveCount=1,ArchiveFiles=[path],
        ArchiveSize=2_000_000_000L,ComparePath=compare,Revision=new string('a',64),Status="Pending" };
    [Fact]
    public void ExactMatchesAndWatchedSeasons()
    {
        var a=Item("A"); var b=Item("B");
        var one=new PlexLibraryItem("a","One","episode",null,"Title",1,1,[],[new("A","hd")]){ViewCount=1,PlexSeriesId="series"};
        var two=one with { RatingKey="b",Episode=2,Files=[new("B","hd")],ViewCount=null };
        LibraryCare.Report Plan(string mode)=>LibraryCare.Plan([a,b],mode,1,[one,two],[],true,false);
        Assert.Empty(Plan("season").Items);
        Assert.Empty(Plan("unwatched").Items);
        Assert.Same(a,Assert.Single(Plan("watched").Items).File);
        two=two with { LastViewedAt=100, ViewCount=0 };
        Assert.Empty(Plan("unwatched").Items);
        Assert.Empty(Plan("season").Items);
        Assert.Single(Plan("watched").Items);
        two=two with { LastViewedAt=null,ViewCount=1,ResumeOffset=2500 };
        Assert.Empty(Plan("season").Items);
        Assert.Single(Plan("target").Items);
        two=two with { ViewCount=0,ResumeOffset=null };
        Assert.Same(b,Assert.Single(Plan("unwatched").Items).File);
        two=two with { ViewCount=2 };
        Assert.Equal(2,Plan("season").Items.Length);
        Assert.Single(Plan("target").Items);
        two=two with { Files=one.Files };
        Assert.Empty(Plan("watched").Items);
    }
    [Fact]
    public void ExplicitPreferencesBeatDefaults()
    {
        string a="Show.2160p.HDR.Remux.mkv",b="Show.1080p.DV.Atmos.mkv";
        string? Winner(EditionPreferences prefs)=>new EditionSelection([Item(a,b),Item(b,a)],prefs).Groups.Single().Preferred?.FolderPath;
        Assert.Equal(a,Winner(new()));
        Assert.Equal(b,Winner(new(1080)));
        Assert.Equal(b,Winner(new(Range:"Dolby Vision")));
        Assert.Equal(b,Winner(new(Audio:"Atmos")));
    }
}
