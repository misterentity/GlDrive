using System.IO;
using GlDrive.Downloads;
using GlDrive.Services.Remote;
using GlDrive.UI;
using GlDrive.Util;

namespace GlDrive.Services.Automation;

internal static class CleanupPlan
{
    private static readonly HashSet<string> Media = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mkv", ".avi", ".mp4", ".m4v", ".wmv", ".ts", ".m2ts", ".mpg", ".mpeg",
        ".mov", ".flv", ".webm", ".vob", ".iso", ".mp3", ".flac", ".wav", ".ogg", ".aac", ".m4a", ".wma"
    };

    internal static List<CleanupItem> Scan(string root, string kind, CancellationToken ct)
        => Scan(root,kind,ct,out _);

    internal static List<CleanupItem> Scan(string root,string kind,CancellationToken ct,out bool partial)
    {
        partial = false;
        if (!MediaCleanup.Supports(kind) && kind is not ("archives" or "empty" or "cache")) throw new ArgumentException("Unknown cleanup category");
        if (!Path.IsPathFullyQualified(root) || !Directory.Exists(root) || !AutomationLocalPathPolicy.WithinRoot(root,root))
            throw new ArgumentException("Choose a local folder without links.");
        root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        if (MediaCleanup.Supports(kind)) return MediaCleanup.Scan(root,kind,Media,ct,out partial);
        var protectedNames = CompanionReport.Protected();
        var results = new List<CleanupItem>();
        var directories = Directory.EnumerateDirectories(root, "*", new EnumerationOptions
        {
            RecurseSubdirectories = true, IgnoreInaccessible = true, MaxRecursionDepth = 5,
            AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.System | FileAttributes.Hidden
        });
        foreach (var folder in directories.Prepend(root))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var entries = new List<string>();
                var stamps = new List<string>();
                long bytes = 0;
                var newest = DateTime.MinValue;
                int media = 0;
                if (kind == "empty")
                {
                    // Include hidden entries in this check. Never remove the selected root or a tree.
                    if (folder == root || Directory.EnumerateFileSystemEntries(folder).Any()) continue;
                    entries.Add(folder);
                    newest = Directory.GetLastWriteTimeUtc(folder);
                    stamps.Add($"{folder}|{newest.Ticks}");
                }
                else
                {
                    foreach (var file in new DirectoryInfo(folder).EnumerateFiles())
                    {
                        ct.ThrowIfCancellationRequested();
                        if ((file.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                        if (kind == "cache")
                        {
                            if (!file.Name.Equals("Thumbs.db", StringComparison.OrdinalIgnoreCase) &&
                                !file.Name.Equals(".DS_Store", StringComparison.OrdinalIgnoreCase)) continue;
                        }
                        else
                        {
                            // ISO images can be the primary media. Never offer them for removal.
                            if (Media.Contains(file.Extension)) { media++; continue; }
                            if (!ArchiveExtractor.IsArchiveFile(file.Name)) continue;
                        }
                        entries.Add(file.FullName);
                        stamps.Add($"{file.FullName}|{file.Length}|{file.LastWriteTimeUtc.Ticks}");
                        bytes += file.Length;
                        if (file.LastWriteTimeUtc > newest) newest = file.LastWriteTimeUtc;
                    }
                }
                if (entries.Count == 0 || kind == "archives" && media == 0) continue;
                var blocked = entries.Any(path => CompanionReport.Matches(path,protectedNames));
                results.Add(new CleanupItem
                {
                    FolderPath = folder, FolderName = Path.GetFileName(folder), ArchiveFiles = entries,
                    ArchiveCount = entries.Count, ArchiveSize = bytes, SizeText = ByteFormat.Compact(bytes),
                    Revision = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                        System.Text.Encoding.UTF8.GetBytes(string.Join("\n",stamps.Order(StringComparer.Ordinal))))),
                    MediaCount = media, NewestUtc = newest, ProtectedTitle = blocked,
                    Status = blocked ? "Protected" : "Pending"
                });
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* inaccessible or changing folder */ }
        }
        return results.OrderByDescending(i => i.ArchiveSize).ThenBy(i => i.FolderPath, StringComparer.OrdinalIgnoreCase).ToList();
    }

    internal static string[] Remove(string root, string kind, IEnumerable<string> selected, CancellationToken ct, string[]? revisions = null, bool quarantine = false)
    {
        var targets = selected.Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (targets.Length is < 1 or > 1000) throw new ArgumentException("Select 1 to 1000 items.");
        if (quarantine && !MediaCleanup.Supports(kind)) throw new ArgumentException("Only media can be quarantined.");
        var reviewed = revisions?.ToHashSet(StringComparer.Ordinal);
        var scan = Scan(root,kind,ct);
        if (MediaCleanup.Supports(kind))
        {
            if (reviewed == null || reviewed.Count != targets.Length)
                throw new ArgumentException("Media deletion requires one reviewed revision per file.");
            var byPath = scan.Where(r=>!r.ProtectedTitle && reviewed.Contains(r.Revision))
                .ToDictionary(r=>r.FolderPath,StringComparer.Ordinal);
            var rows = targets.Select(t=>byPath.TryGetValue(t,out var row) ? row :
                throw new ArgumentException("A selected file changed or is protected. Scan again.")).ToArray();
            MediaCleanup.Remove(root,rows,ct,quarantine);
            return targets;
        }
        var eligible = scan.Where(row => !row.ProtectedTitle && (reviewed == null || reviewed.Contains(row.Revision)))
            .SelectMany(row => row.ArchiveFiles).ToHashSet(StringComparer.Ordinal);
        foreach (var target in targets)
            if (!eligible.Contains(target) || !AutomationLocalPathPolicy.WithinRoot(root,target))
                throw new ArgumentException("A selection changed, is protected or is no longer eligible. Scan again.");
        foreach (var target in targets)
        {
            ct.ThrowIfCancellationRequested();
            if (!AutomationLocalPathPolicy.WithinRoot(root,target) || CompanionReport.Matches(target, CompanionReport.Protected()))
                throw new IOException("Cleanup path or protection changed. Scan again.");
            if (kind == "empty") Directory.Delete(target,recursive:false);
            else if (ApplicationAutomation.IsContainedRegularFile(root,target)) File.Delete(target);
            else throw new IOException("File changed during cleanup. Scan again.");
        }
        return targets;
    }
}
