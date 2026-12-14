using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Threading;
using GlDrive.Downloads.ArchiveExtraction;

namespace GlDrive.Services.Automation;

public sealed class ExtractorAutomation : IAutomationModule, IAutomationApprovalBinding
{
    private static object Schema(object properties, params string[] required) => new { type = "object", properties, required, additionalProperties = false };
    public IReadOnlyList<AutomationToolDefinition> Tools { get; } =
    [
        AutomationToolDefinition.Create("extractor.state", "Inspect archive queue, progress, watch folders and extractor settings. Initializes the existing desktop extractor if needed.", Schema(new { })),
        AutomationToolDefinition.Create("extractor.check","Check pending archives for unreadable or empty volumes, RAR sequence gaps and missing SFV entries. No extraction or checksum verification.",
            Schema(new { paths = new { type = "array", minItems = 1, maxItems = 100, items = new { type = "string", maxLength = 4096 } } }, "paths"),true),
        AutomationToolDefinition.Create("extractor.add", "Add existing absolute archive or directory paths to the extraction queue.", Schema(new { paths = new { type = "array", minItems = 1, maxItems = 100, items = new { type = "string", maxLength = 4096 } } }, "paths")),
        AutomationToolDefinition.Create("extractor.remove", "Remove one archive from the queue without deleting its file.", Schema(new { path = new { type = "string" } }, "path")),
        AutomationToolDefinition.Create("extractor.clear", "Clear the extraction queue or just completed rows without deleting files.", Schema(new { completedOnly = new { type = "boolean" } })),
        AutomationToolDefinition.Create("extractor.start", "Extract all pending archives or selected queued paths. Optional one-run destination, keepSources and conflict (0 overwrite, 1 skip, 2 rename). Read extractor.state first. Returns final archive statuses; check errors. Long work returns jobId.", Schema(new { password = new { type = "string", maxLength = 4096 },
            paths = new { type = "array", minItems = 1, maxItems = 1000, items = new { type = "string", maxLength = 4096 } },
            keepSources = new { type = "boolean" }, conflict = new { type = "integer", minimum = 0, maximum = 2 },
            destination = new { type = "string", maxLength = 4096 } }), destructive: true),
        AutomationToolDefinition.Create("extractor.cancel", "Cancel the current extraction.", Schema(new { })),
        AutomationToolDefinition.Create("extractor.settings", "Replace extractor settings using the settings object from extractor.state. outputMode: 0=beside archive,1=archive subfolder,2=custom. overwriteMode: 0=overwrite,1=skip,2=rename. Enabling watch starts automatic extraction.", Schema(new { settings = new { type = "object" } }, "settings"), destructive: true)
    ];

    public Task<object?> ExecuteAsync(string operation, JsonElement arguments, CancellationToken ct)
        => ExecuteCoreAsync(operation, arguments, ct, null, null);

    public async Task<IAutomationApprovedCall?> BindApprovalAsync(string operation, JsonElement arguments, CancellationToken ct)
    {
        if (operation is not ("extractor.start" or "extractor.settings")) return null;
        var dispatcher = Application.Current?.Dispatcher ?? throw new InvalidOperationException("Desktop session unavailable");
        return await dispatcher.InvokeAsync(() =>
        {
            ct.ThrowIfCancellationRequested();
            var engine = GetEngine(dispatcher);
            return (IAutomationApprovedCall)new BoundCall(this, operation, arguments.Clone(), engine, CaptureApproval(engine, operation, arguments));
        }, DispatcherPriority.Normal, ct);
    }

    /// <summary>
    /// The live extraction engine — the same one the extractor window shows, if it is open.
    /// Inspecting the saved state must never start automatic extraction/deletion, so an
    /// engine created here loads saved settings without starting saved watchers.
    /// </summary>
    private static ArchiveExtractionEngine GetEngine(Dispatcher dispatcher) =>
        ExtractorEngineHost.Acquire(new DispatcherSynchronizationContext(dispatcher), startWatchers: false);

    private sealed class BoundCall(ExtractorAutomation owner, string operation, JsonElement arguments, ArchiveExtractionEngine engine, AutomationStateApproval approval) : IAutomationApprovedCall
    {
        internal async Task ValidatePaths(Remote.PhoneGrant grant,CancellationToken ct)
        {
            var paths = await Application.Current.Dispatcher.InvokeAsync(() =>
            {
                ValidateApproval(engine, approval);
                var selected = Selection(engine,arguments);
                var folder = Destination(arguments);
                var targets = engine.Archives.Where(a=>a.Status != "Done" && (selected == null || selected.Contains(a.FilePath)))
                    .SelectMany(a=>new[] { a.FilePath, folder ?? engine.GetOutputDir(a) }).ToList();
                if (engine.DeleteAfterExtract && !Keep(arguments) && targets.Any(p=>Remote.CompanionReport.Matches(p, Remote.CompanionReport.Protected())))
                    throw new AutomationDeniedException("Choose Keep sources for protected titles.");
                return targets;
            },DispatcherPriority.Normal,ct);
            grant.CheckPaths(paths);
        }
        public string Description => approval.Description;
        public Task<object?> ExecuteAsync(CancellationToken ct) => owner.ExecuteCoreAsync(operation, arguments, ct, engine, approval);
    }

    internal static Task ValidatePaths(IAutomationApprovedCall? bound,Remote.PhoneGrant grant,CancellationToken ct)
        => bound is BoundCall call ? call.ValidatePaths(grant,ct) : throw new AutomationDeniedException("An approved queue is required.");

    private async Task<object?> ExecuteCoreAsync(string operation, JsonElement arguments, CancellationToken ct, ArchiveExtractionEngine? expectedEngine, AutomationStateApproval? approval)
    {
        var dispatcher = Application.Current?.Dispatcher ?? throw new InvalidOperationException("Desktop session unavailable");
        return await (await dispatcher.InvokeAsync(async () =>
        {
            ct.ThrowIfCancellationRequested();
            if (expectedEngine != null && !ReferenceEquals(ExtractorEngineHost.Current, expectedEngine))
                throw new AutomationDeniedException("The extractor window changed while approval was pending.");
            var engine = expectedEngine ?? GetEngine(dispatcher);
            if (approval != null) ValidateApproval(engine, approval);
            return await Execute(engine, dispatcher, operation, arguments, ct);
        }, DispatcherPriority.Normal, ct));
    }

    private static bool Keep(JsonElement args) => args.TryGetProperty("keepSources",out var value) && value.GetBoolean();
    private static int? Conflict(JsonElement args) => args.TryGetProperty("conflict",out var value) ? value.GetInt32() : null;
    private static string? Destination(JsonElement args) => args.TryGetProperty("destination",out var value) ? value.GetString() : null;
    internal static HashSet<string>? Selection(ArchiveExtractionEngine engine, JsonElement args)
    {
        if (!args.TryGetProperty("paths",out var paths)) return null;
        var selected = paths.EnumerateArray().Select(x=>x.GetString()!).ToHashSet(StringComparer.Ordinal);
        if (selected.Count is < 1 or > 1000 || engine.Archives.Count(a=>a.Status != "Done" && selected.Contains(a.FilePath)) != selected.Count)
            throw new ArgumentException("Selection changed. Refresh the extraction queue.");
        return selected;
    }

    private static object State(ArchiveExtractionEngine engine) => new
    {
        extracting = engine.IsExtracting,
        batchOptions = true,
        savedWatchersDeferred = engine.WatchResumeDeferred,
        archives = engine.Archives.ToArray(),
        settings = engine.CurrentSettings()
    };

    private static AutomationStateApproval CaptureApproval(ArchiveExtractionEngine engine, string operation, JsonElement arguments)
    {
        if (engine.IsExtracting) throw new InvalidOperationException("Wait for extraction to finish before requesting approval.");
        var settings = operation == "extractor.settings"
            ? arguments.GetProperty("settings").Deserialize<ExtractorSettings>(ArchiveExtractionEngine.JsonOptions) ?? throw new ArgumentException("settings required")
            : engine.CurrentSettings();
        var selected = Selection(engine,arguments);
        var paths = engine.Archives.Where(a => a.Status != "Done" && (selected == null || selected.Contains(a.FilePath))).Select(a => a.FilePath).ToArray();
        if (operation == "extractor.start")
        {
            if (Keep(arguments)) settings.DeleteAfterExtract = false;
            if (Conflict(arguments) is int c) settings.OverwriteMode = c;
            if (Destination(arguments) is string path)
            {
                settings.OutputMode = 2;
                settings.CreateSubfolder = false;
                settings.CustomOutputPath = path;
            }
        }
        var description = (operation == "extractor.start" ? $"Extract {paths.Length} queued archives." : "Change extractor settings.") +
            $"\nDelete source archives after success: {settings.DeleteAfterExtract}. Overwrite mode: {settings.OverwriteMode} (0 overwrite, 1 skip, 2 rename)." +
            $"\nOutput mode: {settings.OutputMode} (0 beside archive, 1 archive subfolder, 2 custom). Custom path: {settings.CustomOutputPath}." +
            $"\nCreate subfolder: {settings.CreateSubfolder}. Watch enabled: {settings.WatchEnabled}. Recursive scan: {settings.ScanSubfolders}." +
            "\nWatch folders:\n" + string.Join("\n", (settings.WatchFolders ?? []).Take(10)) +
            "\nQueued archives:\n" + string.Join("\n", paths.Take(10));
        if (paths.Length > 10 || settings.WatchFolders?.Count > 10) description += "\nAdditional paths omitted; inspect the local extractor or deny.";
        var secrets = new[] { engine.Password, arguments.TryGetProperty("password", out var password) ? password.GetString() ?? "" : "" };
        return new(ApprovalState(engine), description, secrets, engine);
    }

    private static void ValidateApproval(ArchiveExtractionEngine engine, AutomationStateApproval approval) =>
        approval.Validate(ApprovalState(engine), engine);

    private static object ApprovalState(ArchiveExtractionEngine engine) => new
    {
        state = State(engine), password = engine.Password
    };

    private static async Task<object> Execute(ArchiveExtractionEngine engine, Dispatcher dispatcher, string action, JsonElement arguments, CancellationToken ct)
    {
        dispatcher.VerifyAccess();
        ct.ThrowIfCancellationRequested();
        if (action == "extractor.state") return State(engine);
        if (action == "extractor.check")
        {
            var paths = Selection(engine,arguments) ?? throw new ArgumentException("Choose pending archives.");
            return new { items = await Task.Run(()=>ArchiveCheck.Inspect(paths,ct),ct) };
        }
        if (action == "extractor.cancel") { engine.CancelExtraction(); return State(engine); }
        if (engine.IsExtracting) throw new InvalidOperationException("Wait for extraction to finish or cancel it first");
        if (action == "extractor.add")
        {
            var paths = arguments.GetProperty("paths").EnumerateArray().Select(p => p.GetString()!).ToArray();
            if (paths.Any(p => !Path.IsPathFullyQualified(p) || (!File.Exists(p) && !Directory.Exists(p))))
                throw new ArgumentException("Each archive or directory must be an existing absolute path");
            engine.AddPaths(paths);
        }
        else if (action == "extractor.remove")
        {
            var path = arguments.GetProperty("path").GetString();
            var item = engine.Archives.FirstOrDefault(a => string.Equals(a.FilePath, path, StringComparison.OrdinalIgnoreCase))
                ?? throw new KeyNotFoundException("Archive not found");
            engine.Remove(item);
        }
        else if (action == "extractor.clear")
        {
            if (arguments.TryGetProperty("completedOnly",out var done) && done.GetBoolean())
            {
                foreach (var row in engine.Archives.Where(a=>a.Status == "Done").ToArray()) engine.Remove(row);
            }
            else engine.Clear();
        }
        else if (action == "extractor.settings")
        {
            var settings = arguments.GetProperty("settings").Deserialize<ExtractorSettings>(new JsonSerializerOptions(ArchiveExtractionEngine.JsonOptions)
            { UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow })
                ?? throw new ArgumentException("settings required");
            if (settings.OutputMode is < 0 or > 2 || settings.OverwriteMode is < 0 or > 2)
                throw new ArgumentException("outputMode and overwriteMode must be 0, 1 or 2");
            if (settings.WatchFolders == null || settings.WatchFolders.Any(p => !Path.IsPathFullyQualified(p) || !Directory.Exists(p)))
                throw new ArgumentException("Watch folders must exist and be absolute paths");
            if (settings.WatchEnabled && settings.WatchFolders.Count == 0) throw new ArgumentException("Watch folders required");
            if (settings.OutputMode == 2 && !Path.IsPathFullyQualified(settings.CustomOutputPath)) throw new ArgumentException("Custom output must be absolute");
            engine.ApplySettings(settings);
        }
        else if (action == "extractor.start")
        {
            if (arguments.TryGetProperty("password", out var password)) engine.ReplacePassword(password.GetString() ?? "");
            using var cancellation = ct.Register(() => dispatcher.BeginInvoke(() => engine.CancelExtraction()));
            try { await engine.ExtractAllAsync(Selection(engine,arguments),Keep(arguments),Conflict(arguments),Destination(arguments)); }
            finally { engine.ReplacePassword(""); }
        }
        else throw new KeyNotFoundException("Unknown extractor action");
        return State(engine);
    }
}
