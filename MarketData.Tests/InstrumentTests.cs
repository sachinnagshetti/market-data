using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using KiteConnectSample;
using KiteConnectSample.Helpers;
using KiteConnectSample.Helpers.Reader;
using KiteConnectSample.Models;
using KiteConnectSample.Strategies;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MarketData.Tests;

[TestClass]
public class InstrumentTests
{
    private const string Header = "instrument_token,exchange_token,tradingsymbol,name,last_price,expiry,strike,tick_size,lot_size,instrument_type,segment,exchange\n";

    [TestMethod]
    public void CsvParsesQuotedNamesNullableExpiryAndFractionalPrices()
    {
        var result = ZerodhaInstrumentsReader.ParseCsv(new StringReader(Header +
            "408065,1594,INFY,\"Infosys, Limited\",12.345678,,,0.000001,1,EQ,NSE,NSE\n"));
        Assert.AreEqual(1, result.Count);
        Assert.AreEqual("Infosys, Limited", result[0].Name);
        Assert.IsNull(result[0].Expiry);
        Assert.AreEqual(12.345678m, result[0].LastPrice);
        Assert.AreEqual(0.000001m, result[0].TickSize);
    }

    [TestMethod]
    public void MalformedCsvFailsBeforeAnySnapshotCanBeApplied()
    {
        using var database = new TestDatabase();
        Assert.ThrowsExactly<InvalidDataException>(() => ZerodhaInstrumentsReader.ParseCsv(new StringReader(Header +
            "408065,1594,INFY,Infosys,12,,,0.05,1,EQ,NSE,NSE\ninvalid,1595,OTHER,Other,12,,,0.05,1,EQ,NSE,NSE\n")));
        Assert.AreEqual(0, database.Context.KiteInstruments.Count());
        Assert.ThrowsExactly<InvalidDataException>(() => ZerodhaInstrumentsReader.ParseCsv(new StringReader("instrument_token,tradingsymbol\n408065,INFY\n")));
    }

    [TestMethod]
    public void EmptyDuplicateAndOverprecisionSnapshotsAreRejected()
    {
        Assert.ThrowsExactly<InvalidDataException>(() => ZerodhaInstrumentsReader.ValidateSnapshot(Array.Empty<KiteInstrument>()));
        Assert.ThrowsExactly<InvalidDataException>(() => ZerodhaInstrumentsReader.ValidateSnapshot(new[] { Instrument("NSE", "INFY", 100), Instrument("NSE", "infy", 101) }));
        Assert.ThrowsExactly<InvalidDataException>(() => ZerodhaInstrumentsReader.ValidateSnapshot(new[] { Instrument("NSE", "INFY", 100), Instrument("BSE", "INFY", 100) }));
        var excessive = Instrument("NSE", "INFY", 100);
        excessive.TickSize = 0.0000001m;
        Assert.ThrowsExactly<InvalidDataException>(() => ZerodhaInstrumentsReader.ValidateSnapshot(new[] { excessive }));
    }

    [TestMethod]
    public void MetadataRefreshPreservesStableIdentityAndMissingInstrumentsByDefault()
    {
        using var database = new TestDatabase();
        var context = database.Context;
        ZerodhaInstrumentsReader.Synchronize(context, new[] { Instrument("NSE", "INFY", 100), Instrument("NSE", "OTHER", 101) });
        int id = context.KiteInstruments.Single(i => i.TradingSymbol == "INFY").Id;
        var updated = Instrument("NSE", "INFY", 102);
        updated.Name = "Updated company name";
        updated.TickSize = 0.000001m;
        var result = ZerodhaInstrumentsReader.Synchronize(context, new[] { updated });
        context.ChangeTracker.Clear();
        var saved = context.KiteInstruments.Single(i => i.Id == id);
        Assert.AreEqual(102L, saved.InstrumentToken);
        Assert.AreEqual("Updated company name", saved.Name);
        Assert.AreEqual(0.000001m, saved.TickSize);
        Assert.AreEqual(1, result.Updated);
        Assert.AreEqual(2, context.KiteInstruments.Count());
        Assert.IsTrue(context.KiteInstruments.Single(i => i.TradingSymbol == "OTHER").IsActive);
    }

    [TestMethod]
    public void CompleteSnapshotInactivatesButDoesNotDeleteHistoryAndInactiveTokensCanBeReused()
    {
        using var database = new TestDatabase();
        var context = database.Context;
        ZerodhaInstrumentsReader.Synchronize(context, new[] { Instrument("NSE", "OLD", 100), Instrument("NSE", "KEEP", 101) });
        int oldId = context.KiteInstruments.Single(i => i.TradingSymbol == "OLD").Id;
        context.StocksHistoricalData.Add(new StocksHistoricalData { InstrumentId = oldId, TimeStamp = new DateTime(2026, 11, 20), Open = 1, High = 2, Low = 1, Close = 2, Volume = 42 });
        context.SaveChanges();
        var result = ZerodhaInstrumentsReader.Synchronize(context, new[] { Instrument("NSE", "KEEP", 101) }, completeSnapshot: true);
        Assert.AreEqual(1, result.Inactivated);
        Assert.IsFalse(context.KiteInstruments.Single(i => i.Id == oldId).IsActive);
        ZerodhaInstrumentsReader.Synchronize(context, new[] { Instrument("NSE", "NEW", 100) });
        context.ChangeTracker.Clear();
        Assert.AreEqual(3, context.KiteInstruments.Count());
        Assert.AreEqual(oldId, context.StocksHistoricalData.Single().InstrumentId);
        Assert.AreNotEqual(oldId, InstrumentTokenReader.ResolveProviderToken(context, 100).Id);
    }

    [TestMethod]
    public void ActiveTokenConflictIsRejectedBeforeMutation()
    {
        using var database = new TestDatabase();
        var context = database.Context;
        ZerodhaInstrumentsReader.Synchronize(context, new[] { Instrument("NSE", "OLD", 100) });
        Assert.ThrowsExactly<InvalidDataException>(() => ZerodhaInstrumentsReader.Synchronize(context, new[] { Instrument("NSE", "OTHER", 100) }));
        context.ChangeTracker.Clear();
        Assert.AreEqual(1, context.KiteInstruments.Count());
        Assert.IsTrue(context.KiteInstruments.Single().IsActive);
        Assert.AreEqual("OLD", context.KiteInstruments.Single().TradingSymbol);
    }

    [TestMethod]
    public void ExactSymbolResolutionRequiresExchangeWhenAmbiguous()
    {
        using var database = new TestDatabase();
        ZerodhaInstrumentsReader.Synchronize(database.Context, new[] { Instrument("NSE", "INFY", 100), Instrument("BSE", "INFY", 101), Instrument("NSE", "INFYOTHER", 102) });
        Assert.ThrowsExactly<InvalidOperationException>(() => InstrumentTokenReader.ResolveSymbol(database.Context, "INFY"));
        var exact = InstrumentTokenReader.ResolveSymbol(database.Context, " infy ", " nse ");
        Assert.AreEqual("NSE", exact.Exchange);
        Assert.AreEqual(100L, exact.InstrumentToken);
        Assert.AreEqual(exact.Id, InstrumentTokenReader.ResolveSymbol(database.Context, "NSE:INFY").Id);
        Assert.ThrowsExactly<InvalidOperationException>(() => InstrumentTokenReader.ResolveSymbol(database.Context, "INF"));
    }

    [TestMethod]
    public void WorkbookStableIdentitySurvivesTokenChangeAndLegacyReferencesMustMatch()
    {
        var instrument = Instrument("NSE", "INFY", 200);
        instrument.Id = 7;
        Assert.AreEqual(7, InstrumentTokenReader.ResolveWorkbookInstrument(new[] { instrument }, "INFY", "100", 7).Id);
        Assert.ThrowsExactly<InvalidOperationException>(() => InstrumentTokenReader.ResolveWorkbookInstrument(new[] { instrument }, "INFY", "100"));
        Assert.ThrowsExactly<InvalidOperationException>(() => InstrumentTokenReader.ResolveWorkbookInstrument(new[] { instrument }, "OTHER", "200", 7));
        var ambiguous = Instrument("BSE", "INFY", 200);
        ambiguous.Id = 8;
        Assert.ThrowsExactly<InvalidOperationException>(() => InstrumentTokenReader.ResolveWorkbookInstrument(new[] { instrument, ambiguous }, "INFY", "200"));
    }

    [TestMethod]
    public void DailyWeeklyStrategyGroupsByStableIdentityAcrossTokenChanges()
    {
        var firstMonday = new DateTime(2026, 11, 2);
        var baseline = Enumerable.Range(0, 4).Select(week => new StocksHistoricalData
        {
            InstrumentId = 7, InstrumentationKey = "100", StockName = "INFY", TimeStamp = firstMonday.AddDays(7 * week),
            Open = 100, High = 112, Low = 99, Close = 110, Volume = 42
        }).ToList();
        var expected = ConsecutiveGreenWeeksStrategy.AnalyseDailyCandles(baseline).Single();
        baseline[2].InstrumentationKey = baseline[3].InstrumentationKey = "200";
        baseline.AddRange(Enumerable.Range(0, 4).Select(week => new StocksHistoricalData
        {
            InstrumentId = 8, InstrumentationKey = "300", StockName = "OTHER", TimeStamp = firstMonday.AddDays(7 * week),
            Open = 110, High = 112, Low = 99, Close = 100
        }));
        var actual = ConsecutiveGreenWeeksStrategy.AnalyseDailyCandles(baseline).Single();
        Assert.AreEqual(7, actual.InstrumentId);
        Assert.AreEqual(expected.StartWeek, actual.StartWeek);
        Assert.AreEqual(expected.EndWeek, actual.EndWeek);
        Assert.AreEqual("200", actual.InstrumentationKey);
    }

    [TestMethod]
    public void WeeklyDatabaseResultsAreUnchangedWhenIntradayCandlesArePresent()
    {
        using var database = new TestDatabase();
        var context = database.Context;
        var instrument = Instrument("NSE", "INFY", 500);
        context.KiteInstruments.Add(instrument);
        context.SaveChanges();
        var firstMonday = new DateTime(2026, 11, 2);
        context.StocksHistoricalData.AddRange(Enumerable.Range(0, 4).Select(week => new StocksHistoricalData
        {
            InstrumentId = instrument.Id, TimeStamp = firstMonday.AddDays(7 * week),
            Open = 100, High = 112, Low = 99, Close = 110, Volume = 42
        }));
        context.SaveChanges();
        var before = ConsecutiveGreenWeeksStrategy.AnalyseStoredDailyCandles(context, firstMonday).Single();
        context.StocksIntradayData.AddRange(Enumerable.Range(0, 4).Select(week => new StocksIntradayData
        {
            InstrumentId = instrument.Id, Interval = "5minute",
            TimeStamp = new DateTimeOffset(firstMonday.AddDays(7 * week).AddHours(9).AddMinutes(15), TimeSpan.FromHours(5.5)),
            Open = 110, High = 112, Low = 99, Close = 100, Volume = 42
        }));
        context.SaveChanges();
        var after = ConsecutiveGreenWeeksStrategy.AnalyseStoredDailyCandles(context, firstMonday).Single();
        Assert.AreEqual(4, context.StocksHistoricalData.Count());
        Assert.AreEqual(4, context.StocksIntradayData.Count());
        Assert.AreEqual(before.InstrumentId, after.InstrumentId);
        Assert.AreEqual(before.StartWeek, after.StartWeek);
        Assert.AreEqual(before.EndWeek, after.EndWeek);
    }

    [TestMethod]
    public void ExplicitCompleteRetirementPermitsAbsentIdentityTokenReuseWithoutMovingHistory()
    {
        using var database = new TestDatabase();
        var context = database.Context;
        ZerodhaInstrumentsReader.Synchronize(context, new[] { Instrument("NSE", "OLD", 100), Instrument("NSE", "KEEP", 101) });
        int oldId = context.KiteInstruments.Single(i => i.TradingSymbol == "OLD").Id;
        context.StocksHistoricalData.Add(new StocksHistoricalData { InstrumentId = oldId, TimeStamp = new DateTime(2026, 11, 20), Open = 1, High = 2, Low = 1, Close = 2, Volume = 42 });
        context.SaveChanges();
        var result = ZerodhaInstrumentsReader.Synchronize(context, new[] { Instrument("NSE", "NEW", 100), Instrument("NSE", "KEEP", 101) }, completeSnapshot: true, retireMissingIdentities: true);
        context.ChangeTracker.Clear();
        Assert.AreEqual(1, result.RetiredMissingIdentities);
        Assert.AreEqual(1, result.Inactivated);
        Assert.AreEqual(1, result.Inserted);
        var retained = context.KiteInstruments.Single(i => i.Id == oldId);
        Assert.AreEqual("OLD", retained.TradingSymbol);
        Assert.AreEqual(100L, retained.InstrumentToken);
        Assert.IsFalse(retained.IsActive);
        Assert.AreEqual(oldId, context.StocksHistoricalData.Single().InstrumentId);
        var current = InstrumentTokenReader.ResolveProviderToken(context, 100);
        Assert.AreEqual("NEW", current.TradingSymbol);
        Assert.AreNotEqual(oldId, current.Id);
        Assert.AreEqual(3, context.KiteInstruments.Count());
    }

    [TestMethod]
    public void PresentIdentityTokenConflictRollsBackEarlierRetirementStage()
    {
        using var database = new TestDatabase();
        var context = database.Context;
        ZerodhaInstrumentsReader.Synchronize(context, new[] { Instrument("NSE", "OLD", 100), Instrument("NSE", "KEEP", 101) });
        Assert.ThrowsExactly<InvalidDataException>(() => ZerodhaInstrumentsReader.Synchronize(context,
            new[] { Instrument("NSE", "OLD", 102), Instrument("NSE", "NEW", 100) }, completeSnapshot: true, retireMissingIdentities: true));
        context.ChangeTracker.Clear();
        Assert.AreEqual(2, context.KiteInstruments.Count());
        Assert.IsTrue(context.KiteInstruments.All(i => i.IsActive));
        Assert.AreEqual(100L, context.KiteInstruments.Single(i => i.TradingSymbol == "OLD").InstrumentToken);
        Assert.AreEqual(101L, context.KiteInstruments.Single(i => i.TradingSymbol == "KEEP").InstrumentToken);
    }

    [TestMethod]
    public void RetirementRequiresExplicitCompleteFlagAndValidatedSnapshot()
    {
        using var database = new TestDatabase();
        var context = database.Context;
        ZerodhaInstrumentsReader.Synchronize(context, new[] { Instrument("NSE", "OLD", 100) });
        Assert.ThrowsExactly<ArgumentException>(() => ZerodhaInstrumentsReader.Synchronize(context,
            new[] { Instrument("NSE", "NEW", 100) }, retireMissingIdentities: true));
        Assert.ThrowsExactly<InvalidDataException>(() => ZerodhaInstrumentsReader.Synchronize(context,
            new[] { Instrument("NSE", "NEW", 100), Instrument("NSE", "OTHER", 100) }, completeSnapshot: true, retireMissingIdentities: true));
        Assert.ThrowsExactly<InvalidDataException>(() => ZerodhaInstrumentsReader.Synchronize(context,
            new[] { Instrument("NSE", "NEW", 100) }, completeSnapshot: true));
        context.ChangeTracker.Clear();
        Assert.AreEqual(1, context.KiteInstruments.Count());
        Assert.IsTrue(context.KiteInstruments.Single().IsActive);
        Assert.AreEqual("OLD", context.KiteInstruments.Single().TradingSymbol);
    }

    private static KiteInstrument Instrument(string exchange, string symbol, long token) => new()
    {
        Exchange = exchange, TradingSymbol = symbol, InstrumentToken = token, ExchangeToken = checked((int)token),
        Name = symbol, InstrumentType = "EQ", Segment = exchange, LotSize = 1, TickSize = 0.05m, IsActive = true
    };

    private sealed class TestDatabase : IDisposable
    {
        private readonly SqliteConnection connection = new("Data Source=:memory:");
        public AppDbContext Context { get; }
        public TestDatabase()
        {
            connection.Open();
            Context = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connection).Options);
            Context.Database.EnsureCreated();
        }
        public void Dispose()
        {
            Context.Dispose();
            connection.Dispose();
        }
    }
}
