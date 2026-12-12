using System.Text.Json;

namespace DreamAlpha.AiReview;

/// <summary>Allowlisted transport metadata only. Never add prompts, tool inputs or provider output here.</summary>
public sealed record RequestDiagnosticsSnapshot
{
    public string ClientRequestId { get; init; } = "";
    public string? ProviderRequestId { get; init; }
    public string? ResponseId { get; init; }
    public string? RequestedModelId { get; init; }
    public string? ActualModelId { get; init; }
    public string? Effort { get; init; }
    public string? BillingRoute { get; init; }
    public int? HttpStatus { get; init; }
    public string? HttpVersion { get; init; }
    public string? ContentType { get; init; }
    public DateTimeOffset StartedAt { get; init; }
    public DateTimeOffset? CompletedAt { get; init; }
    public long ElapsedMs { get; init; }
    public long? TimeToFirstEventMs { get; init; }
    public long? TimeToFirstTextMs { get; init; }
    public long TotalEvents { get; init; }
    public IReadOnlyDictionary<string, long> EventCounts { get; init; } = new Dictionary<string, long>();
    public string? LastEventType { get; init; }
    public long? LastSequenceNumber { get; init; }
    public long DuplicateSequenceCount { get; init; }
    public long OutOfOrderSequenceCount { get; init; }
    public int DistinctSearchCount { get; init; }
    public long AnswerCharacterCount { get; init; }
    public bool SawDoneMarker { get; init; }
    public string? TerminalEventType { get; init; }
    public string? IncompleteReason { get; init; }
    public string Outcome { get; init; } = "in_progress";
    public string? ErrorCode { get; init; }
    public string? ProviderErrorCode { get; init; }
    public bool TrackingTruncated { get; init; }
    public string ReceiptStatus { get; init; } = "pending";
    public string? ReceiptWriteError { get; init; }
    public string? ReceiptRelativePath { get; init; }
}

public interface IRequestDiagnosticsSink
{
    Task<RequestDiagnosticsSnapshot> SaveAsync(RequestDiagnosticsSnapshot snapshot, CancellationToken cancellationToken);
}

public sealed class FileRequestDiagnosticsSink(string projectRoot) : IRequestDiagnosticsSink
{
    private readonly string root = Path.GetFullPath(projectRoot);
    public async Task<RequestDiagnosticsSnapshot> SaveAsync(RequestDiagnosticsSnapshot snapshot, CancellationToken cancellationToken)
    {
        // The generated UUID is the only variable filename component. No provider-supplied path is accepted.
        if (!Guid.TryParseExact(snapshot.ClientRequestId, "D", out var requestId))
            return snapshot with { ReceiptStatus = "failed", ReceiptWriteError = "invalid_local_request_id" };
        var name = snapshot.StartedAt.UtcDateTime.ToString("yyyyMMddTHHmmssfff'Z'", System.Globalization.CultureInfo.InvariantCulture) + "-" + requestId.ToString("D") + ".json";
        var directory = Path.Combine(root, ".work", "ai-request-diagnostics");
        var file = Path.Combine(directory, name); string? temporary = null;
        var saved = snapshot with { ReceiptStatus = "saved", ReceiptRelativePath = ".work/ai-request-diagnostics/" + name };
        try
        {
            Directory.CreateDirectory(directory);
            temporary = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
            await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
            {
                await JsonSerializer.SerializeAsync(stream, saved, AiJson.Options, cancellationToken);
                stream.Flush(true);
            }
            File.Move(temporary, file, false); temporary = null;
            return saved;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or OperationCanceledException or System.Security.SecurityException)
        { return snapshot with { ReceiptStatus = "failed", ReceiptWriteError = "local_receipt_write_failed", ReceiptRelativePath = null }; }
        finally { if (temporary != null) try { File.Delete(temporary); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } }
    }
}

internal sealed class RequestDiagnosticsTrace(string modelId, string? effort, string route, TimeProvider clock)
{
    public const string ExceptionDataKey = "DreamAlpha.RequestDiagnostics";
    private readonly DateTimeOffset startedAt = clock.GetUtcNow();
    private readonly long started = clock.GetTimestamp();
    private readonly Dictionary<string, long> eventCounts = new(StringComparer.Ordinal);
    private readonly HashSet<long> sequences = [];
    private readonly HashSet<string> searches = new(StringComparer.Ordinal);
    private long highestSequence = -1, totalEvents, duplicateSequences, outOfOrderSequences, characters;
    private long? lastSequence, firstEventMs, firstTextMs;
    private string? lastType, terminal, incompleteReason, providerErrorCode, providerRequestId, responseId, actualModel, contentType, version;
    private int? httpStatus;
    private bool doneMarker, truncated;
    public string ClientRequestId { get; } = Guid.NewGuid().ToString("D");
    public long ElapsedMs => (long)clock.GetElapsedTime(started).TotalMilliseconds;
    public void Headers(HttpResponseMessage response)
    {
        httpStatus = (int)response.StatusCode; version = response.Version.ToString();
        var type = response.Content.Headers.ContentType?.MediaType;
        contentType = type is { Length: <= 128 } && type.All(c => char.IsAsciiLetterOrDigit(c) || c is '/' or '.' or '+' or '-') ? type : null;
        providerRequestId = response.Headers.TryGetValues("x-request-id", out var ids) ? Identifier(ids.FirstOrDefault()) : null;
    }
    public void Done() => doneMarker = true;
    public void ProviderError(string? code) => providerErrorCode = SafeCode(code, 128);
    public void Completed(ProviderReport report)
    {
        characters = Math.Max(characters, report.Text.Length);
        if (report.Text.Length != 0) firstTextMs ??= ElapsedMs;
        actualModel = Identifier(report.ActualModelId) ?? actualModel;
    }
    public void Observe(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object) return;
        var type = SafeCode(Text(value, "type"), 128) ?? "unrecognized";
        totalEvents++; firstEventMs ??= ElapsedMs; lastType = type;
        if (eventCounts.TryGetValue(type, out var count)) eventCounts[type] = count + 1;
        else if (eventCounts.Count < 128) eventCounts[type] = 1;
        else { eventCounts["other"] = eventCounts.GetValueOrDefault("other") + 1; truncated = true; }
        if (value.TryGetProperty("sequence_number", out var sequence) && sequence.ValueKind == JsonValueKind.Number && sequence.TryGetInt64(out var number))
        {
            lastSequence = number;
            if (sequences.Contains(number)) duplicateSequences++;
            else
            {
                if (number < highestSequence) outOfOrderSequences++;
                if (sequences.Count < 65536) sequences.Add(number); else truncated = true;
            }
            highestSequence = Math.Max(highestSequence, number);
        }
        if (Object(value, "response") is { } response)
        {
            responseId = Identifier(Text(response, "id")) ?? responseId;
            actualModel = Identifier(Text(response, "model")) ?? actualModel;
            if (Object(response, "incomplete_details") is { } details)
                incompleteReason = SafeCode(Text(details, "reason"), 128) ?? incompleteReason;
            if (Object(response, "error") is { } error) ProviderError(Text(error, "code"));
            if (response.TryGetProperty("output", out var output) && output.ValueKind == JsonValueKind.Array)
                foreach (var outputItem in output.EnumerateArray())
                    if (Text(outputItem, "type") == "web_search_call") AddSearch(Text(outputItem, "id"));
        }
        if (Object(value, "error") is { } rootError) ProviderError(Text(rootError, "code"));
        else if (type == "error") ProviderError(Text(value, "code"));
        if (type.StartsWith("response.web_search_call.", StringComparison.Ordinal)) AddSearch(Text(value, "item_id"));
        if (Object(value, "item") is { } item && Text(item, "type") == "web_search_call") AddSearch(Text(item, "id"));
        if (type == "response.output_text.delta")
        {
            var length = Text(value, "delta")?.Length ?? 0;
            characters += length; if (length != 0) firstTextMs ??= ElapsedMs;
        }
        if (type is "response.completed" or "response.failed" or "response.incomplete" or "error") terminal = type;
    }
    private void AddSearch(string? id)
    {
        id = Identifier(id); if (id is null || searches.Contains(id)) return;
        if (searches.Count < 10000) searches.Add(id); else truncated = true;
    }
    public RequestDiagnosticsSnapshot Snapshot(string outcome = "in_progress", string? errorCode = null) => new()
    {
        ClientRequestId = ClientRequestId, ProviderRequestId = providerRequestId, ResponseId = responseId,
        RequestedModelId = Identifier(modelId), ActualModelId = actualModel, Effort = SafeCode(effort, 64),
        BillingRoute = route is AiRoutes.Allowance or AiRoutes.Api ? route : null,
        HttpStatus = httpStatus, HttpVersion = version, ContentType = contentType, StartedAt = startedAt,
        CompletedAt = outcome == "in_progress" ? null : clock.GetUtcNow(), ElapsedMs = ElapsedMs,
        TimeToFirstEventMs = firstEventMs, TimeToFirstTextMs = firstTextMs, TotalEvents = totalEvents,
        EventCounts = new SortedDictionary<string, long>(eventCounts, StringComparer.Ordinal), LastEventType = lastType,
        LastSequenceNumber = lastSequence, DuplicateSequenceCount = duplicateSequences, OutOfOrderSequenceCount = outOfOrderSequences,
        DistinctSearchCount = searches.Count, AnswerCharacterCount = characters, SawDoneMarker = doneMarker,
        TerminalEventType = terminal, IncompleteReason = incompleteReason, Outcome = outcome,
        ErrorCode = SafeCode(errorCode, 128), ProviderErrorCode = providerErrorCode, TrackingTruncated = truncated
    };
    public static JsonElement? Object(JsonElement value, string key) => value.ValueKind == JsonValueKind.Object && value.TryGetProperty(key, out var property) && property.ValueKind == JsonValueKind.Object ? property : null;
    public static string? Text(JsonElement value, string key) => value.ValueKind == JsonValueKind.Object && value.TryGetProperty(key, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
    private static string? Identifier(string? value) => value is { Length: > 0 and <= 256 } && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.' or ':') ? value : null;
    private static string? SafeCode(string? value, int limit) => value != null && value.Length > 0 && value.Length <= limit && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.') ? value : null;
}
