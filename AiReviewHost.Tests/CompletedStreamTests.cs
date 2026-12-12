using System.Net;
using System.Text;
using System.Text.Json;
using DreamAlpha.AiReview;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AiReviewHost.Tests;

[TestClass]
public sealed class CompletedStreamTests
{
    private static JsonElement Event(string json) => JsonSerializer.Deserialize<JsonElement>(json);
    private static object Delta(string text, int output = 1, int content = 0) => new { type = "response.output_text.delta", output_index = output, content_index = content, delta = text };
    private static object Complete(object? output) => new { type = "response.completed", response = new { id = "resp_complete", status = "completed", model = "actual-fixture-model", output } };
    private static async Task<(ProviderReport Report, FakeHttp Http, List<JsonElement> Events)> Run(params object[] events)
    {
        var handler = new FakeHttp((r, c) => Task.FromResult(FakeHttp.Events(events)));
        var emitted = new List<JsonElement>();
        var result = await new OpenAiProvider(new HttpClient(handler)).ReviewAsync(new() { AccessToken = "fake", BillingRoute = AiRoutes.Allowance }, "gpt-6-luna", "Prompt", new(true, null, ["high"]), item => { emitted.Add(JsonSerializer.SerializeToElement(item, AiJson.Options)); return Task.CompletedTask; }, default);
        return (result, handler, emitted);
    }

    [DataTestMethod]
    [DataRow("{\"type\":\"response.completed\",\"response\":{\"status\":\"completed\",\"id\":\"resp_complete\",\"model\":\"actual-fixture-model\"}}")]
    [DataRow("{\"type\":\"response.completed\",\"response\":{\"status\":\"completed\",\"id\":\"resp_complete\",\"model\":\"actual-fixture-model\",\"output\":null}}")]
    [DataRow("{\"type\":\"response.completed\",\"response\":{\"status\":\"completed\",\"id\":\"resp_complete\",\"model\":\"actual-fixture-model\",\"output\":[]}}")]
    public async Task SparseCompletionRetainsStreamedAnswer(string completion)
    {
        const string text = "# Report\n\nExact Unicode: ₹ • 😀\r\nNext line.";
        var (report, http, events) = await Run(Delta(text[..12]), Delta(text[12..]), Event(completion));
        Assert.AreEqual(text, report.Text); Assert.AreEqual("actual-fixture-model", report.ActualModelId); Assert.AreEqual("resp_complete", report.RequestId);
        Assert.AreEqual(1, http.Calls); Assert.AreEqual("completed", events.Last().GetProperty("diagnostics").GetProperty("outcome").GetString());
        Assert.AreEqual("response.completed", events.Last().GetProperty("diagnostics").GetProperty("terminalEventType").GetString());
    }

    [TestMethod]
    public async Task DonePartsReplacePartialDeltasAndPreserveAnnotationsWithoutDuplicates()
    {
        var citation = new { type = "url_citation", url = "https://example.com/filing", title = "Original filing", start_index = 3, end_index = 9 };
        var part = new { type = "output_text", text = "😀 Filing.\r\nEnd", annotations = new object[] { citation, new { type = "url_citation", url = "javascript:bad()", start_index = 0, end_index = 1 } } };
        var (report, _, _) = await Run(
            Delta("partial"),
            new { type = "response.output_text.annotation.added", output_index = 1, content_index = 0, annotation = citation },
            new { type = "response.output_text.done", output_index = 1, content_index = 0, text = part.text },
            new { type = "response.content_part.done", output_index = 1, content_index = 0, part },
            new { type = "response.output_item.done", output_index = 1, item = new { type = "message", role = "assistant", content = new[] { part } } },
            Complete(null));
        Assert.AreEqual(part.text, report.Text); Assert.AreEqual(1, report.Citations.Count);
        Assert.AreEqual(3, report.Citations[0].StartIndex); Assert.AreEqual(9, report.Citations[0].EndIndex); Assert.AreEqual("Original filing", report.Citations[0].Title);
    }

    [TestMethod]
    public async Task ItemDoneCanSupplyPublicTextWithoutDeltasAndOrdersPartsByProviderIndices()
    {
        var (report, _, _) = await Run(
            new { type = "response.output_item.done", output_index = 3, item = new { type = "message", role = "assistant", content = new[] { new { type = "output_text", text = "Second.", annotations = Array.Empty<object>() } } } },
            new { type = "response.content_part.done", output_index = 1, content_index = 1, part = new { type = "output_text", text = "Filing.", annotations = new[] { new { type = "url_citation", url = "https://example.com", title = "Site", start_index = 0, end_index = 6 } } } },
            new { type = "response.output_text.done", output_index = 1, content_index = 0, text = "😀 " },
            Complete(Array.Empty<object>()));
        Assert.AreEqual("😀 Filing.Second.", report.Text); Assert.AreEqual(3, report.Citations[0].StartIndex); Assert.AreEqual(9, report.Citations[0].EndIndex);
    }

    [TestMethod]
    public async Task ReadableTerminalProjectionRemainsAuthoritativeAndMergesMatchingCitations()
    {
        var citation = new { type = "url_citation", url = "https://example.com", title = "Site", start_index = 0, end_index = 6 };
        var (matched, _, _) = await Run(Delta("Filing."), new { type = "response.output_text.annotation.added", output_index = 1, content_index = 0, annotation = citation }, Complete(new[] { new { type = "message", content = new[] { new { type = "output_text", text = "Filing." } } } }));
        Assert.AreEqual("Filing.", matched.Text); Assert.AreEqual(1, matched.Citations.Count);
        var (corrected, _, _) = await Run(Delta("Old partial"), Complete(new[] { new { type = "message", content = new[] { new { type = "output_text", text = "Authoritative final" } } } }));
        Assert.AreEqual("Authoritative final", corrected.Text); Assert.AreEqual(0, corrected.Citations.Count);
    }

    [TestMethod]
    public async Task SparseTerminalPreservesPreviouslyObservedResponseModelAndId()
    {
        var (report, _, _) = await Run(new { type = "response.created", response = new { id = "resp_initial", model = "actual-initial-model" } }, Delta("Public answer"), Event("""{"type":"response.completed","response":{"status":"completed"}}"""));
        Assert.AreEqual("actual-initial-model", report.ActualModelId); Assert.AreEqual("resp_initial", report.RequestId);
    }

    [TestMethod]
    public async Task ReasoningAndNonAssistantMessagesNeverBecomeFallbackOrPublicDeltas()
    {
        var (report, _, events) = await Run(
            new { type = "response.output_item.added", output_index = 0, item = new { type = "reasoning", id = "reasoning-id" } },
            Delta("PRIVATE REASONING", 0),
            new { type = "response.reasoning_summary_text.delta", delta = "PRIVATE SUMMARY" },
            new { type = "response.output_item.done", output_index = 2, item = new { type = "message", role = "user", content = new[] { new { type = "output_text", text = "PRIVATE USER" } } } },
            Delta("Public answer", 1),
            Complete(new object[] { new { type = "reasoning", content = new[] { new { type = "output_text", text = "PRIVATE REASONING" } } } }));
        Assert.AreEqual("Public answer", report.Text);
        Assert.IsFalse(events.Any(e => e.GetRawText().Contains("PRIVATE", StringComparison.Ordinal)));
    }

    [TestMethod]
    public async Task UntaggedLegacyDeltasDoNotCollideWithUnindexedSearchItems()
    {
        var (report, _, events) = await Run(new { type = "response.output_item.added", item = new { type = "web_search_call", id = "search-id" } }, new { type = "response.output_text.delta", delta = "Public answer" }, Complete(null));
        Assert.AreEqual("Public answer", report.Text); Assert.IsTrue(events.Any(e => e.GetProperty("type").GetString() == "delta"));
    }

    [DataTestMethod]
    [DataRow("{\"type\":\"response.incomplete\",\"response\":{\"status\":\"incomplete\",\"error\":null,\"incomplete_details\":{\"reason\":\"max_output_tokens\"}}}", "research_incomplete")]
    [DataRow("{\"type\":\"response.failed\",\"response\":{\"status\":\"failed\"}}", "provider_error")]
    [DataRow("{\"type\":\"response.completed\",\"response\":{\"status\":\"incomplete\"}}", "research_incomplete")]
    public async Task PartialTextDoesNotTurnFailedOrIncompleteResponsesIntoSuccess(string terminal, string expected)
    {
        var error = await Assert.ThrowsExceptionAsync<AiFailure>(() => Run(Delta("Readable partial answer"), Event(terminal)));
        Assert.AreEqual(expected, error.Code);
    }

    [TestMethod]
    public async Task DoneWithoutResponseCompletedStillFailsWithoutRetry()
    {
        var handler = new FakeHttp((r, c) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("data: {\"type\":\"response.output_text.delta\",\"delta\":\"Partial\"}\n\ndata: [DONE]\n\n", Encoding.UTF8, "text/event-stream") }));
        var error = await Assert.ThrowsExceptionAsync<AiFailure>(() => new OpenAiProvider(new HttpClient(handler)).ReviewAsync(new() { AccessToken = "fake" }, "gpt-6-luna", "Prompt", new(true, null, ["high"]), _ => Task.CompletedTask, default));
        Assert.AreEqual("stream_interrupted", error.Code); Assert.AreEqual(1, handler.Calls);
    }

    [TestMethod]
    public async Task EmptyOrWhitespaceOnlyCompletedResponsesStayEmpty()
    {
        foreach (var deltas in new[] { "", " \r\n\t" })
        {
            var error = await Assert.ThrowsExceptionAsync<AiFailure>(() => Run(Delta(deltas), Complete(null)));
            Assert.AreEqual("research_empty", error.Code);
        }
    }

    [TestMethod]
    public async Task ExplicitRefusalCannotBeReplacedWithEarlierPartialText()
    {
        var refusalEvents = new object[] {
            new { type = "response.refusal.done", refusal = "Public refusal" },
            new { type = "response.content_part.done", output_index = 1, content_index = 0, part = new { type = "refusal", refusal = "Public refusal" } }
        };
        foreach (var refusal in refusalEvents)
        {
            var error = await Assert.ThrowsExceptionAsync<AiFailure>(() => Run(Delta("Earlier partial"), refusal, Complete(null)));
            Assert.AreEqual("research_refused", error.Code);
        }
        var terminalError = await Assert.ThrowsExceptionAsync<AiFailure>(() => Run(Delta("Earlier partial"), Complete(new[] { new { type = "message", content = new[] { new { type = "refusal", refusal = "Public refusal" } } } })));
        Assert.AreEqual("research_refused", terminalError.Code);
    }
}
