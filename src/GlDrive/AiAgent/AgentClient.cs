using System.IO;
using System.Net.Http;
using System.Text.Json;
using Serilog;

namespace GlDrive.AiAgent;

public sealed class AgentRunOutcome
{
    public AgentRunResult? Result { get; init; }
    public int InputTokens { get; init; }
    public int OutputTokens { get; init; }
    public double EstimatedCostUsd { get; init; }
    public string? ErrorMessage { get; init; }

    /// <summary>
    /// Raw error body from a non-2xx response. OpenRouter puts the actionable detail here —
    /// the replacement slug for a retired model, or the token budget we can actually afford —
    /// and both were being thrown away with only "HTTP 404"/"HTTP 402" kept.
    /// </summary>
    public string? ErrorBody { get; init; }
}

public sealed class AgentClient : IDisposable
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    };

    private readonly OpenRouterChat _chat;
    private readonly string _model;

    // Reliable JSON-mode fallback for when a free/flaky model returns malformed JSON.
    // Matches AppConfig.ResolveAgentModel default.
    private const string FallbackModel = "anthropic/claude-sonnet-4-6";

    internal const int MaxOutputTokens = 32000;

    /// <summary>Below this a run can't produce a usable change set, so a capped retry is pointless.</summary>
    internal const int MinUsefulOutputTokens = 4000;

    /// <summary>
    /// Retired slug → replacement learned from its 404 body, remembered for the life of the
    /// process so later runs don't spend a doomed call on the dead slug every single time.
    /// Keyed by the retired slug specifically: a bare "last healed model" would keep
    /// overriding a model the user picks in Settings afterwards.
    /// </summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> HealedModels =
        new(StringComparer.OrdinalIgnoreCase);

    public AgentClient(string apiKey, string model) : this(apiKey, model, handler: null) { }

    internal AgentClient(string apiKey, string model, HttpMessageHandler? handler,
        Func<IEnumerable<string>>? liveSecrets = null)
    {
        _model = model;
        _chat = new OpenRouterChat(apiKey, "GlDrive Agent", TimeSpan.FromMinutes(5), handler, liveSecrets);
    }

    public async Task<AgentRunOutcome> RunAsync(string systemPrompt, string userPrompt, CancellationToken ct)
    {
        // Start from the healed slug if a previous run in this process learned one *for the
        // configured model*. If the user switches models in Settings, the new one is used as-is.
        var configured = OpenRouterChat.ResolveKnownModelMigration(_model);
        var primary = HealedModels.TryGetValue(_model, out var healedFor) ? healedFor : configured;
        if (!configured.Equals(_model, StringComparison.OrdinalIgnoreCase))
            Log.Information("AgentClient: using known replacement {Replacement} for retired model {Configured}",
                configured, _model);
        var outcome = await AttemptAsync(primary, systemPrompt, userPrompt, ct);

        // Every attempt in the chain, so the reported failure is the one that actually explains
        // the run rather than whichever happened to come first.
        var attempts = new List<AgentRunOutcome> { outcome };

        // A 404 body names the successor slug outright ("use this slug instead: openai/gpt-oss-120b").
        // Using it is free and keeps the configured tier; jumping straight to the paid fallback
        // burned credits we didn't have and left the loop dead for days.
        if (outcome.Result is null && IsModelUnavailable(outcome.ErrorMessage))
        {
            var suggested = OpenRouterChat.TryParseSuggestedModel(outcome.ErrorBody);
            if (suggested is not null && !suggested.Equals(primary, StringComparison.OrdinalIgnoreCase))
            {
                Log.Warning("AgentClient: {Model} is retired — OpenRouter suggests {Suggested}, retrying with it",
                    primary, suggested);
                var healed = await AttemptAsync(suggested, systemPrompt, userPrompt, ct);
                attempts.Add(healed);
                if (healed.Result is not null)
                {
                    HealedModels[_model] = suggested;
                    Log.Information("AgentClient: healed model {Suggested} succeeded — using it for the rest of this session",
                        suggested);
                    return healed;
                }
                Log.Warning("AgentClient: suggested slug {Suggested} also failed: {Err}", suggested, healed.ErrorMessage);
            }
        }

        // Free models (notably openai/gpt-oss-120b:free) fail two ways the paid tier doesn't:
        //   1. malformed JSON — unescaped newlines mid-key, stray quotes, unbalanced brackets;
        //   2. HTTP 429 rate-limits — the free quota is exhausted (observed: 5 of 6 scheduled
        //      runs returned 429/day, incl. the 04:00 job, so the agent applied nothing).
        // Either way the run produces no useful output. Auto-retry once with a paid quality
        // model. This keeps "free first" economics — we only spend a paid call when the free
        // model actually fails, not on every run.
        //   3. HTTP 404 — the slug no longer exists. OpenRouter retires ":free" variants
        //      without notice, and the configured model then 404s on every single run
        //      forever (observed 2026-07-15..21: openai/gpt-oss-120b:free, 12+ consecutive
        //      failures, so the agent applied nothing for days). Unlike 429 this never
        //      recovers on its own, so falling back is the only way the run produces
        //      anything — and it applies to paid slugs too, since a retired paid slug is
        //      just as dead as a retired free one.
        if (ShouldFallback(outcome.ErrorMessage, primary, FallbackModel))
        {
            var reason = DescribeFallbackReason(outcome.ErrorMessage);
            Log.Warning("AgentClient: model {Model} {Reason} — retrying with {Fallback}",
                primary, reason, FallbackModel);
            var retry = await AttemptAsync(FallbackModel, systemPrompt, userPrompt, ct);
            attempts.Add(retry);
            if (retry.Result is not null)
            {
                Log.Information("AgentClient: fallback {Fallback} succeeded after {Primary} {Reason}",
                    FallbackModel, primary, reason);
                return retry;
            }
            Log.Warning("AgentClient: fallback {Fallback} also failed: {Err}", FallbackModel, retry.ErrorMessage);
        }

        return ChooseReportedFailure([.. attempts]);
    }

    /// <summary>
    /// One model attempt, with a single credit-aware retry.
    /// A 402 is NOT necessarily "out of credits": OpenRouter reserves the full
    /// <c>max_tokens</c> up front, so a request for 32000 is refused while the balance still
    /// covers ~27000 ("You requested up to 32000 tokens, but can only afford 27229"). The loop
    /// sat dead for days on a balance that could have funded every run. Retry once inside the
    /// stated budget rather than treating the whole account as broke.
    /// </summary>
    private async Task<AgentRunOutcome> AttemptAsync(string model, string systemPrompt, string userPrompt, CancellationToken ct)
    {
        var outcome = await RunInternalAsync(model, systemPrompt, userPrompt, MaxOutputTokens, ct);
        if (outcome.Result is not null || !IsInsufficientCredit(outcome.ErrorMessage)) return outcome;

        var capped = CapTokensToBudget(TryParseAffordableTokens(outcome.ErrorBody));
        if (capped is null)
        {
            Log.Warning("AgentClient: {Model} returned 402 with no affordable budget — add OpenRouter credits", model);
            return outcome;
        }

        Log.Warning("AgentClient: {Model} could not afford {Requested} max_tokens — retrying capped to {Capped}",
            model, MaxOutputTokens, capped.Value);
        return await RunInternalAsync(model, systemPrompt, userPrompt, capped.Value, ct);
    }

    /// <summary>
    /// Trims the affordable ceiling by 10% (min 500 tokens) of headroom. The balance drifts
    /// between the quote and the retry — observed 27229 quoted after a 24753 quote moments
    /// earlier — so asking for exactly the quoted number just 402s again.
    /// </summary>
    internal static int? CapTokensToBudget(int? affordable)
    {
        if (affordable is not int n) return null;
        var capped = n - Math.Max(500, n / 10);
        return capped >= MinUsefulOutputTokens ? capped : null;
    }

    /// <summary>Pulls the affordable token count out of a 402 body.</summary>
    internal static int? TryParseAffordableTokens(string? body)
    {
        if (string.IsNullOrEmpty(body)) return null;
        var m = System.Text.RegularExpressions.Regex.Match(
            body, @"can only afford\s+(\d+)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        return m.Success && int.TryParse(m.Groups[1].Value, out var n) ? n : null;
    }

    internal static bool IsInsufficientCredit(string? e) => e == "HTTP 402";

    /// <summary>
    /// Whether a failed primary run should be retried once on <paramref name="fallbackModel"/>.
    /// Rate-limit and parse failures are free-tier symptoms, so they only trigger a paid retry
    /// for ":free" slugs. A 404 means the slug itself is gone, which no tier survives.
    /// </summary>
    internal static bool ShouldFallback(string? errorMessage, string model, string fallbackModel)
    {
        if (string.Equals(model, fallbackModel, StringComparison.OrdinalIgnoreCase)) return false;

        if (IsModelUnavailable(errorMessage)) return true;

        return (IsParseFailure(errorMessage) || IsRateLimited(errorMessage))
               && model.Contains(":free", StringComparison.OrdinalIgnoreCase);
    }

    internal static string DescribeFallbackReason(string? errorMessage) =>
        IsModelUnavailable(errorMessage) ? "is unavailable (HTTP 404 — slug retired?)"
        : IsRateLimited(errorMessage) ? "was rate-limited (HTTP 429)"
        : "returned malformed JSON";

    private static bool IsModelUnavailable(string? e) => e == "HTTP 404";

    /// <summary>
    /// Whether the request was refused because the prompt exceeded the model's context window.
    /// The status alone is a bare "HTTP 400" — the discriminator is only in the body.
    /// </summary>
    internal static bool IsContextLengthExceeded(string? errorMessage, string? errorBody)
    {
        if (errorMessage != "HTTP 400" || string.IsNullOrEmpty(errorBody)) return false;
        return errorBody.Contains("maximum context length", StringComparison.OrdinalIgnoreCase)
            || errorBody.Contains("context_length_exceeded", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Picks which attempt in the primary → healed → fallback chain to report.
    ///
    /// Returning the FIRST outcome reported <c>HTTP 404</c> for 40+ consecutive runs while every
    /// attempt was actually being refused for a 1.5M-token prompt, which sent the operator to
    /// check the model slug and credit balance — both of which were fine. Prefer the failure that
    /// actually explains the run, then the terminal attempt.
    /// </summary>
    internal static AgentRunOutcome ChooseReportedFailure(params AgentRunOutcome[] outcomes)
    {
        var success = outcomes.FirstOrDefault(o => o.Result is not null);
        if (success is not null) return success;

        var failures = outcomes.Where(o => o.Result is null).ToList();
        if (failures.Count == 0) return outcomes[^1];

        // A context overflow is the most actionable thing that can be in this chain: it names a
        // defect on our side rather than a condition on OpenRouter's.
        return failures.FirstOrDefault(o => IsContextLengthExceeded(o.ErrorMessage, o.ErrorBody))
               ?? failures[^1];
    }

    /// <summary>Operator-facing guidance for a terminal failure. Must name the cause that actually applies.</summary>
    internal static string DescribeFailureForOperator(string? errorMessage, string? errorBody)
    {
        if (IsContextLengthExceeded(errorMessage, errorBody))
            return "the prompt was too large for the model's context window — the telemetry digest "
                 + "is oversized, which usually means one pathological row entered a telemetry stream.";
        if (IsModelUnavailable(errorMessage))
            return "the configured model slug no longer exists on OpenRouter — set a current one in Settings → Downloads.";
        if (IsInsufficientCredit(errorMessage))
            return "the OpenRouter credit balance is too low for this request — top up or lower the output budget.";
        if (IsRateLimited(errorMessage))
            return "OpenRouter rate-limited the request (HTTP 429) — the free tier quota is likely exhausted.";
        if (IsParseFailure(errorMessage))
            return "the model returned malformed JSON.";
        return $"the run failed with {errorMessage ?? "an unknown error"}.";
    }

    private static bool IsParseFailure(string? e) => e == "failed-to-parse-json";

    private static bool IsRateLimited(string? e) =>
        e == "HTTP 429" || (e?.StartsWith("upstream:429", StringComparison.OrdinalIgnoreCase) ?? false);

    private async Task<AgentRunOutcome> RunInternalAsync(string model, string systemPrompt, string userPrompt, int maxTokens, CancellationToken ct)
    {
        try
        {
            if (await _chat.PostAsync(model, systemPrompt, userPrompt, 0.2, maxTokens, jsonMode: true, ct)
                is not { } resp)
                return new AgentRunOutcome { ErrorMessage = "outbound-redaction-refused" };
            var responseBody = resp.Body;
            Log.Information("AgentClient response status={Status} bytes={Bytes} model={Model}",
                resp.Status, responseBody.Length, model);

            if (!resp.IsSuccess)
            {
                // Keep the actionable provider message while excluding envelope fields such
                // as user_id/request_id from the durable application log.
                Log.Warning("AgentClient: {Model} returned HTTP {Status}: {Summary}",
                    model, (int)resp.Status,
                    OpenRouterChat.SummarizeErrorBodyForLog(responseBody));
                return new AgentRunOutcome
                {
                    ErrorMessage = $"HTTP {(int)resp.Status}",
                    ErrorBody = responseBody
                };
            }

            using var doc = JsonDocument.Parse(responseBody);
            var root = doc.RootElement;

            // OpenRouter sometimes returns upstream errors as HTTP 200 with an `error` envelope
            // (free-tier rate limits, provider failures). Surface those instead of crashing on missing `choices`.
            if (root.TryGetProperty("error", out var err))
            {
                var em = err.TryGetProperty("message", out var m) ? m.GetString() : "unknown";
                var code = err.TryGetProperty("code", out var c) ? c.ToString() : "?";
                Log.Warning("AgentClient upstream error code={Code} msg={Msg}", code, em);
                return new AgentRunOutcome { ErrorMessage = $"upstream:{code}:{em}" };
            }

            if (!root.TryGetProperty("choices", out var choices)
                || choices.ValueKind != JsonValueKind.Array
                || choices.GetArrayLength() == 0
                || !choices[0].TryGetProperty("message", out var messageEl)
                || !messageEl.TryGetProperty("content", out var contentEl))
            {
                var preview = responseBody.Length > 400 ? responseBody[..400] : responseBody;
                Log.Warning("AgentClient unexpected response shape, body preview: {Preview}", preview);
                return new AgentRunOutcome { ErrorMessage = "malformed-response" };
            }
            var msg = contentEl.GetString() ?? "";

            int inputTok = 0, outputTok = 0;
            if (root.TryGetProperty("usage", out var u))
            {
                if (u.TryGetProperty("prompt_tokens", out var pt)) inputTok = pt.GetInt32();
                if (u.TryGetProperty("completion_tokens", out var ot)) outputTok = ot.GetInt32();
            }

            // Extract the outermost balanced JSON object. Models sometimes wrap the
            // response in markdown fences or add prose; the prior naive IndexOf('{')
            // + LastIndexOf('}') can grab too much (spanning multiple objects).
            var rawJson = OpenRouterChat.ExtractLargestJsonObject(msg);
            AgentRunResult? result = null;
            if (rawJson != null)
            {
                try { result = JsonSerializer.Deserialize<AgentRunResult>(rawJson, JsonOpts); }
                catch (JsonException ex)
                {
                    Log.Warning("AgentClient JSON parse fail, attempting repair: {Msg}", ex.Message);
                    var repaired = OpenRouterChat.RepairTruncatedJson(rawJson);
                    if (repaired != null)
                    {
                        try { result = JsonSerializer.Deserialize<AgentRunResult>(repaired, JsonOpts); }
                        catch (Exception ex2) { Log.Warning("AgentClient JSON repair parse also failed: {Msg}", ex2.Message); }
                    }
                }
            }

            if (result is null)
            {
                // Log first 400 chars of the response so the failure is visible in-log without opening a dump file.
                var preview = msg.Length > 400 ? msg[..400].Replace("\n", "\\n") : msg.Replace("\n", "\\n");
                Log.Warning("AgentClient parse failed — response preview (first 400 chars): {Preview}", preview);

                // Persist full raw response for user inspection.
                try
                {
                    var dumpPath = DumpResponse(Path.Combine(GlDrive.Config.ConfigManager.AppDataPath, "ai-data"),
                        $"# model: {model}\n# tokens: {inputTok} in / {outputTok} out\n\n{msg}", DateTime.Now);
                    Log.Warning("AgentClient parse failed — full response dumped to {Path}", dumpPath);
                }
                catch { /* best-effort */ }
            }

            return new AgentRunOutcome
            {
                Result = result,
                InputTokens = inputTok,
                OutputTokens = outputTok,
                EstimatedCostUsd = EstimateCost(model, inputTok, outputTok),
                ErrorMessage = result is null ? "failed-to-parse-json" : null
            };
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "AgentClient call failed");
            return new AgentRunOutcome { ErrorMessage = ex.Message };
        }
    }

    internal const int MaxResponseDumps = 10;

    /// <summary>Writes an unparseable response for inspection and keeps only the newest few.</summary>
    internal static string DumpResponse(string dumpDir, string content, DateTime now)
    {
        Directory.CreateDirectory(dumpDir);
        var dumpPath = Path.Combine(dumpDir, $"last-response-{now:yyyyMMdd-HHmmss}.txt");
        GlDrive.Util.SecureFile.WriteAllTextRestricted(dumpPath, content);
        // The timestamp in the name sorts chronologically.
        foreach (var old in Directory.GetFiles(dumpDir, "last-response-*.txt")
                     .OrderByDescending(Path.GetFileName, StringComparer.Ordinal).Skip(MaxResponseDumps))
        {
            try { File.Delete(old); } catch { }
        }
        return dumpPath;
    }

    /// <summary>Very rough per-model cost estimator. Revisit when pricing changes.</summary>
    private static double EstimateCost(string model, int inTok, int outTok)
    {
        double ip = 3.0 / 1e6, op = 15.0 / 1e6; // Sonnet default
        if (model.Contains("opus")) { ip = 15.0 / 1e6; op = 75.0 / 1e6; }
        else if (model.Contains("gemini-2.5-pro")) { ip = 1.25 / 1e6; op = 5.0 / 1e6; }
        else if (model.Contains(":free")) { ip = 0; op = 0; }
        return inTok * ip + outTok * op;
    }

    public void Dispose() => _chat.Dispose();
}
