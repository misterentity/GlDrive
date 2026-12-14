using System.IO;
using System.Net.NetworkInformation;
using System.Text.Json;
using System.Text.RegularExpressions;
using GlDrive.Config;
using GlDrive.Downloads;
using GlDrive.Services.Automation;

namespace GlDrive.Services.Remote;

internal static class CompanionReport
{
    private static readonly Lock Gate = new();
    private static readonly string ProtectedFile = Path.Combine(Environment.GetFolderPath(
        Environment.SpecialFolder.ApplicationData),"GlDrive","remote-protected.json");

    internal static string[] Protected()
    {
        lock (Gate)
            return File.Exists(ProtectedFile) ? JsonSerializer.Deserialize<string[]>(File.ReadAllBytes(ProtectedFile))
                ?? throw new InvalidDataException() : [];
    }

    private static string Normalize(string text) => string.Concat(text.Where(char.IsLetterOrDigit)).ToLowerInvariant();
    internal static bool Matches(string path, IEnumerable<string> protectedTitles)
    {
        var normalized = Normalize(path);
        return protectedTitles.Any(s => Normalize(s) is { Length: > 0 } key && normalized.Contains(key,StringComparison.Ordinal));
    }
    internal static object Protect(string title, bool enable)
    {
        title = title.Trim();
        if (title.Length > 160 || Normalize(title).Length < 2 || title.Any(char.IsControl)) throw new ArgumentException();
        lock (Gate)
        {
            var names = Protected().ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (enable) names.Add(title); else names.Remove(title);
            if (names.Count > 200) throw new ArgumentException();
            var temp = ProtectedFile+"."+Guid.NewGuid().ToString("N")+".tmp";
            try
            {
                File.WriteAllBytes(temp,JsonSerializer.SerializeToUtf8Bytes(names.OrderBy(s=>s).ToArray()));
                File.Move(temp,ProtectedFile,true);
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
            return new { titles = Protected() };
        }
    }
    internal static string[] Roots(AppConfig config) =>
        config.Downloads.CategoryPaths.Values.Concat([config.Downloads.LocalPath,config.Library.MovieRoot,config.Library.TvRoot,
            config.Library.StagingRoot]).Where(s => !string.IsNullOrWhiteSpace(s) && Path.IsPathFullyQualified(s) &&
                !s.StartsWith(@"\\",StringComparison.Ordinal)).Select(Path.GetFullPath)
            .Where(s => !Path.TrimEndingDirectorySeparator(s).Equals(Path.GetPathRoot(s),StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

    internal static object Browse(AppConfig config,string path,string kind,string query,int offset,CancellationToken ct)
    {
        if (kind is not ("folder" or "media" or "archive" or "file") || offset is < 0 or > 30000 ||
            query.Length > 200 || path.Length > 4096) throw new ArgumentException("Invalid folder request.");
        var roots = Roots(config);
        if (path.Length == 0)
        {
            var places = config.Downloads.CategoryPaths.Select(k => (k.Key,k.Value)).ToList();
            places.Add(("Downloads",config.Downloads.LocalPath));
            places.Add(("Movies",config.Library.MovieRoot));
            places.Add(("TV",config.Library.TvRoot));
            places.Add(("Staging",config.Library.StagingRoot));
            return new { items = roots.Select(r => new {
                path = r, directory = true, available = AutomationLocalPathPolicy.WithinRoot(r,r),
                name = string.Join(" · ",places.Where(p => !string.IsNullOrWhiteSpace(p.Value) && Path.IsPathFullyQualified(p.Value)
                    && Path.GetFullPath(p.Value).Equals(r,StringComparison.OrdinalIgnoreCase)).Select(p => p.Key).Distinct())
            }).ToArray() };
        }
        if (!roots.Any(r=>AutomationLocalPathPolicy.WithinRoot(r,path)) || !Directory.Exists(path))
            throw new ArgumentException("Choose an available configured folder.");
        var entries = new List<(string Name,string Path,bool Directory)>();
        var options = new EnumerationOptions { IgnoreInaccessible = false, AttributesToSkip =
            FileAttributes.ReparsePoint | FileAttributes.Hidden | FileAttributes.System };
        var seen = 0;
        foreach (var entry in new DirectoryInfo(path).EnumerateFileSystemInfos("*",options))
        {
            ct.ThrowIfCancellationRequested();
            if (++seen > 30000) break;
            if (!entry.Name.Contains(query,StringComparison.OrdinalIgnoreCase) || entry.FullName.Length > 4096) continue;
            bool folder = entry is DirectoryInfo;
            if (!folder && kind == "folder") continue;
            if (!folder && kind == "archive" && !Downloads.ArchiveExtraction.ArchiveVolumes.IsFirstVolume(entry.FullName)) continue;
            if (!folder && kind == "media" && entry.Extension.ToLowerInvariant() is not (".mkv" or ".mp4" or ".avi" or ".m4v" or ".ts" or ".mov")) continue;
            entries.Add((entry.Name,entry.FullName,folder));
        }
        return new { total = entries.Count, partial = seen > 30000, items = entries.OrderByDescending(e=>e.Directory)
            .ThenBy(e=>e.Name,StringComparer.OrdinalIgnoreCase).Skip(offset).Take(100)
            .Select(e=>new {name=e.Name,path=e.Path,directory=e.Directory,available=true}).ToArray() };
    }

    internal static object Overview(AppConfig config, ServerManager servers)
    {
        var queues = servers.GetDownloadQueues().Select(q => (q.Name, Items:q.Manager.Store.Items)).ToArray();
        var projected = queues.SelectMany(q => q.Items).Where(x => x.Status is DownloadStatus.Downloading or DownloadStatus.Queued or DownloadStatus.Paused)
            .Where(x => Path.IsPathFullyQualified(x.LocalPath)).ToArray();
        var drives = new List<object>();
        foreach (var drive in DriveInfo.GetDrives().Where(d => d.DriveType == DriveType.Fixed))
        {
            try
            {
                if (!drive.IsReady) continue;
                var work = projected.Where(x => string.Equals(Path.GetPathRoot(x.LocalPath),drive.Name,StringComparison.OrdinalIgnoreCase)).ToArray();
                var reserve = work.Sum(x => Math.Max(0, x.TotalBytes - x.DownloadedBytes));
                drives.Add(new { name = drive.Name, total = drive.TotalSize, free = drive.AvailableFreeSpace,
                    remaining = reserve, unknown = work.Count(x => x.TotalBytes <= 0) });
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        var links = new List<object>();
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces().Where(n => n.OperationalStatus == OperationalStatus.Up &&
            n.NetworkInterfaceType is NetworkInterfaceType.Ethernet or NetworkInterfaceType.Wireless80211))
        {
            try
            {
                var stats = nic.GetIPStatistics();
                links.Add(new { name = nic.Name, speed = nic.Speed, rx = stats.BytesReceived, tx = stats.BytesSent,
                    errors = stats.IncomingPacketsWithErrors + stats.OutgoingPacketsWithErrors });
            }
            catch (NetworkInformationException) { }
        }
        var history = queues.Select(q => new {
            name = q.Name, samples = q.Items.Where(x => x.StartedAt.HasValue && x.Status is DownloadStatus.Completed or DownloadStatus.Failed)
                .OrderByDescending(x => x.StartedAt).Take(120).Select(x => new {
                    start = x.StartedAt, ok = x.Status == DownloadStatus.Completed, bytes = x.DownloadedBytes,
                    seconds = (x.TransferFinishedUtc - x.StartedAt)?.TotalSeconds
                }).ToArray()
        }).ToArray();
        return new { at = DateTimeOffset.UtcNow, drives, roots = Roots(config), links, history, titles = Protected() };
    }

    internal static object SearchChat(AppConfig config, ServerManager servers, string query, CancellationToken ct)
    {
        query = query.Trim();
        if (query.Length is < 2 or > 120) throw new ArgumentException();
        var results = new List<object>();
        foreach (var site in config.Servers.Where(x=>x.Enabled).Take(50))
        {
            var irc = servers.GetIrcService(site.Id);
            if (irc == null) continue;
            foreach (var channel in irc.GetScrollbackTargets().Where(t => t.StartsWith('#') || t.StartsWith('&')).Take(60))
            {
                ct.ThrowIfCancellationRequested();
                foreach (var m in irc.GetScrollback(channel).TakeLast(300).Reverse().Where(m =>
                    m.Text.Contains(query,StringComparison.OrdinalIgnoreCase)).Take(8))
                {
                    results.Add(new { serverId = site.Id, site.Name, channel, m.Timestamp, m.Nick,
                        text = m.Text[..Math.Min(m.Text.Length,400)] });
                    if (results.Count == 60) return new { items = results };
                }
            }
        }
        return new { items = results };
    }

    private static bool SafeRoot(string path)
    {
        for (DirectoryInfo? dir = new(path); dir != null; dir = dir.Parent)
            if (dir.Attributes.HasFlag(FileAttributes.ReparsePoint)) return false;
        return true;
    }

    internal static object Files(AppConfig config,string root,CancellationToken ct)
    {
        if (!Roots(config).Any(r=>AutomationLocalPathPolicy.WithinRoot(r,root)) ||
            !Directory.Exists(root) || !SafeRoot(root)) throw new ArgumentException();
        return ReviewMedia(root,ct);
    }

    internal sealed record MediaEntry(string name,string relative,long bytes,string quality,bool duplicate,bool lower,bool protectedTitle,string group);
    internal sealed record MediaReport(int scanned,bool partial,int count,MediaEntry[] items);

    internal static MediaReport ReviewMedia(string root,CancellationToken ct)
    {
        if (!Directory.Exists(root) || !SafeRoot(root)) throw new ArgumentException("Invalid media folder");
        var files = new List<(string Name,string Relative,long Bytes,string Quality,string Key)>();
        int scanned = 0;
        bool partial = false;
        var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true,
            MaxRecursionDepth = 10, AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.System | FileAttributes.Hidden };
        var timer = System.Diagnostics.Stopwatch.StartNew();
        foreach (var path in Directory.EnumerateFiles(root,"*",options))
        {
            ct.ThrowIfCancellationRequested();
            if (++scanned > 30000 || timer.Elapsed.TotalSeconds > 12) { partial = true; break; }
            if (Path.GetExtension(path).ToLowerInvariant() is not (".mkv" or ".mp4" or ".avi" or ".m4v" or ".ts" or ".mov")) continue;
            try
            {
                var file = new FileInfo(path);
                if (file.Length < 32 * 1024 * 1024) continue;
                var stem = Path.GetFileNameWithoutExtension(path);
                var quality = Regex.Match(stem,@"(?i)(?:^|[. _-])(2160|1080|720|480)p\b");
                var key = Normalize(quality.Success ? stem[..quality.Index] : stem);
                files.Add((file.Name,Path.GetRelativePath(root,path),file.Length,quality.Groups[1].Value,key));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { partial = true; }
        }
        var groups = files.Where(x=>x.Key.Length>2).GroupBy(x=>x.Key).Where(g=>g.Count()>1)
            .ToDictionary(g=>g.Key,g=>g.Max(x=>int.TryParse(x.Quality,out var n)?n:0));
        var protect = Protected();
        var rows = files.OrderByDescending(x=>x.Bytes).Select(x=>new MediaEntry(
            x.Name,x.Relative,x.Bytes,x.Quality,groups.ContainsKey(x.Key),
            int.TryParse(x.Quality,out int n) && groups.GetValueOrDefault(x.Key)>n,
            Matches(x.Relative,protect),x.Key)).ToArray();
        return new MediaReport(scanned,partial,files.Count,rows.Take(120).Concat(rows.Where(x=>x.duplicate).Take(200)).Distinct().ToArray());
    }
}
