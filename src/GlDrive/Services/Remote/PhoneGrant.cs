using GlDrive.Services.Automation;
using System.Text.Json;

namespace GlDrive.Services.Remote;

// Created only from a verified device session. A control API bearer cannot construct this grant.
internal sealed class PhoneGrant(Phone device, RemoteState state, string[] roots, CancellationToken session,
    Func<string, JsonElement, string, CancellationToken, Task<bool>> approve)
{
    public bool Limited => device.Limited;
    public AutomationPrincipal Principal => new("phone-" + device.Id, device.Name,
        Limited ? AutomationCapability.Observe | AutomationCapability.Operate : (AutomationCapability)63,
        [], !Limited, AllowedLocalRoots: roots) { Phone = this };
    public Task<bool> Approve(string name, JsonElement args, string description, CancellationToken ct)
        => approve(name, args, description, ct);

    internal static bool Supported(string name)
    {
        if (name.StartsWith("ui.", StringComparison.Ordinal) || name.StartsWith("installer.", StringComparison.Ordinal)
            || name.StartsWith("irc.key", StringComparison.Ordinal) || name.StartsWith("player.", StringComparison.Ordinal)
            || name.StartsWith("certificate", StringComparison.Ordinal) || name.StartsWith("cert.", StringComparison.Ordinal)
            || name is "extractor.settings") return false;
        return true;
    }
    public bool Visible(AutomationToolDefinition tool)
    {
        var name = tool.Name;
        if (!Supported(name) || Limited && (name.StartsWith("companion.",StringComparison.Ordinal) || name.StartsWith("approvals.",StringComparison.Ordinal) ||
            name is "problems.preview" or "problems.fix" or "app.restart" or "plex.control" or "plex.activity" or "plex.find_titles" or "spread.queue_batch")) return false;
        if (!Limited) return true;
        var risk = AutomationRiskPolicy.Classify(tool, JsonSerializer.SerializeToElement(new {}));
        return !risk.Destructive && (risk.Required & ~Principal.Capabilities) == 0 && name != "credentials_manage";
    }
    internal AutomationRisk Authorize(AutomationToolDefinition tool, JsonElement arguments, AutomationRisk risk)
    {
        if (session.IsCancellationRequested || !state.Options.Enabled ||
            !state.Devices.Any(p => p.Id == device.Id && p.Limited == device.Limited && p.Key.SequenceEqual(device.Key)))
            throw new AutomationDeniedException("This session has ended.");
        if (!Visible(tool) || (risk.Required & ~Principal.Capabilities) != 0 || Limited && risk.Destructive ||
            AutomationRiskPolicy.ChangesLegacyAuthority(tool.Name, arguments) ||
            ProtectedPath(tool.Name,arguments) ||
            arguments.TryGetProperty("includeSecrets", out var value) && value.ValueKind == JsonValueKind.True)
            throw new AutomationDeniedException("This operation is outside the device scope.");
        if (tool.Name is "cleanup.delete" or "companion.hold")
        {
            var protectedTitles = CompanionReport.Protected();
            if (arguments.GetProperty("files").EnumerateArray().Any(x =>
                CompanionReport.Matches(System.IO.Path.GetFullPath(x.GetString()!),protectedTitles)))
                throw new AutomationDeniedException("A selected archive belongs to a protected title.");
        }
        // ExtractorAutomation validates both the saved queue and destination at approval and execution.
        if (tool.Name != "extractor.start") AutomationLocalPathPolicy.Enforce(tool.Name, arguments, roots);
        if (risk.ApprovalReason == null && (risk.Destructive || tool.Destructive || tool.Name is "config_snapshot_create" ||
            (risk.Required & (AutomationCapability.Secrets | AutomationCapability.Configure | AutomationCapability.RemoteAdmin)) != 0))
            return risk with { ApprovalReason = "Approve " + tool.Name, ApprovalKind = AutomationApprovalKind.Dangerous };
        return risk;
    }
    internal void CheckPaths(IEnumerable<string> paths)
    {
        if (paths.Any(path=>!roots.Any(root=>AutomationLocalPathPolicy.WithinRoot(root,path))))
            throw new AutomationDeniedException("An extraction path is outside the configured roots.");
    }
    internal static bool ProtectedPath(string name, JsonElement args)
    {
        static bool Blocked(string? path) => string.IsNullOrEmpty(path) ||
            path.Split('/').Skip(1).FirstOrDefault()?.ToLowerInvariant() is "controlapi" or "remoteaccess";
        if (name == "config_lease" && args.TryGetProperty("pointer",out var pointer)) return Blocked(pointer.GetString());
        return name is "config_patch" or "config_preview" && args.TryGetProperty("operations",out var operations) &&
            operations.EnumerateArray().Any(op => !op.TryGetProperty("path",out var path) || Blocked(path.GetString()));
    }
}
