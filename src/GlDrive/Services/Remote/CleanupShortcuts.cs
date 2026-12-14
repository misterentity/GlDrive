using System.IO;
using System.Text.Json;
using GlDrive.Services.Automation;

namespace GlDrive.Services.Remote;

// A shortcut only stores scan inputs. Never persist selections or a deletion request.
internal sealed record CleanupShortcut(string Id, string Name, string Root, string Kind, int Days, int Minimum, string Query);

internal sealed class CleanupShortcuts(string file)
{
    internal static readonly CleanupShortcuts Shared = new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),"GlDrive","cleanup-scans.json"));
    private readonly Lock _gate = new();

    private CleanupShortcut[] All() => File.Exists(file)
        ? JsonSerializer.Deserialize<CleanupShortcut[]>(File.ReadAllBytes(file)) ?? throw new InvalidDataException()
        : [];

    private static bool Allowed(string path,string[]? roots) => roots == null ||
        roots.Any(r=>AutomationLocalPathPolicy.WithinRoot(r,path));

    internal CleanupShortcut[] List(string[]? roots = null)
    {
        lock (_gate) return All().Where(s=>Allowed(s.Root,roots)).OrderBy(s=>s.Name,StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private void Write(IEnumerable<CleanupShortcut> rows)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        string temp = file+"."+Guid.NewGuid().ToString("N")+".tmp";
        try
        {
            File.WriteAllBytes(temp,JsonSerializer.SerializeToUtf8Bytes(rows.ToArray()));
            File.Move(temp,file,true);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    internal CleanupShortcut Save(string name,string root,string kind,int days,int minimum,string query,string[]? roots = null)
    {
        name = name.Trim();
        query = query.Trim();
        if (name.Length is < 1 or > 60 || query.Length > 160 || name.Any(char.IsControl) || query.Any(char.IsControl) ||
            (!MediaCleanup.Supports(kind) && kind is not ("archives" or "empty" or "cache")) || days is not (0 or 1 or 7 or 30 or 90 or 180 or 365) ||
            minimum is not (0 or 100 or 1024 or 5120) || kind == "empty" && minimum != 0 ||
            !Path.IsPathFullyQualified(root) || !Directory.Exists(root) || !Allowed(root,roots) ||
            !AutomationLocalPathPolicy.WithinRoot(root,root))
            throw new ArgumentException("Choose a valid name, location and cleanup filters.");
        lock (_gate)
        {
            var existing = All();
            if (existing.Length >= 40) throw new ArgumentException("Remove an old scan before saving another.");
            if (existing.Any(x=>x.Name.Equals(name,StringComparison.OrdinalIgnoreCase)))
                throw new ArgumentException("Choose a different scan name.");
            var item = new CleanupShortcut(Guid.NewGuid().ToString("N"),name,Path.GetFullPath(root),kind,days,minimum,query);
            Write(existing.Append(item));
            return item;
        }
    }

    internal bool Forget(string id,string[]? roots = null)
    {
        lock (_gate)
        {
            var entries = All();
            if (!entries.Any(x=>x.Id==id && Allowed(x.Root,roots))) return false;
            Write(entries.Where(x=>x.Id!=id));
            return true;
        }
    }
}
