using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using GlDrive.Services.Remote;
using GlDrive.UI;
using Microsoft.Win32.SafeHandles;

namespace GlDrive.Services.Automation;

internal static partial class MediaCleanup
{
    private static readonly string Receipts=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),"GlDrive","recovery");
    internal sealed record Receipt(Guid Id,string Root,string Original,long Bytes,long Modified,uint Volume,uint High,uint Low,DateTime HeldUtc)
    {
        internal string Stored => Path.Combine(Path.GetDirectoryName(Original)!,Id.ToString("N")+".glhold");
    }
    private static string Record(Guid id) => Path.Combine(Receipts,id.ToString("N")+".json");

    internal static bool RemoveVerifiedParts(string root,Downloads.ArchiveExtraction.VerifiedArchive.Part[] parts,CancellationToken ct)
    {
        List<SafeFileHandle> handles=[];
        try
        {
            foreach(var part in parts)
            {
                ct.ThrowIfCancellationRequested();
                var handle=Open(root,part.Path,true);
                handles.Add(handle);
                if(!GetFileInformationByHandle(handle,out var info) || info.Modified!=part.Modified ||
                    info.Created!=part.Created || info.Length!=part.Bytes) return false;
            }
            ct.ThrowIfCancellationRequested();
            int delete=1;
            foreach(var handle in handles)
                if(!SetFileInformationByHandle(handle,4,ref delete,sizeof(int))) return false;
            return true;
        }
        finally { foreach(var handle in handles) handle.Dispose(); }
    }
    private static void Hold(string root,CleanupItem row,SafeFileHandle handle)
    {
        if (!GetFileInformationByHandle(handle,out var info)) throw new IOException("Unable to lock this item.");
        var entry=new Receipt(Guid.NewGuid(),Path.GetFullPath(root),row.FolderPath,info.Length,info.Modified.Ticks,
            info.Volume,info.IndexHigh,info.IndexLow,DateTime.UtcNow);
        Directory.CreateDirectory(Receipts);
        // Save the recovery path before changing the name, so an interruption never loses it.
        using (var stream=new FileStream(Record(entry.Id),FileMode.CreateNew,FileAccess.Write,FileShare.None))
        {
            JsonSerializer.Serialize(stream,entry);
            stream.Flush(true);
        }
        try { Rename(handle,entry.Root,entry.Stored); }
        catch { File.Delete(Record(entry.Id)); throw; }
    }

    internal static Receipt[] Held(string root)
    {
        if (!Directory.Exists(Receipts)) return [];
        var results=new List<Receipt>();
        foreach (var path in Directory.EnumerateFiles(Receipts,"*.json"))
        {
            if (!Guid.TryParseExact(Path.GetFileNameWithoutExtension(path),"N",out var id)) continue;
            try
            {
                var entry=ReadReceipt(id,root);
                if (entry!=null) results.Add(entry);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or JsonException) {}
        }
        return results.OrderByDescending(r=>r.HeldUtc).ToArray();
    }

    private static Receipt? ReadReceipt(Guid id,string root)
    {
        var file=Record(id);
        if (!File.Exists(file) || new FileInfo(file).Length>65536 || !AutomationLocalPathPolicy.WithinRoot(Receipts,file)) return null;
        var item=JsonSerializer.Deserialize<Receipt>(File.ReadAllBytes(file));
        if (item==null || item.Id!=id || !Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)).Equals(
            Path.TrimEndingDirectorySeparator(item.Root),StringComparison.OrdinalIgnoreCase) ||
            !AutomationLocalPathPolicy.WithinRoot(root,item.Original) || !AutomationLocalPathPolicy.WithinRoot(root,item.Stored)
            || !File.Exists(item.Stored)) return null;
        return item;
    }

    internal static void Recover(string root,Guid id,bool purge)
    {
        var item=ReadReceipt(id,root) ?? throw new IOException("Missing or invalid quarantine receipt. Refresh this folder.");
        if (purge && CompanionReport.Matches(item.Original,CompanionReport.Protected())) throw new IOException("This title is protected.");
        using (var handle=Open(root,item.Stored,true))
        {
            if (!GetFileInformationByHandle(handle,out var info) || info.Length!=item.Bytes || info.Modified.Ticks!=item.Modified ||
                info.Volume!=item.Volume || info.IndexHigh!=item.High || info.IndexLow!=item.Low)
                throw new IOException("Quarantined file changed. No action taken.");
            if (purge)
            {
                int delete=1;
                if (!SetFileInformationByHandle(handle,4,ref delete,sizeof(int))) throw new IOException("Cannot remove this file.");
            }
            else Rename(handle,root,item.Original);
        }
        File.Delete(Record(id));
    }

    // FILE_RENAME_INFO with ReplaceIfExists=false. Use the exclusive, validated file
    // handle for the same-directory rename. No copy/delete fallback on failure.
    private static void Rename(SafeFileHandle handle,string root,string destination)
    {
        if (!AutomationLocalPathPolicy.WithinRoot(root,destination) || File.Exists(destination) || Directory.Exists(destination))
            throw new IOException("Destination unavailable or already occupied. Nothing overwritten.");
        var name=Encoding.Unicode.GetBytes(Path.GetFullPath(destination));
        int offset=2*IntPtr.Size;
        byte[] data=new byte[offset+4+name.Length+IntPtr.Size];
        BitConverter.GetBytes(name.Length).CopyTo(data,offset);
        name.CopyTo(data,offset+4);
        if (!RenameByHandle(handle,3,data,data.Length)) throw new IOException("The PC could not rename the file. Check permissions or a conflicting path.");
    }

    [DllImport("kernel32.dll", EntryPoint="SetFileInformationByHandle",ExactSpelling=true)]
    private static extern bool RenameByHandle(SafeFileHandle file,int kind,byte[] data,int length);
}
