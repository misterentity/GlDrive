using System.IO;
using GlDrive.Services.Automation;
using GlDrive.Services.Remote;
using SharpCompress.Archives;
using SharpCompress.Readers;
using Serilog;

namespace GlDrive.Downloads.ArchiveExtraction;

internal sealed class VerifiedArchive
{
    internal record Part(string Path,long Bytes,DateTime Created,DateTime Modified);
    private readonly string _first;
    private readonly Part[] _parts;

    internal VerifiedArchive(string path,CancellationToken ct)
    {
        _first=Path.GetFullPath(path);
        var check=ArchiveCheck.Inspect([_first],ct).Single();
        if(!check.Passed) throw new InvalidDataException(check.Summary+" · "+check.Detail);
        _parts=Snapshot();
        if(_parts.Length!=check.Parts || _parts.Sum(p=>p.Bytes)!=check.Bytes)
            throw new IOException("Archive volumes changed. Check the download and retry.");
    }

    private Part[] Snapshot()=>VolumeSetReadiness.DiscoverVolumes(_first)
        .Select(f=>new Part(f.FullName,f.Length,f.CreationTimeUtc,f.LastWriteTimeUtc))
        .OrderBy(p=>p.Path,StringComparer.OrdinalIgnoreCase).ToArray();

    // Only an explicit delete-after-extract request reaches this method. Keep
    // output handles locked through disposition and never re-enumerate for deletion.
    internal bool Cleanup(string output,string password,CancellationToken ct)
    {
        List<FileStream> held=[];
        try
        {
            if(!_parts.SequenceEqual(Snapshot())) return false;
            var options=new ReaderOptions { Password=string.IsNullOrEmpty(password)?null:password };
            var volumes=ArchiveVolumes.TryDiscoverRarVolumes(_first);
            if(_parts.Length>1 && (volumes==null || !volumes.Select(f=>f.FullName).ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(_parts.Select(p=>p.Path))))
                return false;
            var paths=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var buffer=new byte[131072];
            var actual=new byte[buffer.Length];
            using(var archive=volumes is {Count:>1}?ArchiveFactory.OpenArchive(volumes,options):ArchiveFactory.OpenArchive(_first,options))
            {
                foreach(var entry in archive.Entries.Where(e=>!e.IsDirectory))
                {
                    ct.ThrowIfCancellationRequested();
                    if(string.IsNullOrWhiteSpace(entry.Key) || entry.Key.Contains(':') || entry.LinkTarget!=null) return false;
                    var file=Path.GetFullPath(Path.Combine(output,entry.Key));
                    if(!AutomationLocalPathPolicy.WithinRoot(output,file) || !paths.Add(file) || paths.Count>4096 ||
                        _parts.Any(p=>StringComparer.OrdinalIgnoreCase.Equals(p.Path,file))) return false;
                    var disk=new FileStream(file,FileMode.Open,FileAccess.Read,FileShare.Read);
                    held.Add(disk);
                    if(entry.Size<0 || disk.Length!=entry.Size) return false;
                    using var source=entry.OpenEntryStream();
                    int n;
                    while((n=source.Read(buffer))>0)
                    {
                        ct.ThrowIfCancellationRequested();
                        disk.ReadExactly(actual.AsSpan(0,n));
                        if(!actual.AsSpan(0,n).SequenceEqual(buffer.AsSpan(0,n))) return false;
                    }
                    if(disk.Position!=disk.Length) return false;
                }
            }
            if(held.Count==0 || !_parts.SequenceEqual(Snapshot())) return false;
            var protectedTitles=CompanionReport.Protected();
            if(_parts.Any(p=>CompanionReport.Matches(p.Path,protectedTitles))) return false;
            return MediaCleanup.RemoveVerifiedParts(Path.GetDirectoryName(_first)!,_parts,ct);
        }
        catch(OperationCanceledException) { throw; }
        catch(Exception ex) { Log.Warning(ex,"Could not verify archive output for cleanup"); return false; }
        finally { foreach(var file in held) file.Dispose(); }
    }
}
