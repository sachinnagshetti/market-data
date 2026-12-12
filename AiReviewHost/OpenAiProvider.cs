using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace DreamAlpha.AiReview;

public sealed record DiscoveredModel(string Id, string DisplayName, string RawJson, bool Visible);
public sealed record ProviderReport(string Text, IReadOnlyList<Citation> Citations, string? ActualModelId, string? RequestId);

// Provider credentials, discovery and transport are separate from the gateway and catalogue.
// A future provider implements this interface rather than changing the stock page contract.
public interface IAiProvider
{
    string Name { get; }
    Task<IReadOnlyList<DiscoveredModel>> DiscoverAsync(CredentialProfile profile, CancellationToken ct);
    Capability Capabilities(string modelId, string rawMetadata);
    Task<ProviderReport> ReviewAsync(CredentialProfile profile, string modelId, string prompt, Capability capability, Func<object, Task> emit, CancellationToken ct);
}

public sealed class OpenAiProvider(HttpClient http, IRequestDiagnosticsSink? diagnosticsSink = null, TimeProvider? timeProvider = null) : IAiProvider
{
    public string Name => "OpenAI";
    public async Task<IReadOnlyList<DiscoveredModel>> DiscoverAsync(CredentialProfile profile, CancellationToken ct)
    {
        using var req = Authorized(HttpMethod.Get, "https://api.openai.com/v1/models", profile);
        using var response = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        await EnsureSuccessAsync(response, ct);
        using var json = await ReadJsonAsync(response, ct);
        var key = profile.BillingRoute == AiRoutes.Allowance ? "models" : "data";
        if (!json.RootElement.TryGetProperty(key, out var array) || array.ValueKind != JsonValueKind.Array)
            throw new AiFailure("catalog_invalid", "The model catalogue had an unexpected format; the previous catalogue was retained.", 502);
        var found = new List<DiscoveredModel>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in array.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.Object) throw new AiFailure("catalog_invalid", "The model catalogue contained an invalid record; the previous catalogue was retained.", 502);
            var id = AiJson.Text(entry, profile.BillingRoute == AiRoutes.Allowance ? "slug" : "id");
            if (string.IsNullOrWhiteSpace(id) || id.Length > 256 || !seen.Add(id))
                throw new AiFailure("catalog_invalid", "The model catalogue contained an invalid or duplicate identifier; the previous catalogue was retained.", 502);
            found.Add(new(id, AiJson.Text(entry, "display_name") ?? id, entry.GetRawText(), profile.BillingRoute != AiRoutes.Allowance || AiJson.Text(entry, "visibility") == "list"));
        }
        return found;
    }

    public Capability Capabilities(string modelId, string rawMetadata) => OpenAiModelCapabilities.Resolve(modelId, rawMetadata);

    public static object RequestBody(string modelId, string prompt, Capability capability)
    {
        if (!capability.CanResearch || capability.Effort is null || !capability.SupportedReasoningEfforts.Contains(capability.Effort, StringComparer.Ordinal)) throw new AiFailure("model_unsupported", capability.DisabledReason ?? "Choose a supported research model and effort.");
        // Public SIWC-compatible subset only. No background, token/tool caps, files or private reasoning.
        return new { model = modelId, input = new[] { new { role = "user", content = prompt } }, store = false, stream = true,
            reasoning = new { effort = capability.Effort }, tools = new[] { new { type = "web_search" } } };
    }

    public async Task<ProviderReport> ReviewAsync(CredentialProfile profile, string modelId, string prompt, Capability capability, Func<object, Task> emit, CancellationToken ct)
    {
        var trace = new RequestDiagnosticsTrace(modelId, capability.Effort, profile.BillingRoute, timeProvider ?? TimeProvider.System);
        ProviderReport? report = null; Exception? failure = null; long nextDiagnosticAt = 1000;
        async Task Progress(bool force = false)
        {
            if (!force && trace.ElapsedMs < nextDiagnosticAt) return;
            nextDiagnosticAt = trace.ElapsedMs + 1000;
            await emit(new { type = "diagnostics", diagnostics = trace.Snapshot() });
        }
        try
        {
            using var req = Authorized(HttpMethod.Post, "https://api.openai.com/v1/responses", profile);
            req.Headers.Add("X-Client-Request-Id", trace.ClientRequestId);
            req.Content = new StringContent(JsonSerializer.Serialize(RequestBody(modelId, prompt, capability), AiJson.Options), Encoding.UTF8, "application/json");
            using var response = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
            trace.Headers(response);
            if (!response.IsSuccessStatusCode)
            {
                string? providerCode = null;
                try
                {
                    using var rejection = await ReadJsonAsync(response, ct);
                    if (RequestDiagnosticsTrace.Object(rejection.RootElement, "error") is { } error) providerCode = RequestDiagnosticsTrace.Text(error, "code");
                }
                catch (AiFailure) { }
                trace.ProviderError(providerCode);
                throw FailureForCode(providerCode, (int)response.StatusCode);
            }
            await Progress(true);
            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            var data = new StringBuilder(); long streamedCharacters = 0;
            var publicOutput = new StreamedPublicOutput();
            while (true)
            {
                var line = await reader.ReadLineAsync(ct);
                if (line is null && data.Length == 0) break;
                if (line is { Length: > 4 * 1024 * 1024 } || data.Length > 16 * 1024 * 1024) throw new AiFailure("provider_stream_invalid", "The research stream exceeded the supported event size.", 502);
                if (!string.IsNullOrEmpty(line))
                { if (line.StartsWith("data:", StringComparison.Ordinal)) { if (data.Length > 0) data.Append('\n'); data.Append(line.AsSpan(5).TrimStart()); } continue; }
                if (data.Length == 0) continue;
                var payload = data.ToString(); data.Clear();
                if (payload == "[DONE]") { trace.Done(); await Progress(); continue; }
                JsonDocument parsed;
                try { parsed = JsonDocument.Parse(payload); }
                catch (JsonException) { throw new AiFailure("provider_stream_invalid", "The provider emitted invalid streaming JSON. No automatic retry was submitted.", 502); }
                using var item = parsed;
                var root = item.RootElement;
                if (root.ValueKind != JsonValueKind.Object) throw new AiFailure("provider_stream_invalid", "The provider emitted an invalid event object.", 502);
                var type = RequestDiagnosticsTrace.Text(root, "type");
                trace.Observe(root);
                var publicDelta = publicOutput.Observe(root, type);
                if (type == "response.output_text.delta")
                {
                    var delta = RequestDiagnosticsTrace.Text(root, "delta") ?? ""; streamedCharacters += delta.Length;
                    if (streamedCharacters > 16 * 1024 * 1024) throw new AiFailure("provider_output_too_large", "The research response exceeded the supported size.", 502);
                    if (publicDelta) await emit(new { type = "delta", text = delta, providerEventType = type });
                }
                else if (type == "response.completed")
                {
                    var final = RequestDiagnosticsTrace.Object(root, "response") ?? throw new AiFailure("provider_stream_invalid", "The provider's completion event was invalid.", 502);
                    var completedTrace = trace.Snapshot();
                    report = ParseCompleted(final, completedTrace.ProviderRequestId, publicOutput);
                    report = report with { ActualModelId = report.ActualModelId ?? completedTrace.ActualModelId, RequestId = report.RequestId ?? completedTrace.ResponseId };
                    trace.Completed(report); break;
                }
                else if (type is "response.failed" or "response.incomplete" or "error")
                {
                    if (type == "response.incomplete")
                    {
                        var reason = trace.Snapshot().IncompleteReason;
                        throw new AiFailure("research_incomplete", "OpenAI reported an incomplete response" + (reason != null ? $" ({reason})" : "") + ". No automatic retry was submitted.", 502);
                    }
                    var nested = RequestDiagnosticsTrace.Object(root, "response");
                    var err = nested is { } nestedValue ? RequestDiagnosticsTrace.Object(nestedValue, "error") : null;
                    err ??= RequestDiagnosticsTrace.Object(root, "error");
                    throw FailureForCode(err is { } error ? RequestDiagnosticsTrace.Text(error, "code") : RequestDiagnosticsTrace.Text(root, "code"), 502);
                }
                else if (PublicPhase(type) is { } phase)
                    await emit(new { type = "status", message = phase, providerEventType = type });
                await Progress();
            }
            if (report is null)
            {
                var interrupted = trace.Snapshot();
                throw new AiFailure("stream_interrupted", $"The OpenAI stream ended before completion (received {interrupted.TotalEvents} events; last event: {interrupted.LastEventType ?? "none"}). Partial text remains in this page; no retry was submitted. Client request: {trace.ClientRequestId}.", 502);
            }
            return report;
        }
        catch (Exception e) { failure = e; throw; }
        finally
        {
            var outcome = failure switch
            {
                null when report != null => "completed",
                OperationCanceledException when ct.IsCancellationRequested => "cancelled_or_timed_out",
                OperationCanceledException => "transport_timeout",
                AiFailure { Code: "stream_interrupted" } => "interrupted",
                AiFailure { Code: "research_incomplete" } => "incomplete",
                HttpRequestException or IOException => "transport_error",
                _ => "failed"
            };
            var code = failure is AiFailure safe ? safe.Code : failure is null ? null : outcome;
            var final = trace.Snapshot(outcome, code);
            if (diagnosticsSink is null) final = final with { ReceiptStatus = "disabled" };
            else
            {
                try { using var saveDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(5)); final = await diagnosticsSink.SaveAsync(final, saveDeadline.Token); }
                catch (Exception) { final = final with { ReceiptStatus = "failed", ReceiptWriteError = "local_receipt_write_failed" }; }
            }
            if (failure is AiFailure safeFailure) safeFailure.Diagnostics = final;
            else if (failure != null) failure.Data[RequestDiagnosticsTrace.ExceptionDataKey] = final;
            if (!ct.IsCancellationRequested)
            {
                try { await emit(new { type = "diagnostics", diagnostics = final }); }
                catch when (failure != null || ct.IsCancellationRequested) { }
            }
        }
    }

    private static string? PublicPhase(string? type) => type switch
    {
        "response.created" => "OpenAI accepted the request and created the response.",
        "response.in_progress" => "OpenAI is processing the investigation.",
        "response.web_search_call.in_progress" => "OpenAI started a web search.",
        "response.web_search_call.searching" => "OpenAI is searching live web sources.",
        "response.web_search_call.completed" => "OpenAI completed a web search; the investigation may continue.",
        _ => null
    };

    public static ProviderReport ParseCompleted(JsonElement final, string? requestId) => ParseCompleted(final, requestId, null);

    private static ProviderReport ParseCompleted(JsonElement final, string? requestId, StreamedPublicOutput? streamed)
    {
        if (AiJson.Text(final, "status") is { } status && status != "completed") throw new AiFailure("research_incomplete", "The research did not complete. No retry was submitted.", 502);
        var text = new StringBuilder(); var citations = new List<Citation>();
        var refused = streamed?.Refused == true;
        if (final.TryGetProperty("output", out var output) && output.ValueKind == JsonValueKind.Array)
            foreach (var item in output.EnumerateArray())
            {
                // Only public assistant output; never expose reasoning items.
                if (AiJson.Text(item, "type") != "message" || AiJson.Text(item, "role") is { } role && role != "assistant" || !item.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Array) continue;
                foreach (var part in content.EnumerateArray())
                {
                    if (AiJson.Text(part, "type") == "refusal") refused = true;
                    if (AiJson.Text(part, "type") != "output_text") continue;
                    var partText = AiJson.Text(part, "text") ?? ""; var offset = text.Length; text.Append(partText);
                    AppendAnnotations(part, partText.Length, offset, citations);
                }
            }
        if (refused) throw new AiFailure("research_refused", "The provider declined to return research content. No automatic retry was submitted.", 502);
        // Some completed SSE projections omit output or repeat only metadata. The accepted
        // response.completed event remains mandatory; retain public parts already received.
        var recovered = streamed?.Build();
        if (string.IsNullOrWhiteSpace(text.ToString()) && recovered != null)
        {
            text.Clear(); text.Append(recovered.Value.Text); citations = recovered.Value.Citations;
        }
        else if (recovered is { } streamedReport && string.Equals(text.ToString(), streamedReport.Text, StringComparison.Ordinal))
            citations.AddRange(streamedReport.Citations);
        if (string.IsNullOrWhiteSpace(text.ToString())) throw new AiFailure("research_empty", "The provider completed without readable research content.", 502);
        if (text.Length > 16 * 1024 * 1024) throw new AiFailure("provider_output_too_large", "The research response exceeded the supported size.", 502);
        return new(text.ToString(), citations.Distinct().ToArray(), AiJson.Text(final, "model"), requestId ?? AiJson.Text(final, "id"));
    }

    private static Citation? ParseAnnotation(JsonElement annotation, int textLength, int offset)
    {
        if (AiJson.Text(annotation, "type") != "url_citation") return null;
        var url = AiJson.Text(annotation, "url");
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http") || !string.IsNullOrEmpty(uri.UserInfo)) return null;
        var start = AiJson.Integer(annotation, "start_index"); var end = AiJson.Integer(annotation, "end_index");
        var valid = start >= 0 && end > start && end <= textLength;
        return new(uri.AbsoluteUri, AiJson.Text(annotation, "title") ?? uri.Host, valid ? offset + (int)start!.Value : null, valid ? offset + (int)end!.Value : null);
    }
    private static void AppendAnnotations(JsonElement part, int textLength, int offset, List<Citation> citations)
    {
        if (!part.TryGetProperty("annotations", out var annotations) || annotations.ValueKind != JsonValueKind.Array) return;
        foreach (var annotation in annotations.EnumerateArray())
            if (ParseAnnotation(annotation, textLength, offset) is { } citation) citations.Add(citation);
    }

    // In-memory public assistant text only: never retain reasoning or whole provider events.
    private sealed class StreamedPublicOutput
    {
        private sealed class Part
        {
            public readonly StringBuilder Deltas = new();
            public string? CompletedText;
            public readonly List<JsonElement> Annotations = [];
            public string Text => CompletedText ?? Deltas.ToString();
        }
        private readonly SortedDictionary<(int Output, int Content), Part> parts = [];
        private readonly Dictionary<string, int> itemIndices = new(StringComparer.Ordinal);
        private readonly HashSet<int> excludedOutputs = [];
        private int nextOutput;
        public bool Refused { get; private set; }
        private int OutputIndex(JsonElement root, JsonElement? item = null)
        {
            var id = AiJson.Text(root, "item_id") ?? (item is { } value ? AiJson.Text(value, "id") : null);
            int index;
            if (AiJson.Integer(root, "output_index") is { } valueIndex && valueIndex is >= 0 and <= int.MaxValue) index = (int)valueIndex;
            else if (id != null && itemIndices.TryGetValue(id, out var existing)) index = existing;
            else index = id == null ? -1 : nextOutput;
            nextOutput = Math.Max(nextOutput, index == int.MaxValue ? int.MaxValue : index + 1);
            if (id != null) itemIndices[id] = index;
            return index;
        }
        private Part GetPart(int output, int content)
        {
            var key = (output, content);
            if (!parts.TryGetValue(key, out var part)) parts.Add(key, part = new());
            return part;
        }
        private void CompletedPart(int output, int content, JsonElement value)
        {
            if (AiJson.Text(value, "type") == "refusal") { Refused = true; return; }
            if (AiJson.Text(value, "type") != "output_text" || excludedOutputs.Contains(output)) return;
            var part = GetPart(output, content);
            if (AiJson.Text(value, "text") is { } text) part.CompletedText = text;
            if (value.TryGetProperty("annotations", out var annotations) && annotations.ValueKind == JsonValueKind.Array)
                foreach (var annotation in annotations.EnumerateArray())
                    if (AiJson.Text(annotation, "type") == "url_citation") part.Annotations.Add(annotation.Clone());
        }
        public bool Observe(JsonElement root, string? type)
        {
            if (type is "response.refusal.delta" or "response.refusal.done") { Refused = true; return false; }
            if (type is "response.output_item.added" or "response.output_item.done")
            {
                if (RequestDiagnosticsTrace.Object(root, "item") is not { } item) return false;
                var output = OutputIndex(root, item);
                if (AiJson.Text(item, "type") != "message" || AiJson.Text(item, "role") is { } role && role != "assistant") { if (output >= 0) excludedOutputs.Add(output); return false; }
                if (type == "response.output_item.done" && item.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array)
                { var index = 0; foreach (var contentPart in content.EnumerateArray()) CompletedPart(output, index++, contentPart); }
                return false;
            }
            if (type is not ("response.output_text.delta" or "response.output_text.done" or "response.output_text.annotation.added" or "response.content_part.done")) return false;
            var outputIndex = OutputIndex(root);
            if (excludedOutputs.Contains(outputIndex)) return false;
            var contentIndex = AiJson.Integer(root, "content_index") is { } ci && ci is >= 0 and <= int.MaxValue ? (int)ci : 0;
            if (type == "response.content_part.done")
            { if (RequestDiagnosticsTrace.Object(root, "part") is { } partValue) CompletedPart(outputIndex, contentIndex, partValue); return false; }
            var part = GetPart(outputIndex, contentIndex);
            if (type == "response.output_text.delta")
            { if (part.CompletedText == null) part.Deltas.Append(AiJson.Text(root, "delta")); return true; }
            if (type == "response.output_text.done")
            { if (AiJson.Text(root, "text") is { } completedText) part.CompletedText = completedText; return false; }
            if (RequestDiagnosticsTrace.Object(root, "annotation") is { } annotation && AiJson.Text(annotation, "type") == "url_citation") part.Annotations.Add(annotation.Clone());
            return false;
        }
        public (string Text, List<Citation> Citations)? Build()
        {
            var text = new StringBuilder(); var citations = new List<Citation>();
            foreach (var (key, part) in parts)
            {
                if (excludedOutputs.Contains(key.Output)) continue;
                var partText = part.Text; var offset = text.Length; text.Append(partText);
                if (text.Length > 16 * 1024 * 1024) throw new AiFailure("provider_output_too_large", "The research response exceeded the supported size.", 502);
                foreach (var annotation in part.Annotations)
                    if (ParseAnnotation(annotation, partText.Length, offset) is { } citation) citations.Add(citation);
            }
            return string.IsNullOrWhiteSpace(text.ToString()) ? null : (text.ToString(), citations.Distinct().ToList());
        }
    }

    public static HttpRequestMessage Authorized(HttpMethod method, string url, CredentialProfile profile)
    { var req = new HttpRequestMessage(method, url); req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", profile.AccessToken); return req; }
    public static async Task<JsonDocument> ReadJsonAsync(HttpResponseMessage response, CancellationToken ct)
    {
        var data = await response.Content.ReadAsByteArrayAsync(ct);
        if (data.Length > 16 * 1024 * 1024) throw new AiFailure("provider_response_invalid", "The provider response exceeded the supported size.", 502);
        try { return JsonDocument.Parse(data); }
        catch (JsonException) { throw new AiFailure("provider_response_invalid", "The provider returned an unexpected response.", 502); }
    }
    public static async Task EnsureSuccessAsync(HttpResponseMessage response, CancellationToken ct)
    {
        if (response.IsSuccessStatusCode) return;
        string? code = null;
        try { using var json = await ReadJsonAsync(response, ct); if (json.RootElement.ValueKind == JsonValueKind.Object && json.RootElement.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object) code = AiJson.Text(error, "code"); }
        catch (AiFailure) { }
        throw FailureForCode(code, (int)response.StatusCode);
    }
    public static AiFailure FailureForCode(string? code, int status) => code == "subscription_sharing_usage_unavailable"
        ? new("plan_usage_unavailable", "ChatGPT plan usage is temporarily unavailable. Review ChatGPT Settings → Usage and retry manually later. No billing fallback was submitted.", 503)
        : code == "subscription_sharing_user_not_eligible" ? new("plan_usage_ineligible", "This ChatGPT account is not eligible for plan usage in this app. Review its plan and app permission in ChatGPT Settings → Usage.", 403)
        : code is "insufficient_quota" or "usage_limit_reached" or "plan_usage_limit_reached" or "subscription_sharing_usage_limit_exceeded" || status == 429
        ? new("quota_or_rate_limit", "The selected account reached a usage or rate limit. No API billing fallback or automatic retry was submitted.", 429)
        : status is 401 or 403 ? new("provider_access_denied", "The selected AI connection or permission was rejected. Reconnect or review its permissions; no billing route was changed.", status)
        : code is "unsupported_parameter" or "invalid_model" or "model_not_found" ? new("model_unavailable", "The selected model or requested research features are unavailable for this account. Refresh models and choose a supported model.", 400)
        : new("provider_error", "The AI provider could not complete this request. No automatic retry or billing fallback was submitted.", status is >= 400 and < 500 ? status : 502);
}
