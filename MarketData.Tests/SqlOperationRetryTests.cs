using System.Collections;
using System.Data.Common;
using KiteConnect;
using KiteConnectSample;
using KiteConnectSample.Helpers;
using KiteConnectSample.Helpers.Reader.ZerodhaReader;
using KiteConnectSample.Helpers.Writer;
using KiteConnectSample.Models;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MarketData.Tests;

[TestClass]
public class SqlOperationRetryTests
{
    private sealed class TaggedBackendException(int number) : DbException("must-not-log-secret")
    {
        public int Number { get; } = number;
    }
    private static int? Classify(Exception ex) => ex is TaggedBackendException tagged ? tagged.Number : null;

    [DataTestMethod]
    [DataRow(-2, true)]
    [DataRow(1205, true)]
    [DataRow(1222, true)]
    [DataRow(229, false)]
    [DataRow(1105, false)]
    [DataRow(9002, false)]
    [DataRow(18456, false)]
    [DataRow(40613, false)]
    [DataRow(50000, false)]
    [DataRow(0, false)]
    public void RetryPolicyIsLimitedToObservedTimeoutAndLockFailures(int number, bool expected) =>
        Assert.AreEqual(expected, SqlOperationRetry.IsRetryableNumber(number));

    [TestMethod]
    public void TimeoutRecoveryUsesBackoffAndReconnectWithoutLoggingExceptionSecrets()
    {
        int attempts = 0, reconnects = 0;
        var delays = new List<TimeSpan>(); var logs = new List<string>();
        int result = SqlOperationRetry.Execute("read daily window", () =>
        {
            if (++attempts == 1) throw new TaggedBackendException(-2);
            return 42;
        }, Classify, delays.Add, () => reconnects++, logs.Add);
        Assert.AreEqual(42, result); Assert.AreEqual(2, attempts); Assert.AreEqual(1, reconnects);
        CollectionAssert.AreEqual(new[] { TimeSpan.FromMilliseconds(500) }, delays);
        StringAssert.Contains(logs.Single(), "number -2");
        Assert.IsFalse(logs.Single().Contains("must-not-log-secret", StringComparison.Ordinal));
    }

    [DataTestMethod]
    [DataRow(229)]
    [DataRow(1105)]
    [DataRow(9002)]
    [DataRow(18456)]
    public void PermanentSqlFailuresAreNotRetried(int number)
    {
        int attempts = 0, reconnects = 0;
        Assert.ThrowsExactly<TaggedBackendException>(() => SqlOperationRetry.Execute("read daily window", (Action)(() =>
        { attempts++; throw new TaggedBackendException(number); }), Classify,
            _ => Assert.Fail("No backoff expected."), () => reconnects++, _ => Assert.Fail("No retry log expected.")));
        Assert.AreEqual(1, attempts); Assert.AreEqual(0, reconnects);
    }

    [TestMethod]
    public void ExhaustionThrowsAfterThreeAttemptsAndTwoReconnects()
    {
        int attempts = 0, reconnects = 0;
        var delays = new List<TimeSpan>();
        Assert.ThrowsExactly<TaggedBackendException>(() => SqlOperationRetry.Execute("read daily window", (Action)(() =>
        { attempts++; throw new TaggedBackendException(-2); }), Classify, delays.Add, () => reconnects++, _ => { }));
        Assert.AreEqual(3, attempts); Assert.AreEqual(2, reconnects);
        CollectionAssert.AreEqual(new[] { TimeSpan.FromMilliseconds(500), TimeSpan.FromSeconds(1) }, delays);
    }

    [TestMethod]
    public void DefaultClassifierDoesNotTreatArbitraryDbExceptionsAsSqlTimeouts()
    {
        int attempts = 0;
        Assert.ThrowsExactly<TaggedBackendException>(() => SqlOperationRetry.Execute("read daily window", (Action)(() =>
        { attempts++; throw new TaggedBackendException(-2); }), delay: _ => Assert.Fail("No retry expected."),
            reconnect: () => Assert.Fail("No reconnect expected."), log: _ => Assert.Fail("No log expected.")));
        Assert.AreEqual(1, attempts);
    }

    [TestMethod]
    public void CommitAcknowledgementLossAndReadbackTimeoutReplayOnlySqlNotProvider()
    {
        // Real offline SQLite writes exercise the production idempotent window writer.
        // Injected exception classification avoids constructing SqlException or calling SQL Server.
        using var connection = new SqliteConnection("Data Source=:memory:;Foreign Keys=True"); connection.Open();
        var options = new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connection).Options;
        int id;
        using (var db = new AppDbContext(options))
        {
            db.Database.EnsureCreated();
            var instrument = new KiteInstrument { Exchange="NSE", TradingSymbol="OFFLINE", InstrumentToken=1001, ExchangeToken=1, InstrumentType="EQ", Segment="NSE" };
            db.KiteInstruments.Add(instrument); db.SaveChanges(); id = instrument.Id;
        }
        int providerCalls = 0, upsertAttempts = 0, readAttempts = 0, reconnects = 0;
        var date = new DateTimeOffset(2026, 12, 4, 0, 0, 0, TimeSpan.FromMinutes(330));
        var created = new DateTime(2026, 12, 5, 0, 0, 0, DateTimeKind.Utc);
        var collector = new HistoricalCandleCollector(request =>
        {
            providerCalls++;
            return new[] { new Historical(new ArrayList { date.ToString("o"), 100m, 110m, 90m, 101.123456m, ulong.MaxValue }) };
        }, (request, candles) => SqlOperationRetry.Execute("upsert daily window", () =>
        {
            upsertAttempts++;
            HistoricalDataWriter.UpsertDaily(new[] { new StocksHistoricalData
            {
                InstrumentId=id, Interval="day", TimeStamp=date.Date, Open=100m, High=110m, Low=90m, Close=101.123456m,
                Volume=ulong.MaxValue, OI=null, createdDateTime=upsertAttempts == 1 ? created : created.AddYears(1)
            } }, () => new AppDbContext(options));
            if (upsertAttempts == 1) throw new TaggedBackendException(-2); // Commit already succeeded; acknowledgement was lost.
        }, Classify, _ => { }, () => reconnects++, _ => { }), onWindowResult: result =>
        {
            if (result.Status != "completed") return;
            var stored = SqlOperationRetry.Execute("read daily window", () =>
            {
                if (++readAttempts == 1) throw new TaggedBackendException(-2);
                using var db = new AppDbContext(options);
                return db.StocksHistoricalData.Single();
            }, Classify, _ => { }, () => reconnects++, _ => { });
            Assert.AreEqual(created, stored.createdDateTime);
            Assert.AreEqual(101.123456m, stored.Close);
        });
        var report = collector.Collect(new[] { new HistoricalInstrument(id,1001,"NSE","OFFLINE") }, "day", date, date.AddDays(1).AddSeconds(-1));
        Assert.IsTrue(report.Succeeded);
        Assert.AreEqual(1, providerCalls); Assert.AreEqual(1, report.Windows.Single().Attempts);
        Assert.AreEqual(2, upsertAttempts); Assert.AreEqual(2, readAttempts); Assert.AreEqual(2, reconnects);
        using var verify = new AppDbContext(options);
        Assert.AreEqual(1, verify.StocksHistoricalData.Count());
        Assert.AreEqual(ulong.MaxValue, verify.StocksHistoricalData.Single().Volume);
    }
}
