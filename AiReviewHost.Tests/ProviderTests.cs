using System.Net;
using System.Text;
using System.Text.Json;
using DreamAlpha.AiReview;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AiReviewHost.Tests;

internal sealed class FakeHttp(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
{
    public int Calls { get; private set; }
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) { Calls++; return send(request, cancellationToken); }
    public static HttpResponseMessage Json(string body, HttpStatusCode status = HttpStatusCode.OK) => new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    public static HttpResponseMessage Events(params object[] items) => new(HttpStatusCode.OK) { Content = new StringContent(string.Join("", items.Select(x => "data: " + JsonSerializer.Serialize(x, AiJson.Options) + "\n\n")), Encoding.UTF8, "text/event-stream") };
}

[TestClass]
public sealed class ProviderTests
{
    [TestMethod]
    public async Task ParsesApiCatalogueWithExactUnknownMetadata()
    {
        const string body = "{\"data\":[{\"id\":\"gpt-6.3-astra\",\"unknown\":{\"unicode\":\"₹•\"}},{\"id\":\"unknown-model\"}]}";
        var handler = new FakeHttp((req, ct) => { Assert.AreEqual("Bearer", req.Headers.Authorization?.Scheme); Assert.AreEqual("fake-key", req.Headers.Authorization?.Parameter); return Task.FromResult(FakeHttp.Json(body)); });
        var models = await new OpenAiProvider(new HttpClient(handler)).DiscoverAsync(new() { BillingRoute = AiRoutes.Api, AccessToken = "fake-key" }, default);
        CollectionAssert.AreEqual(new[] { "gpt-6.3-astra", "unknown-model" }, models.Select(x => x.Id).ToArray());
        StringAssert.Contains(models[0].RawJson, "₹•"); Assert.IsTrue(models.All(x => x.Visible));
    }
    [TestMethod]
    public async Task ParsesAllowanceSlugDisplayVisibilityAndOrdering()
    {
        var handler = new FakeHttp((req, ct) => Task.FromResult(FakeHttp.Json("""{"models":[{"slug":"z","display_name":"First","visibility":"list"},{"slug":"a","display_name":"Hidden","visibility":"hide"}]}""")));
        var result = await new OpenAiProvider(new HttpClient(handler)).DiscoverAsync(new() { BillingRoute = AiRoutes.Allowance, AccessToken = "fake-token" }, default);
        Assert.AreEqual("z", result[0].Id); Assert.AreEqual("First", result[0].DisplayName); Assert.IsTrue(result[0].Visible); Assert.IsFalse(result[1].Visible);
    }
    [DataTestMethod]
    [DataRow("{\"models\":[]}")]
    [DataRow("{\"data\":[{\"id\":\"x\"},{\"id\":\"x\"}]}")]
    [DataRow("{\"data\":[null]}")]
    public async Task MalformedCatalogueCannotBecomeSuccessfulEmptyRefresh(string body)
    {
        var provider = new OpenAiProvider(new HttpClient(new FakeHttp((r, c) => Task.FromResult(FakeHttp.Json(body)))));
        var error = await Assert.ThrowsExceptionAsync<AiFailure>(() => provider.DiscoverAsync(new() { BillingRoute = AiRoutes.Api, AccessToken = "fake" }, default));
        Assert.AreEqual("catalog_invalid", error.Code);
    }
    [TestMethod]
    public void UnknownCompatibilityDisabledAndMetadataSelectsHighestVerifiedEffort()
    {
        var provider = new OpenAiProvider(new HttpClient());
        Assert.IsFalse(provider.Capabilities("some-future-gpt", "{}").CanResearch);
        var capability = provider.Capabilities("provider-new", """{"supports_web_search":true,"supported_reasoning_efforts":["high","low","max","unsupported"]}""");
        Assert.IsTrue(capability.CanResearch); Assert.AreEqual("max", capability.Effort);
        Assert.AreEqual("max", provider.Capabilities("gpt-6.3-astra", "{}").Effort);
        Assert.IsFalse(provider.Capabilities("gpt-6.3-sol", "{}").CanResearch);
    }
    [TestMethod]
    public void ExplicitCatalogueDenialOverridesKnownCompatibility()
    {
        var p = new OpenAiProvider(new HttpClient());
        Assert.IsFalse(p.Capabilities("gpt-6.3-astra", "{\"supports_web_search\":false}").CanResearch);
        Assert.IsFalse(p.Capabilities("gpt-6.2-sol", "{\"supported_tools\":[\"file_search\"]}").CanResearch);
        Assert.IsFalse(p.Capabilities("gpt-6.1-sol", "{\"supported_reasoning_efforts\":[]}").CanResearch);
    }
    [TestMethod]
    public void SubscriptionUsageErrorsRemainActionableWithoutFallback()
    {
        Assert.AreEqual(429, OpenAiProvider.FailureForCode("subscription_sharing_usage_limit_exceeded", 502).Status);
        Assert.AreEqual(503, OpenAiProvider.FailureForCode("subscription_sharing_usage_unavailable", 502).Status);
        Assert.AreEqual(403, OpenAiProvider.FailureForCode("subscription_sharing_user_not_eligible", 502).Status);
    }
    [TestMethod]
    public void AllowanceRequestHasOnlySupportedPublicFieldsAndNoPrivateReasoning()
    {
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(OpenAiProvider.RequestBody("gpt-6.3-astra", "Prompt", new(true, null, ["high", "max"])), AiJson.Options));
        var root = json.RootElement;
        CollectionAssert.AreEquivalent(new[] { "model", "input", "store", "stream", "reasoning", "tools" }, root.EnumerateObject().Select(x => x.Name).ToArray());
        Assert.IsFalse(root.GetProperty("store").GetBoolean()); Assert.IsTrue(root.GetProperty("stream").GetBoolean());
        Assert.AreEqual(JsonValueKind.Array, root.GetProperty("input").ValueKind); Assert.AreEqual("max", root.GetProperty("reasoning").GetProperty("effort").GetString());
        Assert.AreEqual("web_search", root.GetProperty("tools")[0].GetProperty("type").GetString());
    }
    [TestMethod]
    public async Task StreamingReportUsesActualModelAndSafeCitationsWithoutReasoning()
    {
        var complete = new { type = "response.completed", response = new { status = "completed", model = "gpt-6.3-astra-actual", output = new object[] {
            new { type="reasoning", content=new[]{new {type="output_text",text="PRIVATE"}} },
            new {type="message",content=new[]{new{type="output_text",text="Company event.",annotations=new object[]{new{type="url_citation",url="https://nseindia.com/filing",title="Filing",start_index=0,end_index=7}, new{type="url_citation",url="javascript:bad()",title="Bad",start_index=0,end_index=1}}}}}
        } } };
        var handler = new FakeHttp((req, ct) => Task.FromResult(FakeHttp.Events(new { type = "response.output_text.delta", delta = "Company event." }, complete)));
        var events = new List<string>();
        var report = await new OpenAiProvider(new HttpClient(handler)).ReviewAsync(new() { AccessToken = "fake", BillingRoute = AiRoutes.Allowance }, "gpt-6.3-astra", "Prompt", new(true, null, ["max"]), x => { events.Add(JsonSerializer.Serialize(x, AiJson.Options)); return Task.CompletedTask; }, default);
        Assert.AreEqual("Company event.", report.Text); Assert.AreEqual("gpt-6.3-astra-actual", report.ActualModelId); Assert.AreEqual(1, report.Citations.Count); Assert.AreEqual(0, report.Citations[0].StartIndex);
        Assert.IsFalse(events.Any(x => x.Contains("PRIVATE"))); Assert.AreEqual(1, handler.Calls);
    }
    [TestMethod]
    public async Task UsageLimitDoesNotRetryOrSwitchBilling()
    {
        var handler = new FakeHttp((req, ct) => Task.FromResult(FakeHttp.Json("{\"error\":{\"code\":\"insufficient_quota\",\"message\":\"SECRET DETAIL\"}}", HttpStatusCode.TooManyRequests)));
        var error = await Assert.ThrowsExceptionAsync<AiFailure>(() => new OpenAiProvider(new HttpClient(handler)).ReviewAsync(new() { BillingRoute = AiRoutes.Allowance, AccessToken = "fake" }, "gpt-6.3-astra", "Prompt", new(true, null, ["max"]), _ => Task.CompletedTask, default));
        Assert.AreEqual("quota_or_rate_limit", error.Code); Assert.IsFalse(error.Message.Contains("SECRET")); Assert.AreEqual(1, handler.Calls);
    }
    [TestMethod]
    public async Task PublicProviderLifecycleIsForwardedWithoutReasoningOrPrivatePayloads()
    {
        var handler = new FakeHttp((req, ct) => Task.FromResult(FakeHttp.Events(
            new { type = "response.created", response = new { id = "fixture", private_metadata = "PRIVATE" } },
            new { type = "response.in_progress" },
            new { type = "response.web_search_call.in_progress" },
            new { type = "response.web_search_call.searching" },
            new { type = "response.web_search_call.completed" },
            new { type = "response.reasoning_summary_text.delta", delta = "PRIVATE" },
            new { type = "response.output_text.delta", delta = "Public response" },
            new { type = "response.completed", response = new { status = "completed", model = "fixture-model", output = new[] { new { type = "message", content = new[] { new { type = "output_text", text = "Public response" } } } } } })));
        var events = new List<JsonElement>();
        var report = await new OpenAiProvider(new HttpClient(handler)).ReviewAsync(new() { AccessToken = "fake" }, "gpt-6.3-astra", "Prompt", new(true, null, ["max"]), item => { events.Add(JsonSerializer.SerializeToElement(item, AiJson.Options)); return Task.CompletedTask; }, default);
        var providerEvents = events.Where(e => e.TryGetProperty("providerEventType", out _)).ToArray();
        CollectionAssert.AreEqual(new[] { "response.created", "response.in_progress", "response.web_search_call.in_progress", "response.web_search_call.searching", "response.web_search_call.completed", "response.output_text.delta" }, providerEvents.Select(e => e.GetProperty("providerEventType").GetString()).ToArray());
        Assert.AreEqual("Public response", report.Text); Assert.AreEqual(1, handler.Calls);
        Assert.IsFalse(events.Any(e => e.GetRawText().Contains("PRIVATE", StringComparison.Ordinal)));
        Assert.IsTrue(providerEvents.Take(5).All(e => e.GetProperty("type").GetString() == "status"));
    }
    [TestMethod]
    public async Task InterruptedStreamRetainsDeltaButDoesNotDeclareCompletion()
    {
        var handler = new FakeHttp((r, c) => Task.FromResult(FakeHttp.Events(new { type = "response.output_text.delta", delta = "Partial result" })));
        var events = new List<object>();
        var error = await Assert.ThrowsExceptionAsync<AiFailure>(() => new OpenAiProvider(new HttpClient(handler)).ReviewAsync(new() { AccessToken = "fake" }, "gpt-6.3-astra", "Prompt", new(true, null, ["max"]), e => { events.Add(e); return Task.CompletedTask; }, default));
        Assert.AreEqual("stream_interrupted", error.Code); Assert.AreEqual(1, events.Select(x => JsonSerializer.SerializeToElement(x, AiJson.Options)).Count(x => x.GetProperty("type").GetString() == "delta")); Assert.AreEqual(1, handler.Calls);
        StringAssert.Contains(error.Message, "received 1 events; last event: response.output_text.delta");
    }

    [TestMethod]
    public async Task FinalCompletedPacketAtEofIsConsumedWithoutTrailingBlankLine()
    {
        var packet = JsonSerializer.Serialize(new { type = "response.completed", response = new { status = "completed", model = "fixture-model", output = new[] { new { type = "message", content = new[] { new { type = "output_text", text = "Complete at EOF" } } } } } });
        var handler = new FakeHttp((r, c) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("data: " + packet, Encoding.UTF8, "text/event-stream") }));
        var report = await new OpenAiProvider(new HttpClient(handler)).ReviewAsync(new() { AccessToken = "fake" }, "gpt-6.3-astra", "Prompt", new(true, null, ["max"]), _ => Task.CompletedTask, default);
        Assert.AreEqual("Complete at EOF", report.Text); Assert.AreEqual(1, handler.Calls);
    }
    [TestMethod]
    public async Task CancellationPropagatesWithoutRetry()
    {
        var handler = new FakeHttp(async (r, ct) => { await Task.Delay(Timeout.InfiniteTimeSpan, ct); return FakeHttp.Json("{}"); });
        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));
        await Assert.ThrowsExceptionAsync<TaskCanceledException>(() => new OpenAiProvider(new HttpClient(handler)).ReviewAsync(new() { AccessToken = "fake" }, "gpt-6.3-astra", "Prompt", new(true, null, ["max"]), _ => Task.CompletedTask, cancel.Token));
        Assert.AreEqual(1, handler.Calls);
    }
}
