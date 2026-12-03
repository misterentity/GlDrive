using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Serilog;

namespace GlDrive.Config;

/// <summary>
/// Settings no longer hold secrets, but hand-made and automatic copies taken by older builds
/// still do. This only reports them: the files belong to the user and are never changed.
/// </summary>
internal static class PlaintextSecretCopies
{
    private const int MaxFiles = 500;
    private const long MaxBytes = 8 * 1024 * 1024;
    private static IReadOnlyList<string> _found = [];
    internal static IReadOnlyList<string> Found => Volatile.Read(ref _found);

    internal static void Start(string directory)
    {
        using (ExecutionContext.IsFlowSuppressed() ? default : ExecutionContext.SuppressFlow())
            _ = Task.Run(() =>
            {
                var found = Scan(directory);
                Volatile.Write(ref _found, found);
                if (found.Count > 0)
                    Log.Warning("{Count} old settings copies in {Directory} still contain secrets in plain text: {Files}. " +
                        "The app does not use them and will not delete them; remove them once you no longer need them",
                        found.Count, directory, string.Join(", ", found.Take(20)));
            });
    }

    internal static IReadOnlyList<string> Scan(string directory)
    {
        var found = new List<string>();
        try
        {
            if (!Directory.Exists(directory)) return found;
            foreach (var path in Directory.EnumerateFiles(directory).Where(IsCopy).Take(MaxFiles))
                try
                {
                    if (new FileInfo(path).Length <= MaxBytes && HoldsSecrets(File.ReadAllText(path)))
                        found.Add(Path.GetFileName(path));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return found;
    }

    private static bool IsCopy(string path)
    {
        var name = Path.GetFileName(path);
        return name.StartsWith("appsettings", StringComparison.OrdinalIgnoreCase) &&
            !name.Equals("appsettings.json", StringComparison.OrdinalIgnoreCase) && !name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase);
    }

    internal static bool HoldsSecrets(string text)
    {
        try
        {
            if (JsonNode.Parse(text.TrimStart('\uFEFF')) is not JsonObject root) return false;
            static bool Filled(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) && text.Length > 0;
            if (root["controlApi"] is JsonObject control && Filled(control["token"])) return true;
            if (root["downloads"] is JsonObject downloads && (Filled(downloads["omdbApiKey"]) || Filled(downloads["tmdbApiKey"]))) return true;
            return root["servers"] is JsonArray servers && servers.OfType<JsonObject>().Any(server =>
                server["irc"] is JsonObject irc && irc["channels"] is JsonArray channels &&
                channels.OfType<JsonObject>().Any(channel => Filled(channel["key"])));
        }
        catch (JsonException)
        {
            // A copy preserved because it would not parse can still carry the fields.
            return Regex.IsMatch(text, "\"(token|key|omdbApiKey|tmdbApiKey)\"\\s*:\\s*\"[^\"]+\"", RegexOptions.IgnoreCase);
        }
    }
}
