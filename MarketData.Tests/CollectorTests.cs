using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using KiteConnect;
using KiteConnectSample.Helpers.Reader.ZerodhaReader;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Microsoft.EntityFrameworkCore;

namespace MarketData.Tests
{
    [TestClass]
    public class CollectorTests
    {
        private static readonly HistoricalInstrument First = new(1, 1001, "NSE", "TESTONE");
        private static readonly HistoricalInstrument Second = new(2, 1002, "NSE", "TESTTWO");
        private static DateTimeOffset At(int day, int hour = 9, int minute = 15) => new(2026, 11, day, hour, minute, 0, TimeSpan.FromMinutes(330));
        private static Historical Candle(DateTimeOffset instant, ulong? oi = null)
        {
            var values = new ArrayList { instant.ToString("o"), 100m, 102m, 99m, 101m, 42UL };
            if (oi.HasValue) values.Add(oi.Value);
            return new Historical(values);
        }

        private sealed class FakeClock
        {
            public DateTimeOffset Now = new(2026, 11, 29, 0, 0, 0, TimeSpan.Zero);
            public readonly List<TimeSpan> Delays = new();
            public void Delay(TimeSpan duration) { Delays.Add(duration); Now += duration; }
        }

        [DataTestMethod]
        [DataRow("minute", 60)]
        [DataRow("3minute", 100)]
        [DataRow("5minute", 100)]
        [DataRow("10minute", 100)]
        [DataRow("15minute", 200)]
        [DataRow("30minute", 200)]
        [DataRow("60minute", 400)]
        [DataRow("day", 2000)]
        public void NativeIntervalsExposeWindowLimits(string interval, int days)
        {
            Assert.IsTrue(HistoricalIntervals.Get(interval).HistoricalAvailable);
            Assert.AreEqual(days, HistoricalIntervals.Get(interval).MaxDaysPerRequest);
        }

        [TestMethod]
        public void HistoricalSecondsAreRejectedBeforeProviderOrWriter()
        {
            int calls = 0;
            var collector = new HistoricalCandleCollector(_ => { calls++; return Array.Empty<Historical>(); }, (_, _) => calls++);
            Assert.IsFalse(HistoricalIntervals.Get("1second").HistoricalAvailable);
            Assert.ThrowsException<NotSupportedException>(() => collector.Collect(new[] { First }, "1second", At(1), At(2)));
            Assert.AreEqual(0, calls);
        }

        [TestMethod]
        public void WindowsCoverInclusiveBoundsWithoutOverlapsOrGaps()
        {
            var from = At(1);
            var to = At(3, 12, 0);
            var windows = HistoricalCandleCollector.PlanWindows(First, "5minute", from.ToUniversalTime(), to, 1).ToList();
            Assert.AreEqual(3, windows.Count);
            Assert.AreEqual(from, windows[0].FromInclusive);
            Assert.AreEqual(to, windows[^1].ToInclusive);
            Assert.AreEqual(TimeSpan.FromMinutes(330), windows[0].FromInclusive.Offset);
            for (int i = 1; i < windows.Count; i++)
                Assert.AreEqual(windows[i - 1].ToInclusive.AddSeconds(1), windows[i].FromInclusive);
            Assert.IsTrue(windows.All(w => w.ToInclusive - w.FromInclusive < TimeSpan.FromDays(1)));
        }

        [TestMethod]
        public void ExplicitCutoffAndIncrementalDailyDateAreHonored()
        {
            var cutoff = new DateTime(2020, 3, 1, 12, 0, 0);
            var initial = HistoricalCandleCollector.PlanDailyRange(null, cutoff).Value;
            Assert.AreEqual(new DateTime(2015, 3, 1), initial.FromInclusive.Date);
            Assert.AreEqual(new DateTime(2020, 3, 1, 23, 59, 59), initial.ToInclusive.DateTime);
            var resumed = HistoricalCandleCollector.PlanDailyRange(new DateTime(2020, 2, 28), cutoff).Value;
            Assert.AreEqual(new DateTime(2020, 2, 29), resumed.FromInclusive.Date);
            Assert.IsNull(HistoricalCandleCollector.PlanDailyRange(cutoff, cutoff));
        }

        [TestMethod]
        public void EverySuccessfulWindowIsPersistedOnceAndRequestsArePaced()
        {
            var clock = new FakeClock();
            var starts = new List<DateTimeOffset>();
            var writes = new List<HistoricalFetchRequest>();
            var collector = new HistoricalCandleCollector(
                r => { starts.Add(clock.Now); return new[] { Candle(r.FromInclusive) }; },
                (r, candles) => { Assert.AreEqual(1, candles.Count); writes.Add(r); },
                () => clock.Now, clock.Delay, new Dictionary<string, int> { ["5minute"] = 1 });
            var report = collector.Collect(new[] { First }, "5minute", At(1), At(2));
            Assert.IsTrue(report.Succeeded);
            Assert.AreEqual(2, writes.Count);
            Assert.AreEqual(TimeSpan.FromMilliseconds(500), starts[1] - starts[0]);
            Assert.AreEqual(2, report.Windows.Sum(w => w.Candles));
        }

        [TestMethod]
        public void PacingAlsoAppliesAcrossCallsOnOneCollector()
        {
            var clock = new FakeClock();
            var starts = new List<DateTimeOffset>();
            var collector = new HistoricalCandleCollector(
                r => { starts.Add(clock.Now); return Array.Empty<Historical>(); }, (_, _) => { }, () => clock.Now, clock.Delay);
            collector.Collect(new[] { First }, "day", At(1), At(1));
            collector.Collect(new[] { Second }, "day", At(1), At(1));
            Assert.AreEqual(TimeSpan.FromMilliseconds(500), starts[1] - starts[0]);
        }

        [TestMethod]
        public void TransientFailuresRetryWithBackoffAndPersistOnlyOnce()
        {
            var clock = new FakeClock();
            var starts = new List<DateTimeOffset>();
            int writes = 0;
            var collector = new HistoricalCandleCollector(
                r => { starts.Add(clock.Now); if (starts.Count < 3) throw new NetworkException("temporary"); return new[] { Candle(r.FromInclusive) }; },
                (_, _) => writes++, () => clock.Now, clock.Delay);
            var report = collector.Collect(new[] { First }, "5minute", At(1), At(1));
            Assert.IsTrue(report.Succeeded);
            Assert.AreEqual(3, report.Windows.Single().Attempts);
            Assert.AreEqual(1, writes);
            Assert.IsTrue(starts.Zip(starts.Skip(1), (a, b) => b - a).All(gap => gap >= TimeSpan.FromMilliseconds(500)));
            CollectionAssert.AreEqual(new[] { TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2) }, clock.Delays);
        }

        [TestMethod]
        public void ExhaustedTransientFailureStopsLaterWindowsForInstrument()
        {
            var clock = new FakeClock();
            int calls = 0;
            var collector = new HistoricalCandleCollector(
                _ => { calls++; throw new NetworkException("still unavailable"); },
                (_, _) => Assert.Fail("No failed window may be persisted."), () => clock.Now, clock.Delay,
                new Dictionary<string, int> { ["5minute"] = 1 });
            var report = collector.Collect(new[] { First }, "5minute", At(1), At(3));
            Assert.AreEqual(3, calls);
            Assert.AreEqual(1, report.Windows.Count);
            Assert.AreEqual("fetch_failed", report.Windows.Single().Status);
            Assert.IsFalse(report.Succeeded);
        }

        [TestMethod]
        public void InvalidInputDoesNotRetryOrSkipAheadWithinFailedInstrument()
        {
            var clock = new FakeClock();
            var requests = new List<HistoricalFetchRequest>();
            var collector = new HistoricalCandleCollector(
                r => { requests.Add(r); if (r.Instrument.Id == First.Id) throw new InputException("unsupported instrument"); return Array.Empty<Historical>(); },
                (_, _) => { }, () => clock.Now, clock.Delay,
                new Dictionary<string, int> { ["5minute"] = 1 });
            var report = collector.Collect(new[] { First, Second }, "5minute", At(1), At(2));
            Assert.AreEqual(1, requests.Count(r => r.Instrument.Id == First.Id));
            Assert.AreEqual(2, requests.Count(r => r.Instrument.Id == Second.Id));
            Assert.AreEqual(1, report.Windows[0].Attempts);
            Assert.IsFalse(report.Aborted);
            Assert.IsFalse(report.Succeeded);
        }

        [TestMethod]
        public void AuthenticationFailureAbortsWholeRunWithoutRetry()
        {
            int calls = 0;
            var collector = new HistoricalCandleCollector(
                _ => { calls++; throw new TokenException("expired"); }, (_, _) => Assert.Fail("No writes expected."));
            var report = collector.Collect(new[] { First, Second }, "5minute", At(1), At(3));
            Assert.AreEqual(1, calls);
            Assert.IsTrue(report.Aborted);
            Assert.AreEqual("authentication_failed", report.Windows.Single().Status);
        }

        [TestMethod]
        public void PersistenceFailureDoesNotRefetchOrAdvanceWindow()
        {
            int calls = 0;
            var collector = new HistoricalCandleCollector(
                r => { calls++; return new[] { Candle(r.FromInclusive) }; },
                (_, _) => throw new InvalidOperationException("database unavailable"),
                maxDaysOverrides: new Dictionary<string, int> { ["5minute"] = 1 });
            var report = collector.Collect(new[] { First }, "5minute", At(1), At(3));
            Assert.AreEqual(1, calls);
            Assert.AreEqual("persistence_failed", report.Windows.Single().Status);
            Assert.IsFalse(report.Succeeded);
        }

        [TestMethod]
        public void ProviderOutOfRangeOrDuplicateCandlesAreNotStored()
        {
            int writes = 0;
            var outOfRange = new HistoricalCandleCollector(r => new[] { Candle(r.ToInclusive.AddMinutes(1)) }, (_, _) => writes++);
            var report = outOfRange.Collect(new[] { First }, "5minute", At(1), At(1));
            Assert.AreEqual("fetch_failed", report.Windows.Single().Status);
            var duplicate = new HistoricalCandleCollector(r => new[] { Candle(r.FromInclusive), Candle(r.FromInclusive) }, (_, _) => writes++);
            report = duplicate.Collect(new[] { First }, "5minute", At(1), At(1));
            Assert.AreEqual("fetch_failed", report.Windows.Single().Status);
            Assert.AreEqual(0, writes);
        }

        [TestMethod]
        public void IntradayPrecisionAndUnknownInstrumentAreRejectedBeforeFetch()
        {
            int calls = 0;
            var collector = new HistoricalCandleCollector(_ => { calls++; return Array.Empty<Historical>(); }, (_, _) => calls++);
            Assert.ThrowsException<ArgumentException>(() => collector.Collect(new[] { First }, "5minute", At(1).AddTicks(1), At(2)));
            Assert.ThrowsException<ArgumentException>(() => collector.Collect(new[] { First with { Id = 0 } }, "5minute", At(1), At(2)));
            Assert.ThrowsException<ArgumentException>(() => collector.Collect(new[] { First }, "5minute", At(2), At(1)));
            Assert.AreEqual(0, calls);
        }

        [TestMethod]
        public void ProviderTimestampAndNullableOpenInterestSurviveParsing()
        {
            var absent = Candle(At(27));
            var zero = Candle(At(27).ToUniversalTime(), 0UL);
            Assert.AreEqual(At(27), absent.TimeStampOffset);
            Assert.AreEqual(At(27).DateTime, zero.TimeStamp);
            Assert.AreEqual(DateTimeKind.Unspecified, zero.TimeStamp.Kind);
            Assert.IsNull(absent.OpenInterest);
            Assert.AreEqual((ulong?)0, zero.OpenInterest);
            Assert.AreEqual(0UL, absent.OI);
        }
        [TestMethod]
        public void HttpTimeoutTaskCancellationRetriesWithoutTreatingItAsUserCancellation()
        {
            var clock = new FakeClock();
            var starts = new List<DateTimeOffset>();
            int writes = 0;
            var collector = new HistoricalCandleCollector(
                r => { starts.Add(clock.Now); if (starts.Count < 3) throw new TaskCanceledException("HTTP timeout"); return new[] { Candle(r.FromInclusive) }; },
                (_, _) => writes++, () => clock.Now, clock.Delay);
            var report = collector.Collect(new[] { First }, "5minute", At(1), At(1));
            Assert.IsTrue(report.Succeeded);
            Assert.IsFalse(report.Cancelled);
            Assert.AreEqual(3, starts.Count);
            Assert.AreEqual(3, report.Windows.Single().Attempts);
            Assert.IsTrue(report.Windows.Single().DataPersisted);
            Assert.AreEqual(1, writes);
            Assert.IsTrue(starts.Zip(starts.Skip(1), (a, b) => b - a).All(gap => gap >= TimeSpan.FromMilliseconds(500)));
        }

        [TestMethod]
        public void ExplicitProviderCancellationDoesNotRetryOrStartAnotherStock()
        {
            using var cancellation = new CancellationTokenSource();
            int calls = 0, writes = 0;
            var observed = new List<HistoricalWindowResult>();
            var collector = new HistoricalCandleCollector(
                _ => { calls++; cancellation.Cancel(); throw new TaskCanceledException("User cancelled"); },
                (_, _) => writes++, onWindowResult: observed.Add);
            var report = collector.Collect(new[] { First, Second }, "5minute", At(1), At(2), cancellation.Token);
            Assert.AreEqual(1, calls);
            Assert.AreEqual(0, writes);
            Assert.IsTrue(report.Cancelled);
            Assert.IsTrue(report.Aborted);
            Assert.AreEqual("cancelled", report.Windows.Single().Status);
            Assert.AreEqual(1, observed.Count);
            Assert.IsFalse(observed.Single().DataPersisted);
        }

        [TestMethod]
        public void CancellationBeforeRunMakesNoProviderWriterOrObserverCalls()
        {
            using var cancellation = new CancellationTokenSource();
            cancellation.Cancel();
            int calls = 0;
            var collector = new HistoricalCandleCollector(_ => { calls++; return Array.Empty<Historical>(); }, (_, _) => calls++, onWindowResult: _ => calls++);
            var report = collector.Collect(new[] { First }, "day", At(1), At(2), cancellation.Token);
            Assert.AreEqual(0, calls);
            Assert.AreEqual(0, report.Windows.Count);
            Assert.IsTrue(report.Cancelled);
            Assert.IsFalse(report.Succeeded);
        }

        [TestMethod]
        public void GracefulCancellationFinishesCurrentInstrumentWindowsAndObservesEveryCommit()
        {
            using var cancellation = new CancellationTokenSource();
            var clock = new FakeClock();
            var requests = new List<HistoricalFetchRequest>();
            var observed = new List<HistoricalWindowResult>();
            int writes = 0;
            var collector = new HistoricalCandleCollector(
                r => { requests.Add(r); return new[] { Candle(r.FromInclusive) }; },
                (_, _) => { writes++; cancellation.Cancel(); }, () => clock.Now, clock.Delay,
                new Dictionary<string, int> { ["5minute"] = 1 }, observed.Add);
            var report = collector.Collect(new[] { First, Second }, "5minute", At(1), At(2), cancellation.Token);
            Assert.AreEqual(2, writes);
            Assert.AreEqual(2, requests.Count);
            Assert.IsTrue(requests.All(r => r.Instrument.Id == First.Id));
            Assert.AreEqual(2, observed.Count);
            Assert.IsTrue(observed.All(w => w.Status == "completed" && w.DataPersisted));
            Assert.IsTrue(report.Cancelled);
            Assert.IsTrue(report.Aborted);
            Assert.IsFalse(report.Succeeded);
        }

        [TestMethod]
        public void ObserverRunsAfterPersistenceAndExactlyOnceForSuccessfulWindow()
        {
            var order = new List<string>();
            var collector = new HistoricalCandleCollector(r => new[] { Candle(r.FromInclusive) },
                (_, _) => order.Add("persisted"), onWindowResult: result =>
                {
                    Assert.IsTrue(result.DataPersisted);
                    order.Add("observed");
                });
            var report = collector.Collect(new[] { First }, "5minute", At(1), At(1));
            Assert.IsTrue(report.Succeeded);
            CollectionAssert.AreEqual(new[] { "persisted", "observed" }, order);
        }

        [TestMethod]
        public void ObserverFailureAfterCommitAbortsWithoutFalseCompletionOrAnotherRequest()
        {
            int fetches = 0, writes = 0, observations = 0;
            var collector = new HistoricalCandleCollector(
                r => { fetches++; return new[] { Candle(r.FromInclusive) }; }, (_, _) => writes++,
                maxDaysOverrides: new Dictionary<string, int> { ["5minute"] = 1 },
                onWindowResult: _ => { observations++; throw new InvalidOperationException("Checkpoint unavailable"); });
            var report = collector.Collect(new[] { First, Second }, "5minute", At(1), At(3));
            Assert.AreEqual(1, fetches);
            Assert.AreEqual(1, writes);
            Assert.AreEqual(1, observations);
            Assert.IsTrue(report.Aborted);
            Assert.IsFalse(report.Succeeded);
            Assert.AreEqual("checkpoint_failed", report.Windows.Single().Status);
            Assert.IsTrue(report.Windows.Single().DataPersisted);
        }

        [TestMethod]
        public void EachFailureStatusIsObservedOnceWithoutClaimingPersistence()
        {
            foreach (var mode in new[] { "authentication_failed", "fetch_failed", "persistence_failed" })
            {
                var observed = new List<HistoricalWindowResult>();
                var collector = new HistoricalCandleCollector(
                    r => mode == "authentication_failed" ? throw new TokenException("expired")
                        : mode == "fetch_failed" ? throw new InputException("bad instrument") : new[] { Candle(r.FromInclusive) },
                    (_, _) => { if (mode == "persistence_failed") throw new InvalidOperationException("database unavailable"); },
                    onWindowResult: observed.Add);
                var report = collector.Collect(new[] { First }, "5minute", At(1), At(1));
                Assert.AreEqual(1, observed.Count);
                Assert.AreEqual(mode, observed.Single().Status);
                Assert.IsFalse(observed.Single().DataPersisted);
                Assert.IsFalse(report.Succeeded);
            }
        }

        [TestMethod]
        public void TwoDistinctInstantsOnTheSameIstDailyDateAreRejectedBeforeWriting()
        {
            int writes = 0;
            var observed = new List<HistoricalWindowResult>();
            var collector = new HistoricalCandleCollector(_ => new[] { Candle(At(1).ToUniversalTime()), Candle(At(1, 9, 20)) },
                (_, _) => writes++, onWindowResult: observed.Add);
            var report = collector.Collect(new[] { First }, "day", At(1, 0, 0), At(1, 23, 59));
            Assert.AreEqual(0, writes);
            Assert.AreEqual("fetch_failed", report.Windows.Single().Status);
            Assert.AreEqual(1, report.Windows.Single().Attempts);
            StringAssert.Contains(report.Windows.Single().Error, "same IST trading date");
            Assert.AreEqual(1, observed.Count);
        }

        [TestMethod]
        public void DifferentIstDailyDatesRemainDistinctEvenOnOneUtcDate()
        {
            int writes = 0;
            var collector = new HistoricalCandleCollector(_ => new[] { Candle(At(1, 23, 55).ToUniversalTime()), Candle(At(2, 0, 5).ToUniversalTime()) },
                (_, candles) => { writes++; Assert.AreEqual(2, candles.Count); });
            var report = collector.Collect(new[] { First }, "day", At(1, 0, 0), At(2, 23, 59));
            Assert.IsTrue(report.Succeeded);
            Assert.AreEqual(1, writes);
        }

        [TestMethod]
        public void NegativeInconsistentOrUnrepresentableOhlcIsNotRetriedOrWritten()
        {
            var invalid = new[]
            {
                new[] { -1m, 102m, -1m, 101m },
                new[] { 100m, 99m, 98m, 99m },
                new[] { 100m, 105m, 102m, 104m },
                new[] { 100m, 102m, 99m, 103m },
                new[] { 100.0000001m, 102m, 99m, 101m },
                new[] { 10000000000000m, 10000000000000m, 99m, 101m }
            };
            foreach (var prices in invalid)
            {
                int fetches = 0, writes = 0;
                var collector = new HistoricalCandleCollector(r => { fetches++; return new[] { PriceCandle(r.FromInclusive, prices) }; }, (_, _) => writes++);
                var report = collector.Collect(new[] { First }, "5minute", At(1), At(1));
                Assert.AreEqual("fetch_failed", report.Windows.Single().Status);
                Assert.AreEqual(1, fetches);
                Assert.AreEqual(0, writes);
            }
        }

        [TestMethod]
        public void FractionalSecondProviderTimestampIsRejectedBeforeWriting()
        {
            int writes = 0;
            var collector = new HistoricalCandleCollector(r => new[] { Candle(r.FromInclusive.AddTicks(1)) }, (_, _) => writes++);
            var report = collector.Collect(new[] { First }, "5minute", At(1), At(1).AddMinutes(5));
            Assert.AreEqual("fetch_failed", report.Windows.Single().Status);
            Assert.AreEqual(0, writes);
            StringAssert.Contains(report.Windows.Single().Error, "whole-second");
        }

        [TestMethod]
        public void ZeroAndSixDecimalPricesWithMaximumUnsignedVolumeRemainValid()
        {
            foreach (var prices in new[] { new[] { 0m, 0m, 0m, 0m }, new[] { 100.123456m, 102.999999m, 99.000001m, 101.654321m } })
            {
                int writes = 0;
                var collector = new HistoricalCandleCollector(r => new[] { PriceCandle(r.FromInclusive, prices) }, (_, candles) =>
                {
                    writes++;
                    Assert.AreEqual(prices[0], candles.Single().Open);
                    Assert.AreEqual(ulong.MaxValue, candles.Single().Volume);
                });
                Assert.IsTrue(collector.Collect(new[] { First }, "5minute", At(1), At(1)).Succeeded);
                Assert.AreEqual(1, writes);
            }
        }

        private static Historical PriceCandle(DateTimeOffset instant, decimal[] prices) => new(new ArrayList
        {
            instant.ToString("o"), prices[0], prices[1], prices[2], prices[3], ulong.MaxValue
        });

        [TestMethod]
        public void SqlFailureFormatterRetainsProviderFieldsAndRedactsConnectionCredentials()
        {
            string diagnostic = HistoricalCandleCollector.FormatSqlDiagnostic(1205, 45, 13,
                "Transaction was deadlocked. Password='do-not-log'; Server=local;Database=secret;User Id=account;Password=hidden");
            StringAssert.Contains(diagnostic, "SQL Number=1205 State=45 Class=13");
            StringAssert.Contains(diagnostic, "Transaction was deadlocked.");
            Assert.IsFalse(diagnostic.Contains("do-not-log"));
            Assert.IsFalse(diagnostic.Contains("Database=secret"));
            Assert.IsFalse(diagnostic.Contains("User Id=account"));
            Assert.IsFalse(diagnostic.Contains("Password=hidden"));
            string login = HistoricalCandleCollector.FormatSqlDiagnostic(18456, 8, 14, "Login failed for user 'private-account'.");
            Assert.IsFalse(login.Contains("private-account"));
            StringAssert.Contains(login, "18456");
        }

        [TestMethod]
        public void NonSqlNestedDbUpdateExceptionPreservesExistingFailureMessage()
        {
            var failure = new DbUpdateException("The write failed.", new InvalidOperationException("A non-SQL provider detail."));
            Assert.AreEqual("The write failed.", HistoricalCandleCollector.DescribeFailure(failure));
            var collector = new HistoricalCandleCollector(r => new[] { Candle(r.FromInclusive) }, (_, _) => throw failure);
            var report = collector.Collect(new[] { First }, "5minute", At(1), At(1));
            Assert.AreEqual("persistence_failed", report.Windows.Single().Status);
            Assert.AreEqual("The write failed.", report.Windows.Single().Error);
            Assert.IsFalse(report.Windows.Single().DataPersisted);
        }
    }
}
