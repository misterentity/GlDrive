using System.IO;
using GlDrive.Services.Automation;
using GlDrive.Util;

namespace GlDrive.Downloads.ArchiveExtraction;

internal sealed record ArchiveCheck(string Path, bool Passed, string Summary, string Detail, int Parts, long Bytes)
{
    internal static ArchiveCheck[] Inspect(IEnumerable<string> paths,CancellationToken ct)
    {
        var batch = paths.Distinct(StringComparer.Ordinal).ToArray();
        if (batch.Length is < 1 or > 100) throw new ArgumentException("Check 1 to 100 archives at a time.");
        return batch.Select(path=>Read(path,ct)).ToArray();
    }

    private static ArchiveCheck Read(string path,CancellationToken ct)
    {
        int count = 0;
        long bytes = 0;
        ArchiveCheck Error(string issue,string hint) => new(path,false,issue,hint,count,bytes);
        try
        {
            ct.ThrowIfCancellationRequested();
            var file = new FileInfo(path);
            if (file.DirectoryName is not string dir || !File.Exists(path))
                return Error("Missing file","Restore the first volume or remove this queue entry.");
            if (!ArchiveVolumes.IsFirstVolume(path) || !AutomationLocalPathPolicy.WithinRoot(dir,path))
                return Error("Check source","Choose a supported first volume in a folder without links.");
            var parts = VolumeSetReadiness.DiscoverVolumes(path);
            foreach (var part in parts)
            {
                ct.ThrowIfCancellationRequested();
                if ((part.Attributes & FileAttributes.ReparsePoint) != 0)
                    return Error("Linked part",part.Name);
                using var stream = File.Open(part.FullName,FileMode.Open,FileAccess.Read,FileShare.Read);
                if (stream.Length == 0) return Error("Empty part",part.Name+" · wait for the transfer to finish.");
                bytes += stream.Length;
                count++;
            }
            if (file.Extension.Equals(".rar",StringComparison.OrdinalIgnoreCase))
            {
                // Bound sidecar reads and skip links. The declarations are filenames, never paths to open.
                long remaining = 4*1024*1024;
                var declared = new List<string>();
                foreach (var sfv in file.Directory!.EnumerateFiles("*.sfv"))
                {
                    ct.ThrowIfCancellationRequested();
                    if ((sfv.Attributes & FileAttributes.ReparsePoint) != 0 || (remaining -= sfv.Length) < 0)
                        return Error("Check SFV","A linked or oversized checksum list could not be checked.");
                    using var stream = File.Open(sfv.FullName,FileMode.Open,FileAccess.Read,FileShare.Read);
                    using var reader = new StreamReader(stream);
                    while (reader.ReadLine() is string raw)
                    {
                        var text = raw.Trim();
                        if (text.StartsWith(';') || text.Length < 10 || !char.IsWhiteSpace(text[^9]) || !text[^8..].All(Uri.IsHexDigit)) continue;
                        declared.Add(text[..^8].TrimEnd());
                    }
                }
                var missing = VolumeSetReadiness.CountMissingVolumes(System.IO.Path.GetFileNameWithoutExtension(path),parts.Select(p=>p.Name),declared);
                if (missing > 0) return Error($"{missing} missing", "A volume number or SFV entry is missing. Finish downloading the set and check again.");
            }
            return new(path,true,"Readable",$"{count} part(s) · {ByteFormat.Compact(bytes)} · No known gaps",count,bytes);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return Error("Busy or unreadable","Wait for active writes to finish and check folder permissions.");
        }
    }
}
