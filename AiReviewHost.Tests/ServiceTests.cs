using System.Net;
using System.Text.Json;
using DreamAlpha.AiReview;
using KiteConnectSample;
using KiteConnectSample.Models;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AiReviewHost.Tests;

internal sealed class ServiceFixture : IDisposable
{
    public TestFolder Folder { get; } = new();
    public FixedClock Clock { get; } = new();
    public CredentialVault Vault { get; }
    public SqliteConnection Sqlite { get; } = new("Data Source=:memory:");
    public DbContextOptions<AppDbContext> Options { get; }
    public HttpClient Http { get; }
    public AiReviewService Service { get; }
    public OAuthService OAuth { get; }
    public CredentialProfile Profile { get; } = new() { BillingRoute = AiRoutes.Allowance, AccessToken = "fake", Label = "Fixture", AllowanceOnlyConfirmed = true, Scopes = ["chatgpt.tokens.use.direct", "resource.invoke"] };
    public ServiceFixture(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler)
    {
        Sqlite.Open(); Options = new DbContextOptionsBuilder<AppDbContext>().UseSqlite(Sqlite).Options;
        using var db = Db(); db.Database.EnsureCreated();
        Vault = new(Folder.Root, new TestProtection());
        Profile.CatalogRefreshedAt = Clock.Now;
        Vault.SaveAsync(Profile).GetAwaiter().GetResult();
        Http = new(new FakeHttp(handler)); OAuth = new(Http, Vault, new(Http, Clock), Clock);
        Service = new(Db, Vault, OAuth, [new OpenAiProvider(Http)], Clock);
    }
    public AppDbContext Db() => new(Options);
    public async Task<AiModel> AddModel(string modelId = "gpt-6.3-astra", string route = AiRoutes.Allowance, Guid? profile = null)
    {
        await using var db = Db();
        var row = new AiModel { Provider = "OpenAI", ModelName = "GPT", ModelId = modelId, ModelVersion = "6.3-astra", DisplayName = modelId, BillingRoute = route, CredentialProfileId = profile ?? Profile.ProfileId, IsCurrent = true, RawMetadataJson = "{}", LastSeenAtUtc = Clock.Now };
        db.AiModels.Add(row); await db.SaveChangesAsync();
        await Service.ReconcileEffortCatalogueAsync(default); return row;
    }
    public static ReviewRequest Request(long modelId) => new() { BillingRoute = AiRoutes.Allowance, ModelRowId = modelId, StockContext = new() { QueryId = "saved-query-fixture", InstrumentId = 1234, CompanyName = "Example Company", Symbol = "EXAMPLE", Exchange = "NSE", WeekFrom = "2026-12-07", WeekTo = "2026-12-11", LowPrice = "100.25", HighPrice = "121.75" } };
    public void Dispose() { Http.Dispose(); Sqlite.Dispose(); Folder.Dispose(); }
}

[TestClass]
public sealed class ServiceTests
{
    private static Task<HttpResponseMessage> NoNetwork(HttpRequestMessage r, CancellationToken c) => throw new AssertFailedException("No network request expected.");
    [TestMethod]
    public async Task SuccessfulRefreshMarksMissingOnlyWithinSelectedAccountRouteAndRetainsUnknownFields()
    {
        using var fixture = new ServiceFixture((r, c) => Task.FromResult(FakeHttp.Json("""{"models":[{"slug":"gpt-6.2-sol","display_name":"Light model","visibility":"list","unknown":{"bullet":"•"}},{"slug":"hidden","display_name":"Hidden","visibility":"hide"}]}""")));
        var absent = await fixture.AddModel("gone"); var otherAccount = await fixture.AddModel("other-account", profile: Guid.NewGuid()); var otherRoute = await fixture.AddModel("other-route", AiRoutes.Api);
        var result = await fixture.Service.RefreshModelsAsync(AiRoutes.Allowance, default);
        Assert.AreEqual(1, result.Models.Count); Assert.AreEqual("gpt-6.2-sol", result.Models[0].ModelId); Assert.IsTrue(result.Models[0].CanResearch); Assert.IsFalse(result.Stale);
        await using var db = fixture.Db(); var rows = await db.AiModels.ToListAsync();
        Assert.IsFalse(rows.Single(x => x.Id == absent.Id).IsCurrent); Assert.IsTrue(rows.Single(x => x.Id == otherAccount.Id).IsCurrent); Assert.IsTrue(rows.Single(x => x.Id == otherRoute.Id).IsCurrent);
        var hidden = rows.Single(x => x.ModelId == "hidden"); Assert.IsFalse(hidden.IsCurrent);
        StringAssert.Contains(rows.Single(x => x.ModelId == "gpt-6.2-sol").RawMetadataJson, "•");
    }
    [TestMethod]
    public async Task FailedRefreshPreservesLastGoodCatalogueAndProfileMetadata()
    {
        using var fixture = new ServiceFixture((r, c) => Task.FromResult(FakeHttp.Json("{\"error\":{\"code\":\"usage_limit_reached\"}}", HttpStatusCode.TooManyRequests)));
        var row = await fixture.AddModel();
        await Assert.ThrowsExceptionAsync<AiFailure>(() => fixture.Service.RefreshModelsAsync(AiRoutes.Allowance, default));
        await using var db = fixture.Db(); Assert.IsTrue((await db.AiModels.SingleAsync(x => x.Id == row.Id)).IsCurrent);
        Assert.AreEqual(fixture.Clock.Now, (await fixture.Vault.LoadAsync(AiRoutes.Allowance))!.CatalogRefreshedAt);
    }
    [TestMethod]
    public async Task EmptySuccessfulDayCatalogueMarksPreviousModelsAbsentWithoutTouchingOtherProfiles()
    {
        using var fixture = new ServiceFixture((r, c) => Task.FromResult(FakeHttp.Json("{\"models\":[]}")));
        await fixture.AddModel(); await fixture.AddModel("other", profile: Guid.NewGuid());
        var result = await fixture.Service.RefreshModelsAsync(AiRoutes.Allowance, default); Assert.AreEqual(0, result.Models.Count);
        await using var db = fixture.Db(); Assert.AreEqual(1, await db.AiModels.CountAsync(x => x.IsCurrent));
    }
    [TestMethod]
    public async Task PreviewIncludesOnlyStockIdentityPricesAndFixedResearchInstructions()
    {
        using var fixture = new ServiceFixture(NoNetwork); var row = await fixture.AddModel(); var request = ServiceFixture.Request(row.Id);
        var preview = await fixture.Service.PreviewAsync(request, default); Assert.IsTrue(preview.Eligible);
        StringAssert.Contains(preview.Prompt, "Example Company (NSE:EXAMPLE)"); StringAssert.Contains(preview.Prompt, "₹100.25"); StringAssert.Contains(preview.Prompt, "this week");
        Assert.IsFalse(preview.Prompt.Contains("2026-12")); Assert.IsFalse(preview.Prompt.Contains(request.StockContext.QueryId)); StringAssert.Contains(preview.Prompt, "not the week's closing return");
        Assert.AreEqual("high", preview.CacheContext.Effort); Assert.AreEqual(AiRoutes.Allowance, preview.CacheContext.BillingRoute);
    }
    [TestMethod]
    public async Task HistoricalWeekPreviewExplainsIneligibilityWithoutNetwork()
    {
        using var fixture = new ServiceFixture(NoNetwork); var request = ServiceFixture.Request((await fixture.AddModel()).Id); request.StockContext.WeekFrom = "2026-11-30"; request.StockContext.WeekTo = "2026-12-04";
        var preview = await fixture.Service.PreviewAsync(request, default); Assert.IsFalse(preview.Eligible); StringAssert.Contains(preview.DisabledReason!, "current IST week");
    }
    [TestMethod]
    public async Task CrossRouteModelCannotDispatchAndNeverFallsBack()
    {
        using var fixture = new ServiceFixture(NoNetwork); var request = ServiceFixture.Request((await fixture.AddModel(route: AiRoutes.Api)).Id);
        var preview = await fixture.Service.PreviewAsync(request, default); Assert.IsFalse(preview.Eligible); StringAssert.Contains(preview.DisabledReason!, "different account or billing route");
        request.RequestFingerprint = preview.RequestFingerprint; await Assert.ThrowsExceptionAsync<AiFailure>(() => fixture.Service.ReviewAsync(request, _ => Task.CompletedTask, default));
    }
    [TestMethod]
    public async Task TamperedPreviewFingerprintCannotDispatch()
    {
        using var fixture = new ServiceFixture(NoNetwork); var request = ServiceFixture.Request((await fixture.AddModel()).Id);
        request.RequestFingerprint = (await fixture.Service.PreviewAsync(request, default)).RequestFingerprint; request.StockContext.HighPrice = "125";
        var error = await Assert.ThrowsExceptionAsync<AiFailure>(() => fixture.Service.ReviewAsync(request, _ => Task.CompletedTask, default)); Assert.AreEqual("review_preview_changed", error.Code);
    }
    [TestMethod]
    public async Task RevokedAllowancePolicyMakesExistingPreviewIneligible()
    {
        using var fixture = new ServiceFixture(NoNetwork); var request = ServiceFixture.Request((await fixture.AddModel()).Id);
        request.RequestFingerprint = (await fixture.Service.PreviewAsync(request, default)).RequestFingerprint;
        await fixture.OAuth.ConfirmPolicyAsync(false, default);
        var error = await Assert.ThrowsExceptionAsync<AiFailure>(() => fixture.Service.ReviewAsync(request, _ => Task.CompletedTask, default)); Assert.AreEqual("review_ineligible", error.Code);
    }
    [TestMethod]
    public async Task ReviewSendsOneInferenceAndReturnsCompleteIdentityFundingMetadata()
    {
        var calls = 0;
        using var fixture = new ServiceFixture(async (r, ct) =>
        {
            calls++; Assert.AreEqual("/v1/responses", r.RequestUri!.AbsolutePath);
            using var body = JsonDocument.Parse(await r.Content!.ReadAsStringAsync(ct)); Assert.AreEqual("gpt-6.3-astra", body.RootElement.GetProperty("model").GetString());
            return FakeHttp.Events(new { type = "response.completed", response = new { status = "completed", model = "actual-model", output = new[] { new { type = "message", content = new[] { new { type = "output_text", text = "Verified full research.", annotations = Array.Empty<object>() } } } } } });
        });
        var request = ServiceFixture.Request((await fixture.AddModel()).Id); request.RequestFingerprint = (await fixture.Service.PreviewAsync(request, default)).RequestFingerprint;
        var events = new List<JsonElement>(); await fixture.Service.ReviewAsync(request, e => { events.Add(JsonSerializer.SerializeToElement(e, AiJson.Options)); return Task.CompletedTask; }, default);
        var report = events.Single(e => e.GetProperty("type").GetString() == "completed").GetProperty("report");
        Assert.AreEqual("actual-model", report.GetProperty("actualModelId").GetString()); Assert.AreEqual("gpt-6.3-astra", report.GetProperty("requestedModelId").GetString()); Assert.AreEqual(AiRoutes.Allowance, report.GetProperty("billingRoute").GetString()); Assert.AreEqual(fixture.Profile.ProfileId.ToString(), report.GetProperty("profileId").GetString()); Assert.AreEqual(1, calls);
    }
    [TestMethod]
    public async Task ParallelResearchRequestsAreSerializedWithExplicitBusyResult()
    {
        using var entered = new SemaphoreSlim(0); using var release = new SemaphoreSlim(0);
        using var fixture = new ServiceFixture(async (r, ct) => { entered.Release(); await release.WaitAsync(ct); return FakeHttp.Events(new { type = "response.completed", response = new { status = "completed", output = new[] { new { type = "message", content = new[] { new { type = "output_text", text = "Result" } } } } } }); });
        var request = ServiceFixture.Request((await fixture.AddModel()).Id); request.RequestFingerprint = (await fixture.Service.PreviewAsync(request, default)).RequestFingerprint;
        var first = fixture.Service.ReviewAsync(request, _ => Task.CompletedTask, default); await entered.WaitAsync(TimeSpan.FromSeconds(5));
        var error = await Assert.ThrowsExceptionAsync<AiFailure>(() => fixture.Service.ReviewAsync(request, _ => Task.CompletedTask, default)); Assert.AreEqual("review_in_progress", error.Code);
        release.Release(); await first;
    }
    [TestMethod]
    public async Task AtomicVaultUpdatePreservesTokenAndRejectsReplacedAccount()
    {
        using var folder = new TestFolder(); var vault = new CredentialVault(folder.Root, new TestProtection()); var p = new CredentialProfile { BillingRoute = AiRoutes.Api, AccessToken = "token" }; await vault.SaveAsync(p);
        await Task.WhenAll(vault.UpdateAsync(AiRoutes.Api, p.ProfileId, x => x.CatalogOrder = ["model"]), vault.UpdateAsync(AiRoutes.Api, p.ProfileId, x => x.AllowanceOnlyConfirmed = true));
        var saved = (await vault.LoadAsync(AiRoutes.Api))!; Assert.AreEqual("token", saved.AccessToken); Assert.IsTrue(saved.AllowanceOnlyConfirmed); CollectionAssert.AreEqual(new[] { "model" }, saved.CatalogOrder);
        await Assert.ThrowsExceptionAsync<AiFailure>(() => vault.UpdateAsync(AiRoutes.Api, Guid.NewGuid(), _ => { }));
    }
    [TestMethod]
    public void IstWeekBoundaryUsesMondayIndiaTime()
    {
        Assert.AreEqual("2026-12-07", ReviewPrompt.WeekKey(new DateTimeOffset(2026, 12, 13, 18, 29, 59, TimeSpan.Zero)));
        Assert.AreEqual("2026-12-14", ReviewPrompt.WeekKey(new DateTimeOffset(2026, 12, 13, 18, 30, 0, TimeSpan.Zero)));
    }
}
