using System.Text.Json;
using DreamAlpha.AiReview;
using Microsoft.EntityFrameworkCore;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AiReviewHost.Tests;

[TestClass]
public sealed class EffortSelectionTests
{
    private static Task<HttpResponseMessage> NoNetwork(HttpRequestMessage r, CancellationToken c) => throw new AssertFailedException("No provider request expected.");
    private sealed class InvalidEffortProvider : IAiProvider
    {
        public string Name => "OpenAI";
        public Capability Capabilities(string id, string raw) => new(true, null, ["high", "high "]);
        public Task<IReadOnlyList<DiscoveredModel>> DiscoverAsync(CredentialProfile p, CancellationToken ct) => throw new AssertFailedException("No discovery expected.");
        public Task<ProviderReport> ReviewAsync(CredentialProfile p, string id, string prompt, Capability cap, Func<object, Task> emit, CancellationToken ct) => throw new AssertFailedException("No inference expected.");
    }

    [TestMethod]
    public async Task TrailingSpaceProviderCodeIsRejectedBeforeChangingPriorCatalogue()
    {
        using var f = new ServiceFixture(NoNetwork); await f.AddModel(); string before;
        await using (var db = f.Db()) before = JsonSerializer.Serialize(await db.AiModelEffortLevels.OrderBy(x => x.Id).Select(x => new { x.Id, x.EffortCode, x.IsDefault, x.IsCurrent }).ToArrayAsync());
        var invalid = new AiReviewService(f.Db, f.Vault, f.OAuth, [new InvalidEffortProvider()], f.Clock);
        var failure = await Assert.ThrowsExceptionAsync<AiFailure>(() => invalid.ReconcileEffortCatalogueAsync(default));
        Assert.AreEqual("catalog_invalid_effort", failure.Code);
        await using (var db = f.Db()) Assert.AreEqual(before, JsonSerializer.Serialize(await db.AiModelEffortLevels.OrderBy(x => x.Id).Select(x => new { x.Id, x.EffortCode, x.IsDefault, x.IsCurrent }).ToArrayAsync()));
    }

    [DataTestMethod]
    [DataRow("gpt-6-luna")]
    [DataRow("gpt-5.6-luna")]
    [DataRow("gpt-6.1-terra")]
    [DataRow("gpt-6-sol")]
    public void DocumentedEfficientModelsHaveExactVerifiedLevelsAndWebSearch(string id)
    {
        var capability = OpenAiModelCapabilities.Resolve(id, "{}");
        Assert.IsTrue(capability.CanResearch);
        CollectionAssert.AreEqual(new[] { "none", "low", "medium", "high", "xhigh", "max" }, capability.SupportedReasoningEfforts);
        Assert.IsFalse(OpenAiModelCapabilities.Resolve(id, "{\"supports_web_search\":false}").CanResearch);
    }

    [TestMethod]
    public async Task ExistingRealCatalogueIsReconciledWithoutNetworkAndReplayIsUnchanged()
    {
        using var f = new ServiceFixture(NoNetwork);
        await using (var db = f.Db())
        {
            db.AiModels.Add(new() { Provider = "OpenAI", ModelName = "GPT", ModelId = "gpt-6-luna", DisplayName = "Luna", BillingRoute = AiRoutes.Allowance, CredentialProfileId = f.Profile.ProfileId, RawMetadataJson = "{}", LastSeenAtUtc = f.Clock.Now });
            await db.SaveChangesAsync();
        }
        var first = await f.Service.ReconcileEffortCatalogueAsync(default);
        Assert.AreEqual(1, first.Models); Assert.AreEqual(6, first.Created); Assert.AreEqual(6, first.CurrentEfforts);
        var second = await f.Service.ReconcileEffortCatalogueAsync(default);
        Assert.AreEqual(0, second.Created); Assert.AreEqual(0, second.Updated);
        var result = await f.Service.ModelsAsync(AiRoutes.Allowance, default); var model = result.Models.Single();
        Assert.IsTrue(model.CanResearch); Assert.AreEqual("high", model.DefaultEffort); Assert.AreEqual(6, model.EffortLevels.Count);
        Assert.AreEqual("high", model.EffortLevels.Single(x => x.IsDefault).Code);
    }

    [TestMethod]
    public async Task EffortChoiceChangesFingerprintAndOnlySelectedEffortIsDispatched()
    {
        var calls = 0;
        using var f = new ServiceFixture(async (r, ct) =>
        {
            calls++; using var body = JsonDocument.Parse(await r.Content!.ReadAsStringAsync(ct));
            Assert.AreEqual("low", body.RootElement.GetProperty("reasoning").GetProperty("effort").GetString());
            return FakeHttp.Events(new { type = "response.completed", response = new { status = "completed", output = new[] { new { type = "message", content = new[] { new { type = "output_text", text = "Selected low effort" } } } } } });
        });
        var request = ServiceFixture.Request((await f.AddModel()).Id);
        var defaultPreview = await f.Service.PreviewAsync(request, default); Assert.AreEqual("high", defaultPreview.CacheContext.Effort);
        request.Effort = "low"; var lowPreview = await f.Service.PreviewAsync(request, default);
        Assert.IsTrue(lowPreview.Eligible); Assert.AreNotEqual(defaultPreview.RequestFingerprint, lowPreview.RequestFingerprint);
        request.RequestFingerprint = lowPreview.RequestFingerprint;
        var events = new List<JsonElement>(); await f.Service.ReviewAsync(request, x => { events.Add(JsonSerializer.SerializeToElement(x, AiJson.Options)); return Task.CompletedTask; }, default);
        Assert.AreEqual("low", events.Single(x => x.GetProperty("type").GetString() == "completed").GetProperty("report").GetProperty("effort").GetString());
        Assert.AreEqual(1, calls);
    }

    [DataTestMethod]
    [DataRow("none")]
    [DataRow("HIGH")]
    [DataRow("high ")]
    [DataRow("unknown")]
    public async Task UnsupportedOrTamperedEffortCannotDispatch(string effort)
    {
        using var f = new ServiceFixture(NoNetwork); var request = ServiceFixture.Request((await f.AddModel()).Id); request.Effort = effort;
        var preview = await f.Service.PreviewAsync(request, default); Assert.IsFalse(preview.Eligible);
        request.RequestFingerprint = preview.RequestFingerprint;
        var failure = await Assert.ThrowsExceptionAsync<AiFailure>(() => f.Service.ReviewAsync(request, _ => Task.CompletedTask, default));
        Assert.AreEqual("review_ineligible", failure.Code);
    }

    [TestMethod]
    public async Task EffortRemovedAfterPreviewIsRejectedWithoutInference()
    {
        using var f = new ServiceFixture(NoNetwork); var model = await f.AddModel(); var request = ServiceFixture.Request(model.Id); request.Effort = "low";
        request.RequestFingerprint = (await f.Service.PreviewAsync(request, default)).RequestFingerprint;
        await using (var db = f.Db()) { (await db.AiModelEffortLevels.SingleAsync(x => x.AiModelId == model.Id && x.EffortCode == "low")).IsCurrent = false; await db.SaveChangesAsync(); }
        var failure = await Assert.ThrowsExceptionAsync<AiFailure>(() => f.Service.ReviewAsync(request, _ => Task.CompletedTask, default));
        Assert.AreEqual("review_ineligible", failure.Code);
    }

    [TestMethod]
    public async Task ChangedDefaultUsesTwoPhaseUpdateAndInactiveModelsLoseCurrentEfforts()
    {
        using var f = new ServiceFixture(NoNetwork); var model = await f.AddModel("gpt-6-luna");
        await using (var db = f.Db())
        {
            var saved = await db.AiModels.SingleAsync(x => x.Id == model.Id);
            saved.RawMetadataJson = "{\"supported_reasoning_efforts\":[\"low\",\"medium\"],\"default_reasoning_effort\":\"medium\"}";
            await db.SaveChangesAsync();
        }
        await f.Service.ReconcileEffortCatalogueAsync(default);
        await using (var db = f.Db())
        {
            var levels = await db.AiModelEffortLevels.Where(x => x.AiModelId == model.Id).ToListAsync();
            Assert.AreEqual("medium", levels.Single(x => x.IsDefault && x.IsCurrent).EffortCode);
            Assert.AreEqual(2, levels.Count(x => x.IsCurrent)); Assert.IsFalse(levels.Single(x => x.EffortCode == "high").IsDefault);
            (await db.AiModels.SingleAsync(x => x.Id == model.Id)).IsCurrent = false; await db.SaveChangesAsync();
        }
        await f.Service.ReconcileEffortCatalogueAsync(default);
        await using (var db = f.Db())
        { Assert.AreEqual(0, await db.AiModelEffortLevels.CountAsync(x => x.AiModelId == model.Id && (x.IsCurrent || x.IsDefault))); Assert.AreEqual(6, await db.AiModelEffortLevels.CountAsync(x => x.AiModelId == model.Id)); }
    }

    [TestMethod]
    public async Task FailedDiscoveryRetainsEffortRowsExactly()
    {
        using var f = new ServiceFixture((r, ct) => Task.FromResult(FakeHttp.Json("{\"error\":{\"code\":\"usage_limit_reached\"}}", System.Net.HttpStatusCode.TooManyRequests)));
        await f.AddModel("gpt-6-luna"); string before;
        await using (var db = f.Db()) before = JsonSerializer.Serialize(await db.AiModelEffortLevels.OrderBy(x => x.Id).Select(x => new { x.Id, x.EffortCode, x.IsDefault, x.IsCurrent, x.SortOrder }).ToArrayAsync());
        await Assert.ThrowsExceptionAsync<AiFailure>(() => f.Service.RefreshModelsAsync(AiRoutes.Allowance, default));
        await using (var db = f.Db()) Assert.AreEqual(before, JsonSerializer.Serialize(await db.AiModelEffortLevels.OrderBy(x => x.Id).Select(x => new { x.Id, x.EffortCode, x.IsDefault, x.IsCurrent, x.SortOrder }).ToArrayAsync()));
    }
}
