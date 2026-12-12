using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CsvHelper;

namespace KiteConnectSample.Helpers;

/// <summary>Publishes a separate, offline identity supplement without modifying a frozen universe or batch.</summary>
public static class CompanyIdentitySupplementExporter
{
    private const string Producer = "DreamAlpha.MarketData.CompanyIdentitySupplementExporter/v1";
    private const string ReviewProducer = "DreamAlpha.MarketData.HeldIdentityReview/v1";
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    private static readonly string[] MappingFields = { "instrument_id", "instrument_token", "exchange_token", "symbol", "name", "exchange", "isin", "lot_size", "tick_size" };
    private static readonly string[] IdentityFields = { "instrument_id", "instrument_token", "exchange_token", "symbol", "exchange", "isin", "lot_size", "tick_size" };

    public static CompanyIdentitySupplementExportResult Run(string baseJson, string reviewReport, string currentKiteKeys, string fullOutput, string supplementOutput)
    {
        baseJson = Path.GetFullPath(baseJson); reviewReport = Path.GetFullPath(reviewReport); currentKiteKeys = Path.GetFullPath(currentKiteKeys);
        fullOutput = Path.GetFullPath(fullOutput); supplementOutput = Path.GetFullPath(supplementOutput);
        var outputArtifacts = new[] { fullOutput, supplementOutput }.SelectMany(p => new[] { p, p + ".manifest.json", p + ".review.json" }).ToArray();
        if (outputArtifacts.Distinct(StringComparer.OrdinalIgnoreCase).Count() != outputArtifacts.Length)
            throw new ArgumentException("Full and supplemental outputs and their receipts must be separate.");
        var inputs = new Dictionary<string, InputReceipt>(StringComparer.OrdinalIgnoreCase);
        byte[] Input(string path)
        {
            path = Path.GetFullPath(path);
            if (outputArtifacts.Any(p => SamePath(path, p)))
                throw new ArgumentException("Generated outputs must be separate from all immutable inputs.");
            byte[] bytes = File.ReadAllBytes(path);
            var receipt = new InputReceipt(path, Digest(bytes), bytes.Length);
            if (inputs.TryGetValue(path, out var prior) && prior.Sha256 != receipt.Sha256) throw new IOException("An input changed during review.");
            inputs[path] = receipt;
            return bytes;
        }
        var original = JsonNode.Parse(Input(baseJson))?.AsArray() ?? throw new InvalidDataException("Base universe must be an array.");
        var baseReceipt = JsonNode.Parse(Input(baseJson + ".manifest.json"))!;
        VerifyProduced(baseReceipt, "DreamAlpha.MarketData.CompanyUniverseExporter/v1", inputs[baseJson].Sha256);
        if (S(baseReceipt, "review_sha256") != Digest(Input(baseJson + ".review.json"))) throw new InvalidDataException("Base universe review hash changed.");
        var report = JsonNode.Parse(Input(reviewReport))!;
        var reportReceipt = JsonNode.Parse(Input(reviewReport + ".receipt.json"))!;
        if (S(report, "producer") != ReviewProducer || S(reportReceipt, "producer") != ReviewProducer || S(reportReceipt, "sha256") != inputs[reviewReport].Sha256)
            throw new InvalidDataException("Identity review does not match its producer/hash receipt.");
        var reportSources = report["sources"]!.AsArray();
        foreach (var source in reportSources)
            if (Digest(Input(S(source, "path"))) != S(source, "sha256")) throw new InvalidDataException("A reviewed source changed: " + S(source, "path"));
        if (!reportSources.Any(r => SamePath(S(r, "path"), baseJson)) || !reportSources.Any(r => SamePath(S(r, "path"), currentKiteKeys)))
            throw new InvalidDataException("Identity review is not bound to the supplied base universe and current Kite keys.");
        var publicCaptures = report["public_capture_receipts"]!.AsArray();
        if (!new[] { "upstox-NSE.json.gz", "upstox-BSE.json.gz", "nse-equities.csv", "nse-sme.csv" }.All(name => publicCaptures.Count(c => Path.GetFileName(S(c, "path")) == name) == 1))
            throw new InvalidDataException("The identity review requires all four attributed fresh public references.");
        foreach (var capture in publicCaptures)
        {
            if (N(capture, "status") != 200 || Digest(Input(S(capture, "path"))) != S(capture, "sha256"))
                throw new InvalidDataException("A fresh public capture is unavailable or changed.");
            string receiptPath = S(capture, "path") + ".receipt.json";
            var savedReceipt = JsonNode.Parse(Input(receiptPath))!;
            if (S(savedReceipt, "sha256") != S(capture, "sha256") || N(savedReceipt, "status") != 200 || S(savedReceipt, "url") != S(capture, "url"))
                throw new InvalidDataException("A public capture receipt disagrees with the identity review.");
            if (capture["decoded_path"] != null && Digest(Input(S(capture, "decoded_path"))) != S(capture, "decoded_sha256"))
                throw new InvalidDataException("A decoded public reference changed.");
        }
        string Source(string filename)
        {
            var paths = reportSources.Select(r => S(r, "path")).Where(p => Path.GetFileName(p) == filename).ToList();
            if (paths.Count != 1) throw new InvalidDataException("Identity review needs exactly one source named " + filename);
            return paths[0];
        }
        string importPath = Path.Combine(Path.GetDirectoryName(currentKiteKeys)!, "import-verification.json");
        var importReceipt = JsonNode.Parse(Input(importPath))!;
        if (S(importReceipt, "Status") != "passed" || !string.Equals(S(importReceipt, "InstrumentKeysSha256"), Digest(Input(currentKiteKeys)), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Current Kite keys lack their passing import/hash receipt.");
        var keys = ReadKeys(currentKiteKeys);
        var byId = keys.ToDictionary(k => N(k, "instrument_id"));
        if (keys.Select(k => N(k, "instrument_token")).Distinct().Count() != keys.Count) throw new InvalidDataException("Current active Kite cash tokens are ambiguous.");
        var references = new List<JsonNode>();
        foreach (string exchange in new[] { "NSE", "BSE" })
            foreach (var r in JsonNode.Parse(Input(Source("upstox-" + exchange + ".json")))!.AsArray())
                if (S(r, "segment") == exchange + "_EQ") references.Add(r!.DeepClone());
        var referenceByCode = references.GroupBy(r => S(r, "exchange") + ":" + NumericText(r, "exchange_token"))
            .ToDictionary(g => g.Key, g => g.ToList());
        var official = ReadOfficial(Source("nse-equities.csv")).Concat(ReadOfficial(Source("nse-sme.csv"))).ToList();
        var baseRows = original.Select(n => n!.AsObject()).ToList();
        if (baseRows.Count == 0 || baseRows.Select(r => N(r, "instrument_id")).Distinct().Count() != baseRows.Count)
            throw new InvalidDataException("Base universe is empty or has duplicate IDs.");
        if (baseRows.Any(r => r["backfill_eligible"] == null || !r["backfill_eligible"]!.GetValue<bool>() && string.IsNullOrWhiteSpace(S(r, "backfill_review_reason")) ))
            throw new InvalidDataException("Every base company needs its explicit eligibility decision and hold reason.");
        var baseById = baseRows.ToDictionary(r => N(r, "instrument_id"));
        var changes = new Dictionary<long, JsonNode>();
        var holds = new Dictionary<long, string>();
        var transitions = new List<object>();
        foreach (string collection in new[] { "missing_current_identity_reviews", "nse_roster_hold_reviews" })
        {
            foreach (var decision in report[collection]!.AsArray())
            {
                var old = decision!["old_instrument"]!;
                long oldId = N(old, "instrument_id");
                if (!baseById.TryGetValue(oldId, out var baseline) || !SameMapping(old, baseline, MappingFields))
                    throw new InvalidDataException("Reviewed old mapping is not an exact base-universe member.");
                if (changes.ContainsKey(oldId) || holds.ContainsKey(oldId)) throw new InvalidDataException("An old mapping occurs more than once in the review.");
                var proposed = decision["proposed_current_instrument"];
                if (proposed == null)
                {
                    holds.Add(oldId, S(decision, "reason"));
                    continue;
                }
                if (S(old, "isin").Length != 12 || S(old, "isin") != S(proposed, "isin") || !S(proposed, "isin").StartsWith("INE", StringComparison.Ordinal) || S(proposed, "isin").Substring(7, 2) != "01")
                    throw new InvalidDataException("Supplemental mappings require exact unchanged ordinary-equity ISINs.");
                if (!byId.TryGetValue(N(proposed, "instrument_id"), out var current) || !SameMapping(current, proposed, IdentityFields.Where(f => f != "isin").ToArray()))
                    throw new InvalidDataException("Proposed mapping is not an exact current active Kite cash identity.");
                var matches = references.Where(r => S(r, "isin") == S(old, "isin") && S(r, "exchange") == S(proposed, "exchange") &&
                    NumericText(r, "exchange_token") == N(proposed, "exchange_token") &&
                    (S(proposed, "symbol") == S(r, "trading_symbol") || S(proposed, "exchange") == "NSE" && S(proposed, "symbol") == S(r, "trading_symbol") + "-" + S(r, "instrument_type"))).ToList();
                if (matches.Count != 1) throw new InvalidDataException("Proposed mapping lacks a unique exact-ISIN/current broker token/symbol chain.");
                var fresh = matches[0];
                var nseEvidence = official.Where(o => o.Isin == S(old, "isin")).ToList();
                if (S(proposed, "exchange") == "NSE")
                {
                    // The official roster can lag a renamed broker symbol. Unchanged ISIN is the
                    // security bridge; the requested API symbol must still match current Kite exactly.
                    if (nseEvidence.Count == 0 || !new[] { "EQ", "BE", "BZ", "SM", "ST", "SZ", "IT" }.Contains(S(fresh, "instrument_type")))
                        throw new InvalidDataException("Current NSE identity is not supported by fresh official ordinary-share evidence.");
                }
                else if (S(proposed, "exchange") != "BSE" || nseEvidence.Count != 0 || references.Any(r => S(r, "exchange") == "NSE" && S(r, "isin") == S(old, "isin")))
                    throw new InvalidDataException("BSE replacement would violate NSE preference or an unresolved NSE identity.");
                changes.Add(oldId, proposed.DeepClone());
                transitions.Add(new { old_mapping = old.DeepClone(), current_mapping = proposed.DeepClone(), reason = S(decision, "reason"), fresh_broker_identity = fresh.DeepClone(), fresh_official_nse_evidence = nseEvidence });
            }
        }
        var full = new JsonArray(); var supplement = new JsonArray(); var remainingHolds = new List<object>();
        var metadataUpdates = new List<object>();
        foreach (var originalRow in baseRows)
        {
            var row = originalRow.DeepClone().AsObject();
            long oldId = N(row, "instrument_id");
            if (changes.TryGetValue(oldId, out var replacement))
            {
                foreach (string field in MappingFields) row[field] = replacement[field]?.DeepClone();
                row["backfill_eligible"] = true;
                row["backfill_review_reason"] = null;
                row["identity_transition"] = new JsonObject
                {
                    ["old_mapping"] = JsonNode.Parse(JsonSerializer.Serialize(originalRow)),
                    ["current_mapping"] = replacement.DeepClone(),
                    ["review_report"] = reviewReport,
                    ["review_report_sha256"] = inputs[reviewReport].Sha256,
                    ["review_captured_at_utc"] = S(report, "generated_at_utc"),
                    ["market_cap_reuse"] = "unchanged original ISIN; saved value and original attribution preserved",
                    ["policy"] = "separate supplemental mapping; frozen original universe and batch remain unchanged"
                };
                supplement.Add(row.DeepClone());
            }
            else if (holds.TryGetValue(oldId, out string reason))
            {
                row["backfill_eligible"] = false;
                row["backfill_review_reason"] = reason;
            }
            string[] securityIdentity = { "instrument_id", "instrument_token", "exchange_token", "symbol", "exchange" };
            if (byId.TryGetValue(N(row, "instrument_id"), out var metadataCurrent) && SameMapping(row, metadataCurrent, securityIdentity) &&
                (!SameMapping(row, metadataCurrent, new[] { "lot_size", "tick_size" })))
            {
                var before = new JsonObject { ["lot_size"] = row["lot_size"]?.DeepClone(), ["tick_size"] = row["tick_size"]?.DeepClone() };
                row["lot_size"] = metadataCurrent["lot_size"]!.DeepClone(); row["tick_size"] = metadataCurrent["tick_size"]!.DeepClone();
                row["trading_metadata_refresh"] = new JsonObject { ["previous"] = before, ["source_file"] = currentKiteKeys, ["source_sha256"] = inputs[currentKiteKeys].Sha256 };
                metadataUpdates.Add(new { instrument_id = N(row, "instrument_id"), symbol = S(row, "symbol"), previous = before.DeepClone(), current_lot_size = N(row, "lot_size"), current_tick_size = row["tick_size"]!.GetValue<decimal>() });
            }
            if (row["backfill_eligible"]?.GetValue<bool>() == true)
            {
                if (!byId.TryGetValue(N(row, "instrument_id"), out var current) || !SameMapping(row, current, IdentityFields.Where(f => f != "isin").ToArray()))
                    throw new InvalidDataException("An eligible full-universe mapping is no longer exact/current; another reviewed hold is required.");
                var corroborating = referenceByCode.GetValueOrDefault(S(row, "exchange") + ":" + N(row, "exchange_token")) ?? new();
                if (corroborating.Count(r => S(r, "isin") == S(row, "isin") &&
                    (S(row, "symbol") == S(r, "trading_symbol") || S(row, "exchange") == "NSE" && S(row, "symbol") == S(r, "trading_symbol") + "-" + S(r, "instrument_type"))) != 1)
                    throw new InvalidDataException("An eligible full-universe ISIN is no longer uniquely corroborated by its current broker/Kite cash identity.");
            }
            else remainingHolds.Add(new { old_instrument_id = oldId, symbol = S(row, "symbol"), isin = S(row, "isin"), reason = S(row, "backfill_review_reason") });
            full.Add(row);
        }
        ValidateUnique(full); ValidateUnique(supplement);
        foreach (var source in inputs.Values)
            if (FileHash(source.Path) != source.Sha256) throw new IOException("A source changed during supplemental publication.");
        var review = new
        {
            producer = Producer, status = "passed_with_review", identity_review_report = reviewReport, identity_review_report_sha256 = inputs[reviewReport].Sha256,
            transitions, trading_metadata_updates = metadataUpdates, remaining_holds = remainingHolds, sources = inputs.Values,
            constraints = new[] { "Only exact original ISIN chains are adopted; no fuzzy or token-only reassignment.", "Original market caps, nulls, capture dates and attribution are preserved; no new valuation is calculated.", "Supplemental collection must wait until the existing full batch stops and the shared acquisition lease is free.", "Metadata identity does not guarantee a year of history on a newly assigned series token." }
        };
        EnsureOwned(fullOutput); EnsureOwned(supplementOutput);
        Publish(fullOutput, full, "full_current_company_view", review, inputs.Values.ToArray(), baseRows.Count, changes.Count, remainingHolds.Count);
        Publish(supplementOutput, supplement, "identity_supplement_only", review, inputs.Values.ToArray(), baseRows.Count, changes.Count, remainingHolds.Count);
        return new CompanyIdentitySupplementExportResult(fullOutput, supplementOutput, full.Count, supplement.Count, remainingHolds.Count);
    }

    private static List<JsonObject> ReadKeys(string path)
    {
        using var text = File.OpenText(path); using var csv = new CsvReader(text, CultureInfo.InvariantCulture);
        if (!csv.Read()) throw new InvalidDataException("Current Kite keys are empty."); csv.ReadHeader();
        var result = new List<JsonObject>();
        while (csv.Read())
        {
            string F(string field) => csv.GetField(field)?.Trim() ?? "";
            string exchange = F("Exchange");
            if (F("IsActive") != "True" || F("InstrumentType") != "EQ" || F("Segment") != exchange || !new[] { "NSE", "BSE" }.Contains(exchange)) continue;
            result.Add(new JsonObject { ["instrument_id"] = long.Parse(F("InstrumentId"), CultureInfo.InvariantCulture), ["instrument_token"] = long.Parse(F("InstrumentToken"), CultureInfo.InvariantCulture), ["exchange_token"] = long.Parse(F("ExchangeToken"), CultureInfo.InvariantCulture), ["symbol"] = F("TradingSymbol"), ["name"] = F("Name"), ["exchange"] = exchange, ["lot_size"] = int.Parse(F("LotSize"), CultureInfo.InvariantCulture), ["tick_size"] = decimal.Parse(F("TickSize"), CultureInfo.InvariantCulture) });
        }
        return result;
    }
    private static List<Official> ReadOfficial(string path)
    {
        using var text = File.OpenText(path); using var csv = new CsvReader(text, CultureInfo.InvariantCulture);
        if (!csv.Read()) throw new InvalidDataException("Official NSE CSV is empty."); csv.ReadHeader();
        var headers = csv.HeaderRecord!;
        string H(string normalized) => headers.Single(h => string.Concat(h.Where(char.IsLetterOrDigit)).ToUpperInvariant() == normalized);
        var result = new List<Official>();
        while (csv.Read()) result.Add(new Official(csv.GetField(H("SYMBOL"))!.Trim(), csv.GetField(H("ISINNUMBER"))!.Trim(), csv.GetField(H("SERIES"))!.Trim()));
        return result;
    }
    private static void ValidateUnique(JsonArray rows)
    {
        foreach (string field in new[] { "instrument_id", "instrument_token" })
            if (rows.Select(r => N(r, field)).Distinct().Count() != rows.Count) throw new InvalidDataException("Duplicate output " + field);
        if (rows.Where(r => r!["isin"] != null).Select(r => S(r, "isin")).Distinct().Count() != rows.Count(r => r!["isin"] != null)) throw new InvalidDataException("Duplicate output ISIN.");
    }
    private static void VerifyProduced(JsonNode receipt, string producer, string hash)
    {
        if (S(receipt, "producer") != producer || S(receipt, "output_sha256") != hash || S(receipt, "status") != "passed_with_review")
            throw new InvalidDataException("Base universe producer/hash/status receipt is invalid.");
    }
    private static bool SameMapping(JsonNode a, JsonNode b, string[] fields) => fields.All(f =>
        new[] { "instrument_id", "instrument_token", "exchange_token", "lot_size" }.Contains(f) ? N(a, f) == N(b, f)
        : f == "tick_size" ? a[f]!.GetValue<decimal>() == b[f]!.GetValue<decimal>() : S(a, f) == S(b, f));
    private static string S(JsonNode node, string name) => node?[name]?.GetValue<string>() ?? "";
    private static long N(JsonNode node, string name) => node?[name] != null ? long.Parse(node[name]!.ToString(), CultureInfo.InvariantCulture) : 0;
    private static long NumericText(JsonNode node, string name) => long.Parse(S(node, name), CultureInfo.InvariantCulture);
    private static bool SamePath(string a, string b) => string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase);
    private static string Digest(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    private static string FileHash(string path) { using var stream = File.OpenRead(path); return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant(); }
    private static void Publish(string path, JsonArray rows, string purpose, object review, InputReceipt[] inputs, int baseCount, int changed, int held)
    {
        string manifest = path + ".manifest.json", reviewPath = path + ".review.json";
        EnsureOwned(path);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        Write(reviewPath, review); Write(path, rows);
        Write(manifest, new { producer = Producer, status = "passed_with_review", purpose, generated_at_utc = DateTimeOffset.UtcNow, sources = inputs,
            counts = new { base_companies = baseCount, selected = rows.Count, adopted_identity_updates = changed, remaining_full_universe_holds = held, backfill_eligible = rows.Count(r => r!["backfill_eligible"]!.GetValue<bool>()), market_caps_preserved = rows.Count(r => r!["market_cap_inr_crore"] != null) },
            output_path = path, output_sha256 = FileHash(path), review_path = reviewPath, review_sha256 = FileHash(reviewPath) });
    }
    private static void EnsureOwned(string path)
    {
        string manifest = path + ".manifest.json", reviewPath = path + ".review.json";
        if (File.Exists(path) || File.Exists(manifest) || File.Exists(reviewPath))
        {
            if (!File.Exists(manifest)) throw new IOException("Existing supplemental output has no owned receipt.");
            var old = JsonNode.Parse(File.ReadAllBytes(manifest))!;
            if (S(old, "producer") != Producer || File.Exists(path) && FileHash(path) != S(old, "output_sha256") || File.Exists(reviewPath) && FileHash(reviewPath) != S(old, "review_sha256"))
                throw new IOException("Existing supplemental output was changed and cannot be replaced.");
        }
    }
    private static void Write(string path, object value)
    {
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try { File.WriteAllText(temporary, JsonSerializer.Serialize(value, Json), new UTF8Encoding(false)); File.Move(temporary, path, true); }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
    private sealed record InputReceipt(string Path, string Sha256, long Bytes);
    private sealed record Official(string Symbol, string Isin, string Series);
}

public sealed record CompanyIdentitySupplementExportResult(string FullOutputPath, string SupplementOutputPath, int FullCount, int SupplementCount, int HeldCount);
