using GlDrive.Services.Automation;
using GlDrive.UI;
using Xunit;

namespace GlDrive.Tests;

public class EditionSelectionTests
{
    private static CleanupItem Row(string path,string? link,long bytes=1,bool locked=false) => new()
    {
        FolderPath=path,FolderName=path,ArchiveCount=1,ArchiveSize=bytes,ArchiveFiles=[path],
        ComparePath=link,ProtectedTitle=locked,Revision=new string('a',64)
    };

    [Theory]
    [InlineData("Film.2160p.mkv","Film.1080p.remux.mkv",1,10)]
    [InlineData("Film.1080p.REMUX.mkv","Film.1080p.mkv",1,10)]
    [InlineData("Film.1080p.dV.mkv","Film.1080p.hdr.mkv",10,9)]
    [InlineData(@"Film.4K\file.mkv","Film.720p.mkv",1,2)]
    public void RanksLikePhoneAndAllowsManualOverride(string a,string b,long sizeA,long sizeB)
    {
        var first=Row(a,b,sizeA);
        var second=Row(b,a.ToUpperInvariant(),sizeB);
        var plan=new EditionSelection([second,first]);
        Assert.False(plan.Ready);
        var group=Assert.Single(plan.Groups);
        Assert.Equal(first,group.Preferred);
        plan.ResolvePending(true);
        Assert.True(plan.Ready);
        Assert.Equal(second,Assert.Single(plan.Deleting));
        plan.Choose(group,second);
        plan.ResolvePending(true);
        Assert.Equal(first,Assert.Single(plan.Deleting));
        plan.Choose(group,null);
        Assert.Empty(plan.Deleting);
        Assert.False(plan.Ready);
    }

    [Fact]
    public void TiesAndUnrelatedFilesAreExcludedFromShortcut()
    {
        var files = new[]{Row("a","b"),Row("b","a"),Row("sample",null),Row("protected","other",4,true),
            Row("other","protected"),Row("orphan","missing")};
        var batch=new EditionSelection(files).MatchedBatch();
        Assert.Equal(2,batch.Length);
        var plan=new EditionSelection(batch);
        plan.ResolvePending(true);
        Assert.Empty(plan.Deleting);
        Assert.False(plan.Ready);
    }

    [Fact]
    public void MultipleEditionsKeepEveryRequiredComparison()
    {
        var a=Row("A.1080p","B.2160p",9);
        var b=Row("B.2160p","A.1080p",7);
        var c=Row("C.720p","A.1080p",4);
        var sample=Row("Sample",null);
        var plan=new EditionSelection([a,b,c,sample]);
        plan.ResolvePending(true);
        Assert.True(plan.Keeping(b));
        Assert.True(plan.Keeping(c));
        Assert.True(plan.Ready);
        plan.KeepOther(sample,true);
        Assert.Equal(a,Assert.Single(plan.Deleting));
        plan.Choose(Assert.Single(plan.Groups),a);
        Assert.True(plan.Ready);
        Assert.Equal(new[]{b,c},plan.Deleting);
        Assert.False(CleanupItem.HasConflict(plan.Deleting));
    }

    [Fact]
    public void NeverSplitAGroupAtTheBatchLimit()
    {
        var rows=Enumerable.Range(0,51).SelectMany(n=>new[]{Row($"A{n}",$"B{n}",4),Row($"B{n}",$"A{n}",3)}).ToArray();
        var batch=new EditionSelection(rows).MatchedBatch();
        Assert.Equal(100,batch.Length);
        var review=new EditionSelection(batch);
        Assert.Empty(review.Other);
        review.ResolvePending(false);
        Assert.Empty(review.Deleting);
    }
}
