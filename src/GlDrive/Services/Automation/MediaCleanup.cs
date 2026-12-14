using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using GlDrive.Services.Remote;
using GlDrive.UI;
using GlDrive.Util;
using Microsoft.Win32.SafeHandles;

namespace GlDrive.Services.Automation;

internal static partial class MediaCleanup
{
    internal static bool Supports(string kind) => kind is "suggested" or "duplicates" or "old" or "largest" or "samples" or "versions";
    private const FileAttributes Excluded = FileAttributes.ReparsePoint | FileAttributes.System |
        FileAttributes.Hidden | FileAttributes.Offline | FileAttributes.Temporary | FileAttributes.SparseFile;
    private sealed record Entry(string Path,long Size,DateTime Modified,DateTime Created,bool Protected,bool Sample)
    {
        internal string Stamp => $"{Path}|{Size}|{Modified.Ticks}|{Created.Ticks}";
    }

    // Episode markers take priority over a year in a series name. A title match
    // only permits manual comparison. It never qualifies for duplicate selection.
    internal static string? EditionKey(string path)
    {
        var stem = Path.GetFileNameWithoutExtension(path).ToLowerInvariant();
        var episode = Regex.Match(stem,@"(?:^|[. _-])s\d{1,3}e\d{1,4}(?:[.-]?e\d{1,4})*(?=$|[. _-])");
        var marker = episode.Success ? episode :
            Regex.Match(stem,@"[. _(-](?:19|20)\d{2}(?=$|[. _)-])");
        if (!marker.Success || marker.Index<1) return null;
        if (!episode.Success && Regex.IsMatch(stem,@"(?:^|[. _-])(?:s\d+|e\d+|\d{1,3}x\d+)(?:$|[. _-])")) return null;
        var title = string.Concat(stem[..marker.Index].Where(char.IsLetterOrDigit));
        return title.Length==0 ? null : title+"|"+string.Concat(marker.Value.Where(char.IsLetterOrDigit));
    }

    internal static List<CleanupItem> Scan(string root,string kind,HashSet<string> media,CancellationToken ct,out bool partial)
    {
        partial = false;
        var titles = CompanionReport.Protected();
        var files = new List<Entry>();
        int visited = 0;
        var options = new EnumerationOptions { RecurseSubdirectories=true, IgnoreInaccessible=true,
            MaxRecursionDepth=16, AttributesToSkip=Excluded };
        foreach (var f in new DirectoryInfo(root).EnumerateFiles("*",options))
        {
            ct.ThrowIfCancellationRequested();
            if (++visited > 60000) { partial = true; break; }
            if (!media.Contains(f.Extension) || f.Extension.Equals(".iso",StringComparison.OrdinalIgnoreCase)) continue;
            try
            {
                if (f.Length == 0 || (f.Attributes & Excluded) != 0) continue;
                var sample = Path.GetFileNameWithoutExtension(f.Name).Split(['.','-','_',' '])
                    .Contains("sample",StringComparer.OrdinalIgnoreCase) ||
                    string.Equals(f.Directory?.Name,"sample",StringComparison.OrdinalIgnoreCase);
                files.Add(new(f.FullName,f.Length,f.LastWriteTimeUtc,f.CreationTimeUtc,
                    CompanionReport.Matches(f.FullName,titles),sample));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { partial = true; }
        }

        // Size narrows the search, then sample three regions. A sample match is only a lead.
        // Removal independently compares every byte with the retained file.
        var keep = new Dictionary<string,Entry>(StringComparer.OrdinalIgnoreCase);
        var reserved = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int probes = 0;
        foreach (var group in files.GroupBy(f=>f.Size).Where(g=>g.Count()>1))
        {
            var bySample = new Dictionary<string,Entry>();
            foreach (var item in group.OrderByDescending(x=>x.Protected).ThenBy(x=>x.Sample)
                         .ThenByDescending(x=>x.Modified).ThenBy(x=>x.Path,StringComparer.Ordinal))
            {
                ct.ThrowIfCancellationRequested();
                if (++probes > 5000) { partial = true; reserved.Add(item.Path); continue; }
                try
                {
                    if (!AutomationLocalPathPolicy.WithinRoot(root,item.Path)) { reserved.Add(item.Path); continue; }
                    using var input = File.OpenHandle(item.Path,FileMode.Open,FileAccess.Read,FileShare.Read);
                    if (!GetFileInformationByHandle(input,out var info) || info.Links != 1)
                    { reserved.Add(item.Path); continue; }
                    var key = Sample(input,item.Size);
                    if (bySample.TryAdd(key,item)) continue;
                    keep.Add(item.Path,bySample[key]);
                    reserved.Add(bySample[key].Path);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                { partial = true; reserved.Add(item.Path); }
            }
        }

        var editions = new Dictionary<string,Entry>(StringComparer.OrdinalIgnoreCase);
        foreach (var group in files.Where(f=>!f.Sample && !reserved.Contains(f.Path) && !keep.ContainsKey(f.Path))
                     .GroupBy(f=>EditionKey(f.Path)).Where(g=>g.Key!=null && g.Count()>1))
        {
            var variants = group.OrderByDescending(x=>x.Protected).ThenByDescending(x=>x.Size)
                .ThenBy(x=>x.Path,StringComparer.Ordinal).ToArray();
            foreach (var file in variants) editions[file.Path] = file == variants[0] ? variants[1] : variants[0];
        }
        var now = DateTime.UtcNow;
        var rows = new List<CleanupItem>();
        foreach (var item in files)
        {
            ct.ThrowIfCancellationRequested();
            if (reserved.Contains(item.Path)) continue;
            keep.TryGetValue(item.Path,out var survivor);
            editions.TryGetValue(item.Path,out var other);
            int age = Math.Max(0,(int)(now-item.Modified).TotalDays);
            var large = item.Size >= (5L<<30);
            var match = survivor != null;
            if (!(kind switch
            {
                "duplicates" => match,
                "versions" => other!=null,
                "old" => age >= 30,
                "samples" => item.Sample,
                "largest" => true,
                "suggested" => match || other!=null || age >= 90 || item.Sample || large,
                _ => false
            })) continue;
            var reason = match ? "Possible duplicate · full check before deletion" :
                other!=null ? "Another edition · compare before deleting" :
                item.Sample ? "Sample clip · check playback" :
                age >= 30 ? $"Modified {age:N0} days ago" : large ? "Large media · 5 GiB or more" : "Media file";
            rows.Add(new CleanupItem
            {
                FolderPath=item.Path, FolderName=Path.GetFileName(item.Path),
                ArchiveFiles=[item.Path], ArchiveCount=1, ArchiveSize=item.Size,
                SizeText=ByteFormat.Compact(item.Size), NewestUtc=item.Modified, CreatedUtc=item.Created,
                ComparePath=other?.Path, CompareSize=other?.Size,
                Reason=reason, KeepPath=survivor?.Path, ProtectedTitle=item.Protected,
                Status=item.Protected ? "Protected" : "Pending",
                Revision=Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
                    $"{kind}|{root}|{item.Stamp}|{survivor?.Stamp}|{other?.Stamp}")))
            });
        }
        return rows.OrderBy(r=>r.ProtectedTitle).ThenByDescending(r=>kind=="suggested" && r.KeepPath!=null)
            .ThenByDescending(r=>kind=="suggested" && r.ComparePath!=null)
            .ThenByDescending(r=>kind=="suggested" && r.Reason?.StartsWith("Sample",StringComparison.Ordinal)==true)
            .ThenByDescending(r=>r.ArchiveSize).ThenBy(r=>r.FolderPath,StringComparer.Ordinal).ToList();
    }

    private static string Sample(SafeFileHandle input,long length)
    {
        int block = (int)Math.Min(length,16384);
        byte[] buffer = new byte[3*block];
        Read(input,buffer.AsSpan(0,block),0);
        Read(input,buffer.AsSpan(block,block),(length-block)/2);
        Read(input,buffer.AsSpan(2*block,block),length-block);
        return Convert.ToHexString(SHA256.HashData(buffer));
    }
    private static void Read(SafeFileHandle file,Span<byte> data,long offset)
    {
        while (data.Length>0)
        {
            var n = RandomAccess.Read(file,data,offset);
            if (n==0) throw new IOException("A file changed. Scan again.");
            data=data[n..];
            offset+=n;
        }
    }

    // Open targets exclusively, pin retained files against changes, and verify the whole
    // batch before committing any removal. Delete by the reviewed handle, never by a new path lookup.
    internal static void Remove(string root,CleanupItem[] rows,CancellationToken ct,bool quarantine=false)
    {
        if (rows.Length is < 1 or > 100) throw new ArgumentException("Review up to 100 media files at a time.");
        var selected = rows.Select(x=>x.FolderPath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (rows.Any(r=>r.ComparePath!=null && selected.Contains(r.ComparePath)))
            throw new ArgumentException("Choose which edition to keep.");
        var targets = new List<SafeFileHandle>();
        var retained = new Dictionary<string,SafeFileHandle>(StringComparer.OrdinalIgnoreCase);
        byte[] left = new byte[1024*1024], right = new byte[left.Length];
        try
        {
            foreach (var row in rows)
            {
                ct.ThrowIfCancellationRequested();
                var target = Open(root,row.FolderPath,true);
                targets.Add(target);
                if (!GetFileInformationByHandle(target,out var info) || info.Length!=row.ArchiveSize ||
                    info.Modified!=row.NewestUtc || info.Created!=row.CreatedUtc)
                    throw new IOException("The selected file changed. Scan again.");
                if (row.ComparePath is { } other && !retained.ContainsKey(other))
                {
                    var alternative=Open(root,other,false);
                    retained.Add(other,alternative);
                    if (RandomAccess.GetLength(alternative)!=row.CompareSize) throw new IOException("The other edition changed.");
                }
                if (row.KeepPath is not { } path) continue;
                if (!retained.TryGetValue(path,out var source))
                    retained.Add(path,source=Open(root,path,false));
                if (RandomAccess.GetLength(source)!=row.ArchiveSize) throw new IOException("The retained copy changed.");
                for (long offset=0;offset<row.ArchiveSize;offset+=left.Length)
                {
                    ct.ThrowIfCancellationRequested();
                    int count=(int)Math.Min(left.Length,row.ArchiveSize-offset);
                    Read(target,left.AsSpan(0,count),offset);
                    Read(source,right.AsSpan(0,count),offset);
                    if (!left.AsSpan(0,count).SequenceEqual(right.AsSpan(0,count)))
                        throw new IOException("Different file contents. Both copies were kept.");
                }
            }
            var protection = CompanionReport.Protected();
            if (rows.Any(row=>CompanionReport.Matches(row.FolderPath,protection)))
                throw new ArgumentException("A selection is now protected.");
            for (var i=0;i<targets.Count;i++)
            {
                ct.ThrowIfCancellationRequested();
                var handle=targets[i];
                if (quarantine) { Hold(root,rows[i],handle); continue; }
                int delete = 1;
                if (!SetFileInformationByHandle(handle,4,ref delete,sizeof(int)))
                    throw new IOException("The PC could not delete a file. Rescan to check remaining items.");
            }
        }
        finally
        {
            foreach (var h in targets) h.Dispose();
            foreach (var h in retained.Values) h.Dispose();
        }
    }
    private static SafeFileHandle Open(string root,string path,bool delete)
    {
        if (!AutomationLocalPathPolicy.WithinRoot(root,path) || !File.Exists(path))
            throw new IOException("A cleanup file is unavailable.");
        const uint read=0x80000000, remove=0x10000, existing=3, noFollow=0x00200000;
        var handle=CreateFileW(path,delete ? read|remove : read,delete ? 0u : 1u,IntPtr.Zero,existing,noFollow,IntPtr.Zero);
        if (!handle.IsInvalid && GetFileInformationByHandle(handle,out var info) && info.Links==1 &&
            (info.Attributes & (Excluded | FileAttributes.Directory))==0 &&
            (!delete || (info.Attributes & FileAttributes.ReadOnly)==0) &&
            AutomationLocalPathPolicy.WithinRoot(root,path)) return handle;
        handle.Dispose();
        throw new IOException("File busy, linked or read-only. Close it and scan again.");
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Info
    {
        internal FileAttributes Attributes;
        internal uint CreationLow,CreationHigh,AccessLow,AccessHigh,WriteLow,WriteHigh,Volume,SizeHigh,SizeLow,Links,IndexHigh,IndexLow;
        internal readonly long Length => ((long)SizeHigh<<32)|SizeLow;
        internal readonly DateTime Modified => DateTime.FromFileTimeUtc(((long)WriteHigh<<32)|WriteLow);
        internal readonly DateTime Created => DateTime.FromFileTimeUtc(((long)CreationHigh<<32)|CreationLow);
    }
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,ExactSpelling=true)]
    private static extern SafeFileHandle CreateFileW(string path,uint access,uint share,IntPtr security,uint creation,uint flags,IntPtr template);
    [DllImport("kernel32.dll")]
    private static extern bool GetFileInformationByHandle(SafeFileHandle file,out Info info);
    [DllImport("kernel32.dll")]
    private static extern bool SetFileInformationByHandle(SafeFileHandle file,int kind,ref int value,int size);
}
