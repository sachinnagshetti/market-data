using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CsvHelper;
using KiteConnectSample.Models;
using Microsoft.EntityFrameworkCore;

namespace KiteConnectSample.Helpers
{
    /// <summary>Imports one already captured master CSV. This class never calls Zerodha.</summary>
    public static class InstrumentMasterImport
    {
        private const string Producer = "DreamAlpha.MarketData.InstrumentMasterImport/v1";
        private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

        public static InstrumentMasterImportReport Run(string csvPath, bool completeSnapshot = false, Func<AppDbContext> contextFactory = null, bool retireMissingIdentities = false)
        {
            if (retireMissingIdentities && !completeSnapshot)
                throw new ArgumentException("Retiring missing identities requires --complete-snapshot.", nameof(retireMissingIdentities));
            if (string.IsNullOrWhiteSpace(csvPath)) throw new ArgumentException("An instrument master CSV path is required.", nameof(csvPath));
            csvPath = Path.GetFullPath(csvPath);
            if (!File.Exists(csvPath)) throw new FileNotFoundException("Instrument master CSV not found.", csvPath);
            string directory = Path.GetDirectoryName(csvPath)!;
            string keysPath = Path.Combine(directory, "instrument-keys.csv");
            string reportPath = Path.Combine(directory, "import-verification.json");
            if (SamePath(csvPath, keysPath) || SamePath(csvPath, reportPath))
                throw new ArgumentException("The source CSV must be separate from generated import outputs.", nameof(csvPath));
            VerifyOutputOwnership(csvPath, keysPath, reportPath);
            contextFactory ??= () => new AppDbContext();

            string lockPath = Path.Combine(directory, ".instrument-import.lock");
            using var runLock = new FileStream(lockPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            var report = new InstrumentMasterImportReport
            {
                Producer = Producer, SourcePath = csvPath, InstrumentKeysPath = keysPath,
                CompleteSnapshot = completeSnapshot, RetireMissingIdentities = retireMissingIdentities, ProcessId = Environment.ProcessId, StartedAtUtc = DateTimeOffset.UtcNow,
                InstrumentKeysSha256 = File.Exists(keysPath) ? HashFile(keysPath) : null
            };
            var lockBytes = JsonSerializer.SerializeToUtf8Bytes(new { report.Producer, report.ProcessId, report.StartedAtUtc });
            runLock.Write(lockBytes);
            runLock.Flush(true);
            string phase = "validation";
            try
            {
                IReadOnlyList<KiteInstrument> source;
                // Hold one read handle while hashing/parsing so an ordinary writer cannot change the captured source.
                using (var stream = new FileStream(csvPath, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    report.SourceBytes = stream.Length;
                    report.SourceSha256 = Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
                    stream.Position = 0;
                    using var reader = new StreamReader(stream, new UTF8Encoding(false, true), detectEncodingFromByteOrderMarks: true, leaveOpen: true);
                    source = ZerodhaInstrumentsReader.ParseCsv(reader);
                }
                report.SourceRows = source.Count;
                report.DistinctSourceTokens = source.Select(i => i.InstrumentToken).Distinct().Count();
                report.DistinctSourceIdentities = source.Select(Key).Distinct(StringComparer.OrdinalIgnoreCase).Count();
                report.MinimumInstrumentToken = source.Min(i => i.InstrumentToken);
                report.MaximumInstrumentToken = source.Max(i => i.InstrumentToken);
                report.MinimumExchangeToken = source.Min(i => i.ExchangeToken);
                report.MaximumExchangeToken = source.Max(i => i.ExchangeToken);
                report.SourceGroups = Groups(source);
                Console.WriteLine($"Validated {source.Count:N0} instrument records from the saved CSV. Starting SQL metadata import; no price candles will be fetched.");

                phase = "database import";
                using (var context = contextFactory())
                {
                    report.DailyCandlesBefore = context.StocksHistoricalData.LongCount();
                    report.IntradayCandlesBefore = context.StocksIntradayData.LongCount();
                    var sync = ZerodhaInstrumentsReader.Synchronize(context, source, completeSnapshot, retireMissingIdentities);
                    report.Inserted = sync.Inserted;
                    report.Updated = sync.Updated;
                    report.Inactivated = sync.Inactivated;
                    report.RetiredMissingIdentities = sync.RetiredMissingIdentities;
                    report.DatabaseCommitSucceeded = true;
                }

                phase = "committed metadata verification";
                List<KiteInstrument> saved;
                using (var verification = contextFactory())
                {
                    saved = verification.KiteInstruments.AsNoTracking().ToList();
                    report.DailyCandlesAfter = verification.StocksHistoricalData.LongCount();
                    report.IntradayCandlesAfter = verification.StocksIntradayData.LongCount();
                }
                report.SqlRows = saved.Count;
                report.SqlActiveRows = saved.Count(i => i.IsActive);
                report.SqlInactiveRows = saved.Count - report.SqlActiveRows;
                report.DuplicateIdentityGroups = saved.GroupBy(Key, StringComparer.OrdinalIgnoreCase).Count(g => g.Count() > 1);
                report.DuplicateActiveTokenGroups = saved.Where(i => i.IsActive).GroupBy(i => i.InstrumentToken).Count(g => g.Count() > 1);
                report.SqlActiveGroups = Groups(saved.Where(i => i.IsActive));
                var expectedKeys = source.Select(Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
                var savedByKey = saved.GroupBy(Key, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);
                foreach (var expected in source)
                {
                    if (!savedByKey.TryGetValue(Key(expected), out var matches) || matches.Count != 1 || !MetadataEqual(expected, matches[0]) || !matches[0].IsActive)
                    {
                        report.MetadataMismatchCount++;
                        if (report.MetadataMismatchExamples.Count < 20) report.MetadataMismatchExamples.Add($"{expected.Exchange}:{expected.TradingSymbol}");
                    }
                    else report.VerifiedSourceRows++;
                }
                report.UnexpectedActiveRows = completeSnapshot ? saved.Count(i => i.IsActive && !expectedKeys.Contains(Key(i))) : 0;
                if (report.MetadataMismatchCount != 0) report.VerificationErrors.Add("One or more source identities do not exactly match committed SQL metadata and active state.");
                if (report.DuplicateIdentityGroups != 0 || report.DuplicateActiveTokenGroups != 0) report.VerificationErrors.Add("Duplicate SQL instrument identities or active provider tokens were found.");
                if (report.UnexpectedActiveRows != 0 || (completeSnapshot && report.SqlActiveRows != report.SourceRows)) report.VerificationErrors.Add("The complete snapshot active-row set differs from the captured source.");
                if (report.DailyCandlesBefore != report.DailyCandlesAfter || report.IntradayCandlesBefore != report.IntradayCandlesAfter) report.VerificationErrors.Add("Daily or intraday candle counts changed during the metadata-only import.");
                if (report.VerificationErrors.Count != 0) throw new InvalidDataException("Committed instrument verification failed.");

                phase = "verified key export";
                WriteKeys(keysPath, source.Select(i => savedByKey[Key(i)].Single()));
                report.InstrumentKeysSha256 = HashFile(keysPath);
                report.InstrumentKeysRefreshed = true;
                report.Status = "passed";
                report.CompletedAtUtc = DateTimeOffset.UtcNow;
                WriteReport(reportPath, report);
                Console.WriteLine($"Instrument metadata verified: {report.VerifiedSourceRows:N0} records, {report.SourceGroups.Select(g => g.Exchange).Distinct().Count()} exchanges; candle counts unchanged.");
                Console.WriteLine($"Instrument keys: {keysPath}");
                Console.WriteLine($"Verification: {reportPath}");
                return report;
            }
            catch (Exception ex)
            {
                report.Status = "failed";
                report.FailedPhase = phase;
                report.ErrorType = ex.GetType().Name;
                report.CompletedAtUtc = DateTimeOffset.UtcNow;
                // Do not serialize connection/session configuration or arbitrary exception contents.
                WriteReport(reportPath, report);
                throw new InvalidOperationException($"Instrument master import failed during {phase}. Raw source and committed database records are retained. Verification report: {reportPath}", ex);
            }
            finally
            {
                runLock.Dispose();
                File.Delete(lockPath); // Only the lock created successfully by this invocation is removed.
            }
        }

        public static bool MetadataEqual(KiteInstrument expected, KiteInstrument actual) =>
            expected.InstrumentToken == actual.InstrumentToken && expected.ExchangeToken == actual.ExchangeToken &&
            expected.Exchange == actual.Exchange && expected.TradingSymbol == actual.TradingSymbol && expected.Name == actual.Name &&
            expected.LastPrice == actual.LastPrice && expected.Expiry?.Date == actual.Expiry?.Date && expected.Strike == actual.Strike &&
            expected.TickSize == actual.TickSize && expected.LotSize == actual.LotSize && expected.InstrumentType == actual.InstrumentType &&
            expected.Segment == actual.Segment;

        private static string Key(KiteInstrument instrument) => $"{instrument.Exchange}\0{instrument.TradingSymbol}";
        private static bool SamePath(string left, string right) => string.Equals(Path.GetFullPath(left), Path.GetFullPath(right), StringComparison.OrdinalIgnoreCase);
        private static string HashFile(string path)
        {
            using var stream = File.OpenRead(path);
            return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
        }

        private static List<InstrumentMasterGroup> Groups(IEnumerable<KiteInstrument> instruments) => instruments
            .GroupBy(i => new { i.Exchange, i.Segment, i.InstrumentType })
            .OrderBy(g => g.Key.Exchange, StringComparer.Ordinal).ThenBy(g => g.Key.Segment, StringComparer.Ordinal).ThenBy(g => g.Key.InstrumentType, StringComparer.Ordinal)
            .Select(g => new InstrumentMasterGroup(g.Key.Exchange, g.Key.Segment, g.Key.InstrumentType, g.Count())).ToList();

        private static void VerifyOutputOwnership(string sourcePath, string keysPath, string reportPath)
        {
            if (!File.Exists(reportPath))
            {
                if (File.Exists(keysPath)) throw new IOException("An existing instrument-keys.csv has no owned import report; it will not be overwritten.");
                return;
            }
            InstrumentMasterImportReport prior;
            try
            {
                prior = JsonSerializer.Deserialize<InstrumentMasterImportReport>(File.ReadAllText(reportPath))!;
            }
            catch (JsonException)
            {
                throw new IOException("An existing import-verification.json is not an owned import report; it will not be overwritten.");
            }
            if (prior == null || prior.Producer != Producer || !SamePath(prior.SourcePath, sourcePath) || !SamePath(prior.InstrumentKeysPath, keysPath))
                throw new IOException("Existing import output filenames belong to a different source or producer; they will not be overwritten.");
            if (File.Exists(keysPath) && !string.Equals(HashFile(keysPath), prior.InstrumentKeysSha256, StringComparison.Ordinal))
                throw new IOException("Existing instrument-keys.csv differs from its owned report hash; it will not be overwritten.");
        }

        private static void WriteKeys(string path, IEnumerable<KiteInstrument> instruments)
        {
            string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var writer = new StreamWriter(temporary, append: false, new UTF8Encoding(false)))
                using (var csv = new CsvWriter(writer, CultureInfo.InvariantCulture))
                {
                    foreach (var header in new[] { "InstrumentId", "InstrumentToken", "ExchangeToken", "Exchange", "TradingSymbol", "Name", "Segment", "InstrumentType", "Expiry", "LotSize", "TickSize", "LastPrice", "Strike", "IsActive" }) csv.WriteField(header);
                    csv.NextRecord();
                    foreach (var instrument in instruments.OrderBy(i => i.Exchange, StringComparer.Ordinal).ThenBy(i => i.TradingSymbol, StringComparer.Ordinal))
                    {
                        csv.WriteField(instrument.Id); csv.WriteField(instrument.InstrumentToken); csv.WriteField(instrument.ExchangeToken);
                        csv.WriteField(instrument.Exchange); csv.WriteField(instrument.TradingSymbol); csv.WriteField(instrument.Name);
                        csv.WriteField(instrument.Segment); csv.WriteField(instrument.InstrumentType);
                        csv.WriteField(instrument.Expiry?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "");
                        csv.WriteField(instrument.LotSize); csv.WriteField(instrument.TickSize); csv.WriteField(instrument.LastPrice);
                        csv.WriteField(instrument.Strike); csv.WriteField(instrument.IsActive); csv.NextRecord();
                    }
                }
                File.Move(temporary, path, overwrite: true);
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
        }

        private static void WriteReport(string path, InstrumentMasterImportReport report)
        {
            string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(temporary, JsonSerializer.Serialize(report, JsonOptions), new UTF8Encoding(false));
                File.Move(temporary, path, overwrite: true);
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
        }
    }

    public sealed class InstrumentMasterImportReport
    {
        public string Producer { get; set; } = "";
        public string Status { get; set; } = "running";
        public string Scope => CompleteSnapshot ? "all-exchanges complete instrument master" : "supplied instrument subset";
        public string SourcePath { get; set; } = "";
        public long SourceBytes { get; set; }
        public string SourceSha256 { get; set; } = "";
        public string InstrumentKeysPath { get; set; } = "";
        public string InstrumentKeysSha256 { get; set; }
        public bool InstrumentKeysRefreshed { get; set; }
        public bool CompleteSnapshot { get; set; }
        public bool RetireMissingIdentities { get; set; }
        public int RetiredMissingIdentities { get; set; }
        public int ProcessId { get; set; }
        public DateTimeOffset StartedAtUtc { get; set; }
        public DateTimeOffset? CompletedAtUtc { get; set; }
        public bool DatabaseCommitSucceeded { get; set; }
        public string FailedPhase { get; set; }
        public string ErrorType { get; set; }
        public int SourceRows { get; set; }
        public int DistinctSourceTokens { get; set; }
        public int DistinctSourceIdentities { get; set; }
        public long MinimumInstrumentToken { get; set; }
        public long MaximumInstrumentToken { get; set; }
        public int MinimumExchangeToken { get; set; }
        public int MaximumExchangeToken { get; set; }
        public int Inserted { get; set; }
        public int Updated { get; set; }
        public int Inactivated { get; set; }
        public int SqlRows { get; set; }
        public int SqlActiveRows { get; set; }
        public int SqlInactiveRows { get; set; }
        public int VerifiedSourceRows { get; set; }
        public int MetadataMismatchCount { get; set; }
        public int UnexpectedActiveRows { get; set; }
        public int DuplicateIdentityGroups { get; set; }
        public int DuplicateActiveTokenGroups { get; set; }
        public long? DailyCandlesBefore { get; set; }
        public long? DailyCandlesAfter { get; set; }
        public long? IntradayCandlesBefore { get; set; }
        public long? IntradayCandlesAfter { get; set; }
        public List<string> MetadataMismatchExamples { get; set; } = new();
        public List<string> VerificationErrors { get; set; } = new();
        public List<InstrumentMasterGroup> SourceGroups { get; set; } = new();
        public List<InstrumentMasterGroup> SqlActiveGroups { get; set; } = new();
    }

    public sealed record InstrumentMasterGroup(string Exchange, string Segment, string InstrumentType, int Count);
}
