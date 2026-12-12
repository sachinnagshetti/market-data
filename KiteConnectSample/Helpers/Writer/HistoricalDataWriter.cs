using KiteConnectSample.Models;
using Microsoft.EntityFrameworkCore;
using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;

namespace KiteConnectSample.Helpers.Writer
{
    /// <summary>Idempotent candle writes. Each supplied API window commits or rolls back in full.</summary>
    public static class HistoricalDataWriter
    {
        private const int BatchSize = 500;
        private static readonly HashSet<string> IntradayIntervals = new(StringComparer.Ordinal)
        {
            "1second", "minute", "3minute", "5minute", "10minute", "15minute", "30minute", "60minute"
        };

        public static void InsertHistoricalStockData(List<StocksHistoricalData> historicalData) =>
            UpsertDaily(historicalData);

        public static void UpsertDaily(IReadOnlyCollection<StocksHistoricalData> historicalData) =>
            UpsertDaily(historicalData, () => new AppDbContext());

        public static void UpsertDaily(
            IReadOnlyCollection<StocksHistoricalData> historicalData,
            Func<AppDbContext> contextFactory)
        {
            ArgumentNullException.ThrowIfNull(historicalData);
            ArgumentNullException.ThrowIfNull(contextFactory);
            foreach (var row in historicalData)
            {
                ArgumentNullException.ThrowIfNull(row);
                if (row.InstrumentId <= 0 || row.Interval != "day" || row.TimeStamp.TimeOfDay != TimeSpan.Zero)
                    throw new ArgumentException("Daily candles require an instrument ID, interval day, and an IST trading date at midnight.", nameof(historicalData));
            }
            if (historicalData.Count == 0) return;

            using var context = contextFactory();
            using var transaction = context.Database.BeginTransaction(IsolationLevel.Serializable);
            AcquireWriterLock(context);
            foreach (var chunk in historicalData.Chunk(BatchSize))
            {
                foreach (var group in chunk.GroupBy(x => x.InstrumentId).OrderBy(x => x.Key))
                {
                    // A repeated key in one response is resolved deterministically by its last value.
                    var incoming = group.GroupBy(x => x.TimeStamp).ToDictionary(x => x.Key, x => x.Last());
                    var dates = incoming.Keys.ToArray();
                    int instrumentId = group.Key;
                    var existing = context.StocksHistoricalData
                        .Where(x => x.InstrumentId == instrumentId && dates.Contains(x.TimeStamp))
                        .ToDictionary(x => x.TimeStamp);

                    foreach (var pair in incoming)
                    {
                        var source = pair.Value;
                        if (!existing.TryGetValue(pair.Key, out var target))
                        {
                            target = new StocksHistoricalData
                            {
                                InstrumentId = instrumentId,
                                TimeStamp = DateTime.SpecifyKind(pair.Key, DateTimeKind.Unspecified),
                                Interval = "day",
                                createdDateTime = CreationTime(source.createdDateTime)
                            };
                            context.StocksHistoricalData.Add(target);
                        }
                        target.Open = source.Open;
                        target.High = source.High;
                        target.Low = source.Low;
                        target.Close = source.Close;
                        target.Volume = source.Volume;
                        target.OI = source.OI;
                    }
                }
                context.SaveChanges();
                context.ChangeTracker.Clear();
            }
            transaction.Commit();
        }

        public static void UpsertIntraday(IReadOnlyCollection<StocksIntradayData> historicalData) =>
            UpsertIntraday(historicalData, () => new AppDbContext());

        public static void UpsertIntraday(
            IReadOnlyCollection<StocksIntradayData> historicalData,
            Func<AppDbContext> contextFactory)
        {
            ArgumentNullException.ThrowIfNull(historicalData);
            ArgumentNullException.ThrowIfNull(contextFactory);
            foreach (var row in historicalData)
            {
                ArgumentNullException.ThrowIfNull(row);
                if (row.InstrumentId <= 0 || !IntradayIntervals.Contains(row.Interval)
                    || row.TimeStamp.Ticks % TimeSpan.TicksPerSecond != 0)
                    throw new ArgumentException("Intraday candles require an instrument ID, a recognised interval, and a whole-second timestamp.", nameof(historicalData));
            }
            if (historicalData.Count == 0) return;

            using var context = contextFactory();
            using var transaction = context.Database.BeginTransaction(IsolationLevel.Serializable);
            AcquireWriterLock(context);
            foreach (var chunk in historicalData.Chunk(BatchSize))
            {
                foreach (var group in chunk.GroupBy(x => (x.InstrumentId, x.Interval))
                    .OrderBy(x => x.Key.InstrumentId).ThenBy(x => x.Key.Interval, StringComparer.Ordinal))
                {
                    // Canonical UTC storage also makes equivalent offsets identical in offline SQLite tests.
                    var incoming = group.GroupBy(x => x.TimeStamp.ToUniversalTime())
                        .ToDictionary(x => x.Key, x => x.Last());
                    var timestamps = incoming.Keys.ToArray();
                    int instrumentId = group.Key.InstrumentId;
                    string interval = group.Key.Interval;
                    var existing = context.StocksIntradayData
                        .Where(x => x.InstrumentId == instrumentId && x.Interval == interval
                            && timestamps.Contains(x.TimeStamp))
                        .ToDictionary(x => x.TimeStamp.ToUniversalTime());

                    foreach (var pair in incoming)
                    {
                        var source = pair.Value;
                        if (!existing.TryGetValue(pair.Key, out var target))
                        {
                            target = new StocksIntradayData
                            {
                                InstrumentId = instrumentId,
                                Interval = interval,
                                TimeStamp = pair.Key,
                                createdDateTime = CreationTime(source.createdDateTime)
                            };
                            context.StocksIntradayData.Add(target);
                        }
                        target.Open = source.Open;
                        target.High = source.High;
                        target.Low = source.Low;
                        target.Close = source.Close;
                        target.Volume = source.Volume;
                        target.OI = source.OI;
                    }
                }
                context.SaveChanges();
                context.ChangeTracker.Clear();
            }
            transaction.Commit();
        }

        private static DateTime CreationTime(DateTime value) => value == default
            ? DateTime.UtcNow
            : value.Kind == DateTimeKind.Local ? value.ToUniversalTime()
                : DateTime.SpecifyKind(value, DateTimeKind.Utc);

        private static void AcquireWriterLock(AppDbContext context)
        {
            if (!context.Database.IsSqlServer()) return;

            // Serialize application writers before their reads, avoiding shared-range lock upgrade races.
            // This lock is scoped to this database and released by commit/rollback, never by process files.
            const string resource = "MarketData:CandleWriter";
            context.Database.ExecuteSqlInterpolated($@"
DECLARE @result int;
EXEC @result = sys.sp_getapplock @Resource = {resource},
    @LockMode = 'Exclusive', @LockOwner = 'Transaction', @LockTimeout = 30000;
IF @result < 0 THROW 51001, 'Could not acquire the MarketData candle write lock.', 1;");
        }
    }
}