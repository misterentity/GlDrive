using GlDrive.Downloads;
using GlDrive.Services.Remote;
using GlDrive.Spread;
using System.Text.Json;
using System.Security.Cryptography;
using Xunit;

namespace GlDrive.Tests;

public sealed class CarAccessTests
{
    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }
    [Fact]
    public void Dashboard_proof_requires_the_same_phone_scope_and_handshake_and_expires()
    {
        var clock = new Clock();
        var device = new Phone("test","test",[1],[2],true,clock.Now,clock.Now,"");
        var grants = new CarAccess(clock);
        var hash = RandomNumberGenerator.GetBytes(32);
        var key = grants.Issue(device);
        var proof = HMACSHA256.HashData(key,hash);
        Assert.True(grants.Valid(device,hash,proof));
        Assert.False(grants.Valid(device,[0],proof));
        Assert.False(grants.Valid(device with { Key = [4] },hash,proof));
        Assert.False(grants.Valid(device with { Limited = false },hash,proof));
        Assert.False(grants.Valid(null,hash,proof));
        clock.Now = clock.Now.AddDays(1);
        Assert.False(grants.Valid(device,hash,proof));
        var next = grants.Issue(device);
        Assert.False(grants.Valid(device,hash,proof));
        grants.Remove(device.Id);
        Assert.False(grants.Valid(device,hash,HMACSHA256.HashData(next,hash)));
    }
    [Fact]
    public void Car_summary_counts_work_and_excludes_titles_paths_and_host_names()
    {
        DownloadItem active = new() { Status=DownloadStatus.Downloading,TotalBytes=10,DownloadedBytes=3,ReleaseName="private-title",LocalPath="private-path" };
        RaceDetail race = new() { FilesTotal=12,FilesComplete=9,ActiveTransfers=[new() {Transport="Direct FXP",SourceName="private-server"}] };
        var result = CarSummary.From([active,new(){Status=DownloadStatus.Failed},new(){Status=DownloadStatus.Completed}],
            [race],4,1000,2);
        Assert.Equal(.3,result.Progress);
        Assert.Equal(3,result.Remaining);
        Assert.Equal(1,result.Direct);
        Assert.Equal(1,result.Finished);
        Assert.Equal(1,result.Failed);
        Assert.DoesNotContain("private-",JsonSerializer.Serialize(result));
        active.TotalBytes = 0;
        Assert.Null(CarSummary.From([active],[],0,null,null).Progress);
    }
}
