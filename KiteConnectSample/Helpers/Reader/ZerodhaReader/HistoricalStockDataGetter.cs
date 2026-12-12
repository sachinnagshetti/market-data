using System;
using System.Collections.Generic;
using System.Linq;
using System.Globalization;
using KiteConnect;
using KiteConnectSample.Helpers.Writer;
using KiteConnectSample.Models;
using Microsoft.EntityFrameworkCore;

namespace KiteConnectSample.Helpers.Reader.ZerodhaReader
{
    public static class HistoricalStockDataGetter
    {
        /// <summary>
        /// Backward-compatible daily update: missing instruments start five years
        /// before yesterday in IST; existing instruments resume on the next day.
        /// </summary>
        public static void GetHistoricalDataForAllStocks(Kite kite, List<string> instrumentTokens)
        {
            var yesterday = DateTimeOffset.UtcNow.ToOffset(HistoricalCandleCollector.ExchangeOffset).Date.AddDays(-1);
            CollectDaily(kite, instrumentTokens, yesterday);
        }

        /// <summary>The supplied cutoff is an inclusive exchange-local calendar date.</summary>
        public static void GetHistoricalDataForAllStocks(Kite kite, string instrumentToken, DateTime toDate)
        {
            CollectDaily(kite, new[] { instrumentToken }, toDate.Date);
        }

        /// <summary>
        /// Fetch an explicit inclusive range for stable instrument IDs. Intraday
        /// callers must supply both timestamp bounds; no large implicit backfill is used.
        /// </summary>
        public static HistoricalCollectionReport GetHistoricalData(
            Kite kite,
            IEnumerable<int> instrumentIds,
            string interval,
            DateTimeOffset fromInclusive,
            DateTimeOffset toInclusive,
            bool includeOpenInterest = false)
        {
            var definition = HistoricalIntervals.Get(interval);
            if (!definition.HistoricalAvailable)
                throw new NotSupportedException("Zerodha does not supply historical 1-second candles. Live capture is a separate feature.");
            if (fromInclusive > toInclusive) throw new ArgumentException("From must be at or before To.");
            if (instrumentIds == null) throw new ArgumentNullException(nameof(instrumentIds));
            var ids = instrumentIds.ToList();
            if (ids.Count == 0) throw new ArgumentException("Select at least one instrument.", nameof(instrumentIds));
            if (ids.Count != ids.Distinct().Count()) throw new ArgumentException("Instrument IDs must be unique.", nameof(instrumentIds));
            using var db = new AppDbContext();
            var instruments = db.KiteInstruments.AsNoTracking()
                .Where(i => ids.Contains(i.Id) && i.IsActive)
                .Select(i => new HistoricalInstrument(i.Id, i.InstrumentToken, i.Exchange, i.TradingSymbol))
                .ToList();
            if (instruments.Count != ids.Count)
                throw new InvalidOperationException("Every selected ID must resolve to an active instrument before collection.");
            var byId = instruments.ToDictionary(i => i.Id);
            return CreateCollector(kite, includeOpenInterest).Collect(ids.Select(id => byId[id]), interval, fromInclusive, toInclusive);
        }

        private static void CollectDaily(Kite kite, IEnumerable<string> instrumentTokens, DateTime cutoff)
        {
            if (instrumentTokens == null) throw new ArgumentNullException(nameof(instrumentTokens));
            var tokens = instrumentTokens.Select(token =>
            {
                if (!long.TryParse(token, NumberStyles.None, CultureInfo.InvariantCulture, out long value) || value <= 0)
                    throw new ArgumentException("Every instrument token must be a positive integer.", nameof(instrumentTokens));
                return value;
            }).Distinct().ToList();
            if (tokens.Count == 0) throw new ArgumentException("Select at least one instrument.", nameof(instrumentTokens));

            List<HistoricalInstrument> instruments;
            Dictionary<int, DateTime> lastDates;
            using (var db = new AppDbContext())
            {
                instruments = db.KiteInstruments.AsNoTracking()
                    .Where(i => tokens.Contains(i.InstrumentToken) && i.IsActive)
                    .Select(i => new HistoricalInstrument(i.Id, i.InstrumentToken, i.Exchange, i.TradingSymbol))
                    .ToList();
                if (instruments.Count != tokens.Count || instruments.Select(i => i.InstrumentToken).Distinct().Count() != tokens.Count)
                    throw new InvalidOperationException("Every token must resolve to exactly one active instrument. Refresh the instrument catalogue first.");
                var ids = instruments.Select(i => i.Id).ToList();
                lastDates = db.StocksHistoricalData.AsNoTracking()
                    .Where(s => s.Interval == "day" && ids.Contains(s.InstrumentId))
                    .GroupBy(s => s.InstrumentId)
                    .Select(g => new { Id = g.Key, Last = g.Max(s => s.TimeStamp) })
                    .ToDictionary(v => v.Id, v => v.Last);
            }

            var collector = CreateCollector(kite, false);
            var byToken = instruments.ToDictionary(i => i.InstrumentToken);
            var failures = new List<HistoricalWindowResult>();
            foreach (var token in tokens)
            {
                var instrument = byToken[token];
                var range = HistoricalCandleCollector.PlanDailyRange(
                    lastDates.TryGetValue(instrument.Id, out DateTime last) ? last : (DateTime?)null, cutoff);
                if (!range.HasValue)
                {
                    Console.WriteLine($"{instrument.Exchange}:{instrument.TradingSymbol}: already up-to-date through {cutoff:yyyy-MM-dd}.");
                    continue;
                }

                var report = collector.Collect(new[] { instrument }, "day",
                    range.Value.FromInclusive, range.Value.ToInclusive);
                foreach (var window in report.Windows)
                {
                    Console.WriteLine($"{instrument.Exchange}:{instrument.TradingSymbol} day {window.Request.FromInclusive:yyyy-MM-dd}..{window.Request.ToInclusive:yyyy-MM-dd}: {window.Status}, {window.Candles} candles, {window.Attempts} attempt(s). {window.Error}");
                    if (window.Status != "completed") failures.Add(window);
                }
                if (report.Aborted)
                    throw new InvalidOperationException("Historical collection stopped because authentication or permission failed. Remaining instruments were not requested; inspect the reported window.");
            }
            if (failures.Count > 0)
                throw new InvalidOperationException($"Historical collection finished with {failures.Count} failed window(s). Later windows for affected instruments were not requested; inspect the reported ranges before retrying.");
        }

        private static HistoricalCandleCollector CreateCollector(Kite kite, bool includeOpenInterest)
        {
            if (kite == null) throw new ArgumentNullException(nameof(kite));
            return new HistoricalCandleCollector(
                request => kite.GetHistoricalData(
                    request.Instrument.InstrumentToken.ToString(CultureInfo.InvariantCulture),
                    request.FromInclusive.DateTime, request.ToInclusive.DateTime,
                    request.Interval, false, includeOpenInterest),
                (request, candles) =>
                {
                    if (request.Interval == "day")
                    {
                        HistoricalDataWriter.UpsertDaily(candles.Select(c => new StocksHistoricalData
                        {
                            InstrumentId = request.Instrument.Id,
                            Interval = "day",
                            TimeStamp = c.TimeStampOffset.ToOffset(HistoricalCandleCollector.ExchangeOffset).Date,
                            Open = c.Open, High = c.High, Low = c.Low, Close = c.Close,
                            Volume = c.Volume, OI = c.OpenInterest
                        }).ToList());
                    }
                    else
                    {
                        HistoricalDataWriter.UpsertIntraday(candles.Select(c => new StocksIntradayData
                        {
                            InstrumentId = request.Instrument.Id,
                            Interval = request.Interval,
                            TimeStamp = c.TimeStampOffset,
                            Open = c.Open, High = c.High, Low = c.Low, Close = c.Close,
                            Volume = c.Volume, OI = c.OpenInterest
                        }).ToList());
                    }
                });
        }
    }
}
