using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace KiteConnectSample.Helpers
{
    /// <summary>Offline, attributed company-share selection and saved Tijori market-cap enrichment.</summary>
    public static class CompanyUniverseExporter
    {
        private const string Producer = "DreamAlpha.MarketData.CompanyUniverseExporter/v1";
        private const string CapField = "overview.market_snapshot.market_cap";
        private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
        // These are reviewed security pairs, not a heuristic based on names or ISIN prefixes.
        private static readonly Dictionary<string, string> ReviewedDvrPairs = new(StringComparer.Ordinal)
        {
            ["IN9623B01058"] = "INE623B01027", // FELDVR -> FEL
            ["INE224E01036"] = "INE224E01028", // GATECHDVR -> GATECH
            ["IN9175A01010"] = "INE175A01038"  // JISLDVREQS -> JISLJALEQS
        };
        private static readonly HashSet<string> RosterReviewIsins = new(StringComparer.Ordinal)
        {
            "INE429F01012", "INE275F01019", "INE691G01015", "INE376C01038", "INE981B01011",
            "INE345B01019", "INE011H01014", "INE216H01027", "INE00Y701026", "INE454M01024",
            "INE670X01014", "INE105I01020", "INE224M01013"
        };
        private static readonly HashSet<string> VerifiedBeAliases = new(StringComparer.Ordinal)
            { "STLTECH", "HFCL", "SWANDEF", "BLISSGVS", "OMNI", "MOREPENLAB", "MIDWESTLTD", "MAHASTEEL" };
        private static readonly HashSet<string> KnownIdentityReviews = new(StringComparer.Ordinal)
            { "JSWDULUX", "KMEW", "CCAVENUE", "BANSALWIRE" };

        public static CompanyUniverseExportResult Run(string sourceJson, string tijoriRoot, string outputJson, string frozenNseUniversePath = null)
        {
            sourceJson = Path.GetFullPath(sourceJson);
            tijoriRoot = Path.GetFullPath(tijoriRoot);
            outputJson = Path.GetFullPath(outputJson);
            string manifestPath = outputJson + ".manifest.json", reviewPath = outputJson + ".review.json";
            string indexPath = Path.Combine(tijoriRoot, "Data", "Individual stocks", "index.json");
            frozenNseUniversePath ??= Path.Combine(Path.GetDirectoryName(tijoriRoot)!, "NSEIndia", "Data", "reference", "universe.json");
            frozenNseUniversePath = Path.GetFullPath(frozenNseUniversePath);
            foreach (string input in new[] { sourceJson, indexPath, frozenNseUniversePath })
                if (new[] { outputJson, manifestPath, reviewPath }.Any(o => SamePath(o, input)))
                    throw new ArgumentException("Company output must be separate from all source artifacts.");
            EnsureOwnedOutput(outputJson, manifestPath, reviewPath);
            var inputs = new List<SourceReceipt>();
            byte[] ReadInput(string path)
            {
                byte[] bytes = File.ReadAllBytes(path);
                inputs.Add(new SourceReceipt(path, Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(), bytes.LongLength));
                return bytes;
            }
            var securities = JsonSerializer.Deserialize<List<StockUniverseEntry>>(ReadInput(sourceJson))
                ?? throw new InvalidDataException("Security source must be a JSON array.");
            VerifySourceManifest(sourceJson, inputs[0].Sha256, ReadInput);
            ValidateSecurities(securities);
            using var index = JsonDocument.Parse(ReadInput(indexPath));
            if (!index.RootElement.TryGetProperty("companies", out var indexed) || indexed.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("Tijori index is missing its company map.");
            var anchors = new List<Anchor>();
            if (File.Exists(frozenNseUniversePath))
            {
                using var frozen = JsonDocument.Parse(ReadInput(frozenNseUniversePath));
                foreach (var company in frozen.RootElement.GetProperty("companies").EnumerateArray())
                    anchors.Add(new Anchor(Text(company, "id"), Symbol(Text(company, "symbol")), Text(company, "isin")));
            }
            var removed = new List<object>();
            var entries = new List<CompanyUniverseEntry>();
            foreach (var security in securities)
            {
                if (security.Isin != null && ReviewedDvrPairs.TryGetValue(security.Isin, out string ordinaryIsin))
                {
                    var counterparts = securities.Where(s => s.Isin == ordinaryIsin).ToList();
                    if (counterparts.Count != 1) throw new InvalidDataException("A reviewed DVR has no unique retained ordinary-share counterpart.");
                    removed.Add(new { security, retained_ordinary = counterparts[0], reason = "reviewed_dvr_class_excluded_from_one_company_universe" });
                    continue;
                }
                string hold = security.Isin == null ? "current_isin_and_listing_status_unverified_legacy_bse"
                    : RosterReviewIsins.Contains(security.Isin) ? "nse_broker_listing_outside_captured_official_roster_requires_current_validation" : null;
                entries.Add(new CompanyUniverseEntry(security, hold == null, hold));
            }
            var capCandidates = new Dictionary<int, List<CapCandidate>>();
            var rejected = new List<object>();
            int readableSnapshots = 0, indexedCompanies = 0;
            foreach (var item in indexed.EnumerateObject())
            {
                indexedCompanies++;
                string sourceSymbol = Symbol(Text(item.Value, "symbol"));
                if (!item.Value.TryGetProperty("latest_attempt", out var attempt) || string.IsNullOrWhiteSpace(Text(attempt, "path")))
                {
                    rejected.Add(new { slug = item.Name, symbol = sourceSymbol, reason = "no_indexed_latest_attempt" });
                    continue;
                }
                string snapshotPath = Text(attempt, "path");
                if (!Path.IsPathRooted(snapshotPath)) snapshotPath = Path.Combine(tijoriRoot, snapshotPath);
                snapshotPath = Path.GetFullPath(snapshotPath);
                if (!IsWithin(snapshotPath, Path.Combine(tijoriRoot, "Data", "Individual stocks")))
                    throw new InvalidDataException("Indexed snapshot leaves the Tijori company data root.");
                if (new[] { outputJson, manifestPath, reviewPath }.Any(o => SamePath(o, snapshotPath)))
                    throw new ArgumentException("Company output cannot replace a Tijori snapshot.");
                if (!File.Exists(snapshotPath))
                {
                    rejected.Add(new { slug = item.Name, symbol = sourceSymbol, reason = "indexed_snapshot_missing", path = snapshotPath });
                    continue;
                }
                byte[] snapshotBytes = ReadInput(snapshotPath);
                string snapshotHash = inputs[^1].Sha256;
                using var snapshot = JsonDocument.Parse(snapshotBytes);
                readableSnapshots++;
                var root = snapshot.RootElement;
                string captured = Text(root, "as_of"), status = NestedText(root, "data_quality", "status");
                string actualSymbol = Symbol(NestedText(root, "company", "symbol"));
                if (sourceSymbol.Length == 0 || actualSymbol != sourceSymbol)
                {
                    rejected.Add(new { slug = item.Name, symbol = sourceSymbol, snapshot_symbol = actualSymbol, reason = "index_snapshot_symbol_missing_or_conflicting", source_file = snapshotPath });
                    continue;
                }
                var matches = entries.Where(e => Symbol(e.Symbol) == sourceSymbol).ToList();
                string matchKind = "exact_unique_symbol";
                if (matches.Count == 0 && VerifiedBeAliases.Contains(sourceSymbol))
                {
                    matches = entries.Where(e => e.Exchange == "NSE" && e.Symbol == sourceSymbol + "-BE").ToList();
                    matchKind = "reviewed_exact_nse_be_series_alias";
                }
                if (matches.Count != 1)
                {
                    rejected.Add(new { slug = item.Name, symbol = sourceSymbol, reason = matches.Count == 0 ? "no_exact_company_symbol_match" : "ambiguous_exact_company_symbol", source_file = snapshotPath });
                    continue;
                }
                var target = matches[0];
                var evidence = anchors.Where(a => a.Slug == item.Name || a.Symbol == sourceSymbol).Select(a => a.Isin).Where(i => !string.IsNullOrWhiteSpace(i)).Distinct().ToList();
                string identityReason = evidence.Count > 1 ? "ambiguous_frozen_isin_anchors"
                    : evidence.Count == 1 && evidence[0] != target.Isin ? "frozen_isin_conflicts_with_current_security"
                    : KnownIdentityReviews.Contains(sourceSymbol) ? "known_historical_identity_change_requires_review" : null;
                if (identityReason == null && evidence.Count == 1) matchKind += "_and_frozen_isin";
                if (!TryMarketCap(root, out decimal? amount, out string rawValue, out string unitReason))
                {
                    rejected.Add(new { slug = item.Name, symbol = sourceSymbol, reason = unitReason, source_file = snapshotPath, source_field = CapField, raw_value = rawValue });
                    continue;
                }
                if (!DateTimeOffset.TryParse(captured, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out _))
                {
                    rejected.Add(new { slug = item.Name, symbol = sourceSymbol, reason = "missing_or_invalid_capture_timestamp", source_file = snapshotPath });
                    continue;
                }
                var candidate = new CapCandidate(target.InstrumentId, sourceSymbol, item.Name, snapshotPath, snapshotHash, amount.Value,
                    rawValue, captured, string.IsNullOrWhiteSpace(status) ? Text(attempt, "status") : status, matchKind, identityReason, evidence.Count == 1 ? evidence[0] : null);
                if (!capCandidates.TryGetValue(target.InstrumentId, out var list)) capCandidates[target.InstrumentId] = list = new();
                list.Add(candidate);
            }
            var capReviews = new List<object>();
            int capCount = 0, exactCount = 0, aliasCount = 0, anchoredCount = 0, unanchoredCount = 0;
            foreach (var entry in entries)
            {
                if (!capCandidates.TryGetValue(entry.InstrumentId, out var candidates)) continue;
                if (candidates.Count != 1)
                {
                    entry.MarketCapMetadata = new { status = "requires_review", reason = "multiple_saved_company_candidates", observation_date = (string)null };
                    capReviews.Add(new { instrument_id = entry.InstrumentId, symbol = entry.Symbol, reason = "multiple_saved_company_candidates", candidates });
                    continue;
                }
                var cap = candidates[0];
                if (cap.IdentityReviewReason != null)
                {
                    entry.MarketCapMetadata = Metadata(cap, "requires_identity_review", cap.IdentityReviewReason);
                    capReviews.Add(new { instrument_id = entry.InstrumentId, symbol = entry.Symbol, current_isin = entry.Isin, reason = cap.IdentityReviewReason, candidate = cap });
                    continue;
                }
                entry.MarketCapInrCrore = cap.Amount;
                entry.MarketCapMetadata = Metadata(cap, "saved_value_available", null);
                capCount++;
                if (cap.IdentityMatch.StartsWith("reviewed_", StringComparison.Ordinal)) aliasCount++; else exactCount++;
                if (cap.FrozenIsin == null) unanchoredCount++; else anchoredCount++;
            }
            var held = entries.Where(e => !e.BackfillEligible).Select(e => new { e.InstrumentId, e.Symbol, e.Isin, e.Exchange, reason = e.BackfillReviewReason }).ToList();
            var review = new
            {
                producer = Producer, status = "passed_with_review", removed_reviewed_dvr_classes = removed, held_from_backfill = held,
                market_cap_identity_or_candidate_reviews = capReviews, unmatched_or_rejected_tijori_attempts = rejected,
                snapshot_sources = inputs.Where(i => i.Path.EndsWith(".json", StringComparison.OrdinalIgnoreCase) && IsWithin(i.Path, Path.Combine(tijoriRoot, "Data", "Individual stocks")) && !SamePath(i.Path, indexPath)).ToArray(),
                limitations = new[] { "Market-cap observation dates are absent; capture timestamps are not market-data dates.", "Incomplete snapshots may supply a separately attributed, explicitly measured header market cap.", "A unique symbol match without a frozen ISIN anchor is disclosed; no fuzzy issuer matching is performed.", "Backfill eligibility is an offline selection flag; a fresh Kite identity check is still required before acquisition." }
            };
            // Detect mutable index/source changes without presenting a mixed input snapshot as reproducible.
            foreach (var input in inputs.Where(i => SamePath(i.Path, sourceJson) || SamePath(i.Path, indexPath) || SamePath(i.Path, frozenNseUniversePath)))
                if (Hash(input.Path) != input.Sha256) throw new IOException("An input changed during company-universe export; no output was published.");
            Directory.CreateDirectory(Path.GetDirectoryName(outputJson)!);
            WriteJson(reviewPath, review);
            WriteJson(outputJson, entries);
            var manifest = new
            {
                producer = Producer, status = "passed_with_review", generated_at_utc = DateTimeOffset.UtcNow,
                policy = "one reviewed ordinary share class per company; remove only three explicit DVR pairs; retain legacy and roster exceptions on hold; saved Tijori header caps with explicit INR-crore units and no guessed observation date",
                sources = inputs.Where(i => !IsWithin(i.Path, Path.Combine(tijoriRoot, "Data", "Individual stocks")) || SamePath(i.Path, indexPath)).ToArray(),
                snapshot_source_count = readableSnapshots,
                counts = new { source_securities = securities.Count, companies = entries.Count, removed_dvr = removed.Count, nse = entries.Count(e => e.Exchange == "NSE"), bse = entries.Count(e => e.Exchange == "BSE"), backfill_eligible = entries.Count(e => e.BackfillEligible), held_from_backfill = held.Count,
                    indexed_tijori_companies = indexedCompanies, readable_tijori_snapshots = readableSnapshots, matched_cap_candidates = capCandidates.Values.Sum(c => c.Count), canonical_market_caps = capCount, exact_symbol_caps = exactCount, reviewed_be_alias_caps = aliasCount, frozen_isin_confirmed_caps = anchoredCount, no_frozen_isin_anchor_caps = unanchoredCount, market_cap_review_records = capReviews.Count, without_canonical_market_cap = entries.Count - capCount },
                market_cap_unit = "INR crore", market_cap_source_field = CapField, market_cap_observation_date = (string)null,
                output_path = outputJson, output_sha256 = Hash(outputJson), review_path = reviewPath, review_sha256 = Hash(reviewPath)
            };
            WriteJson(manifestPath, manifest);
            Console.WriteLine($"Company JSON saved: {entries.Count:N0} companies; {capCount:N0} saved market caps; {held.Count} backfill holds.");
            return new CompanyUniverseExportResult(outputJson, manifestPath, reviewPath, entries.Count, capCount, held.Count);
        }

        private static object Metadata(CapCandidate c, string status, string reason) => new
        {
            status, source = "Tijori Finance saved company snapshot", source_file = c.SourceFile, source_sha256 = c.SourceSha256,
            source_field = CapField, source_symbol = c.SourceSymbol, source_company_slug = c.Slug, captured_at = c.CapturedAt,
            observation_date = (string)null, unit = "INR crore", source_measurement = new { unit = "INR", scale = 10000000, currency = "INR" },
            identity_match = c.IdentityMatch, frozen_isin_anchor = c.FrozenIsin, identity_review_reason = reason,
            snapshot_status = c.SnapshotStatus, raw_display_value = c.RawValue
        };
        private static bool TryMarketCap(JsonElement root, out decimal? value, out string raw, out string reason)
        {
            value = null; raw = ""; reason = "missing_market_cap_field";
            if (!root.TryGetProperty("overview", out var overview) || !overview.TryGetProperty("market_snapshot", out var market) || !market.TryGetProperty("market_cap", out var cap)) return false;
            raw = cap.ValueKind == JsonValueKind.String ? cap.GetString() : cap.ToString();
            if (!market.TryGetProperty("measurements", out var measurements) || !measurements.TryGetProperty("market_cap", out var measurement) ||
                Text(measurement, "unit") != "INR" || Text(measurement, "currency") != "INR" ||
                !measurement.TryGetProperty("scale", out var scale) || !scale.TryGetDecimal(out decimal amountScale) || amountScale != 10000000m)
            { reason = "market_cap_unit_not_explicit_inr_crore"; return false; }
            if (root.TryGetProperty("data_quality", out var quality))
                foreach (string collection in new[] { "unit_issues", "missing" })
                    if (quality.TryGetProperty(collection, out var issues) && issues.ValueKind == JsonValueKind.Array)
                        foreach (var issue in issues.EnumerateArray())
                            if (Text(issue, "path").StartsWith(CapField, StringComparison.Ordinal) || Text(issue, "path").StartsWith("overview.market_snapshot.measurements.market_cap", StringComparison.Ordinal))
                            { reason = "market_cap_specific_quality_issue"; return false; }
            string numeric = (raw ?? "").Replace("₹", "", StringComparison.Ordinal).Replace(",", "", StringComparison.Ordinal).Trim();
            if (!Regex.IsMatch(numeric, @"^[+]?(?:\d+(?:\.\d*)?|\.\d+)$", RegexOptions.CultureInvariant) ||
                !decimal.TryParse(numeric, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out decimal parsed))
            { reason = "market_cap_display_not_a_nonnegative_number"; return false; }
            value = parsed; reason = null; return true;
        }
        private static void ValidateSecurities(List<StockUniverseEntry> entries)
        {
            if (entries.Count == 0 || entries.Any(e => e.InstrumentId <= 0 || e.InstrumentToken <= 0 || e.ExchangeToken <= 0 || !new[] { "NSE", "BSE" }.Contains(e.Exchange) || string.IsNullOrWhiteSpace(e.Symbol)))
                throw new InvalidDataException("Security universe contains invalid identifiers.");
            if (entries.Select(e => e.InstrumentId).Distinct().Count() != entries.Count || entries.Select(e => e.InstrumentToken).Distinct().Count() != entries.Count ||
                entries.Where(e => e.Isin != null).Select(e => e.Isin).Distinct().Count() != entries.Count(e => e.Isin != null))
                throw new InvalidDataException("Security universe contains duplicate identifiers or ISINs.");
            if (entries.Any(e => e.Isin != null && (!ValidIsin(e.Isin) || !(e.Isin.StartsWith("INE", StringComparison.Ordinal) || e.Isin.StartsWith("IN9", StringComparison.Ordinal)) || e.Isin.Substring(7, 2) != "01")))
                throw new InvalidDataException("Security universe contains a non-equity or invalid ISIN.");
        }
        private static bool ValidIsin(string isin)
        {
            if (!Regex.IsMatch(isin, @"^[A-Z]{2}[A-Z0-9]{9}[0-9]$", RegexOptions.CultureInvariant)) return false;
            string expanded = string.Concat(isin.Select(c => c is >= 'A' and <= 'Z' ? ((int)c - 55).ToString(CultureInfo.InvariantCulture) : c.ToString()));
            int sum = 0; bool twice = false;
            for (int i = expanded.Length - 1; i >= 0; i--) { int n = (expanded[i] - '0') * (twice ? 2 : 1); sum += n / 10 + n % 10; twice = !twice; }
            return sum % 10 == 0;
        }
        private static void VerifySourceManifest(string source, string hash, Func<string, byte[]> read)
        {
            string path = source + ".manifest.json";
            if (!File.Exists(path)) return;
            using var document = JsonDocument.Parse(read(path));
            if (Text(document.RootElement, "producer") != "DreamAlpha.MarketData.StockUniverseExporter/v1" || Text(document.RootElement, "output_sha256") != hash)
                throw new InvalidDataException("Security source disagrees with its producer/hash receipt.");
            string reviewPath = source + ".review.json";
            if (File.Exists(reviewPath) && Text(document.RootElement, "review_sha256") != Convert.ToHexString(SHA256.HashData(read(reviewPath))).ToLowerInvariant())
                throw new InvalidDataException("Security source review disagrees with its receipt.");
        }
        private static string Symbol(string value) => value.Trim().ToUpperInvariant();
        private static string NestedText(JsonElement root, string parent, string name) => root.TryGetProperty(parent, out var node) ? Text(node, name) : "";
        private static string Text(JsonElement node, string field) => node.ValueKind == JsonValueKind.Object && node.TryGetProperty(field, out var value) && value.ValueKind != JsonValueKind.Null ? value.ToString().Trim() : "";
        private static bool SamePath(string a, string b) => string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase);
        private static bool IsWithin(string path, string directory) => Path.GetFullPath(path).StartsWith(Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        private static string Hash(string path) { using var input = File.OpenRead(path); return Convert.ToHexString(SHA256.HashData(input)).ToLowerInvariant(); }
        private static void EnsureOwnedOutput(string output, string manifest, string review)
        {
            if (!File.Exists(output) && !File.Exists(manifest) && !File.Exists(review)) return;
            if (!File.Exists(manifest)) throw new IOException("Existing company output has no owned receipt.");
            using var doc = JsonDocument.Parse(File.ReadAllBytes(manifest));
            if (Text(doc.RootElement, "producer") != Producer || File.Exists(output) && Hash(output) != Text(doc.RootElement, "output_sha256") || File.Exists(review) && Hash(review) != Text(doc.RootElement, "review_sha256"))
                throw new IOException("Existing company output differs from its owned receipt.");
        }
        private static void WriteJson(string path, object value)
        {
            string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try { File.WriteAllText(temporary, JsonSerializer.Serialize(value, JsonOptions), new UTF8Encoding(false)); File.Move(temporary, path, true); }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
        }
        private sealed record SourceReceipt([property: JsonPropertyName("path")] string Path, [property: JsonPropertyName("sha256")] string Sha256, [property: JsonPropertyName("bytes")] long Bytes);
        private sealed record Anchor(string Slug, string Symbol, string Isin);
        private sealed record CapCandidate(int InstrumentId, string SourceSymbol, string Slug, string SourceFile, string SourceSha256,
            decimal Amount, string RawValue, string CapturedAt, string SnapshotStatus, string IdentityMatch, string IdentityReviewReason, string FrozenIsin);
    }

    public sealed class CompanyUniverseEntry
    {
        [JsonPropertyName("instrument_id")] public int InstrumentId { get; }
        [JsonPropertyName("instrument_token")] public long InstrumentToken { get; }
        [JsonPropertyName("exchange_token")] public long ExchangeToken { get; }
        [JsonPropertyName("symbol")] public string Symbol { get; }
        [JsonPropertyName("name")] public string Name { get; }
        [JsonPropertyName("exchange")] public string Exchange { get; }
        [JsonPropertyName("isin")] public string Isin { get; }
        [JsonPropertyName("lot_size")] public int LotSize { get; }
        [JsonPropertyName("tick_size")] public decimal TickSize { get; }
        [JsonPropertyName("market_cap_inr_crore")] public decimal? MarketCapInrCrore { get; set; }
        [JsonPropertyName("market_cap_metadata")] public object MarketCapMetadata { get; set; } = new { status = "not_available_in_saved_sources", observation_date = (string)null };
        [JsonPropertyName("backfill_eligible")] public bool BackfillEligible { get; }
        [JsonPropertyName("backfill_review_reason")] public string BackfillReviewReason { get; }
        public CompanyUniverseEntry(StockUniverseEntry source, bool eligible, string reason)
        {
            InstrumentId = source.InstrumentId; InstrumentToken = source.InstrumentToken; ExchangeToken = source.ExchangeToken;
            Symbol = source.Symbol; Name = source.Name; Exchange = source.Exchange; Isin = source.Isin; LotSize = source.LotSize; TickSize = source.TickSize;
            BackfillEligible = eligible; BackfillReviewReason = reason;
        }
    }
    public sealed record CompanyUniverseExportResult(string OutputPath, string ManifestPath, string ReviewPath, int Count, int MarketCapCount, int HeldCount);
}
