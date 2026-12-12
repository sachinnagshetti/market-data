using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CsvHelper;
using KiteConnectSample;
using KiteConnectSample.Helpers;
using KiteConnectSample.Models;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MarketData.Tests;

[TestClass]
public class InstrumentMasterImportTests
{
    [TestMethod]
    public void SavedMasterImportVerifiesCommittedMetadataAndExportsStableKeys()
    {
        using var fixture = new ImportFixture();
        var sourceHash = fixture.SourceHash();
        var report = InstrumentMasterImport.Run(fixture.SourcePath, true, fixture.CreateContext);
        Assert.AreEqual("passed", report.Status);
        Assert.AreEqual(2, report.SourceRows);
        Assert.AreEqual(2, report.Inserted);
        Assert.AreEqual(2, report.VerifiedSourceRows);
        Assert.AreEqual(2, report.SqlActiveRows);
        Assert.AreEqual(sourceHash, report.SourceSha256);
        Assert.AreEqual(sourceHash, fixture.SourceHash());
        Assert.AreEqual(0L, report.DailyCandlesBefore);
        Assert.AreEqual(0L, report.DailyCandlesAfter);
        Assert.AreEqual(0L, report.IntradayCandlesBefore);
        Assert.AreEqual(0L, report.IntradayCandlesAfter);
        Assert.AreEqual(100L, report.MinimumInstrumentToken);
        Assert.AreEqual(200L, report.MaximumInstrumentToken);
        Assert.AreEqual(2, report.SourceGroups.Count);
        using var reader = File.OpenText(report.InstrumentKeysPath);
        using var csv = new CsvReader(reader, CultureInfo.InvariantCulture);
        Assert.IsTrue(csv.Read());
        csv.ReadHeader();
        CollectionAssert.Contains(csv.HeaderRecord!, "InstrumentId");
        CollectionAssert.Contains(csv.HeaderRecord!, "TickSize");
        CollectionAssert.Contains(csv.HeaderRecord!, "Strike");
        int rows = 0;
        while (csv.Read())
        {
            Assert.IsTrue(csv.GetField<int>("InstrumentId") > 0);
            if (csv.GetField<string>("TradingSymbol") == "INFY")
            {
                Assert.AreEqual("Infosys, Limited", csv.GetField<string>("Name"));
                Assert.AreEqual(0.000001m, csv.GetField<decimal>("TickSize"));
            }
            rows++;
        }
        Assert.AreEqual(2, rows);
        var json = JsonSerializer.Deserialize<InstrumentMasterImportReport>(File.ReadAllText(fixture.ReportPath))!;
        Assert.AreEqual("passed", json.Status);
        Assert.AreEqual(report.InstrumentKeysSha256, json.InstrumentKeysSha256);
        Assert.IsFalse(File.Exists(Path.Combine(fixture.DirectoryPath, ".instrument-import.lock")));
    }

    [TestMethod]
    public void RepeatedImportPreservesStableIdsAndOverwritesOnlyOwnedOutputs()
    {
        using var fixture = new ImportFixture();
        InstrumentMasterImport.Run(fixture.SourcePath, true, fixture.CreateContext);
        using var beforeContext = fixture.CreateContext();
        var before = beforeContext.KiteInstruments.AsNoTracking().OrderBy(i => i.Id).Select(i => i.Id).ToArray();
        var second = InstrumentMasterImport.Run(fixture.SourcePath, true, fixture.CreateContext);
        Assert.AreEqual(0, second.Inserted);
        Assert.AreEqual(2, second.Updated);
        using var afterContext = fixture.CreateContext();
        CollectionAssert.AreEqual(before, afterContext.KiteInstruments.AsNoTracking().OrderBy(i => i.Id).Select(i => i.Id).ToArray());
    }

    [TestMethod]
    public void UnownedOutputOrExistingWriterLockPreventsImport()
    {
        using var fixture = new ImportFixture();
        var keys = Path.Combine(fixture.DirectoryPath, "instrument-keys.csv");
        File.WriteAllText(keys, "user file");
        Assert.ThrowsExactly<IOException>(() => InstrumentMasterImport.Run(fixture.SourcePath, true, fixture.CreateContext));
        using var context = fixture.CreateContext();
        Assert.AreEqual(0, context.KiteInstruments.Count());
        Assert.AreEqual("user file", File.ReadAllText(keys));
        File.Delete(keys);
        var runLock = Path.Combine(fixture.DirectoryPath, ".instrument-import.lock");
        File.WriteAllText(runLock, "existing writer");
        Assert.ThrowsExactly<IOException>(() => InstrumentMasterImport.Run(fixture.SourcePath, true, fixture.CreateContext));
        Assert.AreEqual("existing writer", File.ReadAllText(runLock));
        Assert.AreEqual(0, context.KiteInstruments.Count());
    }

    [TestMethod]
    public void VerificationFailureReportsFailedAndPreservesCommittedRowsAndRawSource()
    {
        using var fixture = new ImportFixture();
        var sourceHash = fixture.SourceHash();
        int contextsCreated = 0;
        AppDbContext CreateContext()
        {
            var context = fixture.CreateContext();
            if (++contextsCreated == 2)
            {
                context.KiteInstruments.Single(i => i.TradingSymbol == "INFY").Name = "tampered after commit";
                context.SaveChanges();
                context.ChangeTracker.Clear();
            }
            return context;
        }
        Assert.ThrowsExactly<InvalidOperationException>(() => InstrumentMasterImport.Run(fixture.SourcePath, true, CreateContext));
        var report = JsonSerializer.Deserialize<InstrumentMasterImportReport>(File.ReadAllText(fixture.ReportPath))!;
        Assert.AreEqual("failed", report.Status);
        Assert.IsTrue(report.DatabaseCommitSucceeded);
        Assert.AreEqual(1, report.MetadataMismatchCount);
        Assert.IsTrue(report.VerificationErrors.Count > 0);
        Assert.AreEqual(sourceHash, fixture.SourceHash());
        using var verification = fixture.CreateContext();
        Assert.AreEqual(2, verification.KiteInstruments.Count());
        Assert.AreEqual("tampered after commit", verification.KiteInstruments.Single(i => i.TradingSymbol == "INFY").Name);
    }

    [TestMethod]
    public void DefaultSubsetModeDoesNotInactivateUnrelatedRowsButExplicitCompleteSnapshotDoes()
    {
        using var fixture = new ImportFixture();
        using (var context = fixture.CreateContext())
        {
            context.KiteInstruments.Add(new KiteInstrument { Exchange = "NSE", TradingSymbol = "OLD", Name = "Old", InstrumentToken = 999, InstrumentType = "EQ", Segment = "NSE" });
            context.SaveChanges();
        }
        var subset = InstrumentMasterImport.Run(fixture.SourcePath, contextFactory: fixture.CreateContext);
        Assert.AreEqual(3, subset.SqlActiveRows);
        Assert.AreEqual(0, subset.Inactivated);
        Assert.AreEqual("supplied instrument subset", subset.Scope);
        var complete = InstrumentMasterImport.Run(fixture.SourcePath, true, fixture.CreateContext);
        Assert.AreEqual(2, complete.SqlActiveRows);
        Assert.AreEqual(1, complete.SqlInactiveRows);
        Assert.AreEqual(1, complete.Inactivated);
        Assert.AreEqual(3, complete.SqlRows);
    }

    [TestMethod]
    public void MetadataComparisonChecksEveryProviderColumn()
    {
        using var fixture = new ImportFixture();
        IReadOnlyList<KiteInstrument> Parse()
        {
            using var reader = File.OpenText(fixture.SourcePath);
            return ZerodhaInstrumentsReader.ParseCsv(reader);
        }
        var expected = Parse()[0];
        var mutations = new Action<KiteInstrument>[]
        {
            i => i.InstrumentToken++, i => i.ExchangeToken++, i => i.TradingSymbol += "X", i => i.Name += "X",
            i => i.LastPrice += 0.000001m, i => i.Expiry = new DateTime(2026, 12, 31), i => i.Strike += 0.000001m,
            i => i.TickSize += 0.000001m, i => i.LotSize++, i => i.InstrumentType += "X", i => i.Segment += "X", i => i.Exchange += "X"
        };
        Assert.IsTrue(InstrumentMasterImport.MetadataEqual(expected, Parse()[0]));
        foreach (var mutate in mutations)
        {
            var actual = Parse()[0];
            mutate(actual);
            Assert.IsFalse(InstrumentMasterImport.MetadataEqual(expected, actual));
        }
    }

    [TestMethod]
    public void ImportReportRecordsExplicitCompleteRetirementAndPreservedCandleCounts()
    {
        using var fixture = new ImportFixture();
        int oldId;
        using (var seed = fixture.CreateContext())
        {
            var old = new KiteInstrument { Exchange = "NSE", TradingSymbol = "OLD", Name = "Old identity", InstrumentToken = 100, ExchangeToken = 1, Segment = "NSE", InstrumentType = "EQ" };
            seed.KiteInstruments.Add(old);
            seed.SaveChanges();
            oldId = old.Id;
            seed.StocksHistoricalData.Add(new StocksHistoricalData { InstrumentId = oldId, TimeStamp = new DateTime(2026, 11, 20), Open = 1, High = 2, Low = 1, Close = 2, Volume = 42 });
            seed.SaveChanges();
        }
        var report = InstrumentMasterImport.Run(fixture.SourcePath, true, fixture.CreateContext, retireMissingIdentities: true);
        Assert.AreEqual("passed", report.Status);
        Assert.IsTrue(report.RetireMissingIdentities);
        Assert.AreEqual(1, report.RetiredMissingIdentities);
        Assert.AreEqual(1, report.Inactivated);
        Assert.AreEqual(1L, report.DailyCandlesBefore);
        Assert.AreEqual(1L, report.DailyCandlesAfter);
        Assert.AreEqual(3, report.SqlRows);
        Assert.AreEqual(2, report.SqlActiveRows);
        var savedReport = JsonSerializer.Deserialize<InstrumentMasterImportReport>(File.ReadAllText(fixture.ReportPath))!;
        Assert.IsTrue(savedReport.RetireMissingIdentities);
        Assert.AreEqual(1, savedReport.RetiredMissingIdentities);
        using var verification = fixture.CreateContext();
        Assert.IsFalse(verification.KiteInstruments.Single(i => i.Id == oldId).IsActive);
        Assert.AreEqual(oldId, verification.StocksHistoricalData.Single().InstrumentId);
        Assert.AreNotEqual(oldId, verification.KiteInstruments.Single(i => i.TradingSymbol == "INFY").Id);
    }

    [TestMethod]
    public void ImportRetirementWithoutCompleteFlagDoesNotWriteOutputsOrSql()
    {
        using var fixture = new ImportFixture();
        Assert.ThrowsExactly<ArgumentException>(() => InstrumentMasterImport.Run(fixture.SourcePath, contextFactory: fixture.CreateContext, retireMissingIdentities: true));
        Assert.IsFalse(File.Exists(fixture.ReportPath));
        using var context = fixture.CreateContext();
        Assert.AreEqual(0, context.KiteInstruments.Count());
    }

    private sealed class ImportFixture : IDisposable
    {
        private readonly SqliteConnection connection = new("Data Source=:memory:");
        public string DirectoryPath { get; } = Path.Combine(Path.GetTempPath(), "MarketData-import-test-" + Guid.NewGuid().ToString("N"));
        public string SourcePath => Path.Combine(DirectoryPath, "instruments.csv");
        public string ReportPath => Path.Combine(DirectoryPath, "import-verification.json");
        public ImportFixture()
        {
            Directory.CreateDirectory(DirectoryPath);
            File.WriteAllText(SourcePath,
                "instrument_token,exchange_token,tradingsymbol,name,last_price,expiry,strike,tick_size,lot_size,instrument_type,segment,exchange\n" +
                "100,1,INFY,\"Infosys, Limited\",12.345678,,,0.000001,1,EQ,NSE,NSE\n" +
                "200,2,ACME,Acme,22,,,0.05,1,EQ,BSE,BSE\n", new UTF8Encoding(false));
            connection.Open();
            using var context = CreateContext();
            context.Database.EnsureCreated();
        }
        public AppDbContext CreateContext() => new(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connection).Options);
        public string SourceHash() => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(SourcePath))).ToLowerInvariant();
        public void Dispose()
        {
            connection.Dispose();
            Directory.Delete(DirectoryPath, recursive: true);
        }
    }
}
