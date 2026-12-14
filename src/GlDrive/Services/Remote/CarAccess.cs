using System.Security.Cryptography;
using GlDrive.Downloads;

namespace GlDrive.Services.Remote;

// Volatile, single-purpose grants never participate in phone authentication.
// Each proof is bound to one fresh, PC-signed ephemeral channel.
internal sealed class CarAccess(TimeProvider? clock = null)
{
    private readonly Lock gate = new();
    private readonly Dictionary<string,(byte[] Secret, DateTimeOffset Until, bool Limited, byte[] Key)> grants = new();
    private DateTimeOffset Now => (clock ?? TimeProvider.System).GetUtcNow();
    internal byte[] Issue(Phone device)
    {
        lock (gate)
        {
            var secret = RandomNumberGenerator.GetBytes(32);
            grants[device.Id] = (secret,Now.AddDays(1),device.Limited,device.Key);
            return secret;
        }
    }
    internal void Remove(string id) { lock (gate) grants.Remove(id); }
    internal void Clear() { lock (gate) grants.Clear(); }
    internal bool Valid(Phone? device,byte[] hash,byte[] proof)
    {
        lock (gate)
        {
            if (device == null || !grants.TryGetValue(device.Id,out var item) || item.Until <= Now ||
                device.Limited != item.Limited || !device.Key.SequenceEqual(item.Key)) return false;
            return CryptographicOperations.FixedTimeEquals(proof,HMACSHA256.HashData(item.Secret,hash));
        }
    }
}

internal sealed record CarSummary(int Active,int Waiting,int Finished,int Failed,
    double? Progress,double? Rate,int Races,int Queued,int? Remaining,int Direct,long? Free)
{
    internal static CarSummary From(DownloadItem[] items,Spread.RaceDetail[] races,int queued,long? free,double? rate)
    {
        var active = items.Where(x=>x.Status is DownloadStatus.Downloading or DownloadStatus.Extracting).ToArray();
        var total = active.Sum(x=>(double)x.TotalBytes);
        var transferred = active.Sum(x=>(double)Math.Clamp(x.DownloadedBytes,0,Math.Max(x.TotalBytes,0)));
        return new(active.Length,items.Count(x=>x.Status==DownloadStatus.Queued),
            items.Count(x=>x.Status==DownloadStatus.Completed),items.Count(x=>x.Status==DownloadStatus.Failed),
            total>0 && active.All(x=>x.TotalBytes>0) ? transferred/total : null,
            active.Length>0 ? rate : null,races.Length,queued,
            races.Length>0 && races.All(x=>x.FilesTotal>0) ? races.Sum(x=>Math.Max(0,x.FilesTotal-x.FilesComplete)) : null,
            races.SelectMany(x=>x.ActiveTransfers).Count(t=>t.Transport=="Direct FXP"),free);
    }
}
