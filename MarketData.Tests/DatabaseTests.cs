using KiteConnectSample;
using KiteConnectSample.Helpers.Writer;
using KiteConnectSample.Models;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MarketData.Tests;

[TestClass]
public class DatabaseTests
{
    [TestMethod]
    public void SqlServerModelHasIntervalAwareCoveringIndexesAndLosslessTypes()
    {
        // Reading the provider model never opens this connection.
        using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlServer("Server=localhost;Database=MarketData;Integrated Security=true;TrustServerCertificate=true")
            .Options);
        var model = db.GetService<IDesignTimeModel>().Model;
        var daily = model.FindEntityType(typeof(StocksHistoricalData))!;
        var intraday = model.FindEntityType(typeof(StocksIntradayData))!;
        var instruments = model.FindEntityType(typeof(KiteInstrument))!;

        Assert.AreEqual("date", daily.FindProperty(nameof(StocksHistoricalData.TimeStamp))!.GetColumnType());
        Assert.AreEqual("datetimeoffset(0)", intraday.FindProperty(nameof(StocksIntradayData.TimeStamp))!.GetColumnType());
        Assert.AreEqual("decimal(20,0)", daily.FindProperty(nameof(StocksHistoricalData.Volume))!.GetColumnType());
        Assert.IsTrue(daily.FindProperty(nameof(StocksHistoricalData.OI))!.IsNullable);
        Assert.AreEqual(19, daily.FindProperty(nameof(StocksHistoricalData.Open))!.GetPrecision());
        Assert.AreEqual(6, daily.FindProperty(nameof(StocksHistoricalData.Open))!.GetScale());
        Assert.IsNull(daily.FindProperty(nameof(StocksHistoricalData.StockName)));
        Assert.IsNull(daily.FindProperty(nameof(StocksHistoricalData.InstrumentationKey)));
        Assert.IsNull(daily.FindProperty(nameof(StocksHistoricalData.isDayInterval)));

        var dailyKey = Index(daily, "InstrumentId", "TimeStamp");
        Assert.IsTrue(dailyKey.IsUnique);
        CollectionAssert.AreEquivalent(new[] { "Open", "High", "Low", "Close", "Volume", "OI" },
            dailyKey.GetIncludeProperties()!.ToArray());
        var dateScan = Index(daily, "TimeStamp", "InstrumentId");
        CollectionAssert.AreEquivalent(new[] { "Open", "High", "Low", "Close" },
            dateScan.GetIncludeProperties()!.ToArray());
        Assert.IsTrue(Index(intraday, "InstrumentId", "Interval", "TimeStamp").IsUnique);
        Assert.IsTrue(Index(instruments, "Exchange", "TradingSymbol").IsUnique);
        var activeToken = Index(instruments, "InstrumentToken");
        Assert.IsTrue(activeToken.IsUnique);
        Assert.AreEqual("[IsActive] = 1", activeToken.GetFilter());
        Assert.AreEqual(16, instruments.FindProperty("Exchange")!.GetMaxLength());
        Assert.AreEqual(128, instruments.FindProperty("TradingSymbol")!.GetMaxLength());
        Assert.AreEqual(DeleteBehavior.NoAction, daily.GetForeignKeys().Single().DeleteBehavior);
        Assert.AreEqual(DeleteBehavior.NoAction, intraday.GetForeignKeys().Single().DeleteBehavior);
    }

    [TestMethod]
    public void DailyRerunCorrectsValuesWithoutDuplicatesOrChangingCreationTime()
    {
        using var database = new TestDatabase();
        var original = Daily(database.InstrumentId, new DateTime(2026, 11, 27));
        original.Volume = ulong.MaxValue;
        original.OI = ulong.MaxValue;
        original.Close = 123.123456m;
        var created = original.createdDateTime;

        HistoricalDataWriter.UpsertDaily(new[] { original }, database.CreateContext);
        using (var db = database.CreateContext())
        {
            var stored = db.StocksHistoricalData.Single();
            Assert.AreEqual(ulong.MaxValue, stored.Volume);
            Assert.AreEqual((ulong?)ulong.MaxValue, stored.OI);
            Assert.AreEqual(123.123456m, stored.Close);
        }
        var correction = Daily(database.InstrumentId, original.TimeStamp);
        correction.Close = 124.654321m;
        correction.OI = null;
        correction.createdDateTime = created.AddYears(1);
        HistoricalDataWriter.UpsertDaily(new[] { correction, correction }, database.CreateContext);

        using var verify = database.CreateContext();
        var result = verify.StocksHistoricalData.Single();
        Assert.AreEqual(124.654321m, result.Close);
        Assert.IsNull(result.OI);
        Assert.AreEqual(created, result.createdDateTime);
        Assert.AreEqual(DateTimeKind.Utc, result.createdDateTime.Kind);
        Assert.AreEqual(original.TimeStamp, result.TimeStamp);
    }

    [TestMethod]
    public void IntradayIntervalsCoexistAndEquivalentOffsetsUpdateOneInstant()
    {
        using var database = new TestDatabase();
        var indiaTime = new DateTimeOffset(2026, 11, 27, 9, 15, 0, TimeSpan.FromMinutes(330));
        var five = Intraday(database.InstrumentId, "5minute", indiaTime);
        five.Volume = ulong.MaxValue;
        five.OI = ulong.MaxValue;
        var fifteen = Intraday(database.InstrumentId, "15minute", indiaTime);
        HistoricalDataWriter.UpsertIntraday(new[] { five, fifteen }, database.CreateContext);

        var correction = Intraday(database.InstrumentId, "5minute", indiaTime.ToUniversalTime());
        correction.Close = 150.123456m;
        correction.Volume = ulong.MaxValue;
        correction.OI = ulong.MaxValue;
        HistoricalDataWriter.UpsertIntraday(new[] { correction }, database.CreateContext);

        using var verify = database.CreateContext();
        Assert.AreEqual(2, verify.StocksIntradayData.Count());
        var result = verify.StocksIntradayData.Single(x => x.Interval == "5minute");
        Assert.AreEqual(indiaTime, result.TimeStamp);
        Assert.AreEqual(TimeSpan.Zero, result.TimeStamp.Offset);
        Assert.AreEqual(150.123456m, result.Close);
        Assert.AreEqual(ulong.MaxValue, result.Volume);
        Assert.AreEqual((ulong?)ulong.MaxValue, result.OI);
        Assert.AreEqual(five.createdDateTime, result.createdDateTime);
    }

    [TestMethod]
    public void AWindowFailureAfterFirstChunkRollsBackEveryDailyRow()
    {
        using var database = new TestDatabase();
        var window = Enumerable.Range(0, 500)
            .Select(day => Daily(database.InstrumentId, new DateTime(2020, 1, 1).AddDays(day)))
            .Append(Daily(int.MaxValue, new DateTime(2026, 11, 27))).ToArray();

        Assert.ThrowsException<DbUpdateException>(() =>
            HistoricalDataWriter.UpsertDaily(window, database.CreateContext));

        using var verify = database.CreateContext();
        Assert.AreEqual(0, verify.StocksHistoricalData.Count());
    }

    [TestMethod]
    public void AWindowFailureAfterFirstChunkRollsBackEveryIntradayRow()
    {
        using var database = new TestDatabase();
        var start = new DateTimeOffset(2026, 11, 1, 3, 45, 0, TimeSpan.Zero);
        var window = Enumerable.Range(0, 500)
            .Select(candle => Intraday(database.InstrumentId, "5minute", start.AddMinutes(5 * candle)))
            .Append(Intraday(int.MaxValue, "5minute", start)).ToArray();

        Assert.ThrowsException<DbUpdateException>(() =>
            HistoricalDataWriter.UpsertIntraday(window, database.CreateContext));

        using var verify = database.CreateContext();
        Assert.AreEqual(0, verify.StocksIntradayData.Count());
    }

    [TestMethod]
    public void ReferencedInstrumentCannotBeDeletedAndTokenReuseDoesNotMoveHistory()
    {
        using var database = new TestDatabase();
        HistoricalDataWriter.UpsertDaily(new[] { Daily(database.InstrumentId, new DateTime(2026, 11, 27)) },
            database.CreateContext);
        using (var db = database.CreateContext())
        {
            db.KiteInstruments.Remove(db.KiteInstruments.Single());
            Assert.ThrowsException<DbUpdateException>(() => db.SaveChanges());
        }
        using (var db = database.CreateContext())
        {
            db.KiteInstruments.Single().IsActive = false;
            db.SaveChanges();
            db.KiteInstruments.Add(new KiteInstrument
            {
                Exchange = "NSE", TradingSymbol = "OTHER", InstrumentToken = 123,
                InstrumentType = "EQ", Segment = "NSE", IsActive = true
            });
            db.SaveChanges();
        }
        using var verify = database.CreateContext();
        Assert.AreEqual(2, verify.KiteInstruments.Count());
        var historicalOwner = verify.StocksHistoricalData.Include(x => x.Instrument).Single().Instrument;
        Assert.AreEqual(database.InstrumentId, historicalOwner.Id);
        Assert.AreEqual("TEST", historicalOwner.TradingSymbol);
        Assert.IsFalse(historicalOwner.IsActive);
    }

    [TestMethod]
    public void DatabaseRejectsDuplicateCandleKeysAndUnknownIntervals()
    {
        using var database = new TestDatabase();
        using (var db = database.CreateContext())
        {
            db.StocksHistoricalData.AddRange(Daily(database.InstrumentId, new DateTime(2026, 11, 27)),
                Daily(database.InstrumentId, new DateTime(2026, 11, 27)));
            Assert.ThrowsException<DbUpdateException>(() => db.SaveChanges());
        }
        using (var db = database.CreateContext())
        {
            db.StocksIntradayData.Add(Intraday(database.InstrumentId, "unknown",
                new DateTimeOffset(2026, 11, 27, 3, 45, 0, TimeSpan.Zero)));
            Assert.ThrowsException<DbUpdateException>(() => db.SaveChanges());
        }
    }

    private static IIndex Index(IEntityType type, params string[] names) => type.GetIndexes()
        .Single(index => index.Properties.Select(property => property.Name).SequenceEqual(names));

    private static StocksHistoricalData Daily(int instrumentId, DateTime date) => new()
    {
        InstrumentId = instrumentId, TimeStamp = date, Open = 120.123456m, High = 160m,
        Low = 100m, Close = 130.654321m, Volume = 12345, OI = null,
        createdDateTime = new DateTime(2026, 11, 28, 0, 0, 0, DateTimeKind.Utc)
    };

    private static StocksIntradayData Intraday(int instrumentId, string interval, DateTimeOffset start) => new()
    {
        InstrumentId = instrumentId, Interval = interval, TimeStamp = start,
        Open = 120.123456m, High = 160m, Low = 100m, Close = 130.654321m, Volume = 12345,
        createdDateTime = new DateTime(2026, 11, 28, 0, 0, 0, DateTimeKind.Utc)
    };

    private sealed class TestDatabase : IDisposable
    {
        private readonly SqliteConnection connection = new("Data Source=:memory:;Foreign Keys=True");
        private readonly DbContextOptions<AppDbContext> options;
        public int InstrumentId { get; }

        public TestDatabase()
        {
            connection.Open();
            options = new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connection).Options;
            using var db = CreateContext();
            db.Database.EnsureCreated();
            var instrument = new KiteInstrument
            {
                Exchange = "NSE", TradingSymbol = "TEST", InstrumentToken = 123,
                InstrumentType = "EQ", Segment = "NSE", IsActive = true
            };
            db.KiteInstruments.Add(instrument);
            db.SaveChanges();
            InstrumentId = instrument.Id;
        }

        public AppDbContext CreateContext() => new(options);
        public void Dispose() => connection.Dispose();
    }
}

/// <summary>Explicit opt-in integration checks against the named local MarketData database.</summary>
[TestClass]
[DoNotParallelize]
public class SqlServerDatabaseTests
{
    private FileStream acquisitionLease;

    [TestInitialize]
    public void AcquireExclusiveLeaseBeforeOptInSqlTests()
    {
        if (Environment.GetEnvironmentVariable("MARKETDATA_SQL_TESTS") != "1") return;
        string path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "DreamAlpha", "MarketData", ".daily-backfill-acquisition.lock");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        try
        {
            // The same OS lease as acquisition prevents migrations/fixtures from overlapping a live batch.
            acquisitionLease = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException ex) when ((ex.HResult & 0xffff) is 32 or 33)
        {
            Assert.Inconclusive("MarketData acquisition or another SQL test owns the exclusive lease; live SQL tests were not started.");
        }
    }

    [TestCleanup]
    public void ReleaseOptInSqlTestLease()
    {
        acquisitionLease?.Dispose();
        acquisitionLease = null;
    }

    [TestMethod]
    public void SqlServerMigrationsReapplyAndLiveIndexesMatchTheCandleQueries()
    {
        using var db = OpenOptInDatabase();
        db.Database.Migrate();
        Assert.AreEqual(0, db.Database.GetPendingMigrations().Count());
        int instrumentId = 0;
        try
        {
            instrumentId = AddFixtureInstrument(db);
            HistoricalDataWriter.UpsertDaily(new[] { Candle(instrumentId, 123.123456m) });
            db.Database.Migrate();
            Assert.AreEqual(0, db.Database.GetPendingMigrations().Count());
            Assert.AreEqual(1, db.StocksHistoricalData.Count(x => x.InstrumentId == instrumentId));

            var indexes = db.Database.SqlQueryRaw<LiveIndexColumn>(@"
SELECT t.name AS TableName, i.name AS IndexName, c.name AS ColumnName,
       CAST(ic.key_ordinal AS int) AS KeyOrdinal, ic.is_included_column AS IsIncluded,
       i.is_unique AS IsUnique, COALESCE(i.filter_definition, '') AS FilterDefinition
FROM sys.indexes AS i
JOIN sys.tables AS t ON t.object_id = i.object_id
JOIN sys.schemas AS s ON s.schema_id = t.schema_id
JOIN sys.index_columns AS ic ON ic.object_id = i.object_id AND ic.index_id = i.index_id
JOIN sys.columns AS c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
WHERE s.name = 'dbo' AND t.name IN ('StocksHistoricalData', 'StocksIntradayData', 'KiteInstruments')")
                .ToList();
            AssertLiveIndex(indexes, "StocksHistoricalData", new[] { "InstrumentId", "TimeStamp" },
                new[] { "Open", "High", "Low", "Close", "Volume", "OI" }, true);
            AssertLiveIndex(indexes, "StocksHistoricalData", new[] { "TimeStamp", "InstrumentId" },
                new[] { "Open", "High", "Low", "Close" }, false);
            AssertLiveIndex(indexes, "StocksIntradayData", new[] { "InstrumentId", "Interval", "TimeStamp" },
                new[] { "Open", "High", "Low", "Close", "Volume", "OI" }, true);
            AssertLiveIndex(indexes, "KiteInstruments", new[] { "Exchange", "TradingSymbol" },
                Array.Empty<string>(), true);
            var token = AssertLiveIndex(indexes, "KiteInstruments", new[] { "InstrumentToken" },
                Array.Empty<string>(), true);
            string filter = token.FilterDefinition.Replace("[", "").Replace("]", "")
                .Replace("(", "").Replace(")", "").Replace(" ", "");
            Assert.AreEqual("IsActive=1", filter);
        }
        finally
        {
            CleanupFixture(db, instrumentId);
        }
    }

    [TestMethod]
    public void ConcurrentSqlServerWritersProduceOneCorrectedCandle()
    {
        using var db = OpenOptInDatabase();
        db.Database.Migrate();
        int instrumentId = 0;
        try
        {
            instrumentId = AddFixtureInstrument(db);
            int id = instrumentId;
            Task.WaitAll(
                Task.Run(() => HistoricalDataWriter.UpsertDaily(new[] { Candle(id, 123.123456m) })),
                Task.Run(() => HistoricalDataWriter.UpsertDaily(new[] { Candle(id, 124.654321m) })));
            var result = db.StocksHistoricalData.AsNoTracking().Single(x => x.InstrumentId == id);
            Assert.IsTrue(result.Close == 123.123456m || result.Close == 124.654321m);
            Assert.AreEqual(ulong.MaxValue, result.Volume);
            Assert.IsNull(result.OI);
        }
        finally
        {
            CleanupFixture(db, instrumentId);
        }
    }

    [TestMethod]
    public void SqlServerIntradayUpsertsPreservePrecisionIntervalsAndHistory()
    {
        using var db = OpenOptInDatabase();
        int instrumentId = 0;
        try
        {
            instrumentId = AddFixtureInstrument(db);
            var indiaTime = new DateTimeOffset(2026, 11, 27, 9, 15, 0, TimeSpan.FromMinutes(330));
            var created = new DateTime(2026, 11, 28, 1, 2, 3, DateTimeKind.Utc);
            StocksIntradayData NewCandle(string interval, DateTimeOffset timestamp, ulong? oi) => new()
            {
                InstrumentId = instrumentId, Interval = interval, TimeStamp = timestamp,
                Open = 123.123456m, High = 124.654321m, Low = 120.234567m,
                Close = 123.987654m, Volume = ulong.MaxValue, OI = oi, createdDateTime = created
            };

            HistoricalDataWriter.UpsertIntraday(new[]
            {
                NewCandle("5minute", indiaTime, ulong.MaxValue),
                NewCandle("15minute", indiaTime, 0)
            });
            var initial = db.StocksIntradayData.AsNoTracking()
                .Single(x => x.InstrumentId == instrumentId && x.Interval == "5minute");
            Assert.AreEqual((ulong?)ulong.MaxValue, initial.OI);

            var correction = NewCandle("5minute", indiaTime.ToUniversalTime(), null);
            correction.Close = 124.111111m;
            correction.createdDateTime = created.AddDays(1);
            HistoricalDataWriter.UpsertIntraday(new[] { correction });

            var candles = db.StocksIntradayData.AsNoTracking()
                .Where(x => x.InstrumentId == instrumentId).ToList();
            Assert.AreEqual(2, candles.Count);
            var five = candles.Single(x => x.Interval == "5minute");
            var fifteen = candles.Single(x => x.Interval == "15minute");
            Assert.AreEqual(indiaTime, five.TimeStamp);
            Assert.AreEqual(TimeSpan.Zero, five.TimeStamp.Offset);
            Assert.AreEqual(123.123456m, five.Open);
            Assert.AreEqual(124.654321m, five.High);
            Assert.AreEqual(120.234567m, five.Low);
            Assert.AreEqual(124.111111m, five.Close);
            Assert.AreEqual(123.987654m, fifteen.Close);
            Assert.AreEqual(ulong.MaxValue, five.Volume);
            Assert.AreEqual(ulong.MaxValue, fifteen.Volume);
            Assert.IsNull(five.OI);
            Assert.AreEqual((ulong?)0, fifteen.OI);
            Assert.AreEqual(created, five.createdDateTime);

            using (var deletion = new AppDbContext())
            {
                deletion.KiteInstruments.Remove(deletion.KiteInstruments.Single(x => x.Id == instrumentId));
                Assert.ThrowsException<DbUpdateException>(() => deletion.SaveChanges());
            }
            Assert.AreEqual(1, db.KiteInstruments.Count(x => x.Id == instrumentId));
            Assert.AreEqual(2, db.StocksIntradayData.Count(x => x.InstrumentId == instrumentId));
        }
        finally
        {
            CleanupFixture(db, instrumentId);
        }
    }

    private static AppDbContext OpenOptInDatabase()
    {
        if (Environment.GetEnvironmentVariable("MARKETDATA_SQL_TESTS") != "1")
            Assert.Inconclusive("Set MARKETDATA_SQL_TESTS=1 after the administrator bootstrap to enable local SQL Server integration checks.");
        var db = new AppDbContext();
        var connection = new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(db.Database.GetConnectionString());
        Assert.IsTrue(string.Equals(connection.InitialCatalog, "MarketData", StringComparison.OrdinalIgnoreCase));
        if (!db.Database.CanConnect())
        {
            db.Dispose();
            Assert.Inconclusive("The local MarketData database is unavailable; finish the administrator bootstrap before enabling these checks.");
        }
        var identity = db.Database.SqlQueryRaw<ServerIdentity>(@"
SELECT CONVERT(nvarchar(128), SERVERPROPERTY('ServerName')) AS ServerName,
       CONVERT(nvarchar(128), DB_NAME()) AS DatabaseName").Single();
        Assert.IsTrue(string.Equals(identity.ServerName, @"RINAI\SQLEXPRESS", StringComparison.OrdinalIgnoreCase),
            "Integration tests are restricted to the verified local RINAI\\SQLEXPRESS instance.");
        Assert.IsTrue(string.Equals(identity.DatabaseName, "MarketData", StringComparison.OrdinalIgnoreCase));
        return db;
    }

    private static int AddFixtureInstrument(AppDbContext db)
    {
        // Only this marked instrument and its candles are removed by cleanup; the database is never dropped.
        var token = -(long)Random.Shared.Next(1, int.MaxValue);
        var instrument = new KiteInstrument
        {
            Exchange = "TEST", TradingSymbol = "DBTEST_" + Guid.NewGuid().ToString("N"),
            Name = "MarketData integration test fixture", InstrumentToken = token,
            InstrumentType = "EQ", Segment = "TEST", IsActive = true
        };
        db.KiteInstruments.Add(instrument);
        db.SaveChanges();
        return instrument.Id;
    }

    private static StocksHistoricalData Candle(int instrumentId, decimal close) => new()
    {
        InstrumentId = instrumentId, TimeStamp = new DateTime(2026, 11, 27),
        Open = 120m, High = 160m, Low = 100m, Close = close, Volume = ulong.MaxValue, OI = null
    };

    private static void CleanupFixture(AppDbContext db, int instrumentId)
    {
        if (instrumentId <= 0) return;
        db.ChangeTracker.Clear();
        db.StocksHistoricalData.Where(x => x.InstrumentId == instrumentId).ExecuteDelete();
        db.StocksIntradayData.Where(x => x.InstrumentId == instrumentId).ExecuteDelete();
        db.KiteInstruments.Where(x => x.Id == instrumentId && x.Exchange == "TEST"
            && x.TradingSymbol.StartsWith("DBTEST_")).ExecuteDelete();
    }

    private static LiveIndexColumn AssertLiveIndex(List<LiveIndexColumn> all, string table,
        string[] keys, string[] includes, bool unique)
    {
        var match = all.Where(x => x.TableName == table).GroupBy(x => x.IndexName)
            .Single(group => group.Where(x => !x.IsIncluded && x.KeyOrdinal > 0)
                .OrderBy(x => x.KeyOrdinal).Select(x => x.ColumnName).SequenceEqual(keys));
        Assert.AreEqual(unique, match.First().IsUnique);
        CollectionAssert.AreEquivalent(includes, match.Where(x => x.IsIncluded)
            .Select(x => x.ColumnName).ToArray());
        return match.First();
    }

    private sealed class LiveIndexColumn
    {
        public string TableName { get; set; } = string.Empty;
        public string IndexName { get; set; } = string.Empty;
        public string ColumnName { get; set; } = string.Empty;
        public int KeyOrdinal { get; set; }
        public bool IsIncluded { get; set; }
        public bool IsUnique { get; set; }
        public string FilterDefinition { get; set; } = string.Empty;
    }

    private sealed class ServerIdentity
    {
        public string ServerName { get; set; } = string.Empty;
        public string DatabaseName { get; set; } = string.Empty;
    }
}
