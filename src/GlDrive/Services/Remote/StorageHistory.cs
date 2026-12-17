using System.IO;
using System.Text.Json;

namespace GlDrive.Services.Remote;

internal static class StorageHistory
{
    internal record Point(string Name,long Total,long Free,DateTime Utc);
    internal record Trend(string Name,long Total,long Free,double? DailyBytes,double? DaysLeft,int Samples,string Summary);
    private static readonly string FileName=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),"GlDrive","drive-trends.json");
    private static readonly Lock Gate=new();

    internal static Trend Estimate(Point now,IEnumerable<Point> history)
    {
        var points=history.Where(x=>x.Name==now.Name && x.Total==now.Total && x.Utc<=now.Utc &&
            x.Utc>=now.Utc.AddDays(-30) && x.Free>=0 && x.Free<=x.Total).OrderBy(x=>x.Utc).ToArray();
        var days=points.Length==0 ? 0 : (now.Utc-points[0].Utc).TotalDays;
        double? rate=days>=1 ? (points[0].Free-now.Free)/days : null;
        double? left=rate>0 ? now.Free/rate : null;
        var text=rate==null ? "Learning usage · needs 24 hours of history" :
            rate<=0 ? "No net growth over the sampled period" :
            $"{rate/1e9:N2} GB/day · {(left<1 ? "under a day" : $"about {left:N0} days")} to full";
        return new(now.Name,now.Total,now.Free,rate,left,points.Length,text);
    }

    internal static Trend[] Read() => ReadCore(collect: true);
    // A read-only phone request must never change the hourly sampling history.
    internal static Trend[] ReadOnly() => ReadCore(collect: false);

    private static Trend[] ReadCore(bool collect)
    {
        lock(Gate)
        {
            List<Point> records=[];
            try { if(File.Exists(FileName)) records=JsonSerializer.Deserialize<List<Point>>(File.ReadAllBytes(FileName)) ?? []; }
            catch(Exception e) when(e is JsonException or IOException or UnauthorizedAccessException) {}
            var now=DateTime.UtcNow;
            records.RemoveAll(x=>x==null || x.Utc<now.AddDays(-31));
            var results=new List<Trend>();
            var changed=false;
            foreach(var d in DriveInfo.GetDrives())
            {
                try
                {
                    if(d.DriveType!=DriveType.Fixed || !d.IsReady) continue;
                    var sample=new Point(d.Name,d.TotalSize,d.AvailableFreeSpace,now);
                    if(collect && !records.Any(x=>x.Name==sample.Name && x.Total==sample.Total && x.Utc>now.AddHours(-1)))
                    { records.Add(sample); changed=true; }
                    results.Add(Estimate(sample,records));
                }
                catch(Exception e) when(e is IOException or UnauthorizedAccessException) {}
            }
            if(changed)
            {
                var temp=FileName+"."+Guid.NewGuid().ToString("N");
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(FileName)!);
                    File.WriteAllBytes(temp,JsonSerializer.SerializeToUtf8Bytes(records));
                    File.Move(temp,FileName,true);
                }
                catch(Exception e) when(e is IOException or UnauthorizedAccessException) {}
            }
            return results.ToArray();
        }
    }
    internal static void Collect(object? _)
    {
        try { Read(); }
        catch(Exception e) { Serilog.Log.Debug(e,"Drive history unavailable"); }
    }
}
