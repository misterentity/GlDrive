using System.Text.Json;
using System.Text.RegularExpressions;

namespace GlDrive.Services.Alerts;

/// <summary>Turns the already redacted outbound payload into a readable phone notification. Adds no new data.</summary>
internal sealed record NtfyMessage(string Title, string Body, string Priority, string Click)
{
    internal static NtfyMessage From(string payload)
    {
        var rows = new List<Dictionary<string, string>>();
        try
        {
            foreach (var line in payload.Split('\n', StringSplitOptions.RemoveEmptyEntries))
                rows.Add(JsonSerializer.Deserialize<Dictionary<string, string>>(line) ?? []);
        }
        catch (JsonException) { rows.Clear(); }
        if (rows.Count == 0) return new("GlDrive", payload, "default", Link("alerts"));
        if (rows.Count > 1)
            return new("GlDrive daily summary", string.Join("\n", rows.Select(row => Describe(row))), "default", Link("alerts"));
        var only = rows[0];
        var kind = Value(only, "kind");
        if (kind == nameof(AlertKind.ApprovalRequired))
            return new("Approval needed", "Your PC is waiting for a decision. Open GlDrive Remote to review it before it expires.", "high", Link("approvals"));
        if (kind == nameof(AlertKind.Test))
            return new("GlDrive test", "Alerts from your PC are working.", "default", Link("alerts"));
        return new("GlDrive: " + Label(kind), Describe(only, withKind: false),
            Value(only, "severity") == nameof(AlertSeverity.Error) ? "high" : "default", Link("alerts"));
    }

    private static string Describe(Dictionary<string, string> row, bool withKind = true)
    {
        var parts = new[] { withKind ? Label(Value(row, "kind")) : "", Value(row, "server"), Value(row, "release") }
            .Where(part => part.Length > 0).ToArray();
        return parts.Length > 0 ? string.Join(" · ", parts) : "Open GlDrive Remote for details.";
    }

    private static string Value(Dictionary<string, string> row, string name) => row.GetValueOrDefault(name) ?? "";
    private static string Label(string kind) => kind switch
    {
        "" or nameof(AlertKind.General) => "Alert",
        nameof(AlertKind.AnnounceSilent) => "Announce channel quiet",
        nameof(AlertKind.AnnounceRecovered) => "Announce channel active again",
        nameof(AlertKind.OwnNuke) or nameof(AlertKind.OwnedReleaseNuke) => "Release nuked",
        _ => Regex.Replace(kind, "(?<=[a-z])(?=[A-Z])", " ") is var words ? words[..1] + words[1..].ToLowerInvariant() : kind
    };
    private static string Link(string page) => "gldrive://open/" + page;
}
