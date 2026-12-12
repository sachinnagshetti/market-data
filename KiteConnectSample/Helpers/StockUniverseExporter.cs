using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using CsvHelper;

namespace KiteConnectSample.Helpers
{
    /// <summary>Builds a security-level NSE-preferred stock universe from captured, attributed reference files.</summary>
    public static class StockUniverseExporter
    {
        private const string Producer = "DreamAlpha.MarketData.StockUniverseExporter/v1";
        private static readonly HashSet<string> NseEquitySeries = new(StringComparer.Ordinal) { "EQ", "BE", "BZ", "SM", "ST", "SZ", "IT" };
        private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

        public static StockUniverseExportResult Run(string keysCsvPath, string referenceDirectory, string outputPath)
        {
            keysCsvPath = Path.GetFullPath(keysCsvPath);
            referenceDirectory = Path.GetFullPath(referenceDirectory);
            outputPath = Path.GetFullPath(outputPath);
            string manifestPath = outputPath + ".manifest.json", reviewPath = outputPath + ".review.json";
            var sourcePaths = new Dictionary<string, string>
            {
                ["kite_keys"] = keysCsvPath,
                ["upstox_nse"] = Path.Combine(referenceDirectory, "upstox-NSE.json"),
                ["upstox_bse"] = Path.Combine(referenceDirectory, "upstox-BSE.json"),
                ["nse_equities"] = Path.Combine(referenceDirectory, "nse-equities.csv"),
                ["nse_sme"] = Path.Combine(referenceDirectory, "nse-sme.csv")
            };
            string overridesPath = Path.Combine(referenceDirectory, "stock-overrides.json");
            if (File.Exists(overridesPath)) sourcePaths["explicit_overrides"] = overridesPath;
            foreach (var path in sourcePaths.Values)
            {
                if (!File.Exists(path)) throw new FileNotFoundException("Stock-universe reference file is missing.", path);
                if (SamePath(path, outputPath) || SamePath(path, manifestPath) || SamePath(path, reviewPath))
                    throw new ArgumentException("Generated stock files must be separate from every source artifact.");
            }
            EnsureOwnedOutput(outputPath, manifestPath, reviewPath);
            var sourceHashes = sourcePaths.ToDictionary(x => x.Key, x => new { path = x.Value, sha256 = Hash(x.Value) });
            bool priorImportVerified = VerifyKiteReceipt(keysCsvPath, sourceHashes["kite_keys"].sha256);
            var keys = ReadKeys(keysCsvPath);
            var official = ReadOfficial(sourcePaths["nse_equities"]).Concat(ReadOfficial(sourcePaths["nse_sme"])).ToList();
            var references = ReadReferences(sourcePaths["upstox_nse"], "NSE").Concat(ReadReferences(sourcePaths["upstox_bse"], "BSE")).ToList();
            var changes = new List<IsinChange>();
            var additions = new List<ManualEquity>();
            if (File.Exists(overridesPath)) ReadOverrides(overridesPath, changes, additions);
            var errors = new List<string>();
            var alias = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var change in changes)
            {
                if (!BasicEquityIsin(change.OldIsin) || !BasicEquityIsin(change.NewIsin) || change.OldIsin == change.NewIsin ||
                    !Uri.TryCreate(change.SourceUrl, UriKind.Absolute, out var uri) || uri.Scheme != "https" ||
                    !DateOnly.TryParseExact(change.EffectiveFrom, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _) ||
                    !new[] { "NSE", "BSE" }.Contains(change.Exchange) || change.ExchangeToken <= 0 || string.IsNullOrWhiteSpace(change.Symbol))
                    throw new InvalidDataException("An explicit ISIN-change override is invalid or lacks its primary source/date.");
                if (alias.TryGetValue(change.OldIsin, out var prior) && prior != change.NewIsin)
                    throw new InvalidDataException("ISIN aliases have conflicting targets.");
                if (!keys.Any(k => k.Exchange == change.Exchange && k.ExchangeToken == change.ExchangeToken && k.Symbol == change.Symbol))
                    throw new InvalidDataException("An ISIN-change override does not identify an exact captured Kite listing.");
                if (!references.Any(r => r.Exchange == change.Exchange && r.ExchangeToken == change.ExchangeToken &&
                    (r.Isin == change.OldIsin || r.Isin == change.NewIsin) && SymbolMatches(keys.Single(k => k.Exchange == change.Exchange && k.ExchangeToken == change.ExchangeToken && k.Symbol == change.Symbol), r)))
                    throw new InvalidDataException("An ISIN-change override is not supported by the captured broker reference.");
                alias[change.OldIsin] = change.NewIsin;
            }
            string Canonical(string isin)
            {
                var visited = new HashSet<string>(StringComparer.Ordinal);
                while (alias.TryGetValue(isin, out var replacement))
                {
                    if (!visited.Add(isin)) throw new InvalidDataException("ISIN aliases contain a cycle.");
                    isin = replacement;
                }
                return isin;
            }
            var officialOrdinary = official.Where(o => NseEquitySeries.Contains(o.Series) && BasicEquityIsin(o.Isin)).ToList();
            var officialOriginalIsins = officialOrdinary.Select(o => o.Isin).ToHashSet(StringComparer.Ordinal);
            var officialByIsin = officialOrdinary.GroupBy(o => Canonical(o.Isin)).ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
            var byExchangeToken = keys.GroupBy(k => ListingKey(k.Exchange, k.ExchangeToken))
                .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
            var joined = new List<Candidate>();
            var matchedKite = new HashSet<long>();
            var unmatchedReferences = new List<object>();
            var classifications = new Dictionary<string, int>(StringComparer.Ordinal);
            void Count(string key) => classifications[key] = classifications.GetValueOrDefault(key) + 1;
            foreach (var reference in references)
            {
                string reason = Classify(reference, officialOriginalIsins);
                Count(reference.Exchange + ":" + reason);
                if (!byExchangeToken.TryGetValue(ListingKey(reference.Exchange, reference.ExchangeToken), out var tokenMatches))
                {
                    if (reason == "ordinary_equity") unmatchedReferences.Add(new { exchange = reference.Exchange, exchange_token = reference.ExchangeToken, symbol = reference.Symbol, isin = reference.Isin, reason = "no_kite_cash_token" });
                    continue;
                }
                var exact = tokenMatches.Where(k => SymbolMatches(k, reference)).ToList();
                if (exact.Count > 1)
                {
                    errors.Add($"Ambiguous Kite token/symbol mapping: {reference.Exchange}:{reference.ExchangeToken}:{reference.Symbol}.");
                    continue;
                }
                if (exact.Count == 0)
                {
                    if (reason == "ordinary_equity") unmatchedReferences.Add(new { exchange = reference.Exchange, exchange_token = reference.ExchangeToken, symbol = reference.Symbol, isin = reference.Isin, reason = "kite_symbol_disagrees" });
                    continue;
                }
                var key = exact[0];
                matchedKite.Add(key.InstrumentToken);
                // Even excluded references participate in conflict detection below.
                joined.Add(new Candidate(key, reference, string.IsNullOrEmpty(reference.Isin) ? "" : Canonical(reference.Isin), reason));
            }
            var conflicts = joined.GroupBy(c => c.Key.InstrumentToken)
                .Where(g => g.Select(c => c.Isin).Distinct(StringComparer.Ordinal).Count() > 1)
                .Select(g => new { instrument_token = g.Key, listings = g.Select(c => new { exchange = c.Key.Exchange, symbol = c.Key.Symbol, isin = c.Reference.Isin, canonical_isin = c.Isin }).ToArray() }).ToList();
            if (conflicts.Count != 0) errors.Add("One or more Kite tokens map to conflicting reference ISINs.");
            var candidates = joined.Where(c => c.Classification == "ordinary_equity")
                .GroupBy(c => c.Key.InstrumentToken).Select(g => g.First()).ToList();
            var nseIsins = candidates.Where(c => c.Key.Exchange == "NSE").Select(c => c.Isin).ToHashSet(StringComparer.Ordinal);
            var officialGaps = officialOrdinary.Where(o => !nseIsins.Contains(Canonical(o.Isin)))
                .GroupBy(o => new { Isin = Canonical(o.Isin), o.Symbol, o.Series })
                .Select(g => new { isin = g.Key.Isin, symbol = g.Key.Symbol, series = g.Key.Series, name = g.First().Name, reason = "official_nse_equity_has_no_validated_kite_nse_candidate" }).ToList();
            var blockedIsins = officialGaps.Select(g => g.isin).ToHashSet(StringComparer.Ordinal);
            var blockedBse = candidates.Where(c => c.Key.Exchange == "BSE" && blockedIsins.Contains(c.Isin)).ToList();
            var available = candidates.Where(c => c.Key.Exchange == "NSE" || !blockedIsins.Contains(c.Isin)).ToList();
            var selected = available.GroupBy(c => c.Isin).Select(g => g
                .OrderBy(c => c.Key.Exchange == "NSE" ? 0 : 1).ThenBy(c => SeriesRank(c.Reference.Type))
                .ThenBy(c => c.Key.ExchangeToken).ThenBy(c => c.Key.Symbol, StringComparer.Ordinal).First()).ToList();
            var chosenTokens = selected.Select(c => c.Key.InstrumentToken).ToHashSet();
            var removedBse = available.Where(c => c.Key.Exchange == "BSE" && !chosenTokens.Contains(c.Key.InstrumentToken) && nseIsins.Contains(c.Isin)).ToList();
            var duplicateListings = available.GroupBy(c => new { c.Key.Exchange, c.Isin }).Where(g => g.Count() > 1)
                .Select(g => new { exchange = g.Key.Exchange, isin = g.Key.Isin, symbols = g.Select(c => c.Key.Symbol).OrderBy(s => s, StringComparer.Ordinal).ToArray() }).ToList();
            var entries = selected.Select(c => ToEntry(c, officialByIsin)).ToList();
            var manualReview = new List<object>();
            foreach (var addition in additions)
            {
                if (addition.Exchange != "BSE" || !addition.ConfirmedBseOnly || addition.Isin != null || string.IsNullOrWhiteSpace(addition.Reason) ||
                    !Uri.TryCreate(addition.SourceUrl, UriKind.Absolute, out var uri) || uri.Scheme != "https")
                    throw new InvalidDataException("Code-only additions require explicit BSE-only confirmation, null ISIN, reason, and primary HTTPS source.");
                var matches = keys.Where(k => k.Exchange == addition.Exchange && k.ExchangeToken == addition.ExchangeToken && k.Symbol == addition.Symbol).ToList();
                if (matches.Count != 1 || entries.Any(e => e.InstrumentToken == matches[0].InstrumentToken))
                    throw new InvalidDataException("A code-only addition is ambiguous, unavailable in Kite, or already selected.");
                var key = matches[0];
                if (joined.Any(c => c.Key.InstrumentToken == key.InstrumentToken && c.Classification == "ordinary_equity"))
                    throw new InvalidDataException("An addition with a known ordinary-equity ISIN cannot be exported as code-only.");
                entries.Add(new StockUniverseEntry(key.InstrumentId, key.InstrumentToken, key.ExchangeToken, key.Symbol,
                    string.IsNullOrWhiteSpace(addition.Name) ? key.Name : addition.Name, key.Exchange, null, key.LotSize, key.TickSize));
                manualReview.Add(new { exchange = key.Exchange, exchange_token = key.ExchangeToken, symbol = key.Symbol, isin = (string)null, source_url = addition.SourceUrl, reason = addition.Reason, confirmed_bse_only = true });
            }
            entries = entries.OrderBy(e => e.Exchange == "NSE" ? 0 : 1).ThenBy(e => e.Symbol, StringComparer.Ordinal).ToList();
            if (entries.Select(e => e.InstrumentToken).Distinct().Count() != entries.Count) errors.Add("Duplicate selected instrument tokens.");
            var unmatchedKite = keys.Where(k => !matchedKite.Contains(k.InstrumentToken))
                .Select(k => new { instrument_token = k.InstrumentToken, exchange = k.Exchange, exchange_token = k.ExchangeToken, symbol = k.Symbol, name = k.Name, reason = "no_validated_reference_token_and_symbol_join" }).ToList();
            var seriesDifferences = candidates.Where(c => c.Key.Exchange == "NSE" && officialByIsin.ContainsKey(c.Isin))
                .SelectMany(c => officialByIsin[c.Isin].Where(o => o.Symbol == c.Reference.Symbol && o.Series != c.Reference.Type)
                    .Select(o => new { symbol = c.Key.Symbol, isin = c.Isin, official_series = o.Series, broker_reference_series = c.Reference.Type })).ToList();
            DateOnly snapshotDate = DateOnly.TryParseExact(Path.GetFileName(referenceDirectory), "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
                ? date : DateOnly.FromDateTime(DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(5.5)).Date);
            var changeReview = changes.Select(c => new { exchange = c.Exchange, exchange_token = c.ExchangeToken, symbol = c.Symbol,
                old_isin = c.OldIsin, new_isin = c.NewIsin, effective_from = c.EffectiveFrom, source_url = c.SourceUrl,
                scheduled_after_snapshot = DateOnly.ParseExact(c.EffectiveFrom, "yyyy-MM-dd", CultureInfo.InvariantCulture) > snapshotDate,
                policy = "captured_broker_isin_is_canonical_with_explicit_old_official_alias" }).ToList();
            var review = new
            {
                producer = Producer, status = errors.Count == 0 ? "passed_with_review" : "failed", errors,
                unmatched_kite_cash_listings = unmatchedKite, unmatched_ordinary_equity_reference_listings = unmatchedReferences,
                official_nse_mapping_gaps = officialGaps,
                blocked_bse_fallbacks = blockedBse.Select(ReviewListing).ToArray(),
                removed_bse_duplicates = removedBse.Select(ReviewListing).ToArray(),
                same_exchange_security_duplicates = duplicateListings, conflicting_reference_isins = conflicts,
                official_broker_series_differences = seriesDifferences, explicit_isin_changes = changeReview,
                code_only_exceptions = manualReview
            };
            Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
            WriteJson(reviewPath, review);
            if (errors.Count != 0)
            {
                WriteJson(manifestPath, new { producer = Producer, status = "failed", generated_at_utc = DateTimeOffset.UtcNow, sources = sourceHashes, errors });
                throw new InvalidDataException("Stock-universe export has ambiguous mappings; review file written and main output was not replaced.");
            }
            WriteJson(outputPath, entries);
            var manifest = new
            {
                producer = Producer, status = "passed_with_review", generated_at_utc = DateTimeOffset.UtcNow,
                policy = "ordinary shares including SMEs, institutional trading platform (IT) equities, and separately identified DVR classes; one listing per ISIN, NSE preferred; no company-name deduplication; official NSE gaps block BSE fallback",
                sources = sourceHashes, kite_import_receipt_verified = priorImportVerified,
                counts = new { captured_kite_cash_listings = keys.Count, broker_cash_references = references.Count, selected = entries.Count,
                    nse = entries.Count(e => e.Exchange == "NSE"), bse = entries.Count(e => e.Exchange == "BSE"),
                    distinct_isins = entries.Where(e => e.Isin != null).Select(e => e.Isin).Distinct().Count(), code_only_exceptions = manualReview.Count,
                    removed_bse_duplicates = removedBse.Count, unmatched_kite_cash_listings = unmatchedKite.Count,
                    unmatched_equity_reference_listings = unmatchedReferences.Count, official_nse_mapping_gaps = officialGaps.Count,
                    blocked_bse_fallbacks = blockedBse.Count, official_broker_series_differences = seriesDifferences.Count },
                reference_classifications = classifications, output_path = outputPath, output_sha256 = Hash(outputPath),
                review_path = reviewPath, review_sha256 = Hash(reviewPath)
            };
            WriteJson(manifestPath, manifest);
            Console.WriteLine($"Stock JSON saved: {entries.Count:N0} securities ({entries.Count(e => e.Exchange == "NSE"):N0} NSE, {entries.Count(e => e.Exchange == "BSE"):N0} BSE), {manualReview.Count} explicit code-only exceptions.");
            return new StockUniverseExportResult(outputPath, manifestPath, reviewPath, entries.Count, entries.Count(e => e.Exchange == "NSE"), entries.Count(e => e.Exchange == "BSE"));
        }

        private static string Classify(Reference reference, HashSet<string> officialIsins)
        {
            if (reference.Exchange == "NSE" && reference.Type == "E1") return "excluded_partly_paid_series";
            if (reference.Exchange == "NSE" && !NseEquitySeries.Contains(reference.Type)) return "excluded_nonordinary_nse_series";
            if (reference.Isin.Length != 12 || !reference.Isin.All(char.IsAsciiLetterOrDigit)) return "excluded_missing_or_invalid_isin";
            if (reference.Isin.StartsWith("INF", StringComparison.Ordinal)) return "excluded_fund";
            if (reference.Isin.Substring(7, 2) == "20") return "excluded_rights";
            if (reference.Isin.Substring(7, 2) != "01") return "excluded_nonordinary_security_class";
            if (reference.Isin.StartsWith("INE", StringComparison.Ordinal)) return "ordinary_equity";
            if (reference.Isin.StartsWith("IN9", StringComparison.Ordinal) && officialIsins.Contains(reference.Isin)) return "ordinary_equity";
            return "excluded_nonordinary_isin_prefix";
        }
        private static bool BasicEquityIsin(string isin) => isin.Length == 12 && isin.All(char.IsAsciiLetterOrDigit) &&
            (isin.StartsWith("INE", StringComparison.Ordinal) || isin.StartsWith("IN9", StringComparison.Ordinal)) && isin.Substring(7, 2) == "01";
        private static int SeriesRank(string series) => series switch { "EQ" => 0, "BE" => 1, "BZ" => 2, "SM" => 3, "ST" => 4, "SZ" => 5, "IT" => 6, _ => 7 };
        private static string ListingKey(string exchange, long token) => exchange + ":" + token.ToString(CultureInfo.InvariantCulture);
        private static bool SymbolMatches(KiteKey key, Reference reference) => key.Symbol == reference.Symbol ||
            (key.Exchange == "NSE" && key.Symbol == reference.Symbol + "-" + reference.Type);
        private static object ReviewListing(Candidate c) => new { instrument_token = c.Key.InstrumentToken, exchange = c.Key.Exchange, exchange_token = c.Key.ExchangeToken, symbol = c.Key.Symbol, isin = c.Isin };
        private static StockUniverseEntry ToEntry(Candidate candidate, Dictionary<string, List<Official>> official)
        {
            string name = candidate.Reference.Name;
            if (candidate.Key.Exchange == "NSE" && official.TryGetValue(candidate.Isin, out var matches))
                name = (matches.FirstOrDefault(o => o.Symbol == candidate.Reference.Symbol) ?? matches[0]).Name;
            if (string.IsNullOrWhiteSpace(name)) name = candidate.Key.Name;
            return new(candidate.Key.InstrumentId, candidate.Key.InstrumentToken, candidate.Key.ExchangeToken, candidate.Key.Symbol,
                name, candidate.Key.Exchange, candidate.Isin, candidate.Key.LotSize, candidate.Key.TickSize);
        }
        private static List<KiteKey> ReadKeys(string path) => ReadCsv(path).Where(r => Field(r, "INSTRUMENTTYPE") == "EQ" &&
            new[] { "NSE", "BSE" }.Contains(Field(r, "EXCHANGE")) && Field(r, "SEGMENT") == Field(r, "EXCHANGE") && Field(r, "ISACTIVE") != "False").Select(r => new KiteKey(
                int.Parse(Field(r, "INSTRUMENTID"), CultureInfo.InvariantCulture), long.Parse(Field(r, "INSTRUMENTTOKEN"), CultureInfo.InvariantCulture),
                long.Parse(Field(r, "EXCHANGETOKEN"), CultureInfo.InvariantCulture), Field(r, "EXCHANGE"), Field(r, "TRADINGSYMBOL"),
                Field(r, "NAME"), int.Parse(Field(r, "LOTSIZE"), CultureInfo.InvariantCulture), decimal.Parse(Field(r, "TICKSIZE"), CultureInfo.InvariantCulture))).ToList();
        private static List<Official> ReadOfficial(string path) => ReadCsv(path).Select(r => new Official(Field(r, "SYMBOL"), Field(r, "NAMEOFCOMPANY"), Field(r, "SERIES"), Field(r, "ISINNUMBER"))).ToList();
        private static List<Dictionary<string, string>> ReadCsv(string path)
        {
            using var reader = File.OpenText(path);
            using var csv = new CsvReader(reader, CultureInfo.InvariantCulture);
            if (!csv.Read()) throw new InvalidDataException("A stock reference CSV is empty.");
            csv.ReadHeader();
            var headers = csv.HeaderRecord!.Select(h => new string(h.Where(char.IsLetterOrDigit).Select(char.ToUpperInvariant).ToArray())).ToArray();
            var result = new List<Dictionary<string, string>>();
            while (csv.Read())
            {
                var row = new Dictionary<string, string>(StringComparer.Ordinal);
                for (int i = 0; i < headers.Length; i++) if (!string.IsNullOrEmpty(headers[i])) row.Add(headers[i], csv.GetField(i)?.Trim() ?? "");
                result.Add(row);
            }
            return result;
        }
        private static string Field(Dictionary<string, string> row, string key) => row.TryGetValue(key, out var value) ? value : throw new InvalidDataException($"Required stock reference field {key} is missing.");
        private static List<Reference> ReadReferences(string path, string exchange)
        {
            using var json = JsonDocument.Parse(File.ReadAllText(path));
            var result = new List<Reference>();
            foreach (var row in json.RootElement.EnumerateArray())
                if (Text(row, "segment") == exchange + "_EQ") result.Add(new Reference(exchange, Number(row, "exchange_token"), Text(row, "trading_symbol"), Text(row, "name"), Text(row, "isin"), Text(row, "instrument_type")));
            return result;
        }
        private static void ReadOverrides(string path, List<IsinChange> changes, List<ManualEquity> additions)
        {
            using var json = JsonDocument.Parse(File.ReadAllText(path));
            if (json.RootElement.TryGetProperty("isinChanges", out var changeRows))
                foreach (var r in changeRows.EnumerateArray()) changes.Add(new IsinChange(Text(r, "exchange"), Number(r, "exchangeToken"), Text(r, "symbol"), Text(r, "oldIsin"), Text(r, "newIsin"), Text(r, "effectiveFrom"), Text(r, "sourceUrl")));
            if (json.RootElement.TryGetProperty("additionalEquities", out var rows))
                foreach (var r in rows.EnumerateArray()) additions.Add(new ManualEquity(Text(r, "exchange"), Number(r, "exchangeToken"), Text(r, "symbol"), Text(r, "name"),
                    r.TryGetProperty("isin", out var isin) && isin.ValueKind != JsonValueKind.Null ? isin.GetString() : null, Text(r, "sourceUrl"), Text(r, "reason"),
                    r.TryGetProperty("confirmedBseOnly", out var confirmed) && confirmed.ValueKind == JsonValueKind.True));
        }
        private static string Text(JsonElement row, string field) => row.TryGetProperty(field, out var value) && value.ValueKind != JsonValueKind.Null ? value.ToString().Trim() : "";
        private static long Number(JsonElement row, string field) => long.TryParse(Text(row, field), NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? number : throw new InvalidDataException($"Invalid reference numeric field {field}.");
        private static string Hash(string path) { using var stream = File.OpenRead(path); return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant(); }
        private static bool SamePath(string first, string second) => string.Equals(Path.GetFullPath(first), Path.GetFullPath(second), StringComparison.OrdinalIgnoreCase);
        private static bool VerifyKiteReceipt(string path, string hash)
        {
            string receipt = Path.Combine(Path.GetDirectoryName(path)!, "import-verification.json");
            if (!File.Exists(receipt)) return false;
            using var json = JsonDocument.Parse(File.ReadAllText(receipt));
            if (Text(json.RootElement, "Status") != "passed" || Text(json.RootElement, "InstrumentKeysSha256") != hash)
                throw new InvalidDataException("The captured Kite key CSV does not match its passing import verification receipt.");
            return true;
        }
        private static void EnsureOwnedOutput(string outputPath, string manifestPath, string reviewPath)
        {
            if (!File.Exists(outputPath) && !File.Exists(manifestPath) && !File.Exists(reviewPath)) return;
            if (!File.Exists(manifestPath)) throw new IOException("Existing stock output has no owned manifest and will not be overwritten.");
            using var json = JsonDocument.Parse(File.ReadAllText(manifestPath));
            if (Text(json.RootElement, "producer") != Producer ||
                (File.Exists(outputPath) && Text(json.RootElement, "output_sha256") != Hash(outputPath)) ||
                (File.Exists(reviewPath) && Text(json.RootElement, "review_sha256") != Hash(reviewPath)))
                throw new IOException("Existing stock output or review differs from its owned manifest and will not be overwritten.");
        }
        private static void WriteJson(string path, object value)
        {
            string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try { File.WriteAllText(temporary, JsonSerializer.Serialize(value, JsonOptions), new UTF8Encoding(false)); File.Move(temporary, path, true); }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
        }
        private sealed record KiteKey(int InstrumentId, long InstrumentToken, long ExchangeToken, string Exchange, string Symbol, string Name, int LotSize, decimal TickSize);
        private sealed record Reference(string Exchange, long ExchangeToken, string Symbol, string Name, string Isin, string Type);
        private sealed record Official(string Symbol, string Name, string Series, string Isin);
        private sealed record Candidate(KiteKey Key, Reference Reference, string Isin, string Classification);
        private sealed record IsinChange(string Exchange, long ExchangeToken, string Symbol, string OldIsin, string NewIsin, string EffectiveFrom, string SourceUrl);
        private sealed record ManualEquity(string Exchange, long ExchangeToken, string Symbol, string Name, string Isin, string SourceUrl, string Reason, bool ConfirmedBseOnly);
    }

    public sealed record StockUniverseExportResult(string OutputPath, string ManifestPath, string ReviewPath, int Count, int NseCount, int BseCount);
    public sealed record StockUniverseEntry(
        [property: JsonPropertyName("instrument_id")] int InstrumentId,
        [property: JsonPropertyName("instrument_token")] long InstrumentToken,
        [property: JsonPropertyName("exchange_token")] long ExchangeToken,
        [property: JsonPropertyName("symbol")] string Symbol,
        [property: JsonPropertyName("name")] string Name,
        [property: JsonPropertyName("exchange")] string Exchange,
        [property: JsonPropertyName("isin")] string Isin,
        [property: JsonPropertyName("lot_size")] int LotSize,
        [property: JsonPropertyName("tick_size")] decimal TickSize);
}
