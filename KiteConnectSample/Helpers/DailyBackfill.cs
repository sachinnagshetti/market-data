using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using KiteConnect;
using KiteConnectSample.Helpers.Reader.ZerodhaReader;
using KiteConnectSample.Helpers.Writer;
using KiteConnectSample.Models;
using Microsoft.EntityFrameworkCore;

namespace KiteConnectSample.Helpers;

public sealed record DailyBackfillOptions(string UniversePath, DateOnly From, DateOnly To,
    string BatchDirectory, bool RetryFailed = false, int? MaxStocks = null);

/// <summary>Injection points used by offline tests. Production defaults never prompt for authentication.</summary>
public sealed class DailyBackfillDependencies
{
    public Func<IReadOnlyCollection<int>, IReadOnlyList<KiteInstrument>> LoadInstruments { get; init; }
    public Func<bool> HasAuthentication { get; init; }
    public Func<HistoricalFetchRequest, IReadOnlyList<Historical>> Fetch { get; init; }
    public Action<IReadOnlyCollection<StocksHistoricalData>> Upsert { get; init; }
    public Func<int, DateTime, DateTime, IReadOnlyList<StocksHistoricalData>> ReadDaily { get; init; }
    public Func<DateTimeOffset> UtcNow { get; init; } = () => DateTimeOffset.UtcNow;
    public Action<TimeSpan> Delay { get; init; } = duration => Thread.Sleep(duration);
    public Action<string> BeforeCheckpoint { get; init; } = _ => { };
    public string AcquisitionLockPath { get; init; }
}

public sealed class DailyBackfillReport
{
    public string Status { get; set; } = "ready";
    public int ExitCode { get; set; }
    public int Total { get; set; }
    public int Completed { get; set; }
    public int Empty { get; set; }
    public int ShortHistory { get; set; }
    public int EndsBeforeRequestedTo { get; set; }
    public string CoverageNote { get; set; } = "Parsed source candles and SQL values verified; calendar-session completeness is not certified. Boundary dates can differ because of holidays, listing age or source coverage.";
    public int Held { get; set; }
    public int Failed { get; set; }
    public int Pending { get; set; }
    public long VerifiedCandles { get; set; }
    public string BatchDirectory { get; set; } = "";
}

public sealed class DailyBackfillItem
{
    public int InstrumentId { get; set; }
    public string Status { get; set; } = "pending";
    public int Attempts { get; set; }
    public int Candles { get; set; }
    public string FirstDate { get; set; }
    public string LastDate { get; set; }
    public bool EndsBeforeRequestedTo { get; set; }
    public string Error { get; set; }
    public string ReceiptPath { get; set; }
    public string ReceiptSha256 { get; set; }
    public string CandleSha256 { get; set; }
    public DateTimeOffset? VerifiedAtUtc { get; set; }
    public List<DailyBackfillEvent> History { get; set; } = new();
}

public sealed record DailyBackfillEvent(DateTimeOffset AtUtc, string Status, int Attempts, string Error);
public sealed record DailyBackfillMember(StockUniverseEntry Instrument, bool InitiallyEligible, string IdentityReview,
    bool SourceEligible = true, string SourceReviewReason = null);
public sealed class DailyBackfillManifest
{
    public string Producer { get; set; } = "DreamAlpha.MarketData.DailyBackfill/v1";
    public string UniverseSha256 { get; set; }
    public string UniversePath { get; set; }
    public string UniverseReceiptSha256 { get; set; }
    public string From { get; set; }
    public string To { get; set; }
    public string Interval { get; set; } = "day";
    public DateTimeOffset CreatedAtUtc { get; set; }
    public List<DailyBackfillMember> Members { get; set; } = new();
}
public sealed class DailyBackfillState
{
    public string ManifestSha256 { get; set; }
    public DateTimeOffset UpdatedAtUtc { get; set; }
    public string Status { get; set; } = "ready";
    public List<DailyBackfillItem> Items { get; set; } = new();
}

public static class DailyBackfill
{
    public static DailyBackfillReport Run(string universePath, string fromDate, string toDate, string batchDirectory,
        bool retryFailed = false, int? maxStocks = null, CancellationToken cancellationToken = default) =>
        new DailyBackfillRunner(LiveDependencies()).Run(new DailyBackfillOptions(universePath,
            DateOnly.ParseExact(fromDate, "yyyy-MM-dd", CultureInfo.InvariantCulture),
            DateOnly.ParseExact(toDate, "yyyy-MM-dd", CultureInfo.InvariantCulture),
            batchDirectory, retryFailed, maxStocks), cancellationToken);

    private static DailyBackfillDependencies LiveDependencies()
    {
        Kite kite = null;
        return new DailyBackfillDependencies
        {
            AcquisitionLockPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DreamAlpha", "MarketData", ".daily-backfill-acquisition.lock"),
            LoadInstruments = ids => SqlOperationRetry.Execute("load instrument mappings", () =>
            {
                using var db = DailyBackfillDatabase.CreateContext();
                return db.KiteInstruments.AsNoTracking().Where(i => ids.Contains(i.Id)).ToList();
            }),
            HasAuthentication = () =>
            {
                try { return !string.IsNullOrWhiteSpace(AppConfig.APIKey) && !string.IsNullOrWhiteSpace(AppConfig.AccessToken); }
                catch (InvalidOperationException) { return false; }
            },
            Fetch = request =>
            {
                if (kite == null)
                {
                    kite = new KiteService().Kite;
                    kite.SetAccessToken(AppConfig.AccessToken);
                }
                return kite.GetHistoricalData(request.Instrument.InstrumentToken.ToString(CultureInfo.InvariantCulture),
                    request.FromInclusive.DateTime, request.ToInclusive.DateTime, "day", false, false);
            },
            Upsert = rows => SqlOperationRetry.Execute("upsert daily window", () => HistoricalDataWriter.UpsertDaily(rows, DailyBackfillDatabase.CreateContext)),
            ReadDaily = (id, from, to) => SqlOperationRetry.Execute("read daily window", () =>
            {
                using var db = DailyBackfillDatabase.CreateContext();
                return db.StocksHistoricalData.AsNoTracking()
                    .Where(c => c.InstrumentId == id && c.TimeStamp >= from && c.TimeStamp <= to)
                    .OrderBy(c => c.TimeStamp)
                    .Select(c => new StocksHistoricalData
                    {
                        InstrumentId = c.InstrumentId, Interval = "day", TimeStamp = c.TimeStamp,
                        Open = c.Open, High = c.High, Low = c.Low, Close = c.Close, Volume = c.Volume, OI = c.OI
                    }).ToList();
            })
        };
    }
}

/// <summary>Frozen, resumable daily collection. Parsed-candle receipts are not raw HTTP responses.</summary>
public sealed class DailyBackfillRunner
{
    private const string Producer = "DreamAlpha.MarketData.DailyBackfill/v1";
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    private readonly DailyBackfillDependencies dependencies;
    public DailyBackfillRunner(DailyBackfillDependencies dependencies) =>
        this.dependencies = dependencies ?? throw new ArgumentNullException(nameof(dependencies));

    public DailyBackfillReport Run(DailyBackfillOptions options, CancellationToken cancellationToken = default)
    {
        if (options.From > options.To) throw new ArgumentException("From must be at or before To.");
        if (options.MaxStocks.HasValue && options.MaxStocks.Value <= 0) throw new ArgumentException("MaxStocks must be positive when supplied.");
        if (options.To.DayNumber - options.From.DayNumber >= 2000)
            throw new ArgumentException("This batch wrapper supports at most 2,000 inclusive daily dates.");
        var universeBytes = File.ReadAllBytes(options.UniversePath);
        string universeHash = Hash(universeBytes);
        string universeReceiptHash = VerifyUniverseReceipt(options.UniversePath, universeHash);
        using var companyJson = JsonDocument.Parse(universeBytes);
        if (companyJson.RootElement.ValueKind != JsonValueKind.Array) throw new InvalidDataException("The company universe must be a JSON array.");
        var sourceHolds = new Dictionary<int, string>();
        foreach (var entry in companyJson.RootElement.EnumerateArray())
        {
            if (!entry.TryGetProperty("backfill_eligible", out var eligible) || eligible.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                throw new InvalidDataException("Every company requires an explicit boolean backfill_eligible decision.");
            if (!eligible.GetBoolean())
            {
                string reason = entry.TryGetProperty("backfill_review_reason", out var sourceReview) && sourceReview.ValueKind == JsonValueKind.String ? sourceReview.GetString() : null;
                if (string.IsNullOrWhiteSpace(reason)) throw new InvalidDataException("An ineligible company requires its backfill review reason.");
                sourceHolds.Add(entry.GetProperty("instrument_id").GetInt32(), reason);
            }
        }
        var stocks = JsonSerializer.Deserialize<List<StockUniverseEntry>>(universeBytes)
            ?? throw new InvalidDataException("The universe must be a JSON array.");
        ValidateUniverse(stocks);
        string directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(options.BatchDirectory));
        string sourcePath = Path.GetFullPath(options.UniversePath);
        Directory.CreateDirectory(directory);
        if (sourcePath.StartsWith(directory + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Keep the immutable universe outside the batch directory.");
        string lockPath = Path.Combine(directory, ".daily-backfill.lock");
        if (!string.IsNullOrEmpty(dependencies.AcquisitionLockPath))
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(dependencies.AcquisitionLockPath))!);
        using var acquisitionLease = string.IsNullOrEmpty(dependencies.AcquisitionLockPath) ? null :
            new FileStream(dependencies.AcquisitionLockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        // An exclusive OS handle provides the lock; a leftover file after a crash is safe to reopen.
        using var lease = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        lease.SetLength(0);
        var owner = Encoding.UTF8.GetBytes($"{Producer}\nPID={Environment.ProcessId}\nStarted={dependencies.UtcNow():O}\n");
        lease.Write(owner); lease.Flush(true);

        string manifestPath = Path.Combine(directory, "manifest.json"), statePath = Path.Combine(directory, "status.json");
        var actual = dependencies.LoadInstruments(stocks.Select(s => s.InstrumentId).ToArray());
        if (actual.GroupBy(i => i.Id).Any(g => g.Count() > 1) || actual.Where(i => i.IsActive).GroupBy(i => i.InstrumentToken).Any(g => g.Count() > 1))
            throw new InvalidDataException("The SQL instrument mapping contains duplicate identities or active tokens.");
        var byId = actual.ToDictionary(i => i.Id);
        string EligibilityError(StockUniverseEntry stock, IReadOnlyDictionary<int, KiteInstrument> mappings) =>
            sourceHolds.TryGetValue(stock.InstrumentId, out var hold) ? "Source eligibility hold: " + hold : IdentityError(stock, mappings);
        DailyBackfillManifest manifest;
        if (File.Exists(manifestPath))
        {
            manifest = Read<DailyBackfillManifest>(manifestPath);
            if (manifest.Producer != Producer || manifest.UniverseSha256 != universeHash || manifest.UniverseReceiptSha256 != universeReceiptHash || manifest.From != options.From.ToString("yyyy-MM-dd") ||
                manifest.To != options.To.ToString("yyyy-MM-dd") || manifest.Interval != "day" ||
                !manifest.Members.Select(m => m.Instrument).SequenceEqual(stocks))
                throw new InvalidDataException("Resume requires the same universe hash, ordered mappings, interval and frozen dates.");
        }
        else
        {
            if (File.Exists(statePath)) throw new InvalidDataException("A status file without its manifest cannot be resumed.");
            manifest = new DailyBackfillManifest
            {
                UniversePath = sourcePath, UniverseSha256 = universeHash, UniverseReceiptSha256 = universeReceiptHash,
                From = options.From.ToString("yyyy-MM-dd"), To = options.To.ToString("yyyy-MM-dd"), CreatedAtUtc = dependencies.UtcNow(),
                Members = stocks.Select(s => new DailyBackfillMember(s, EligibilityError(s, byId) == null, EligibilityError(s, byId),
                    !sourceHolds.ContainsKey(s.InstrumentId), sourceHolds.GetValueOrDefault(s.InstrumentId))).ToList()
            };
            AtomicJson(manifestPath, manifest);
        }
        string manifestHash = Hash(File.ReadAllBytes(manifestPath));
        var state = File.Exists(statePath) ? Read<DailyBackfillState>(statePath) : new DailyBackfillState
        {
            ManifestSha256 = manifestHash,
            Items = manifest.Members.Select(m => new DailyBackfillItem
            {
                InstrumentId = m.Instrument.InstrumentId, Status = m.InitiallyEligible ? "pending" : "identity_review", Error = m.IdentityReview
            }).ToList()
        };
        if (state.ManifestSha256 != manifestHash || !state.Items.Select(i => i.InstrumentId).SequenceEqual(stocks.Select(s => s.InstrumentId)))
            throw new InvalidDataException("Checkpoint does not match the frozen manifest.");
        if (state.Items.Any(i => i.Attempts < 0 || i.Candles < 0 || !KnownStatus(i.Status)))
            throw new InvalidDataException("Checkpoint contains an invalid status or counter.");
        var items = state.Items.ToDictionary(i => i.InstrumentId);
        var from = options.From.ToDateTime(TimeOnly.MinValue);
        var to = options.To.ToDateTime(TimeOnly.MinValue);
        var receipts = new Dictionary<int, (string Path, string ReceiptHash, string CandleHash, List<StocksHistoricalData> Rows)>();
        void Save(string status)
        {
            state.Status = status; state.UpdatedAtUtc = dependencies.UtcNow(); AtomicJson(statePath, state);
        }
        void Event(DailyBackfillItem item) => item.History.Add(new(dependencies.UtcNow(), item.Status, item.Attempts, item.Error));
        bool Verify(DailyBackfillItem item)
        {
            try
            {
                if (string.IsNullOrEmpty(item.ReceiptPath) || !File.Exists(item.ReceiptPath) || Hash(File.ReadAllBytes(item.ReceiptPath)) != item.ReceiptSha256)
                    throw new InvalidDataException("The saved parsed-candle receipt is missing or changed.");
                var stored = dependencies.ReadDaily(item.InstrumentId, from, to);
                if (stored.Count != item.Candles || CandleHash(stored) != item.CandleSha256)
                    throw new InvalidDataException("SQL readback differs from the parsed source-candle projection.");
                return true;
            }
            catch (System.Data.Common.DbException) { throw; }
            catch (Exception ex)
            {
                item.Status = "verification_failed"; item.Error = ex.Message; item.VerifiedAtUtc = null; Event(item); return false;
            }
        }
        int preflightTotal = manifest.Members.Count(m => IsCompleted(items[m.Instrument.InstrumentId].Status) && EligibilityError(m.Instrument, byId) == null);
        int preflightChecked = 0, preflightVerified = 0;
        Console.WriteLine($"Preflight readback: checking {preflightTotal} completed stocks against SQL and parsed-candle receipts.");
        foreach (var member in manifest.Members)
        {
            var item = items[member.Instrument.InstrumentId];
            string identityError = EligibilityError(member.Instrument, byId);
            if (identityError != null)
            {
                if (item.Status != "identity_review" || item.Error != identityError)
                { item.Status = "identity_review"; item.Error = identityError; Event(item); }
            }
            else if (IsCompleted(item.Status))
            {
                if (Verify(item)) preflightVerified++;
                preflightChecked++;
                if (preflightChecked % 100 == 0 || preflightChecked == preflightTotal)
                    Console.WriteLine($"Preflight readback: checked {preflightChecked}/{preflightTotal}; matched {preflightVerified}; mismatched {preflightChecked - preflightVerified}.");
            }
        }
        Save("ready");

        var collector = new HistoricalCandleCollector(dependencies.Fetch, (request, candles) =>
        {
            var rows = MapCandles(request, candles);
            string receiptDirectory = Path.Combine(directory, "receipts", request.Instrument.Id.ToString(CultureInfo.InvariantCulture));
            Directory.CreateDirectory(receiptDirectory);
            string receiptPath = Path.Combine(receiptDirectory, Guid.NewGuid().ToString("N") + ".parsed-candles.json");
            AtomicJson(receiptPath, new
            {
                Producer, ManifestSha256 = manifestHash, Description = "Source-parsed candles; not a raw HTTP response", CapturedAtUtc = dependencies.UtcNow(),
                Request = request, Candles = candles.Select(c => new { c.TimeStampOffset, c.Open, c.High, c.Low, c.Close, c.Volume, c.OpenInterest }).ToArray()
            });
            receipts[request.Instrument.Id] = (receiptPath, Hash(File.ReadAllBytes(receiptPath)), CandleHash(rows), rows);
            dependencies.Upsert(rows);
        }, dependencies.UtcNow, dependencies.Delay, onWindowResult: result =>
        {
            var item = items[result.Request.Instrument.Id];
            item.Attempts += result.Attempts;
            item.Error = result.Error;
            if (result.Status == "completed")
            {
                var receipt = receipts[item.InstrumentId];
                item.ReceiptPath = receipt.Path; item.ReceiptSha256 = receipt.ReceiptHash; item.CandleSha256 = receipt.CandleHash;
                item.Candles = receipt.Rows.Count;
                item.FirstDate = receipt.Rows.Count == 0 ? null : receipt.Rows.Min(r => r.TimeStamp).ToString("yyyy-MM-dd");
                item.LastDate = receipt.Rows.Count == 0 ? null : receipt.Rows.Max(r => r.TimeStamp).ToString("yyyy-MM-dd");
                item.EndsBeforeRequestedTo = receipt.Rows.Count > 0 && receipt.Rows.Max(r => r.TimeStamp) < to;
                item.Status = receipt.Rows.Count == 0 ? "completed_empty" : receipt.Rows.Min(r => r.TimeStamp) > from ? "completed_short_history" : "completed";
                if (Verify(item)) item.VerifiedAtUtc = dependencies.UtcNow();
                dependencies.BeforeCheckpoint("after_sql_readback");
            }
            else item.Status = result.Status == "authentication_failed" ? "awaiting_login" : result.Status;
            Event(item); Save("running");
            Console.WriteLine($"{result.Request.Instrument.Exchange}:{result.Request.Instrument.TradingSymbol} {item.Status}: {item.Candles} candles; {item.Error}");
        });

        int processed = 0;
        IEnumerable<DailyBackfillMember> scheduled = manifest.Members;
        if (options.MaxStocks.HasValue)
        {
            // A bounded pilot samples supported listing categories while the immutable
            // manifest and the subsequent unlimited resume retain their original order.
            var ready = manifest.Members.Where(m => !IsCompleted(items[m.Instrument.InstrumentId].Status)
                && Retryable(items[m.Instrument.InstrumentId].Status, options.RetryFailed)
                && EligibilityError(m.Instrument, byId) == null).ToList();
            bool Sme(StockUniverseEntry stock) => stock.Exchange == "NSE" && (stock.LotSize > 1 ||
                new[] { "-SM", "-ST", "-SZ" }.Any(suffix => stock.Symbol.EndsWith(suffix, StringComparison.Ordinal)));
            var representatives = new[]
            {
                ready.FirstOrDefault(m => m.Instrument.Exchange == "NSE" && !Sme(m.Instrument)),
                ready.FirstOrDefault(m => Sme(m.Instrument)),
                ready.FirstOrDefault(m => m.Instrument.Exchange == "BSE")
            }.Where(m => m != null);
            scheduled = representatives.Concat(manifest.Members).DistinctBy(m => m.Instrument.InstrumentId).ToList();
        }
        foreach (var member in scheduled)
        {
            var item = items[member.Instrument.InstrumentId];
            if (IsCompleted(item.Status)) continue;
            if (item.Status == "identity_review" && EligibilityError(member.Instrument, byId) != null) continue;
            if (!Retryable(item.Status, options.RetryFailed)) continue;
            if (cancellationToken.IsCancellationRequested || File.Exists(Path.Combine(directory, "STOP_REQUESTED.json")))
            { Save("paused_by_user"); return Report(state, directory, 130); }
            if (options.MaxStocks.HasValue && processed >= options.MaxStocks.Value) { Save("paused_after_limit"); return Report(state, directory, 0); }
            if (!dependencies.HasAuthentication()) { Save("awaiting_login"); return Report(state, directory, 2); }
            var refreshed = dependencies.LoadInstruments(new[] { item.InstrumentId }).ToDictionary(i => i.Id);
            string changed = EligibilityError(member.Instrument, refreshed);
            if (changed != null) { item.Status = "identity_review"; item.Error = changed; Event(item); Save("running"); continue; }
            item.Status = "in_progress"; item.Error = null; Event(item); Save("running");
            processed++;
            var stock = member.Instrument;
            var result = collector.Collect(new[] { new HistoricalInstrument(stock.InstrumentId, stock.InstrumentToken, stock.Exchange, stock.Symbol) }, "day",
                new DateTimeOffset(from, HistoricalCandleCollector.ExchangeOffset),
                new DateTimeOffset(to, HistoricalCandleCollector.ExchangeOffset).AddDays(1).AddSeconds(-1), cancellationToken);
            if (result.Aborted)
            {
                string status = result.Windows.LastOrDefault()?.Status ?? "cancelled";
                if (status == "authentication_failed") { Save("awaiting_login"); return Report(state, directory, 2); }
                if (status == "cancelled") { Save("paused_by_user"); return Report(state, directory, 130); }
                item.Status = "checkpoint_failed"; item.Error = result.Windows.LastOrDefault()?.Error; Event(item);
                Save("checkpoint_failed"); return Report(state, directory, 1);
            }
        }
        bool failed = state.Items.Any(i => IsFailed(i.Status));
        bool review = state.Items.Any(i => i.Status is "identity_review" or "completed_empty" or "completed_short_history" || i.EndsBeforeRequestedTo);
        Save(failed ? "completed_with_errors" : review ? "completed_with_review" : "completed");
        return Report(state, directory, failed ? 1 : 0);
    }

    private static bool IsCompleted(string status) => status is "completed" or "completed_empty" or "completed_short_history";
    private static bool IsFailed(string status) => status is "fetch_failed" or "persistence_failed" or "verification_failed";
    private static bool KnownStatus(string status) => IsCompleted(status) || IsFailed(status) || status is
        "pending" or "in_progress" or "checkpoint_failed" or "cancelled" or "awaiting_login" or "identity_review";
    private static bool Retryable(string status, bool retryFailed) => status is "pending" or "in_progress" or "checkpoint_failed" or "cancelled" or "awaiting_login"
        || retryFailed && (IsFailed(status) || status == "identity_review");
    private static DailyBackfillReport Report(DailyBackfillState state, string directory, int exitCode) => new()
    {
        Status = state.Status, ExitCode = exitCode, BatchDirectory = directory, Total = state.Items.Count,
        Completed = state.Items.Count(i => IsCompleted(i.Status)), Empty = state.Items.Count(i => i.Status == "completed_empty"),
        ShortHistory = state.Items.Count(i => i.Status == "completed_short_history"), Held = state.Items.Count(i => i.Status == "identity_review"),
        EndsBeforeRequestedTo = state.Items.Count(i => IsCompleted(i.Status) && i.EndsBeforeRequestedTo),
        Failed = state.Items.Count(i => IsFailed(i.Status) || i.Status == "checkpoint_failed"),
        Pending = state.Items.Count(i => !IsCompleted(i.Status) && !IsFailed(i.Status) && i.Status is not ("identity_review" or "checkpoint_failed")),
        VerifiedCandles = state.Items.Where(i => IsCompleted(i.Status)).Sum(i => (long)i.Candles)
    };
    private static string IdentityError(StockUniverseEntry expected, IReadOnlyDictionary<int, KiteInstrument> actual)
    {
        if (!actual.TryGetValue(expected.InstrumentId, out var item)) return "The frozen instrument ID is absent from SQL.";
        if (!item.IsActive || item.InstrumentType != "EQ" || item.Segment != expected.Exchange || item.InstrumentToken != expected.InstrumentToken || item.ExchangeToken != expected.ExchangeToken ||
            !string.Equals(item.Exchange, expected.Exchange, StringComparison.Ordinal) || !string.Equals(item.TradingSymbol, expected.Symbol, StringComparison.Ordinal))
            return "The active SQL ID/token/exchange/security-code/symbol mapping differs from the frozen universe; held without a request.";
        return null;
    }
    private static void ValidateUniverse(List<StockUniverseEntry> stocks)
    {
        if (stocks.Count == 0 || stocks.Any(s => s == null || s.InstrumentId <= 0 || s.InstrumentToken <= 0 || s.ExchangeToken <= 0 ||
            s.Exchange is not ("NSE" or "BSE") || string.IsNullOrWhiteSpace(s.Symbol))) throw new InvalidDataException("Every universe row requires a valid NSE/BSE stock mapping.");
        if (stocks.Select(s => s.InstrumentId).Distinct().Count() != stocks.Count || stocks.Select(s => s.InstrumentToken).Distinct().Count() != stocks.Count ||
            stocks.Select(s => s.Exchange + ":" + s.Symbol).Distinct(StringComparer.OrdinalIgnoreCase).Count() != stocks.Count ||
            stocks.Where(s => !string.IsNullOrWhiteSpace(s.Isin)).GroupBy(s => s.Isin, StringComparer.OrdinalIgnoreCase).Any(g => g.Count() > 1))
            throw new InvalidDataException("The stock universe contains duplicate IDs, tokens, listing identities or nonblank ISINs.");
    }
    private static List<StocksHistoricalData> MapCandles(HistoricalFetchRequest request, IReadOnlyList<Historical> candles)
    {
        var rows = candles.Select(c => new StocksHistoricalData
        {
            InstrumentId = request.Instrument.Id, Interval = "day", TimeStamp = c.TimeStampOffset.ToOffset(HistoricalCandleCollector.ExchangeOffset).Date,
            Open = c.Open, High = c.High, Low = c.Low, Close = c.Close, Volume = c.Volume, OI = c.OpenInterest
        }).ToList();
        if (candles.Any(c => c.TimeStampOffset.ToOffset(HistoricalCandleCollector.ExchangeOffset).TimeOfDay != TimeSpan.Zero) ||
            rows.Select(r => r.TimeStamp).Distinct().Count() != rows.Count)
            throw new InvalidDataException("Daily provider candles must have unique IST trading dates at midnight.");
        foreach (var row in rows)
            if (new[] { row.Open, row.High, row.Low, row.Close }.Any(p => p < 0 || p > 9999999999999.999999m || decimal.Round(p, 6) != p) ||
                row.Low > row.High || row.Open < row.Low || row.Open > row.High || row.Close < row.Low || row.Close > row.High)
                throw new InvalidDataException("Daily OHLC values are inconsistent or cannot be stored without rounding.");
        return rows.OrderBy(r => r.TimeStamp).ToList();
    }
    private static string CandleHash(IEnumerable<StocksHistoricalData> rows) => Hash(Encoding.UTF8.GetBytes(string.Join("\n", rows.OrderBy(r => r.TimeStamp).Select(r =>
        string.Join("|", r.TimeStamp.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), r.Open.ToString("G29", CultureInfo.InvariantCulture),
            r.High.ToString("G29", CultureInfo.InvariantCulture), r.Low.ToString("G29", CultureInfo.InvariantCulture), r.Close.ToString("G29", CultureInfo.InvariantCulture),
            r.Volume.ToString(CultureInfo.InvariantCulture), r.OI?.ToString(CultureInfo.InvariantCulture) ?? "null")))));
    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    private static string VerifyUniverseReceipt(string path, string expectedHash)
    {
        byte[] receiptBytes = File.ReadAllBytes(path + ".manifest.json");
        using var receipt = JsonDocument.Parse(receiptBytes);
        var root = receipt.RootElement;
        string producer = root.GetProperty("producer").GetString();
        if ((producer != "DreamAlpha.MarketData.CompanyUniverseExporter/v1" &&
             producer != "DreamAlpha.MarketData.CompanyIdentitySupplementExporter/v1") ||
            root.GetProperty("output_sha256").GetString() != expectedHash)
            throw new InvalidDataException("Company universe does not match its approved producer/hash receipt.");
        string reviewPath = path + ".review.json";
        if (!File.Exists(reviewPath) || !root.TryGetProperty("review_sha256", out var reviewHash) ||
            reviewHash.GetString() != Hash(File.ReadAllBytes(reviewPath)))
            throw new InvalidDataException("Company universe review artifact does not match its receipt.");
        return Hash(receiptBytes);
    }
    private static T Read<T>(string path) => JsonSerializer.Deserialize<T>(File.ReadAllBytes(path)) ?? throw new InvalidDataException("Invalid checkpoint JSON: " + path);
    private static void AtomicJson<T>(string path, T value)
    {
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            { stream.Write(JsonSerializer.SerializeToUtf8Bytes(value, Json)); stream.Flush(true); }
            // Windows readers that omit FileShare.Delete temporarily prevent an
            // atomic replacement. Keep the completed temporary file and retry a
            // bounded interval; persistent access/IO failures still reach the caller.
            for (int attempt = 0; ; attempt++)
            {
                try { File.Move(temporary, path, true); break; }
                catch (Exception ex) when ((ex is IOException || ex is UnauthorizedAccessException) && attempt < 20)
                { Thread.Sleep(50); }
            }
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}
