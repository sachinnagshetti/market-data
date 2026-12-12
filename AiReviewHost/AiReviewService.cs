using KiteConnectSample;
using KiteConnectSample.Models;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace DreamAlpha.AiReview;

public sealed record EffortLevelChoice(long Id, string Code, string DisplayName, int SortOrder, bool IsDefault);
public sealed record EffortReconciliationResult(int Models, int CurrentEfforts, int Created, int Updated);
public sealed record ModelChoice(long Id, string Provider, string ModelName, string? ModelVersion, string ModelId, string DisplayName,
    string[] SupportedReasoningEfforts, bool CanResearch, string? DisabledReason, string ScopeKey, bool IsCurrent,
    IReadOnlyList<EffortLevelChoice> EffortLevels, string? DefaultEffort);
public sealed record ModelChoices(IReadOnlyList<ModelChoice> Models, Guid? ProfileId, bool Stale, string? Error = null);
public sealed record CacheContext(string Provider, string? ModelId, string BillingRoute, Guid? ProfileId, string WeekKey, string? Effort, string PromptVersion, string ToolsVersion);
public sealed record PreviewResult(string Prompt, string RequestFingerprint, CacheContext CacheContext, bool Eligible, string? DisabledReason);
public sealed record CompletedReport(string Text, IReadOnlyList<Citation> Citations, string RequestedModelId, string? ActualModelId, string BillingRoute, string Provider, DateTimeOffset CompletedAt, string? RequestId, string? Effort, Guid ProfileId);

public sealed class AiReviewService(Func<AppDbContext> database, CredentialVault vault, OAuthService oauth, IEnumerable<IAiProvider> providers, TimeProvider clock)
{
    private readonly IReadOnlyDictionary<string, IAiProvider> adapters = providers.ToDictionary(x => x.Name, StringComparer.Ordinal);
    private readonly SemaphoreSlim catalogGate = new(1, 1), reviewGate = new(1, 1);
    public async Task<ModelChoices> ModelsAsync(string route, CancellationToken ct)
    {
        AiRoutes.Check(route);
        var p = await vault.LoadAsync(route, ct);
        if (p is null) return new([], null, true, "Connect the selected billing route to discover its available models.");
        var (rows, levels) = await WithDatabase(async db =>
        {
            var models = await db.AiModels.AsNoTracking().Where(x => x.CredentialProfileId == p.ProfileId && x.BillingRoute == route && x.IsCurrent).ToListAsync(ct);
            var ids = models.Select(x => x.Id).ToArray();
            var efforts = await db.AiModelEffortLevels.AsNoTracking().Where(x => ids.Contains(x.AiModelId) && x.IsCurrent).ToListAsync(ct);
            return (models, efforts);
        });
        var ordered = rows.OrderBy(x => { var i = Array.IndexOf(p.CatalogOrder, x.ModelId); return i < 0 ? int.MaxValue : i; }).ThenBy(x => x.Id);
        return new(ordered.Select(x => Choice(x, p, levels.Where(e => e.AiModelId == x.Id))).ToArray(), p.ProfileId, IsStale(p));
    }
    public async Task<ModelChoices> RefreshModelsAsync(string route, CancellationToken ct)
    {
        AiRoutes.Check(route);
        await catalogGate.WaitAsync(ct);
        try
        {
            // Verify schema before network access, without migration or data mutation.
            await WithDatabase(async db => await db.AiModelEffortLevels.AsNoTracking().Select(x => x.Id).Take(1).ToArrayAsync(ct));
            var p = await oauth.AuthorizedProfileAsync(route, ct);
            var provider = Adapter("OpenAI");
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct); deadline.CancelAfter(TimeSpan.FromSeconds(60));
            var entries = await provider.DiscoverAsync(p, deadline.Token); // Entire response must validate before any SQL mutation.
            var now = clock.GetUtcNow();
            await WithDatabase(async db =>
            {
                await using var tx = await db.Database.BeginTransactionAsync(ct);
                var rows = await db.AiModels.Where(x => x.CredentialProfileId == p.ProfileId && x.BillingRoute == route && x.Provider == provider.Name).ToListAsync(ct);
                foreach (var row in rows) row.IsCurrent = false;
                foreach (var entry in entries)
                {
                    var row = rows.SingleOrDefault(x => x.ModelId == entry.Id);
                    if (row is null)
                    { row = new AiModel { Provider = provider.Name, BillingRoute = route, CredentialProfileId = p.ProfileId, ModelId = entry.Id }; db.AiModels.Add(row); rows.Add(row); }
                    row.ModelName = entry.Id.StartsWith("gpt-", StringComparison.Ordinal) ? "GPT" : entry.Id.Split('-')[0];
                    row.ModelVersion = entry.Id.StartsWith("gpt-", StringComparison.Ordinal) ? entry.Id[4..] : null;
                    row.DisplayName = entry.DisplayName; row.RawMetadataJson = entry.RawJson; row.LastSeenAtUtc = now; row.IsCurrent = entry.Visible;
                }
                await db.SaveChangesAsync(ct);
                await ReconcileRowsAsync(db, rows, ct);
                await tx.CommitAsync(ct); return true;
            });
            // Preserve any concurrent token rotation; catalogue metadata is not a credential.
            await vault.UpdateAsync(route, p.ProfileId, active => { active.CatalogOrder = entries.Where(x => x.Visible).Select(x => x.Id).ToArray(); active.CatalogRefreshedAt = now; }, ct);
            return await ModelsAsync(route, ct);
        }
        finally { catalogGate.Release(); }
    }

    /// <summary>Backfills effort choices for already discovered model rows. No credentials, provider calls or model seeds.</summary>
    public async Task<EffortReconciliationResult> ReconcileEffortCatalogueAsync(CancellationToken ct)
    {
        await catalogGate.WaitAsync(ct);
        try
        {
            return await WithDatabase(async db =>
            {
                await using var tx = await db.Database.BeginTransactionAsync(ct);
                var models = await db.AiModels.ToListAsync(ct);
                var result = await ReconcileRowsAsync(db, models, ct);
                await tx.CommitAsync(ct); return result;
            });
        }
        finally { catalogGate.Release(); }
    }

    private async Task<EffortReconciliationResult> ReconcileRowsAsync(AppDbContext db, IReadOnlyList<AiModel> models, CancellationToken ct)
    {
        var ids = models.Select(x => x.Id).ToArray();
        var rows = await db.AiModelEffortLevels.Where(x => ids.Contains(x.AiModelId)).ToListAsync(ct);
        var desired = models.ToDictionary(x => x.Id, x =>
        {
            var capability = adapters.TryGetValue(x.Provider, out var a) ? a.Capabilities(x.ModelId, x.RawMetadataJson) : new Capability(false, "Provider not configured.", []);
            var codes = capability.SupportedReasoningEfforts.Distinct(StringComparer.Ordinal).ToArray();
            if (codes.Any(code => string.IsNullOrWhiteSpace(code) || code != code.Trim() || code.Length > 64 || code.Any(char.IsControl)))
                throw new AiFailure("catalog_invalid_effort", "The provider returned an unsupported effort identifier; the prior catalogue was retained.", 502);
            return (Codes: codes, Default: DefaultEffort(codes, x.RawMetadataJson), Current: x.IsCurrent);
        });
        var updated = new HashSet<AiModelEffortLevel>(); var created = 0;
        // Clear only displaced defaults before assigning replacements: the filtered unique index is immediate on SQL Server.
        foreach (var row in rows)
        {
            var d = desired[row.AiModelId];
            if (row.IsDefault && (!d.Current || row.EffortCode != d.Default || !d.Codes.Contains(row.EffortCode, StringComparer.Ordinal)))
            { row.IsDefault = false; updated.Add(row); }
        }
        await db.SaveChangesAsync(ct);
        foreach (var model in models)
        {
            var d = desired[model.Id];
            foreach (var row in rows.Where(x => x.AiModelId == model.Id))
            {
                var current = d.Current && d.Codes.Contains(row.EffortCode, StringComparer.Ordinal);
                if (row.IsCurrent != current) { row.IsCurrent = current; updated.Add(row); }
            }
            for (var index = 0; index < d.Codes.Length; index++)
            {
                var code = d.Codes[index]; var row = rows.SingleOrDefault(x => x.AiModelId == model.Id && x.EffortCode == code);
                if (row is null)
                { row = new AiModelEffortLevel { AiModelId = model.Id, EffortCode = code }; db.AiModelEffortLevels.Add(row); rows.Add(row); created++; }
                var display = DisplayEffort(code); var isDefault = d.Current && code == d.Default;
                if (row.DisplayName != display || row.SortOrder != index || row.IsDefault != isDefault || row.IsCurrent != d.Current)
                { if (row.Id > 0) updated.Add(row); row.DisplayName = display; row.SortOrder = index; row.IsDefault = isDefault; row.IsCurrent = d.Current; }
            }
        }
        await db.SaveChangesAsync(ct);
        return new(models.Count, rows.Count(x => x.IsCurrent), created, updated.Count);
    }

    private static string DisplayEffort(string code) => code switch
    { "none" => "None", "minimal" => "Minimal", "low" => "Low", "medium" => "Medium", "high" => "High", "xhigh" => "Extra high", "max" => "Maximum", _ => code };
    private static string? DefaultEffort(string[] codes, string rawMetadata)
    {
        if (codes.Contains("high", StringComparer.Ordinal)) return "high";
        try
        {
            using var metadata = System.Text.Json.JsonDocument.Parse(rawMetadata);
            if (metadata.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object && AiJson.Text(metadata.RootElement, "default_reasoning_effort") is { } declared && codes.Contains(declared, StringComparer.Ordinal)) return declared;
        }
        catch (System.Text.Json.JsonException) { }
        return codes.Contains("medium", StringComparer.Ordinal) ? "medium" : codes.FirstOrDefault();
    }

    public async Task<PreviewResult> PreviewAsync(ReviewRequest request, CancellationToken ct)
    {
        var route = AiRoutes.Check(request.BillingRoute); ReviewPrompt.Validate(request.StockContext);
        var prompt = ReviewPrompt.Build(request.StockContext); var week = ReviewPrompt.WeekKey(clock.GetUtcNow());
        var p = await vault.LoadAsync(route, ct);
        AiModel? row = null;
        if (request.ModelRowId > 0)
            row = await WithDatabase(db => db.AiModels.AsNoTracking().SingleOrDefaultAsync(x => x.Id == request.ModelRowId, ct));
        var capability = row != null && adapters.TryGetValue(row.Provider, out var adapter) ? adapter.Capabilities(row.ModelId, row.RawMetadataJson) : new Capability(false, "Choose an available research model.", []);
        var levels = row is null ? [] : await WithDatabase(db => db.AiModelEffortLevels.AsNoTracking().Where(x => x.AiModelId == row.Id && x.IsCurrent).ToListAsync(ct));
        var selectedEffort = request.Effort ?? levels.SingleOrDefault(x => x.IsDefault)?.EffortCode;
        var validEffort = selectedEffort != null && capability.SupportedReasoningEfforts.Contains(selectedEffort, StringComparer.Ordinal) && levels.Any(x => x.EffortCode == selectedEffort);
        var disabled = DateReason(request.StockContext, week) ?? (p is null ? "Connect the selected billing route." :
            row is null ? "Choose an available research model." : row.CredentialProfileId != p.ProfileId || row.BillingRoute != route ? "The model belongs to a different account or billing route. Refresh the model picker." :
            !row.IsCurrent ? "This model is no longer in the account's current catalogue." : IsStale(p) ? "Refresh the selected account's model catalogue before requesting research." :
            !capability.CanResearch ? capability.DisabledReason : !validEffort ? "Choose a current supported effort level for the selected model. Refresh models if its effort catalogue is empty." :
            route == AiRoutes.Allowance && !p.AllowanceOnlyConfirmed ? "Confirm that extra usage credits are disabled in ChatGPT before using weekly allowance." : null);
        var context = new CacheContext(row?.Provider ?? "OpenAI", row?.ModelId, route, p?.ProfileId, week, selectedEffort, ReviewPrompt.Version, ReviewPrompt.ToolsVersion);
        var fingerprint = ReviewPrompt.Fingerprint(new { request.ModelRowId, request.StockContext, context, prompt });
        return new(prompt, fingerprint, context, disabled is null, disabled);
    }

    public async Task ReviewAsync(ReviewRequest request, Func<object, Task> emit, CancellationToken cancellation)
    {
        if (!await reviewGate.WaitAsync(0, cancellation)) throw new AiFailure("review_in_progress", "A research request is already running. Cancel it before starting another.", 409);
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation); deadline.CancelAfter(TimeSpan.FromMinutes(30));
            var ct = deadline.Token;
            var preview = await PreviewAsync(request, ct);
            if (!preview.Eligible) throw new AiFailure("review_ineligible", preview.DisabledReason ?? "This review is unavailable.", 409);
            if (!IdTokenValidator.FixedEquals(preview.RequestFingerprint, request.RequestFingerprint)) throw new AiFailure("review_preview_changed", "The selected stock, prompt, model or connection changed. Review the updated prompt first.", 409);
            var p = await oauth.AuthorizedProfileAsync(request.BillingRoute, ct);
            if (p.ProfileId != preview.CacheContext.ProfileId) throw new AiFailure("account_changed", "The selected AI account changed. Preview the prompt again.", 409);
            var row = await WithDatabase(db => db.AiModels.AsNoTracking().SingleOrDefaultAsync(x => x.Id == request.ModelRowId, ct));
            if (row is null || !row.IsCurrent || row.CredentialProfileId != p.ProfileId || row.BillingRoute != p.BillingRoute || row.ModelId != preview.CacheContext.ModelId)
                throw new AiFailure("model_scope_mismatch", "The selected model is not available to this account and billing route.", 409);
            var adapter = Adapter(row.Provider); var capability = adapter.Capabilities(row.ModelId, row.RawMetadataJson);
            var latest = await vault.LoadAsync(p.BillingRoute, ct);
            if (latest?.ProfileId != p.ProfileId) throw new AiFailure("account_changed", "The selected AI connection changed. Preview the prompt again.", 409);
            if (p.BillingRoute == AiRoutes.Allowance && !latest.AllowanceOnlyConfirmed) throw new AiFailure("allowance_policy_required", "The allowance-only confirmation was revoked. Confirm the policy before requesting research.", 409);
            var effortStillCurrent = await WithDatabase(db => db.AiModelEffortLevels.AsNoTracking().AnyAsync(x => x.AiModelId == row.Id && x.IsCurrent && x.EffortCode == preview.CacheContext.Effort, ct));
            if (!capability.CanResearch || preview.CacheContext.Effort is null || !capability.SupportedReasoningEfforts.Contains(preview.CacheContext.Effort, StringComparer.Ordinal) || !effortStillCurrent)
                throw new AiFailure("model_capabilities_changed", "The selected model's research capabilities or effort levels changed. Preview the prompt again.", 409);
            capability = capability with { SelectedEffort = preview.CacheContext.Effort };
            await emit(new { type = "status", message = "Starting detailed web research with the selected model and billing route…" });
            var report = await adapter.ReviewAsync(p, row.ModelId, preview.Prompt, capability, emit, ct);
            await emit(new { type = "completed", providerEventType = "response.completed", report = new CompletedReport(report.Text, report.Citations, row.ModelId, report.ActualModelId, p.BillingRoute, row.Provider, clock.GetUtcNow(), report.RequestId, capability.Effort, p.ProfileId) });
        }
        finally { reviewGate.Release(); }
    }

    public async Task<object> StatusAsync(CancellationToken ct)
    {
        var allowance = await vault.LoadAsync(AiRoutes.Allowance, ct); var api = await vault.LoadAsync(AiRoutes.Api, ct);
        return new { reviewInProgress = reviewGate.CurrentCount == 0, connections = new { chatgpt_allowance = new { connected = allowance != null, profileId = allowance?.ProfileId, label = allowance?.Label,
            expiresAt = allowance?.ExpiresAt, allowanceOnlyConfirmed = allowance?.AllowanceOnlyConfirmed ?? false }, api = new { connected = api != null, profileId = api?.ProfileId, label = api?.Label } } };
    }
    public async Task<object> SaveApiCredentialsAsync(string? key, string? label, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(key) || key.Length > 8192 || key.Any(char.IsWhiteSpace) || key.Any(char.IsControl)) throw new AiFailure("api_key_invalid", "Enter a valid OpenAI API key.");
        label = string.IsNullOrWhiteSpace(label) ? "OpenAI API account" : label.Trim();
        if (label.Length > 120 || label.Any(char.IsControl)) throw new AiFailure("api_label_invalid", "Use a connection label of at most 120 characters.");
        var p = new CredentialProfile { BillingRoute = AiRoutes.Api, AccessToken = key, Label = label };
        // Validation is read-only model discovery, never paid inference. Persist only after success.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct); deadline.CancelAfter(TimeSpan.FromSeconds(60));
        await Adapter("OpenAI").DiscoverAsync(p, deadline.Token);
        await vault.SaveAsync(p, ct);
        return new { connected = true, profileId = p.ProfileId, label = p.Label };
    }
    private static string? DateReason(StockContext stock, string week)
    {
        if (!DateOnly.TryParseExact(stock.WeekFrom, "yyyy-MM-dd", out var from) || !DateOnly.TryParseExact(stock.WeekTo, "yyyy-MM-dd", out var to) || to < from || to > from.AddDays(6)) return "The saved week is invalid.";
        return stock.WeekFrom == week ? null : "Live AI research is available for the current IST week only. Select this week's top movers.";
    }
    private bool IsStale(CredentialProfile profile) => profile.CatalogRefreshedAt is null || clock.GetUtcNow() - profile.CatalogRefreshedAt > TimeSpan.FromHours(24);
    private IAiProvider Adapter(string name) => adapters.TryGetValue(name, out var provider) ? provider : throw new AiFailure("provider_unsupported", "This AI provider does not yet have a research adapter.");
    private ModelChoice Choice(AiModel row, CredentialProfile profile, IEnumerable<AiModelEffortLevel> rows)
    {
        var capability = adapters.TryGetValue(row.Provider, out var adapter) ? adapter.Capabilities(row.ModelId, row.RawMetadataJson) : new Capability(false, "This provider is not configured.", []);
        var levels = rows.Where(x => x.IsCurrent && capability.SupportedReasoningEfforts.Contains(x.EffortCode, StringComparer.Ordinal)).OrderBy(x => x.SortOrder).ThenBy(x => x.Id)
            .Select(x => new EffortLevelChoice(x.Id, x.EffortCode, x.DisplayName, x.SortOrder, x.IsDefault)).ToArray();
        var eligible = capability.CanResearch && levels.Length > 0;
        return new(row.Id, row.Provider, row.ModelName, row.ModelVersion, row.ModelId, row.DisplayName, levels.Select(x => x.Code).ToArray(), eligible,
            capability.DisabledReason ?? (levels.Length == 0 ? "The effort catalogue needs reconciliation. Refresh models." : null), profile.ProfileId.ToString(), row.IsCurrent,
            levels, levels.SingleOrDefault(x => x.IsDefault)?.Code);
    }
    private async Task<T> WithDatabase<T>(Func<AppDbContext, Task<T>> action)
    {
        try { await using var db = database(); return await action(db); }
        catch (SqlException e) when (e.Number is 208 or 207) { throw new AiFailure("ai_schema_missing", "The AI model catalogue schema is missing or outdated. Apply the reviewed additive AI migration, then refresh models.", 503); }
        catch (Exception e) when (e is SqlException or DbUpdateException) { throw new AiFailure("ai_database_unavailable", "The AI model catalogue database is unavailable. No research request was submitted.", 503); }
    }
}
