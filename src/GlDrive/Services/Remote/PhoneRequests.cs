using System.Text.Json;
using GlDrive.Services.Automation;
using GlDrive.Downloads;

namespace GlDrive.Services.Remote;

// Deliberately absent from the loopback and MCP catalogs.
internal sealed class PhoneRequests(AutomationApprovalBroker broker, PhoneExtras? extras = null) : IAutomationModule
{
    internal static readonly AutomationToolDefinition[] Catalog =
    [
        ..PhoneExtras.Catalog,
        AutomationToolDefinition.Create("upcoming.movies","Browse the desktop's upcoming movie selection for the next 30 days. Uses the PC's TMDB account.",
            new { type="object",properties=new {},additionalProperties=false },true),
        AutomationToolDefinition.Create("approvals.list","Read pending automation requests eligible for phone review.",
            new { type="object", properties=new {}, additionalProperties=false },true),
        AutomationToolDefinition.Create("approvals.decide","Approve or deny this pending request once.",
            new { type="object", properties=new { id=new {type="string"}, approved=new {type="boolean"} },
                required=new[]{"id","approved"},additionalProperties=false },false,true),
        AutomationToolDefinition.Create("problems.preview","Review the exact setting, impact and revision for an automatic fix.",
            new { type="object",properties=new {id=new {type="string"}},required=new[]{"id"},additionalProperties=false },true),
        AutomationToolDefinition.Create("problems.fix","Apply the specific change shown in the preview if the condition and settings are unchanged.",
            new { type="object",properties=new {id=new {type="string"},revision=new {type="string"},diff=new {type="string"}},
                required=new[]{"id","revision","diff"},additionalProperties=false },false,true)
    ];
    public IReadOnlyList<AutomationToolDefinition> Tools => Catalog;
    public Task<object?> ExecuteAsync(string operation,JsonElement arguments,CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (PhoneExtras.Catalog.Any(t => t.Name == operation))
            return (extras ?? throw new InvalidOperationException()).Execute(operation, arguments, ct);
        if (operation == "upcoming.movies") return Movies(MetadataClients.Tmdb,DateOnly.FromDateTime(DateTime.Today),ct);
        if (operation is "problems.preview" or "problems.fix")
            return Problem(operation,arguments,ct);
        var pending = broker.Snapshot().Where(r=>r.MobileReview).ToArray();
        if (operation == "approvals.list") return Task.FromResult<object?>(pending);
        var id = arguments.GetProperty("id").GetString()!;
        if (!pending.Any(r=>r.Id==id) || !broker.Decide(id,arguments.GetProperty("approved").GetBoolean()))
            throw new KeyNotFoundException();
        return Task.FromResult<object?>(new { decided = true });
    }
    internal static async Task<object?> Movies(TmdbClient client, DateOnly today, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var configured = client.HasApiKey;
        var to = today.AddDays(30);
        TmdbMovie[] results = configured ? await client.GetUpcomingReleases(today,to,ct) : [];
        ct.ThrowIfCancellationRequested();
        return new { configured, from = today, to, items = results.Where(m => m.Id > 0 && !string.IsNullOrWhiteSpace(m.Title))
            .DistinctBy(m => m.Id).Take(40).Select(m => new {
                type = "Movie", tmdbId = m.Id, m.Title, year = m.YearParsed, m.ReleaseDate,
                m.PosterUrl, plot = m.Overview, genres = m.GenreText,
                rating = m.VoteAverage > 0 ? m.VoteAverage.ToString("F1",System.Globalization.CultureInfo.InvariantCulture) : null
            }).ToArray() };
    }
    private static async Task<object?> Problem(string operation,JsonElement args,CancellationToken ct)
    {
        var service = App.Problems ?? throw new InvalidOperationException();
        var preview = service.PreviewFix(args.GetProperty("id").GetString()!);
        if (PhoneGrant.ProtectedPath("config_patch",JsonSerializer.SerializeToElement(new { operations=preview.Operations })))
            throw new AutomationDeniedException("This setting is local only.");
        if (operation == "problems.preview") return preview;
        if (preview.Revision != args.GetProperty("revision").GetString() || preview.Diff != args.GetProperty("diff").GetString())
            throw new AutomationDeniedException("Refresh the problem preview.","stale_preview");
        await service.ApplyFixAsync(preview,ct);
        return new { applied=true };
    }
}
