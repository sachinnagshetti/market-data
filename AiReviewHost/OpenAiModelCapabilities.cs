using System.Text.Json;

namespace DreamAlpha.AiReview;

/// <summary>Exact documented model compatibility, overridden by explicit account catalogue restrictions.</summary>
public static class OpenAiModelCapabilities
{
    private static readonly string[] EffortOrder = ["none", "minimal", "low", "medium", "high", "xhigh", "max"];
    // Evidence reviewed 2026-12-12. Each exact ID has a model page with its effort list and native web_search support:
    // https://developers.openai.com/api/docs/models/{model-id}
    // Account access is still established only by that account's successful model catalogue response.
    private static readonly IReadOnlyDictionary<string, string[]> Known = new Dictionary<string, string[]>(StringComparer.Ordinal)
    {
        ["gpt-6.3-astra"] = ["low", "medium", "high", "xhigh", "max"],
        ["gpt-6.2-astra"] = ["low", "medium", "high", "xhigh", "max"],
        ["gpt-6.2-sol"] = ["low", "medium", "high", "xhigh", "max"],
        ["gpt-6.1-sol"] = ["low", "medium", "high", "xhigh", "max"],
        ["gpt-6-astra"] = ["low", "medium", "high", "xhigh", "max"],
        ["gpt-6.1-terra"] = ["none", "low", "medium", "high", "xhigh", "max"],
        ["gpt-6-sol"] = ["none", "low", "medium", "high", "xhigh", "max"],
        ["gpt-6-luna"] = ["none", "low", "medium", "high", "xhigh", "max"],
        ["gpt-5.6-luna"] = ["none", "low", "medium", "high", "xhigh", "max"]
    };

    public static Capability Resolve(string modelId, string rawMetadata)
    {
        JsonDocument json;
        try { json = JsonDocument.Parse(rawMetadata); }
        catch (JsonException) { return new(false, "The model catalogue metadata is invalid. Refresh models.", []); }
        using (json)
        {
            var root = json.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return new(false, "The model catalogue metadata is not a model object. Refresh models.", []);
            var efforts = new HashSet<string>(StringComparer.Ordinal);
            if (root.TryGetProperty("supported_reasoning_efforts", out var items) && items.ValueKind == JsonValueKind.Array)
                foreach (var item in items.EnumerateArray())
                {
                    var value = item.ValueKind == JsonValueKind.String ? item.GetString() : item.ValueKind == JsonValueKind.Object ? AiJson.Text(item, "reasoning_effort") : null;
                    if (value != null && EffortOrder.Contains(value, StringComparer.Ordinal)) efforts.Add(value);
                }
            var declaredWeb = root.TryGetProperty("supports_web_search", out var direct) && direct.ValueKind is JsonValueKind.True or JsonValueKind.False;
            var web = declaredWeb && direct.ValueKind == JsonValueKind.True;
            var declaredTools = root.TryGetProperty("supported_tools", out var tools) && tools.ValueKind == JsonValueKind.Array;
            var webTool = declaredTools && tools.EnumerateArray().Any(x => x.ValueKind == JsonValueKind.String && x.GetString() == "web_search" || x.ValueKind == JsonValueKind.Object && AiJson.Text(x, "type") == "web_search");
            if (!declaredWeb) web = webTool;
            if (declaredTools && !webTool) web = false;
            if (Known.TryGetValue(modelId, out var known))
            {
                if (!declaredWeb && !declaredTools) web = true;
                if (!root.TryGetProperty("supported_reasoning_efforts", out _)) efforts.UnionWith(known);
            }
            var ordered = EffortOrder.Where(efforts.Contains).ToArray();
            return new(web && ordered.Length > 0,
                !web ? "Native web research compatibility has not been verified for this model." : ordered.Length == 0 ? "Supported reasoning efforts have not been verified for this model." : null, ordered);
        }
    }
}
