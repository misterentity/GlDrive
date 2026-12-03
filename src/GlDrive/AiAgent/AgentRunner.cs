using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using GlDrive.Config;
using Microsoft.Win32;
using Serilog;

namespace GlDrive.AiAgent;

public sealed class AgentRunner : IDisposable
{
    public event Action<string, string>? RunCompleted;
    private readonly LogDigester _digester;
    private readonly AgentMemo _memo;
    private readonly FreezeStore _freeze;
    private readonly ChangeApplier _applier;
    private readonly AuditTrail _audit;
    private readonly SnapshotStore _snapshots;
    private readonly string _configFilePath;
    private readonly Action<AppConfig> _saveConfig;
    private readonly Func<string, AppConfig, List<AuditRow>, Task>? _commitConfig;
    private readonly Func<AppConfig> _getConfig;
    private readonly string _aiDataRoot;
    private readonly string _briefsDir;

    private readonly SemaphoreSlim _runGate = new(1, 1);
    private Timer? _timer;
    private int _disposed;
    private DateTime _lastRunUtc = DateTime.MinValue;
    // Consecutive transient run failures (model HTTP errors / exceptions). Drives
    // exponential retry backoff in ScheduleNext — the old flat 1-min catch-up retry
    // hammered OpenRouter while rate-limited (18 runs in 21 min on 2026-07-01, all
    // HTTP 429), and a failed scheduled 04:00 run previously waited a full day.
    private int _consecutiveFailedRuns;
    /// <summary>Failure count past which the loop is stuck, not merely unlucky, and must be logged at ERR.</summary>
    internal const int PersistentFailureThreshold = 5;
    private CancellationTokenSource? _activeRunCts;

    public AgentRunner(
        LogDigester digester,
        AgentMemo memo,
        FreezeStore freeze,
        ChangeApplier applier,
        AuditTrail audit,
        SnapshotStore snapshots,
        string configFilePath,
        Action<AppConfig> saveConfig,
        Func<AppConfig> getConfig,
        string aiDataRoot,
        Func<string, AppConfig, List<AuditRow>, Task>? commitConfig = null)
    {
        _digester = digester;
        _memo = memo;
        _freeze = freeze;
        _applier = applier;
        _audit = audit;
        _snapshots = snapshots;
        _configFilePath = configFilePath;
        _saveConfig = saveConfig;
        _commitConfig = commitConfig;
        _getConfig = getConfig;
        _aiDataRoot = aiDataRoot;
        _briefsDir = Path.Combine(aiDataRoot, "ai-briefs");
        Directory.CreateDirectory(_briefsDir);

        SystemEvents.PowerModeChanged += OnPower;
        SystemEvents.TimeChanged += OnTimeChanged;

        LoadLastRun();
    }

    public void Start()
    {
        if (!_getConfig().Agent.Enabled) return;
        ScheduleNext();
    }

    /// <summary>
    /// Stops future scheduled runs. Does NOT abort a currently-executing run — that lets
    /// a ~30-second-remaining HTTP round-trip finish naturally instead of losing the work
    /// when the user toggles Enabled off (or WPF re-fires the setter during Settings save).
    /// Call Dispose() to fully shut down including active-run cancellation.
    /// </summary>
    public void Stop()
    {
        _timer?.Dispose();
        _timer = null;
        // Intentionally NOT cancelling _activeRunCts here — see doc comment above.
    }

    /// <summary>
    /// Forcibly cancels the in-flight run (if any) and stops the scheduler. Only called
    /// from Dispose() or an explicit "kill switch" path that genuinely needs to abort.
    /// </summary>
    public void Abort()
    {
        Stop();
        try { _activeRunCts?.Cancel(); }
        catch (ObjectDisposedException) { } // Run finished between capture and cancellation.
    }

    public Task RunNowAsync() => Task.Run(() => RunOnceAsync(manualTrigger: true));

    private void OnPower(object? _, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Resume) ScheduleNext();
    }

    private void OnTimeChanged(object? _, EventArgs e) => ScheduleNext();

    private void ScheduleNext()
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        _timer?.Dispose();
        var cfg = _getConfig().Agent;
        if (!cfg.Enabled) return;

        var plan = PlanSchedule(_lastRunUtc, DateTime.UtcNow, cfg.RunHourLocal, TimeZoneInfo.Local);
        if (plan.CatchUp || _consecutiveFailedRuns > 0)
        {
            // Catch up a missed run, or retry a transiently-failed one, with
            // exponential backoff: 1, 2, 4 ... 64 min cap. Retrying keeps a failed
            // scheduled run from losing the whole day; the backoff keeps the retry
            // from hammering a rate-limited API every minute.
            var minutes = Math.Min(64, 1 << Math.Min(6, _consecutiveFailedRuns));
            _timer = CreateScheduledTimer(_ => _ = RunOnceAsync(), TimeSpan.FromMinutes(minutes));
            Log.Information("AgentRunner {Kind} scheduled in {Minutes} min (consecutive failures: {Failures})",
                plan.CatchUp ? "catch-up" : "retry", minutes, _consecutiveFailedRuns);
            return;
        }

        var delay = plan.NextRunUtc - DateTime.UtcNow;
        if (delay < TimeSpan.Zero) delay = TimeSpan.Zero;
        _timer = CreateScheduledTimer(_ => _ = RunOnceAsync(), delay);
        Log.Information("AgentRunner next run in {Delay}", delay);
    }

    internal static Timer CreateScheduledTimer(TimerCallback callback, TimeSpan delay)
    {
        // A settings refresh may schedule us inside a human/lease attribution scope.
        // The future callback must not inherit any of that caller's execution context.
        if (ExecutionContext.IsFlowSuppressed())
            return new Timer(callback, null, delay, Timeout.InfiniteTimeSpan);
        using (ExecutionContext.SuppressFlow())
            return new Timer(callback, null, delay, Timeout.InfiniteTimeSpan);
    }

    internal const int MaxRejectionLinesPerRun = 8;

    /// <summary>
    /// Per-run applied/rejected counts for the last three runs, plus each rejected change and its
    /// reason. Counts alone let the model write "raised maxConcurrentRaces to 2" into its memo after
    /// the validator had refused it, then re-propose it the next day — for 50 days.
    /// </summary>
    internal static List<string> SummarizeRecentRuns(IEnumerable<AuditRow> rows)
    {
        var lines = new List<string>();
        foreach (var g in rows.Reverse().GroupBy(r => r.RunId).Take(3))
        {
            lines.Add($"run {g.Key[..Math.Min(8, g.Key.Length)]}: applied={g.Count(r => r.WasApplied)} rejected={g.Count(r => !r.Applied)} previews={g.Count(r => r.Applied && r.DryRun)}");
            foreach (var r in g.Where(r => !r.Applied).Take(MaxRejectionLinesPerRun))
            {
                var after = r.After is null ? "null" : JsonSerializer.Serialize(r.After);
                if (after.Length > 80) after = after[..80] + "…";
                lines.Add($"  rejected {r.Category} {r.Target} -> {after}: {r.RejectionReason}");
            }
        }
        return lines;
    }

    /// <summary>A run within this long before a slot already serves that slot.</summary>
    internal static readonly TimeSpan SlotServedWindow = TimeSpan.FromHours(12);

    internal readonly record struct SchedulePlan(bool CatchUp, DateTime NextRunUtc);

    /// <summary>
    /// Decides whether a daily slot was missed and when the next one is due. Both instants are UTC.
    ///
    /// A slot is SERVED by any run in the <see cref="SlotServedWindow"/> before it (or after it).
    /// The old predicate — "&gt;= 23h since the last run" — asked about elapsed time instead of
    /// slots, so any ScheduleNext call (TimeChanged, Resume, restart) in the hour before 04:00
    /// read a 04:04 run from yesterday as a miss, caught up, then ran the 04:00 slot again
    /// minutes later: double runs on 2026-09-13, 09-14 and 09-22. And a legitimate late catch-up
    /// (23:04) was followed by the 04:00 slot five hours later over the same digest.
    /// </summary>
    internal static SchedulePlan PlanSchedule(DateTime lastRunUtc, DateTime nowUtc, int runHourLocal, TimeZoneInfo tz)
    {
        var localNow = TimeZoneInfo.ConvertTimeFromUtc(nowUtc, tz);
        var mostRecentSlotLocal = localNow.Date.AddHours(runHourLocal);
        if (mostRecentSlotLocal > localNow) mostRecentSlotLocal = mostRecentSlotLocal.AddDays(-1);

        bool Served(DateTime slotLocal) =>
            lastRunUtc != DateTime.MinValue && lastRunUtc >= SlotUtc(slotLocal, tz) - SlotServedWindow;

        var catchUp = lastRunUtc != DateTime.MinValue && !Served(mostRecentSlotLocal);

        var next = mostRecentSlotLocal.AddDays(1);
        if (Served(next)) next = next.AddDays(1);
        return new SchedulePlan(catchUp, SlotUtc(next, tz));
    }

    private static DateTime SlotUtc(DateTime slotLocal, TimeZoneInfo tz)
    {
        var unspecified = DateTime.SpecifyKind(slotLocal, DateTimeKind.Unspecified);
        // A slot inside a spring-forward gap does not exist; run at the first valid minute after it.
        while (tz.IsInvalidTime(unspecified)) unspecified = unspecified.AddMinutes(30);
        return TimeZoneInfo.ConvertTimeToUtc(unspecified, tz);
    }

    private async Task RunOnceAsync(bool manualTrigger = false)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        if (!await _runGate.WaitAsync(0))
        {
            Log.Information("AgentRunner: run already in progress; skipping trigger (manual={Manual})", manualTrigger);
            return;
        }

        _activeRunCts = new CancellationTokenSource();
        if (Volatile.Read(ref _disposed) != 0) _activeRunCts.Cancel();
        var ct = _activeRunCts.Token;
        var runId = Guid.NewGuid().ToString();
        using var attribution = ConfigWriteScope.Begin("agent:" + runId, runId);
        var started = DateTime.Now;
        var briefPath = Path.Combine(_briefsDir, $"{started:yyyyMMdd-HHmmss}-{runId[..8]}.md");
        string status = "ok";

        Log.Information("AgentRunner run {Id} STARTED (manual={Manual})", runId, manualTrigger);

        try
        {
            ct.ThrowIfCancellationRequested();
            AgentConfigCommit.Recover(_configFilePath, _aiDataRoot, _audit);
            var baseline = File.ReadAllText(_configFilePath);
            // Work from the same detached snapshot used by the prompt and compare-and-save.
            var cfg = JsonSerializer.Deserialize<AppConfig>(baseline,
                new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase })
                ?? throw new IOException("Configuration is null");
            if (!cfg.Agent.Enabled && !manualTrigger)
            {
                status = "disabled";
                return;
            }

            string snapshotPath;
            try { snapshotPath = _snapshots.Save(_configFilePath, runId); }
            catch (Exception ex)
            {
                status = "failed-pre-run-snapshot";
                try { GlDrive.Util.SecureFile.WriteAllTextRestricted(briefPath, $"# Agent run failed — snapshot\n\n```\n{ex}\n```\n"); } catch { }
                Log.Warning(ex, "AgentRunner pre-run snapshot failed");
                return;
            }

            var digest = await _digester.BuildAsync(cfg.Agent.WindowDays, ct).ConfigureAwait(false);
            var reviewedRows = AccountabilityReview.Assess(_audit, new LogDigester(_aiDataRoot), cfg, DateTime.UtcNow);
            if (cfg.Agent.AccountabilityEnabled)
            {
                digest.AgentOutcomes = AccountabilityReview.Feedback(reviewedRows, DateTime.UtcNow);
                digest.ManualCorrections = AccountabilityReview.Corrections(new LogDigester(_aiDataRoot), cfg, reviewedRows, DateTime.UtcNow);
            }
            var memoText = _memo.Load();
            var frozenPaths = _freeze.All.Select(e => e.Path).ToList();

            JsonNode? configNode;
            try { configNode = JsonNode.Parse(baseline); }
            catch (Exception ex)
            {
                status = "failed-config-read";
                try { GlDrive.Util.SecureFile.WriteAllTextRestricted(briefPath, $"# Agent run failed — config read\n\n```\n{ex}\n```\n"); } catch { }
                return;
            }
            if (configNode is null)
            {
                status = "failed-config-parse";
                try { GlDrive.Util.SecureFile.WriteAllTextRestricted(briefPath, "# Agent run failed — config is null\n"); } catch { }
                return;
            }

            var redacted = AgentPrompt.RedactFrozen(OutboundPayloadRedactor.RedactConfig(configNode), frozenPaths);

            var lastSummaries = SummarizeRecentRuns(_audit.ReadAll());

            var composer = new AgentPrompt();
            var userPrompt = composer.Compose(digest, memoText, frozenPaths, redacted, lastSummaries);
            var apiKey = cfg.Downloads.ResolveOpenRouterKey();
            if (string.IsNullOrWhiteSpace(apiKey))
            {
                status = "no-api-key";
                try
                {
                    GlDrive.Util.SecureFile.WriteAllTextRestricted(briefPath,
                        "# Agent run skipped\n\nNo OpenRouter API key configured. Set one via Settings → Downloads → OpenRouter API key.\n");
                }
                catch { }
                return;
            }

            using var client = new AgentClient(apiKey, cfg.ResolveAgentModel());
            var outcome = await client.RunAsync(AgentPrompt.SystemPrompt, userPrompt, ct);
            if (outcome.Result is null)
            {
                status = outcome.ErrorMessage ?? "model-failure";
                _consecutiveFailedRuns++; // transient (429/5xx/parse) — retry with backoff
                // A stuck loop used to be invisible: every failure logged at INF, so a retired
                // model slug kept the agent from applying anything for days without one ERR line.
                // Escalate once the failures stop looking transient, then periodically.
                if (_consecutiveFailedRuns == PersistentFailureThreshold
                    || (_consecutiveFailedRuns > PersistentFailureThreshold && _consecutiveFailedRuns % 20 == 0))
                {
                    // Name the cause that actually applies. This line blamed the model slug and
                    // the credit balance for 40+ consecutive runs while every attempt was really
                    // being refused for an oversized prompt — both suggestions were dead ends.
                    Log.Error("AgentRunner: AI self-tuning has applied nothing for {Failures} consecutive runs " +
                              "(last reason: {Reason}) — {Guidance}",
                        _consecutiveFailedRuns, status,
                        AgentClient.DescribeFailureForOperator(outcome.ErrorMessage, outcome.ErrorBody));
                }
                try
                {
                    GlDrive.Util.SecureFile.WriteAllTextRestricted(briefPath,
                        $"# Agent run failed\n\nReason: {status}\n\n" +
                        AgentClient.DescribeFailureForOperator(outcome.ErrorMessage, outcome.ErrorBody) + "\n");
                }
                catch { }
                return;
            }

            bool dryRun = cfg.Agent.DryRunsRemaining > 0;

            ct.ThrowIfCancellationRequested();
            var auditRows = dryRun ? new List<AuditRow>()
                : AccountabilityReview.RevertRegressions(_applier, cfg, reviewedRows, runId);
            var applyReport = _applier.Apply(outcome.Result.Changes, cfg, cfg.Agent, runId, dryRun,
                auditRows.Add, configOnly: true, winnerEvidence: digest.Races);
            var suggestionReport = _applier.Apply(outcome.Result.Suggestions, cfg, cfg.Agent, runId, dryRun: true,
                auditRows.Add, configOnly: true, winnerEvidence: digest.Races);
            if (cfg.Agent.DryRunsRemaining > 0) cfg.Agent.DryRunsRemaining--;
            ct.ThrowIfCancellationRequested();
            _applier.VerifyCommitFreezes(auditRows, cfg);
            if (_commitConfig != null)
                await _commitConfig(baseline, cfg, auditRows).ConfigureAwait(false);
            else
                _applier.GuardCommit(_configFilePath, auditRows, cfg, () =>
                    AgentConfigCommit.Commit(_configFilePath, baseline, cfg, auditRows, _aiDataRoot, _saveConfig, _audit));
            foreach (var reverted in auditRows.Where(r => r.WasApplied && r.AutomaticRevertOf != null))
            {
                var original = reviewedRows.FirstOrDefault(r => r.Id == reverted.AutomaticRevertOf);
                if (original != null)
                    try { _audit.MarkUndone(original.RunId, original.Target, "automatic-regression-revert"); }
                    catch { Log.Warning("Regression revert was saved; audit resolution could not be persisted"); }
            }
            try { _audit.PrunePending(DateTime.UtcNow); }
            catch (Exception ex) { Log.Warning(ex, "Pending agent proposals could not be pruned"); }
            _memo.Save(outcome.Result.MemoUpdate);

            var footer =
                $"\n\n---\n_Tokens: {outcome.InputTokens} in / {outcome.OutputTokens} out — est. ${outcome.EstimatedCostUsd:F3}_\n" +
                $"_Applied: {applyReport.Applied} / Rejected: {applyReport.Rejected} ({(dryRun ? "DRY RUN" : "live")})_\n" +
                $"_Suggestions: {suggestionReport.Applied + suggestionReport.Rejected}_\n";
            try { GlDrive.Util.SecureFile.WriteAllTextRestricted(briefPath, ComposeBrief(cfg.Agent.AccountabilityEnabled
                ? AccountabilityReview.Report(auditRows, reviewedRows) : outcome.Result.BriefMarkdown, footer)); } catch { }

            _lastRunUtc = DateTime.UtcNow;
            _consecutiveFailedRuns = 0;
            SaveLastRun();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            status = "cancelled";
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "AgentRunner partial-failure");
            _consecutiveFailedRuns++;
            status = "partial-failure";
            try { GlDrive.Util.SecureFile.WriteAllTextRestricted(briefPath, $"# Agent partial failure\n\n```\n{ex}\n```\n"); } catch { }
        }
        finally
        {
            _activeRunCts?.Dispose();
            _activeRunCts = null;
            // Persist on EVERY exit, not just the success path. The failure count is the state
            // that has to survive a restart (that is the whole point of persisting it), and
            // the success path was the one place it never needed saving urgently.
            try { SaveLastRun(); } catch (Exception ex) { Log.Debug(ex, "SaveLastRun failed"); }
            try { ScheduleNext(); } catch (Exception ex) { Log.Warning(ex, "ScheduleNext failed"); }
            // Prune ai-briefs: one .md is written per run and nothing ever deleted them
            // (4150+ files / 7MB observed). Keep the newest 60. Non-recursive GetFiles so
            // the ai-briefs/issues subdir is untouched. Runs on EVERY path (incl. the
            // early-return failure briefs above), since it's in the finally.
            try
            {
                foreach (var old in Directory.GetFiles(_briefsDir, "*.md")
                                            .OrderByDescending(f => f).Skip(60).ToList())
                {
                    try { File.Delete(old); } catch { }
                }
            }
            catch (Exception ex) { Log.Debug(ex, "ai-briefs prune failed"); }
            Log.Information("AgentRunner run {Id} finished status={Status}", runId, status);
            foreach (Action<string, string> observer in RunCompleted?.GetInvocationList() ?? [])
                try { observer(runId, status); } catch { /* Diagnostics never alter agent scheduling. */ }
            _runGate.Release();
        }
    }

    private string LastRunPath => Path.Combine(_aiDataRoot, "last-run.json");

    /// <summary>BriefMarkdown defaults to "", so a model that omits it used to leave a blank
    /// brief with no hint why (2026-10-08). Say so explicitly.</summary>
    internal static string ComposeBrief(string? briefMarkdown, string footer)
        => (string.IsNullOrWhiteSpace(briefMarkdown)
            ? "# (model returned no brief)\n\nThe model's response contained no brief_markdown; see the counts below and ai-audit.jsonl."
            : briefMarkdown) + footer;

    /// <summary>
    /// Parses the persisted last-run stamp back into a genuine UTC instant.
    ///
    /// A bare <c>DateTime.TryParse</c> is WRONG here. Given an ISO-8601 string carrying a zone
    /// designator ("...Z" or "...-07:00") the default styles CONVERT the value to the machine's
    /// local time and hand back Kind=Local. That result was then subtracted from
    /// <c>DateTime.UtcNow</c> — mixing a local wall-clock reading with a UTC one and inflating
    /// the elapsed time by the whole UTC offset (7h on this box).
    ///
    /// Effect: every process restart re-read the stamp 7h "older" than it was, so the old >=23h
    /// catch-up predicate fired on a gap of only ~22h and the agent ran a second, unwanted time
    /// at ~02:00 — burning an extra LLM call, an extra change budget and an extra DryRunsRemaining
    /// decrement. Observed 2026-08-25..28: exactly one run/day at 04:00 while the process was
    /// stable (08-18..08-24), then two runs every day across the restart-heavy release window.
    /// East of UTC the sign flips and a legitimately-missed run is SUPPRESSED instead.
    ///
    /// RoundtripKind preserves the offset instead of applying it; ToUniversalTime then normalises
    /// both the "Z" form and the "-07:00" form that an already-corrupted file was saved with, so
    /// this also self-heals state written by the buggy build. This is the same
    /// RoundtripKind + ToUniversalTime pairing HeartbeatMonitor and UpdateChecker's marker
    /// readers already used — this was the one sibling in the codebase that missed it.
    /// </summary>
    internal static bool TryParseLastRunUtc(string? raw, out DateTime utc)
    {
        utc = DateTime.MinValue;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        if (!DateTime.TryParse(raw, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.RoundtripKind, out var parsed)) return false;
        utc = parsed.ToUniversalTime();
        return true;
    }

    private void LoadLastRun()
    {
        try
        {
            if (File.Exists(LastRunPath))
            {
                var node = JsonNode.Parse(File.ReadAllText(LastRunPath));
                if (node != null && TryParseLastRunUtc(node["utc"]?.ToString(), out var t))
                    _lastRunUtc = t;
                // A give-up counter that a restart zeroes is not a counter. This drives the
                // ERR that tells the operator the loop is stuck, and that ERR fires at the
                // 5th consecutive failure: with the count in a field alone, every restart
                // (crash, watchdog, auto-update) bought the stuck loop five more silent runs.
                // Observed 2026-08-17 21:14 — the log printed "consecutive failures: 0"
                // immediately after a run that had reached 7.
                if (node != null && int.TryParse(node["consecutiveFailures"]?.ToString(), out var f) && f >= 0)
                    _consecutiveFailedRuns = f;
            }
        }
        catch { }
    }

    private void SaveLastRun()
    {
        try
        {
            var obj = new JsonObject
            {
                ["utc"] = _lastRunUtc.ToString("O"),
                ["consecutiveFailures"] = _consecutiveFailedRuns,
            };
            GlDrive.Util.SecureFile.WriteAllTextRestricted(LastRunPath, obj.ToJsonString());
        }
        catch { }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        Abort();  // app is shutting down — full cancel is OK
        SystemEvents.PowerModeChanged -= OnPower;
        SystemEvents.TimeChanged -= OnTimeChanged;
    }
}
