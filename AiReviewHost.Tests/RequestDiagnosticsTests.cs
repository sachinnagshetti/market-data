using System.Net;
using System.Text;
using System.Text.Json;
using DreamAlpha.AiReview;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AiReviewHost.Tests;

[TestClass]
public sealed class RequestDiagnosticsTests
{
    private sealed class CaptureSink(bool fail = false) : IRequestDiagnosticsSink
    {
        public RequestDiagnosticsSnapshot? Saved { get; private set; }
        public int Calls { get; private set; }
        public bool SaveTokenWasCancelled { get; private set; }
        public Task<RequestDiagnosticsSnapshot> SaveAsync(RequestDiagnosticsSnapshot snapshot, CancellationToken cancellationToken)
        {
            Calls++; SaveTokenWasCancelled = cancellationToken.IsCancellationRequested; Saved = snapshot;
            if (fail) throw new IOException("PRIVATE disk detail");
            return Task.FromResult(snapshot with { ReceiptStatus = "saved", ReceiptRelativePath = ".work/ai-request-diagnostics/fixture.json" });
        }
    }
    private static object Complete(string text = "Public answer") => new
    {
        type = "response.completed", sequence_number = 20,
        response = new { id = "resp_fixture", status = "completed", model = "gpt-6-luna", output = new[] { new { type = "message", content = new[] { new { type = "output_text", text } } } } }
    };
    private static CredentialProfile Profile() => new() { BillingRoute = AiRoutes.Allowance, AccessToken = "TOKEN_PRIVATE" };
    private static Capability Capability() => new(true, null, ["low", "high"], "low");

    [TestMethod]
    public async Task CompleteRequestHasClientIdTransportTimingDistinctSearchAndSequenceMetadataWithoutPayloads()
    {
        string? clientId = null; var sink = new CaptureSink();
        var handler = new FakeHttp((request, ct) =>
        {
            clientId = request.Headers.GetValues("X-Client-Request-Id").Single(); Assert.IsTrue(Guid.TryParse(clientId, out _));
            var response = FakeHttp.Events(
                new { type = "response.created", sequence_number = 1, response = new { id = "resp_fixture", model = "gpt-6-luna", private_token = "TOKEN_PRIVATE" } },
                new { type = "response.web_search_call.in_progress", sequence_number = 2, item_id = "ws_first", query = "QUERY_PRIVATE" },
                new { type = "response.web_search_call.searching", sequence_number = 3, item_id = "ws_first" },
                new { type = "response.web_search_call.completed", sequence_number = 3, item_id = "ws_first" },
                new { type = "response.output_item.added", sequence_number = 0, item = new { type = "web_search_call", id = "ws_second", action = new { query = "QUERY_PRIVATE" } } },
                new { type = "response.reasoning_summary_text.delta", sequence_number = 8, delta = "REASONING_PRIVATE" },
                new { type = "response.output_text.delta", sequence_number = 10, delta = "Public answer" }, Complete());
            response.Version = new Version(2, 0); response.Headers.Add("x-request-id", "req_fixture"); return Task.FromResult(response);
        });
        var events = new List<JsonElement>();
        var report = await new OpenAiProvider(new HttpClient(handler), sink).ReviewAsync(Profile(), "gpt-6-luna", "PROMPT_PRIVATE", Capability(), value => { events.Add(JsonSerializer.SerializeToElement(value, AiJson.Options)); return Task.CompletedTask; }, default);
        Assert.AreEqual("Public answer", report.Text); Assert.AreEqual(1, handler.Calls); Assert.AreEqual(1, sink.Calls);
        var d = sink.Saved!; Assert.AreEqual(clientId, d.ClientRequestId); Assert.AreEqual("req_fixture", d.ProviderRequestId); Assert.AreEqual("resp_fixture", d.ResponseId);
        Assert.AreEqual(200, d.HttpStatus); Assert.AreEqual("2.0", d.HttpVersion); Assert.AreEqual("text/event-stream", d.ContentType);
        Assert.AreEqual("gpt-6-luna", d.ActualModelId); Assert.AreEqual("low", d.Effort); Assert.AreEqual("completed", d.Outcome);
        Assert.AreEqual(8L, d.TotalEvents); Assert.AreEqual(2, d.DistinctSearchCount); Assert.AreEqual(1L, d.DuplicateSequenceCount); Assert.AreEqual(1L, d.OutOfOrderSequenceCount);
        Assert.AreEqual(20L, d.LastSequenceNumber); Assert.AreEqual("response.completed", d.TerminalEventType); Assert.AreEqual(13L, d.AnswerCharacterCount);
        Assert.IsNotNull(d.TimeToFirstEventMs); Assert.IsNotNull(d.TimeToFirstTextMs); Assert.IsTrue(d.ElapsedMs >= d.TimeToFirstEventMs); Assert.IsTrue(d.CompletedAt >= d.StartedAt);
        var json = JsonSerializer.Serialize(d, AiJson.Options);
        foreach (var privateValue in new[] { "TOKEN_PRIVATE", "QUERY_PRIVATE", "REASONING_PRIVATE", "PROMPT_PRIVATE", "Public answer", "ws_first", "ws_second" }) Assert.IsFalse(json.Contains(privateValue, StringComparison.Ordinal), privateValue);
        var last = events.Last(); Assert.AreEqual("diagnostics", last.GetProperty("type").GetString()); Assert.AreEqual("saved", last.GetProperty("diagnostics").GetProperty("receiptStatus").GetString());
    }

    [TestMethod]
    public async Task DoneMarkerWithoutSemanticCompletionRemainsInterruptedAndRetainsCorrelation()
    {
        var sink = new CaptureSink();
        var handler = new FakeHttp((r, c) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        { Content = new StringContent("data: {\"type\":\"response.output_text.delta\",\"sequence_number\":7,\"delta\":\"Partial\"}\n\ndata: [DONE]\n\n", Encoding.UTF8, "text/event-stream") }));
        var failure = await Assert.ThrowsExceptionAsync<AiFailure>(() => new OpenAiProvider(new HttpClient(handler), sink).ReviewAsync(Profile(), "gpt-6-luna", "PROMPT_PRIVATE", Capability(), _ => Task.CompletedTask, default));
        Assert.AreEqual("stream_interrupted", failure.Code); Assert.AreEqual(1, handler.Calls);
        var d = (RequestDiagnosticsSnapshot)failure.Diagnostics!;
        Assert.AreEqual("interrupted", d.Outcome); Assert.IsTrue(d.SawDoneMarker); Assert.IsNull(d.TerminalEventType); Assert.AreEqual(7L, d.AnswerCharacterCount);
        Assert.AreEqual("response.output_text.delta", d.LastEventType); Assert.AreEqual(7L, d.LastSequenceNumber); Assert.AreEqual("saved", d.ReceiptStatus);
        StringAssert.Contains(failure.Message, d.ClientRequestId);
    }

    [TestMethod]
    public async Task IncompleteWithNullErrorPreservesStructuredReason()
    {
        var sink = new CaptureSink();
        var handler = new FakeHttp((r, c) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("data: {\"type\":\"response.incomplete\",\"response\":{\"id\":\"resp_incomplete\",\"status\":\"incomplete\",\"error\":null,\"incomplete_details\":{\"reason\":\"max_output_tokens\"}}}\n\n", Encoding.UTF8, "text/event-stream") }));
        var error = await Assert.ThrowsExceptionAsync<AiFailure>(() => new OpenAiProvider(new HttpClient(handler), sink).ReviewAsync(Profile(), "gpt-6-luna", "Prompt", Capability(), _ => Task.CompletedTask, default));
        Assert.AreEqual("research_incomplete", error.Code); StringAssert.Contains(error.Message, "max_output_tokens");
        var d = (RequestDiagnosticsSnapshot)error.Diagnostics!; Assert.AreEqual("incomplete", d.Outcome); Assert.AreEqual("max_output_tokens", d.IncompleteReason); Assert.AreEqual("response.incomplete", d.TerminalEventType);
    }

    [TestMethod]
    public async Task FailedEventWithNullErrorDoesNotLoseDiagnosticsOrThrowGenericJsonError()
    {
        var sink = new CaptureSink();var handler = new FakeHttp((r, c) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("data: {\"type\":\"response.failed\",\"response\":{\"error\":null}}\n\n", Encoding.UTF8, "text/event-stream") }));
        var error = await Assert.ThrowsExceptionAsync<AiFailure>(() => new OpenAiProvider(new HttpClient(handler), sink).ReviewAsync(Profile(), "gpt-6-luna", "Prompt", Capability(), _ => Task.CompletedTask, default));
        Assert.AreEqual("provider_error", error.Code); Assert.AreEqual("response.failed", ((RequestDiagnosticsSnapshot)error.Diagnostics!).TerminalEventType); Assert.AreEqual(1, handler.Calls);
    }

    [TestMethod]
    public async Task ErrorHttpResponseCapturesStatusAndRequestIdWithoutRawMessage()
    {
        var sink = new CaptureSink(); var handler = new FakeHttp((r, c) => { var response = FakeHttp.Json("{\"error\":{\"code\":\"insufficient_quota\",\"message\":\"PROVIDER_PRIVATE\"}}", HttpStatusCode.TooManyRequests); response.Headers.Add("x-request-id", "req_quota");return Task.FromResult(response); });
        var error = await Assert.ThrowsExceptionAsync<AiFailure>(() => new OpenAiProvider(new HttpClient(handler), sink).ReviewAsync(Profile(), "gpt-6-luna", "PROMPT_PRIVATE", Capability(), _ => Task.CompletedTask, default));
        var d = (RequestDiagnosticsSnapshot)error.Diagnostics!;Assert.AreEqual(429,d.HttpStatus);Assert.AreEqual("req_quota",d.ProviderRequestId);Assert.AreEqual(0L,d.TotalEvents);Assert.IsNull(d.TimeToFirstEventMs);Assert.AreEqual("quota_or_rate_limit",d.ErrorCode);Assert.AreEqual("insufficient_quota",d.ProviderErrorCode);
        Assert.IsFalse(JsonSerializer.Serialize(d,AiJson.Options).Contains("PRIVATE",StringComparison.Ordinal));Assert.AreEqual(1,handler.Calls);
    }

    [DataTestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task UnknownProviderMachineCodeIsPreservedWithoutErrorMessagesOrParams(bool streaming)
    {
        var sink=new CaptureSink();var handler=new FakeHttp((r,c)=>Task.FromResult(streaming
            ?FakeHttp.Events(new {type="response.failed",response=new {error=new {code="new_provider_failure",message="PRIVATE message",param="PRIVATE param"}}})
            :FakeHttp.Json("{\"error\":{\"code\":\"new_provider_failure\",\"message\":\"PRIVATE message\",\"param\":\"PRIVATE param\"}}",HttpStatusCode.BadRequest)));
        var error=await Assert.ThrowsExceptionAsync<AiFailure>(()=>new OpenAiProvider(new HttpClient(handler),sink).ReviewAsync(Profile(),"gpt-6-luna","PROMPT_PRIVATE",Capability(),_=>Task.CompletedTask,default));
        var d=(RequestDiagnosticsSnapshot)error.Diagnostics!;Assert.AreEqual("new_provider_failure",d.ProviderErrorCode);Assert.AreEqual("provider_error",d.ErrorCode);Assert.AreEqual(streaming?200:400,d.HttpStatus);Assert.IsFalse(JsonSerializer.Serialize(d,AiJson.Options).Contains("PRIVATE",StringComparison.Ordinal));Assert.AreEqual(1,handler.Calls);
    }

    [TestMethod]
    public async Task ReceiptWriteFailureDoesNotDowngradeCompletedReport()
    {
        var handler = new FakeHttp((r, c) => Task.FromResult(FakeHttp.Events(Complete())));var events=new List<JsonElement>();
        var report=await new OpenAiProvider(new HttpClient(handler),new CaptureSink(true)).ReviewAsync(Profile(),"gpt-6-luna","Prompt",Capability(),value=>{events.Add(JsonSerializer.SerializeToElement(value,AiJson.Options));return Task.CompletedTask;},default);
        Assert.AreEqual("Public answer",report.Text);var d=events.Last().GetProperty("diagnostics");Assert.AreEqual("completed",d.GetProperty("outcome").GetString());Assert.AreEqual("failed",d.GetProperty("receiptStatus").GetString());Assert.AreEqual("local_receipt_write_failed",d.GetProperty("receiptWriteError").GetString());Assert.IsFalse(d.GetRawText().Contains("PRIVATE",StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task CancelledRequestStillSavesReceiptWithoutRetryOrCancelledSaveToken()
    {
        var sink=new CaptureSink();var handler=new FakeHttp(async(r,c)=>{await Task.Delay(Timeout.InfiniteTimeSpan,c);return FakeHttp.Events();});using var cancel=new CancellationTokenSource(TimeSpan.FromMilliseconds(50));
        await Assert.ThrowsExceptionAsync<TaskCanceledException>(()=>new OpenAiProvider(new HttpClient(handler),sink).ReviewAsync(Profile(),"gpt-6-luna","Prompt",Capability(),_=>Task.CompletedTask,cancel.Token));
        Assert.AreEqual(1,handler.Calls);Assert.AreEqual(1,sink.Calls);Assert.IsFalse(sink.SaveTokenWasCancelled);Assert.AreEqual("cancelled_or_timed_out",sink.Saved!.Outcome);Assert.IsNull(sink.Saved.HttpStatus);
    }

    [TestMethod]
    public async Task InvalidStreamingJsonHasSafeTypedFailureAndReceipt()
    {
        var sink=new CaptureSink();var handler=new FakeHttp((r,c)=>Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK){Content=new StringContent("data: {PRIVATE\n\n",Encoding.UTF8,"text/event-stream")}));
        var error=await Assert.ThrowsExceptionAsync<AiFailure>(()=>new OpenAiProvider(new HttpClient(handler),sink).ReviewAsync(Profile(),"gpt-6-luna","Prompt",Capability(),_=>Task.CompletedTask,default));
        Assert.AreEqual("provider_stream_invalid",error.Code);Assert.IsNotNull(error.Diagnostics);Assert.IsFalse(error.Message.Contains("PRIVATE",StringComparison.Ordinal));Assert.AreEqual(1,handler.Calls);
    }

    [TestMethod]
    public async Task FileReceiptIsValidMetadataJsonAndUsesGeneratedRelativePath()
    {
        var directory=Path.Combine(Path.GetTempPath(),"dreamalpha-diag-test-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(directory);
        try
        {
            var sink=new FileRequestDiagnosticsSink(directory);var handler=new FakeHttp((r,c)=>Task.FromResult(FakeHttp.Events(Complete())));RequestDiagnosticsSnapshot? saved=null;
            await new OpenAiProvider(new HttpClient(handler),sink).ReviewAsync(Profile(),"gpt-6-luna","PROMPT_PRIVATE",Capability(),value=>{var packet=JsonSerializer.SerializeToElement(value,AiJson.Options);if(packet.GetProperty("type").GetString()=="diagnostics")saved=packet.GetProperty("diagnostics").Deserialize<RequestDiagnosticsSnapshot>(AiJson.Options);return Task.CompletedTask;},default);
            Assert.AreEqual("saved",saved!.ReceiptStatus);Assert.IsTrue(saved.ReceiptRelativePath!.StartsWith(".work/ai-request-diagnostics/",StringComparison.Ordinal));
            var file=Path.GetFullPath(Path.Combine(directory,saved.ReceiptRelativePath.Replace('/',Path.DirectorySeparatorChar)));Assert.IsTrue(file.StartsWith(Path.GetFullPath(directory)+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase));
            var json=await File.ReadAllTextAsync(file);var readback=JsonSerializer.Deserialize<RequestDiagnosticsSnapshot>(json,AiJson.Options)!;Assert.AreEqual(saved.ClientRequestId,readback.ClientRequestId);Assert.AreEqual("completed",readback.Outcome);Assert.IsFalse(json.Contains("PRIVATE",StringComparison.Ordinal));Assert.IsFalse(json.Contains("Public answer",StringComparison.Ordinal));
        }
        finally
        {
            var resolved=Path.GetFullPath(directory);Assert.IsTrue(resolved.StartsWith(Path.GetFullPath(Path.GetTempPath())+"dreamalpha-diag-test-",StringComparison.OrdinalIgnoreCase));Directory.Delete(resolved,true);
        }
    }
}
