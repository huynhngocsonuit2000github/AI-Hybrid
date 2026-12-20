using System.Text.Json;
using System.Text.RegularExpressions;
using FactoryCentral.Application.Contracts;
using FactoryCentral.Domain.AiAccounts;
using FactoryCentral.Infrastructure.Connectivity;
using FactoryCentral.Infrastructure.ControlCenter;
using FactoryCentral.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace FactoryCentral.Infrastructure.Execution;

public sealed class WorkerAiProbeService
{
    private readonly WorkerSshClient _ssh;
    private readonly AgentPolicyService _policy;
    private readonly IDbContextFactory<FactoryCentralDbContext> _dbFactory;

    public WorkerAiProbeService(
        WorkerSshClient ssh,
        AgentPolicyService policy,
        IDbContextFactory<FactoryCentralDbContext> dbFactory)
    {
        _ssh = ssh;
        _policy = policy;
        _dbFactory = dbFactory;
    }

    public static bool Valid(WorkerAiSelection selection) => selection.Provider is "agy" or "codex" &&
        ValidOption(selection.Model) && ValidOption(selection.Effort) && (selection.Model is not null || selection.Effort is null);

    private static bool ValidOption(string? value) => value is null || Regex.IsMatch(value, "\\A[A-Za-z0-9][A-Za-z0-9_.:/-]{0,127}\\z");

    public async Task<WorkerAiObservation> RefreshAsync(StoredWorkerRef worker, WorkerAiSelection selection, bool models, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var reason = await _policy.CheckAsync(selection.Provider, worker.Public.Connection.Id, ct);
        if (reason is not null && !reason.Contains("cooldown", StringComparison.OrdinalIgnoreCase))
            return new(selection.Provider, "Unavailable", null, null, null, [], null, now, _ssh.Redact(reason));

        var obs = selection.Provider == "codex"
            ? await ProbeCodexAsync(worker, models, now, ct)
            : await ProbeAgyAsync(worker, selection, models, now, ct);

        await RecordQuotaSnapshotFromObservationAsync(worker.Public.Connection.Id, obs, ct);
        return obs;
    }

    private async Task RecordQuotaSnapshotFromObservationAsync(Guid workerId, WorkerAiObservation obs, CancellationToken ct)
    {
        try
        {
            await using var db = await _dbFactory.CreateDbContextAsync(ct);
            var pool = await db.WorkerPool.FirstOrDefaultAsync(p => p.WorkerId == workerId, ct);
            var accountId = pool?.AiAccountId;
            var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

            if (accountId.HasValue)
            {
                var acct = await db.AiAccounts.FirstOrDefaultAsync(a => a.Id == accountId.Value, ct);
                if (acct is not null)
                {
                    acct.AuthStatus = obs.Authentication;
                    acct.LastVerifiedAtUtc = nowMs;
                    if (!string.IsNullOrWhiteSpace(obs.Account)) acct.AccountEmail = obs.Account;
                    if (!string.IsNullOrWhiteSpace(obs.Subscription)) acct.SubscriptionType = obs.Subscription;
                    if (obs.Models.Length > 0)
                        acct.SupportedModelsJson = JsonSerializer.Serialize(obs.Models.Select(m => m.Id).ToArray(), FactoryJson.Options);
                    acct.UpdatedAtUtc = nowMs;
                }
            }

            double? primaryRem = null;
            double? secondaryRem = null;
            decimal? credits = null;
            long? primaryReset = null;
            long? secondaryReset = null;
            var hasProviderQuota = false;
            var status = QuotaRateLimitStatus.Unknown;

            if (obs.Quota is { ValueKind: JsonValueKind.Object } q)
            {
                if (q.TryGetProperty("primary", out var p) && p.ValueKind == JsonValueKind.Object)
                {
                    hasProviderQuota = true;
                    if (p.TryGetProperty("usedPercent", out var u) && u.TryGetDouble(out var up))
                        primaryRem = Math.Clamp(100.0 - up, 0, 100);
                    if (p.TryGetProperty("resetsAt", out var r) && r.TryGetInt64(out var rs))
                        primaryReset = rs * 1000L;
                }
                if (q.TryGetProperty("secondary", out var s) && s.ValueKind == JsonValueKind.Object)
                {
                    hasProviderQuota = true;
                    if (s.TryGetProperty("usedPercent", out var u) && u.TryGetDouble(out var up))
                        secondaryRem = Math.Clamp(100.0 - up, 0, 100);
                    if (s.TryGetProperty("resetsAt", out var r) && r.TryGetInt64(out var rs))
                        secondaryReset = rs * 1000L;
                }
                if (q.TryGetProperty("credits", out var c) && c.ValueKind == JsonValueKind.Object &&
                    c.TryGetProperty("balance", out var b) && b.TryGetDecimal(out var bal))
                {
                    hasProviderQuota = true;
                    credits = bal;
                }

                if (primaryRem is <= 0 || secondaryRem is <= 0)
                    status = QuotaRateLimitStatus.Exhausted;
                else if (primaryRem is <= 15 || secondaryRem is <= 15)
                    status = QuotaRateLimitStatus.Warning;
                else if (hasProviderQuota)
                    status = QuotaRateLimitStatus.Ok;
            }

            var ledgerEntries = await db.AiUsageLedger.AsNoTracking()
                .Where(u => accountId.HasValue ? u.AccountId == accountId.Value : u.WorkerId == workerId)
                .ToListAsync(ct);

            db.AiQuotaSnapshots.Add(new AiQuotaSnapshot
            {
                AccountId = accountId,
                WorkerId = workerId,
                Provider = obs.Provider,
                DataSource = hasProviderQuota ? TelemetrySource.ProviderReported
                    : ledgerEntries.Count > 0 ? TelemetrySource.LocallyMeasured
                    : TelemetrySource.Unknown,
                RequestsUsed = ledgerEntries.Sum(l => (long)l.RequestCount),
                TokensInput = ledgerEntries.Sum(l => l.InputTokens),
                TokensOutput = ledgerEntries.Sum(l => l.OutputTokens),
                PrimaryRemainingPercent = primaryRem,
                SecondaryRemainingPercent = secondaryRem,
                CreditsBalance = credits,
                PrimaryResetAtUtc = primaryReset,
                SecondaryResetAtUtc = secondaryReset,
                RateLimitStatus = status,
                DiagnosticMessage = obs.Error,
                RawSummaryJson = obs.Quota?.GetRawText(),
                CapturedAtUtc = nowMs
            });

            if (accountId.HasValue && status == QuotaRateLimitStatus.Exhausted)
            {
                var acct = await db.AiAccounts.FirstOrDefaultAsync(a => a.Id == accountId.Value, ct);
                if (acct is not null && !acct.CooldownUntilUtc.HasValue)
                {
                    acct.CooldownUntilUtc = primaryReset ?? nowMs + 15 * 60_000L;
                    acct.CooldownReason = "Provider quota exhausted (0% remaining).";
                }
            }
            else if (accountId.HasValue && status == QuotaRateLimitStatus.Ok)
            {
                var acct = await db.AiAccounts.FirstOrDefaultAsync(a => a.Id == accountId.Value, ct);
                if (acct is not null && acct.CooldownUntilUtc.HasValue && acct.CooldownUntilUtc.Value <= nowMs)
                {
                    acct.CooldownUntilUtc = null;
                    acct.CooldownReason = null;
                }
            }

            await db.SaveChangesAsync(ct);
        }
        catch { /* Best-effort telemetry persistence */ }
    }

    private async Task<WorkerAiObservation> ProbeAgyAsync(StoredWorkerRef worker, WorkerAiSelection selection, bool models,
        DateTimeOffset now, CancellationToken ct)
    {
        var probeScript = $$"""
            set +e
            printf '__VER__\n'
            agy --version 2>&1
            ver_rc=$?
            printf '\n__VER_RC__%d\n' "$ver_rc"
            printf '__USAGE__\n'
            agy usage --json 2>&1
            printf '\n__MODEL__\n'
            agy -p /model --output-format json 2>&1
            printf '\n__CREDITS__\n'
            agy -p /credits --output-format json 2>&1
            {{(models ? "printf '\\n__MODELS__\\n'\nagy models 2>&1\nprintf '\\n__MODELS_RC__%d\\n' \"$?\"\n" : "")}}
            """.ReplaceLineEndings("\n");
        var probe = await _ssh.Run(worker, probeScript, "/", 25, ct);
        if (!probe.Success && string.IsNullOrWhiteSpace(probe.Stdout))
            return new("agy", "Unknown", null, null, null, [], null, now, "AGY CLI could not be probed.");

        var text = probe.Stdout.Replace("\r\n", "\n");
        var verBlock = ExtractSection(text, "__VER__", "__VER_RC__");
        var verRc = ExtractIntAfter(text, "__VER_RC__");
        if (verRc != 0 || string.IsNullOrWhiteSpace(verBlock))
            return new("agy", "Unavailable", null, null, null, [], null, now, "AGY CLI version could not be read.");
        var versionText = verBlock.Trim();

        var usageBlock = ExtractSection(text, "__USAGE__", "__MODEL__");
        var modelBlock = ExtractSection(text, "__MODEL__", "__CREDITS__");
        var creditsBlock = ExtractSection(text, "__CREDITS__", models ? "__MODELS__" : null);
        var modelsBlock = models ? ExtractSection(text, "__MODELS__", "__MODELS_RC__") : null;
        var modelsRc = models ? ExtractIntAfter(text, "__MODELS_RC__") : null;

        var auth = "Unknown";
        object? primaryQuota = null;
        object? secondaryQuota = null;
        string? probeError = null;

        if (TryFindJsonLine(usageBlock, out var usageDoc))
        {
            using (usageDoc)
            {
                var root = usageDoc.RootElement;
                if (root.TryGetProperty("status", out var st) && st.GetString() == "SUCCESS" &&
                    root.TryGetProperty("command", out var cmd) && cmd.TryGetProperty("data", out var data) &&
                    data.TryGetProperty("groups", out var groups) && groups.ValueKind == JsonValueKind.Array)
                {
                    auth = "Authenticated";
                    foreach (var group in groups.EnumerateArray())
                    {
                        if (!group.TryGetProperty("buckets", out var buckets) || buckets.ValueKind != JsonValueKind.Array)
                            continue;
                        foreach (var bucket in buckets.EnumerateArray())
                        {
                            var window = bucket.TryGetProperty("window", out var w) ? w.GetString() : null;
                            if (!bucket.TryGetProperty("remaining_fraction", out var fracEl) ||
                                fracEl.ValueKind != JsonValueKind.Number) continue;
                            var remainingPct = Math.Clamp((int)Math.Round(fracEl.GetDouble() * 100.0), 0, 100);
                            var usedPct = Math.Clamp(100 - remainingPct, 0, 100);
                            var disabled = bucket.TryGetProperty("disabled", out var disEl) && disEl.ValueKind == JsonValueKind.True;
                            long? resetsAt = bucket.TryGetProperty("reset_time", out var rt) &&
                                DateTimeOffset.TryParse(rt.GetString(), out var dto)
                                    ? dto.ToUnixTimeSeconds()
                                    : null;
                            var entry = new { usedPercent = usedPct, resetsAt, disabled };
                            if (window == "5h" && primaryQuota is null) primaryQuota = entry;
                            else if (window == "weekly" && secondaryQuota is null) secondaryQuota = entry;
                            else if (primaryQuota is null) primaryQuota = entry;
                        }
                    }
                }
                else if (root.TryGetProperty("error", out var errEl))
                {
                    probeError = _ssh.Redact(errEl.GetString() ?? "AGY usage failed.");
                    auth = LooksLikeAuthError(probeError) ? "LoginRequired" : "Unknown";
                }
            }
        }
        else if (!string.IsNullOrWhiteSpace(usageBlock) && LooksLikeAuthError(usageBlock))
        {
            auth = "LoginRequired";
            probeError = "AGY login required on this worker.";
        }

        string? activeModel = null;
        string? activeEffort = null;
        if (TryFindJsonLine(modelBlock, out var modelDoc))
        {
            using (modelDoc)
            {
                if (modelDoc.RootElement.TryGetProperty("command", out var cmd) &&
                    cmd.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object)
                {
                    if (data.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String)
                        activeModel = idEl.GetString();
                    if (data.TryGetProperty("effort", out var effEl) && effEl.ValueKind == JsonValueKind.String)
                        activeEffort = effEl.GetString();
                }
            }
        }

        object? creditsObj = null;
        if (TryFindJsonLine(creditsBlock, out var creditsDoc))
        {
            using (creditsDoc)
            {
                if (creditsDoc.RootElement.TryGetProperty("command", out var cmd) &&
                    cmd.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object &&
                    data.TryGetProperty("remaining_credits", out var remEl) && remEl.ValueKind == JsonValueKind.Number)
                {
                    creditsObj = new { balance = remEl.GetDecimal() };
                }
            }
        }

        JsonElement? quotaJson = (primaryQuota is not null || secondaryQuota is not null || creditsObj is not null)
            ? JsonSerializer.SerializeToElement(new { primary = primaryQuota, secondary = secondaryQuota, credits = creditsObj },
                FactoryJson.Options)
            : null;

        var items = new List<WorkerAiModel>();
        if (models && modelsRc == 0 && !string.IsNullOrWhiteSpace(modelsBlock))
        {
            foreach (var line in modelsBlock.Split('\n'))
            {
                var match = Regex.Match(line, @"^\s*([a-z0-9][a-z0-9_.:/-]+)(?:\t+| {2,})(\S.*?)\s*$");
                if (match.Success)
                {
                    var id = match.Groups[1].Value;
                    var inferredEffort = InferEffortFromModelId(id);
                    var modelMultimodal = !IsNonMultimodalModelId(id);
                    items.Add(new(id, match.Groups[2].Value, inferredEffort is null ? [] : [inferredEffort], modelMultimodal));
                }
            }
        }

        var supportsMultimodal = !IsNonMultimodalModelId(activeModel);
        var multimodalReason = supportsMultimodal
            ? "AGY CLI supports multimodal image inspection via --add-dir and read_file."
            : $"Active model '{activeModel}' does not support multimodal image inspection.";

        return new("agy", auth, versionText, null, null, items.DistinctBy(item => item.Id).ToArray(),
            quotaJson, now, probeError, activeModel, activeEffort, supportsMultimodal, multimodalReason);
    }

    private static bool IsNonMultimodalModelId(string? modelId)
    {
        if (string.IsNullOrWhiteSpace(modelId)) return false;
        var lower = modelId.ToLowerInvariant();
        return lower.Contains("text-only") || lower.Contains("non-multimodal") || lower.Contains("no-vision");
    }

    private async Task<WorkerAiObservation> ProbeCodexAsync(StoredWorkerRef worker, bool models, DateTimeOffset now, CancellationToken ct)
    {
        var command = "timeout 22s python3 - " + (models ? "models" : "status") + " <<'RUNNER_AI'\n" +
            CodexProbe.ReplaceLineEndings("\n") + "\nRUNNER_AI\n";
        var result = await _ssh.Run(worker, command, "/", 25, ct);
        if (result.Success)
        {
            try
            {
                var info = JsonSerializer.Deserialize<WorkerAiObservation>(result.Stdout, FactoryJson.Options);
                if (info is not null) return info with { RefreshedAt = now };
            }
            catch (JsonException) { }
        }
        return new("codex", "Unknown", null, null, null, [], null, now, "Codex App Server metadata is unavailable.");
    }

    private static string? InferEffortFromModelId(string modelId)
    {
        foreach (var suffix in new[] { "xhigh", "high", "medium", "low", "max", "minimal" })
            if (modelId.EndsWith("-" + suffix, StringComparison.OrdinalIgnoreCase)) return suffix;
        return null;
    }

    private static bool LooksLikeAuthError(string text)
    {
        var lower = text.ToLowerInvariant();
        return lower.Contains("login", StringComparison.Ordinal) ||
               lower.Contains("auth", StringComparison.Ordinal) ||
               lower.Contains("credential", StringComparison.Ordinal) ||
               lower.Contains("token", StringComparison.Ordinal);
    }

    private static string? ExtractSection(string text, string startMarker, string? endMarker)
    {
        var start = text.IndexOf(startMarker, StringComparison.Ordinal);
        if (start < 0) return null;
        start += startMarker.Length;
        var end = endMarker is null ? text.Length : text.IndexOf(endMarker, start, StringComparison.Ordinal);
        if (end < 0) end = text.Length;
        return text[start..end].Trim();
    }

    private static int? ExtractIntAfter(string text, string marker)
    {
        var idx = text.IndexOf(marker, StringComparison.Ordinal);
        if (idx < 0) return null;
        var rest = text[(idx + marker.Length)..];
        var nl = rest.IndexOf('\n');
        var token = (nl >= 0 ? rest[..nl] : rest).Trim();
        return int.TryParse(token, out var value) ? value : null;
    }

    private static bool TryFindJsonLine(string? block, out JsonDocument doc)
    {
        doc = null!;
        if (string.IsNullOrWhiteSpace(block)) return false;
        foreach (var raw in block.Split('\n'))
        {
            var line = raw.Trim();
            if (!line.StartsWith('{')) continue;
            try { doc = JsonDocument.Parse(line); return true; }
            catch (JsonException) { }
        }
        return false;
    }

    private const string CodexProbe = """
        import json, subprocess, sys
        proc = subprocess.Popen(['codex', 'app-server'], stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                                stderr=subprocess.DEVNULL, text=True)
        sequence = 0
        def rpc(method, params={}):
            global sequence
            sequence += 1
            proc.stdin.write(json.dumps(dict(method=method, id=sequence, params=params)) + '\n')
            proc.stdin.flush()
            for line in proc.stdout:
                result = json.loads(line)
                if result.get('id') == sequence:
                    return result.get('result') or {}
            return {}
        try:
            rpc('initialize', {'clientInfo': {'name': 'factory-central', 'version': '2.0'}})
            proc.stdin.write('{"method":"initialized"}\n')
            proc.stdin.flush()
            account = rpc('account/read', {'refreshToken': False}).get('account') or {}
            limits = rpc('account/rateLimits/read').get('rateLimits') or {}
            exec_help = subprocess.run(['codex', 'exec', '--help'], text=True, capture_output=True)
            supports_image = (exec_help.returncode == 0 and '--image' in (exec_help.stdout + exec_help.stderr))
            catalog = []
            cursor = None
            for _ in range(8 if sys.argv[1] == 'models' else 0):
                page = rpc('model/list', {'limit': 50, 'includeHidden': False, **({'cursor':cursor} if cursor else {})})
                for model in page.get('data', []):
                    mid = model['id']
                    m_mm = supports_image and ('text-only' not in mid.lower()) and ('non-multimodal' not in mid.lower())
                    catalog.append(dict(id=mid, name=model.get('displayName', mid),
                                        efforts=[e['reasoningEffort'] for e in model.get('supportedReasoningEfforts', [])],
                                        supportsMultimodal=m_mm))
                cursor = page.get('nextCursor')
                if not cursor: break
            quota = {k: limits[k] for k in ('primary', 'secondary', 'credits') if k in limits}
            mm_reason = 'Codex CLI supports multimodal -i/--image attachment.' if supports_image else 'Codex CLI lacks --image support.'
            print(json.dumps(dict(provider='codex', authentication='Authenticated' if account.get('type') else 'Unknown',
                                  account=account.get('email'), subscription=account.get('planType'),
                                  version=subprocess.check_output(['codex','--version'], text=True).strip(),
                                  quota=quota or None, models=catalog,
                                  supportsMultimodal=supports_image, multimodalReason=mm_reason)))
        finally:
            proc.terminate()
        """;
}
