using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using KiteConnect;
using Microsoft.Data.SqlClient;

namespace KiteConnectSample.Helpers.Reader.ZerodhaReader
{
    public sealed record HistoricalInterval(string Code, bool HistoricalAvailable, int MaxDaysPerRequest);

    public static class HistoricalIntervals
    {
        public static readonly IReadOnlyDictionary<string, HistoricalInterval> All =
            new Dictionary<string, HistoricalInterval>(StringComparer.Ordinal)
            {
                ["1second"] = new("1second", false, 0),
                ["minute"] = new("minute", true, 60),
                ["3minute"] = new("3minute", true, 100),
                ["5minute"] = new("5minute", true, 100),
                ["10minute"] = new("10minute", true, 100),
                ["15minute"] = new("15minute", true, 200),
                ["30minute"] = new("30minute", true, 200),
                ["60minute"] = new("60minute", true, 400),
                ["day"] = new("day", true, 2000)
            };

        public static HistoricalInterval Get(string code)
        {
            if (code == null || !All.TryGetValue(code, out var interval))
                throw new ArgumentException("Choose a supported interval: " + string.Join(", ", All.Keys), nameof(code));
            return interval;
        }
    }

    public sealed record HistoricalInstrument(int Id, long InstrumentToken, string Exchange, string TradingSymbol);
    public sealed record HistoricalFetchRequest(HistoricalInstrument Instrument, string Interval, DateTimeOffset FromInclusive, DateTimeOffset ToInclusive);
    public sealed record HistoricalWindowResult(HistoricalFetchRequest Request, string Status, int Attempts, int Candles, string Error)
    {
        /// <summary>The persistence callback returned successfully, even if recording its result later failed.</summary>
        public bool DataPersisted { get; init; }
    }

    public sealed class HistoricalCollectionReport
    {
        public List<HistoricalWindowResult> Windows { get; } = new();
        public bool Aborted { get; internal set; }
        public bool Cancelled { get; internal set; }
        public bool Succeeded => !Aborted && Windows.All(w => w.Status == "completed");
    }

    /// <summary>
    /// A sequential, replay-safe collection engine. Dependencies are injected so its
    /// range planning, retries and persistence can be tested without authentication.
    /// The caller's writer must enforce one candle per instrument/interval/instant.
    /// </summary>
    public sealed class HistoricalCandleCollector
    {
        public static readonly TimeSpan ExchangeOffset = TimeSpan.FromMinutes(330);
        private readonly Func<HistoricalFetchRequest, IReadOnlyList<Historical>> fetch;
        private readonly Action<HistoricalFetchRequest, IReadOnlyList<Historical>> persist;
        private readonly Func<DateTimeOffset> utcNow;
        private readonly Action<TimeSpan> delay;
        private readonly IReadOnlyDictionary<string, int> maxDaysOverrides;
        private readonly Action<HistoricalWindowResult> onWindowResult;
        private DateTimeOffset? lastRequestStarted;

        public HistoricalCandleCollector(
            Func<HistoricalFetchRequest, IReadOnlyList<Historical>> fetch,
            Action<HistoricalFetchRequest, IReadOnlyList<Historical>> persist,
            Func<DateTimeOffset> utcNow = null,
            Action<TimeSpan> delay = null,
            IReadOnlyDictionary<string, int> maxDaysOverrides = null,
            Action<HistoricalWindowResult> onWindowResult = null)
        {
            this.fetch = fetch ?? throw new ArgumentNullException(nameof(fetch));
            this.persist = persist ?? throw new ArgumentNullException(nameof(persist));
            this.utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
            this.delay = delay ?? (duration => Thread.Sleep(duration));
            this.maxDaysOverrides = maxDaysOverrides ?? new Dictionary<string, int>();
            this.onWindowResult = onWindowResult;
            foreach (var entry in this.maxDaysOverrides)
            {
                var definition = HistoricalIntervals.Get(entry.Key);
                if (!definition.HistoricalAvailable || entry.Value < 1 || entry.Value > definition.MaxDaysPerRequest)
                    throw new ArgumentOutOfRangeException(nameof(maxDaysOverrides), "Window overrides must be positive and no larger than the provider maximum.");
            }
        }

        public HistoricalCollectionReport Collect(
            IEnumerable<HistoricalInstrument> instruments,
            string interval,
            DateTimeOffset fromInclusive,
            DateTimeOffset toInclusive,
            CancellationToken cancellationToken = default)
        {
            if (instruments == null) throw new ArgumentNullException(nameof(instruments));
            var definition = HistoricalIntervals.Get(interval);
            if (!definition.HistoricalAvailable)
                throw new NotSupportedException("Zerodha does not supply historical 1-second candles. Live capture is a separate feature.");
            if (fromInclusive > toInclusive)
                throw new ArgumentException("From must be at or before To.");
            if (fromInclusive.Ticks % TimeSpan.TicksPerSecond != 0 || toInclusive.Ticks % TimeSpan.TicksPerSecond != 0)
                throw new ArgumentException("Historical request bounds must have whole-second precision.");

            var resolved = instruments.ToList();
            if (resolved.Count == 0) throw new ArgumentException("Select at least one instrument.", nameof(instruments));
            if (resolved.Any(i => i == null || i.Id <= 0 || i.InstrumentToken <= 0 || string.IsNullOrWhiteSpace(i.Exchange) || string.IsNullOrWhiteSpace(i.TradingSymbol)))
                throw new ArgumentException("Each instrument must have a resolved stable ID, current token, exchange and symbol.", nameof(instruments));
            if (resolved.Select(i => i.Id).Distinct().Count() != resolved.Count)
                throw new ArgumentException("Instrument IDs must be unique within a run.", nameof(instruments));

            int days = maxDaysOverrides.TryGetValue(interval, out int value) ? value : definition.MaxDaysPerRequest;
            var report = new HistoricalCollectionReport();
            foreach (var instrument in resolved)
            {
                // A graceful stop finishes the current instrument and its committed-window observations.
                // It never starts a later instrument after the caller has requested cancellation.
                if (cancellationToken.IsCancellationRequested)
                {
                    report.Cancelled = true;
                    report.Aborted = true;
                    return report;
                }
                foreach (var window in PlanWindows(instrument, interval, fromInclusive, toInclusive, days))
                {
                    IReadOnlyList<Historical> candles = null;
                    int attempts = 0;
                    Exception failure = null;
                    for (int attempt = 1; attempt <= 3; attempt++)
                    {
                        try
                        {
                            if (attempt > 1) delay(TimeSpan.FromSeconds(attempt - 1));
                            Pace();
                            attempts = attempt;
                            candles = fetch(window) ?? throw new InvalidOperationException("Provider returned a null candle list.");
                            ValidateResponse(window, candles);
                            failure = null;
                            break;
                        }
                        catch (Exception ex) when (ex is TokenException || ex is PermissionException)
                        {
                            report.Aborted = true;
                            Publish(report, new(window, "authentication_failed", attempts, 0, DescribeFailure(ex)));
                            return report;
                        }
                        catch (OperationCanceledException ex) when (cancellationToken.IsCancellationRequested)
                        {
                            // HttpClient timeouts also use TaskCanceledException. A requested caller token
                            // distinguishes explicit cancellation from those retryable transport timeouts.
                            report.Cancelled = true;
                            report.Aborted = true;
                            Publish(report, new(window, "cancelled", attempts, 0, DescribeFailure(ex)));
                            return report;
                        }
                        catch (Exception ex)
                        {
                            failure = ex;
                            if (attempt == 3 || !IsTransient(ex)) break;
                        }
                    }

                    if (failure != null)
                    {
                        if (!Publish(report, new(window, "fetch_failed", attempts, 0, DescribeFailure(failure)))) return report;
                        // Never advance beyond a failed window and hide an earlier gap.
                        break;
                    }

                    Exception persistenceFailure = null;
                    try { persist(window, candles); }
                    catch (Exception ex) { persistenceFailure = ex; }
                    if (persistenceFailure != null)
                    {
                        bool cancelled = persistenceFailure is OperationCanceledException && cancellationToken.IsCancellationRequested;
                        if (cancelled) { report.Cancelled = true; report.Aborted = true; }
                        if (!Publish(report, new(window, cancelled ? "cancelled" : "persistence_failed", attempts, 0, DescribeFailure(persistenceFailure)))) return report;
                        if (cancelled) return report;
                        break;
                    }
                    // Persistence and observation are separate boundaries. A checkpoint exception after
                    // SQL commit must abort, preserve the committed-state fact, and remain replayable.
                    if (!Publish(report, new(window, "completed", attempts, candles.Count, null) { DataPersisted = true })) return report;
                }
            }
            return report;
        }

        private bool Publish(HistoricalCollectionReport report, HistoricalWindowResult result)
        {
            report.Windows.Add(result);
            try { onWindowResult?.Invoke(result); return true; }
            catch (Exception ex)
            {
                report.Windows[^1] = result with
                {
                    Status = "checkpoint_failed",
                    Error = $"Could not record the {result.Status} window result: {DescribeFailure(ex)}"
                };
                report.Aborted = true;
                return false;
            }
        }

        /// <summary>Retain provider SQL diagnostics hidden by EF wrappers without logging connection configuration.</summary>
        public static string DescribeFailure(Exception exception)
        {
            ArgumentNullException.ThrowIfNull(exception);
            for (Exception current = exception; current != null; current = current.InnerException)
                if (current is SqlException sql)
                    return FormatSqlDiagnostic(sql.Number, sql.State, sql.Class, sql.Message);
            return exception.Message;
        }

        public static string FormatSqlDiagnostic(int number, byte state, byte severityClass, string message)
        {
            string safe = Regex.Replace(message ?? "",
                @"(?i)\b(connection\s*string|connectionstring|data\s+source|server|initial\s+catalog|database)\s*=\s*[^\r\n]*",
                "$1=[redacted connection configuration]");
            safe = Regex.Replace(safe,
                @"(?i)\b(password|pwd|user\s*id|uid|api[_-]?key|api[_-]?secret|access[_-]?token|request[_-]?token|authorization)\s*[:=]\s*(""[^""]*""|'[^']*'|[^;\r\n]+)",
                "$1=[redacted]");
            safe = Regex.Replace(safe, @"(?i)(login failed for user\s*)'[^']*'", "$1'[redacted]'");
            return $"SQL Number={number} State={state} Class={severityClass}: {safe}";
        }

        public static IEnumerable<HistoricalFetchRequest> PlanWindows(
            HistoricalInstrument instrument, string interval, DateTimeOffset fromInclusive, DateTimeOffset toInclusive, int maxDays)
        {
            if (maxDays <= 0) throw new ArgumentOutOfRangeException(nameof(maxDays));
            var from = fromInclusive.ToOffset(ExchangeOffset);
            var to = toInclusive.ToOffset(ExchangeOffset);
            while (from <= to)
            {
                var last = to - from < TimeSpan.FromDays(maxDays)
                    ? to
                    : from.AddDays(maxDays).AddSeconds(-1);
                yield return new(instrument, interval, from, last);
                if (last == to) yield break;
                from = last.AddSeconds(1);
            }
        }

        /// <summary>Plan a daily resume using the supplied inclusive exchange date.</summary>
        public static (DateTimeOffset FromInclusive, DateTimeOffset ToInclusive)? PlanDailyRange(DateTime? lastRecordedDate, DateTime cutoff)
        {
            cutoff = cutoff.Date;
            var from = lastRecordedDate.HasValue ? lastRecordedDate.Value.Date.AddDays(1) : cutoff.AddYears(-5);
            if (from > cutoff) return null;
            return (new DateTimeOffset(DateTime.SpecifyKind(from, DateTimeKind.Unspecified), ExchangeOffset),
                new DateTimeOffset(DateTime.SpecifyKind(cutoff, DateTimeKind.Unspecified), ExchangeOffset).AddDays(1).AddSeconds(-1));
        }

        private void Pace()
        {
            if (lastRequestStarted.HasValue)
            {
                var wait = lastRequestStarted.Value.AddMilliseconds(500) - utcNow();
                if (wait > TimeSpan.Zero) delay(wait);
            }
            lastRequestStarted = utcNow();
        }

        private static bool IsTransient(Exception ex) =>
            ex is NetworkException || ex is GeneralException || ex is TimeoutException || ex is HttpRequestException || ex is TaskCanceledException;

        private static void ValidateResponse(HistoricalFetchRequest request, IReadOnlyList<Historical> candles)
        {
            if (candles.Any(c => c.TimeStampOffset < request.FromInclusive || c.TimeStampOffset > request.ToInclusive))
                throw new InvalidOperationException("Provider returned a candle outside the requested range.");
            if (candles.Select(c => c.TimeStampOffset).Distinct().Count() != candles.Count)
                throw new InvalidOperationException("Provider returned duplicate candle timestamps in one window.");
            if (request.Interval == "day" && candles.Select(c => c.TimeStampOffset.ToOffset(ExchangeOffset).Date).Distinct().Count() != candles.Count)
                throw new InvalidOperationException("Provider returned more than one candle for the same IST trading date.");
            foreach (var candle in candles)
            {
                if (candle.TimeStampOffset.Ticks % TimeSpan.TicksPerSecond != 0)
                    throw new InvalidOperationException("Provider candle timestamps must have whole-second precision.");
                foreach (decimal price in new[] { candle.Open, candle.High, candle.Low, candle.Close })
                    if (price < 0 || price > 9999999999999.999999m || decimal.Round(price, 6) != price)
                        throw new InvalidOperationException("Provider candle prices must fit decimal(19,6) without rounding and cannot be negative.");
                if (candle.High < candle.Low || candle.High < candle.Open || candle.High < candle.Close ||
                    candle.Low > candle.Open || candle.Low > candle.Close)
                    throw new InvalidOperationException("Provider candle OHLC values are inconsistent.");
            }
        }
    }
}
