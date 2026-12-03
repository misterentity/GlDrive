using System.IO;
using System.Text;
using System.Text.Json;
using GlDrive.Util;
using Serilog;

namespace GlDrive.AiAgent;

public class AuditRow
{
    public ExpectedEffect? ExpectedEffect { get; set; }
    public AgentOutcome? Outcome { get; set; }
    public ImpactSummary? Impact { get; set; }
    public string? AutomaticRevertOf { get; set; }
    public string? Id { get; set; }
    public string Ts { get; set; } = DateTime.UtcNow.ToString("O");
    public string RunId { get; set; } = "";
    public string? Origin { get; set; }
    public string Category { get; set; } = "";
    public string Target { get; set; } = "";
    public object? Before { get; set; }
    public object? After { get; set; }
    public string Reasoning { get; set; } = "";
    public string EvidenceRef { get; set; } = "";
    public double Confidence { get; set; }
    public bool Applied { get; set; }
    public bool DryRun { get; set; }
    public string? RejectionReason { get; set; }
    public bool Undone { get; set; }
    public string? UndoneAt { get; set; }
    public string? UndoneReason { get; set; }

    // Legacy previews have Applied=true: this meant validation succeeded, not that
    // the mutation ran. Keep reading those rows without offering a destructive undo.
    [System.Text.Json.Serialization.JsonIgnore]
    public bool WasApplied => Applied && !DryRun;
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsAgentRun => Origin == "agent" || Origin == null && !string.IsNullOrWhiteSpace(RunId)
        && !RunId.StartsWith("manual-", StringComparison.Ordinal) && !RunId.StartsWith("mcp-", StringComparison.Ordinal)
        && !RunId.StartsWith("undo-", StringComparison.Ordinal) && RunId != "simulation";
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsSuggestion => !WasApplied && !Undone && RejectionReason is not ("frozen" or "malformed" or "secret-target")
        && !IsExpiredPending;
    /// <summary>Held for a person's decision; applied through the same validator on approval.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsPendingApproval => !Applied && !Undone && RejectionReason == PendingApproval.Reason;
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsExpiredPending => IsPendingApproval && PendingApproval.IsExpired(Ts, DateTime.UtcNow);
    [System.Text.Json.Serialization.JsonIgnore]
    public string Status => Undone ? "Resolved" : WasApplied ? "Applied" : Applied ? "Preview"
        : IsPendingApproval ? "Needs approval" : "Rejected";
}

public class AuditTrail
{
    private readonly string _path;
    private readonly object _lock = new();
    private readonly Dictionary<string, AgentOutcome> _outcomes = new();
    private bool _outcomeWarning;
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    };

    /// <summary>
    /// BOM-free UTF-8. <c>Encoding.UTF8</c> is UTF8Encoding(encoderShouldEmitUTF8Identifier: true),
    /// so handing it to File.AppendAllText/WriteAllText stamps a BOM at position 0 — the same
    /// defect fixed in <see cref="TelemetryRecorder"/> for v3.10.80, which was left in place here
    /// because only the writer half of that subsystem was swept. Readers strip a leading BOM, so
    /// it was survivable, but any consumer reading raw bytes (jq, a digester, an external tool)
    /// chokes on line 1.
    /// </summary>
    internal static readonly Encoding FileEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

    /// <summary>Rows this process could not parse. Non-zero means the audit trail is degraded.</summary>
    public int ParseSkips { get; private set; }

    public AuditTrail(string aiDataRoot)
    {
        Directory.CreateDirectory(aiDataRoot);
        _path = Path.Combine(aiDataRoot, "ai-audit.jsonl");
    }

    public virtual void Append(AuditRow row)
    {
        row.Id ??= Guid.NewGuid().ToString("N");
        try
        {
            lock (_lock)
                File.AppendAllText(_path,
                    JsonSerializer.Serialize(row, JsonOpts) + "\n", FileEncoding);
        }
        catch (Exception ex) { Log.Warning(ex, "AuditTrail append failed"); }
    }

    internal void AppendBatchRequired(IReadOnlyList<AuditRow> rows)
    {
        lock (_lock)
        {
            var existing = File.Exists(_path) ? File.ReadAllText(_path) : "";
            var ids = ReadAll().Where(r => r.Id != null).Select(r => r.Id!).ToHashSet();
            var pending = rows.Where(r => r.Id == null || !ids.Contains(r.Id)).ToList();
            if (pending.Count == 0) return;
            var separator = existing.Length > 0 && !existing.EndsWith('\n') ? "\n" : "";
            SecureFile.WriteAllTextRestricted(_path, existing + separator +
                string.Join("\n", pending.Select(r => JsonSerializer.Serialize(r, JsonOpts))) + "\n");
        }
    }

    public IEnumerable<AuditRow> ReadAll()
    {
        if (!File.Exists(_path)) yield break;
        var skips = 0;
        foreach (var line in File.ReadLines(_path))
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            AuditRow? row = null;
            try { row = JsonSerializer.Deserialize<AuditRow>(line, JsonOpts); }
            catch (Exception ex)
            {
                // Skip the row, not the stream — but COUNT it and report at Warning.
                // The Serilog sink runs at Information, so a Debug line here would be
                // invisible; that blind spot is exactly how the 2026-08-14 poison row
                // hid for 40+ agent runs.
                skips++;
                Log.Warning(ex, "AuditTrail parse skip in {Path}", _path);
                continue;
            }
            if (row != null)
            {
                lock (_lock)
                    if (row.Id != null && _outcomes.TryGetValue(row.Id, out var outcome)) row.Outcome = outcome;
                yield return row;
            }
        }
        ParseSkips = skips;
        if (skips > 0)
            Log.Warning("AuditTrail: {Skips} unparseable row(s) in {Path} — undo history is incomplete",
                skips, _path);
    }

    /// <summary>
    /// Marks all applied rows matching (runId, target) as undone. Rewrites the whole file.
    /// Unparseable rows are preserved VERBATIM: this rewrite is the only destructive operation
    /// on the audit trail, and dropping a row it merely failed to deserialize would erase undo
    /// evidence permanently. Rows that parse but do not match are also written back verbatim so
    /// a rewrite never reserializes untouched history.
    /// </summary>
    public void MarkUndone(string runId, string target, string reason)
        => MarkResolved(row => row.RunId == runId && row.Target == target && row.WasApplied, reason);

    public void Dismiss(AuditRow suggestion, string reason = "user-dismiss")
        => MarkResolved(row => !row.WasApplied && (suggestion.Id is { } id
            ? row.Id == id
            : row.Id == null && row.RunId == suggestion.RunId && row.Target == suggestion.Target
                && row.Category == suggestion.Category && row.Ts == suggestion.Ts), reason);

    /// <summary>
    /// Closes pending proposals that are expired, repeated by a newer identical proposal, or
    /// beyond the newest <paramref name="cap"/>. Closed rows stay in the trail as resolved.
    /// </summary>
    internal int PrunePending(DateTime nowUtc, int cap = PendingApproval.MaxOpen)
    {
        static string Key(AuditRow r) => r.Id ?? $"{r.RunId}|{r.Target}|{r.Ts}";
        var close = new Dictionary<string, string>();
        var seen = new HashSet<string>();
        var kept = 0;
        foreach (var row in ReadAll().Where(r => r.IsPendingApproval).Reverse().ToList())
        {
            var proposal = $"{row.Category}|{row.Target}|{(row.After is null ? "null" : JsonSerializer.Serialize(row.After))}";
            if (PendingApproval.IsExpired(row.Ts, nowUtc)) close[Key(row)] = "pending-expired";
            else if (!seen.Add(proposal)) close[Key(row)] = "pending-superseded";
            else if (++kept > cap) close[Key(row)] = "pending-cap";
        }
        foreach (var reason in close.Values.Distinct().ToList())
            MarkResolved(r => r.IsPendingApproval && close.GetValueOrDefault(Key(r)) == reason, reason);
        return close.Count;
    }

    public virtual void RecordOutcomes(IReadOnlyDictionary<string, AgentOutcome> outcomes)
    {
        if (outcomes.Count == 0) return;
        lock (_lock)
        {
            foreach (var (id, outcome) in outcomes) _outcomes[id] = outcome;
            try
            {
                var lines = File.ReadAllLines(_path);
                for (var i = 0; i < lines.Length; i++)
                {
                    AuditRow? row = null;
                    try { row = JsonSerializer.Deserialize<AuditRow>(lines[i], JsonOpts); } catch { }
                    if (row?.Id == null || !outcomes.TryGetValue(row.Id, out var outcome)) continue;
                    row.Outcome = outcome;
                    lines[i] = JsonSerializer.Serialize(row, JsonOpts);
                }
                // Preserve unparseable and untouched evidence byte-for-byte at line level.
                SecureFile.WriteAllTextRestricted(_path, string.Join("\n", lines) + "\n");
            }
            catch
            {
                if (!_outcomeWarning) Log.Warning("Agent outcome write failed; assessments remain in memory");
                _outcomeWarning = true;
            }
        }
    }

    private void MarkResolved(Func<AuditRow, bool> matches, string reason)
    {
        lock (_lock)
        {
            if (!File.Exists(_path)) return;
            var lines = File.ReadAllLines(_path);
            var output = new List<string>(lines.Length);
            var updated = false;

            foreach (var line in lines)
            {
                if (string.IsNullOrWhiteSpace(line)) continue;

                AuditRow? row = null;
                try { row = JsonSerializer.Deserialize<AuditRow>(line, JsonOpts); }
                catch { /* fall through — preserved verbatim below */ }

                if (row is not null && matches(row) && !row.Undone)
                {
                    row.Undone = true;
                    row.UndoneAt = DateTime.UtcNow.ToString("O");
                    row.UndoneReason = reason;
                    output.Add(JsonSerializer.Serialize(row, JsonOpts));
                    updated = true;
                }
                else
                {
                    output.Add(line);
                }
            }

            if (!updated) return;
            // "\n" to match Append; StringBuilder.AppendLine would emit CRLF and leave
            // the file with mixed line endings after the first undo.
            SecureFile.WriteAllTextRestricted(_path, string.Join("\n", output) + "\n");
        }
    }
}
