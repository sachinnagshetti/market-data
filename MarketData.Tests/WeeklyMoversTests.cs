using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using KiteConnectSample.Analysers;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MarketData.Tests;

[TestClass]
public class WeeklyMoversTests
{
    private static readonly DateTime Monday = new(2026, 12, 7);
    private static WeeklyMoversConfig Config() => new() { SnapshotFrom = Monday, SnapshotTo = Monday.AddDays(4) };
    private static GreenWeeksCompany Company(int id = 1, decimal? cap = 1000m, bool eligible = true) => new()
    {
        InstrumentId = id, Symbol = "STOCK" + id, Name = "Company " + id, Exchange = "NSE",
        MarketCapInrCrore = cap, CapGroup = GreenWeeksEngine.ClassifyMarketCap(cap), BackfillEligible = eligible
    };
    private static GreenWeeksCandle Candle(int offset, decimal low, decimal high, int id = 1) =>
        new(id, Monday.AddDays(offset), (low + high) / 2m, high, low, (low + high) / 2m);
    private static WeeklyMoversStock Stock(params GreenWeeksCandle[] candles) =>
        WeeklyMoversEngine.Run(candles, new[] { Company() }, Config()).Stocks.Single();

    [TestMethod]
    public void OrderedMaximumRejectsGlobalHighBeforeGlobalLow()
    {
        var stock = Stock(Candle(0, 90m, 200m), Candle(1, 50m, 100m), Candle(2, 60m, 80m));
        Assert.AreEqual(60m, stock.MovePct);
        Assert.AreEqual("2026-12-08", stock.MinDate);
        Assert.AreEqual("2026-12-09", stock.MaxDate);
        Assert.AreEqual(50m, stock.MinPrice);
        Assert.AreEqual(80m, stock.MaxPrice);
        Assert.IsTrue(stock.IsCandidate);
    }

    [TestMethod]
    public void SameDayRangeDoesNotCreateAWinningMove()
    {
        var stock = Stock(Candle(0, 90m, 100m), Candle(1, 10m, 60m));
        Assert.IsTrue(stock.MovePct < 0);
        Assert.IsFalse(stock.IsCandidate);
        Assert.AreEqual("2026-12-07", stock.MinDate);
        Assert.AreEqual("2026-12-08", stock.MaxDate);
    }

    [TestMethod]
    public void SingleSessionAndNoHistoryRemainUnavailableRatherThanZero()
    {
        var result = WeeklyMoversEngine.Run(new[] { Candle(0, 10m, 100m) },
            new[] { Company(), Company(2), Company(3, eligible: false) }, Config());
        var single = result.Stocks.Single(s => s.InstrumentId == 1);
        Assert.AreEqual("insufficient_sessions", single.Status);
        Assert.IsNull(single.MovePct); Assert.IsNull(single.MinPrice); Assert.IsNull(single.MaxDate);
        Assert.IsFalse(single.IsCandidate);
        Assert.AreEqual("empty_history", result.Stocks.Single(s => s.InstrumentId == 2).Status);
        Assert.AreEqual("identity_hold", result.Stocks.Single(s => s.InstrumentId == 3).Status);
    }

    [TestMethod]
    public void EqualBestPairsUseEarliestHighAndEarliestEqualLow()
    {
        var stock = Stock(Candle(0, 50m, 70m), Candle(1, 50m, 100m), Candle(2, 50m, 100m));
        Assert.AreEqual(100m, stock.MovePct);
        Assert.AreEqual("2026-12-07", stock.MinDate); Assert.AreEqual("2026-12-08", stock.MaxDate);
    }

    [TestMethod]
    public void UnsortedInputProducesTheSameOrderedPairAndDailySequence()
    {
        var stock = Stock(Candle(2, 70m, 100m), Candle(0, 50m, 70m), Candle(1, 60m, 80m));
        Assert.AreEqual(100m, stock.MovePct);
        CollectionAssert.AreEqual(new[] { "2026-12-07", "2026-12-08", "2026-12-09" }, stock.Daily.Select(d => d.Date).ToArray());
    }

    [TestMethod]
    public void MissingObservedExchangeSessionsStayExplicitWithPartialOrderedRise()
    {
        var result = WeeklyMoversEngine.Run(new[] { Candle(0, 50m, 60m), Candle(2, 60m, 100m),
            Candle(0, 50m, 60m, 2), Candle(1, 50m, 60m, 2), Candle(2, 50m, 60m, 2) },
            new[] { Company(), Company(2) }, Config());
        var partial = result.Stocks.Single(s => s.InstrumentId == 1);
        Assert.AreEqual("partial_history", partial.Status);
        Assert.AreEqual(3, partial.ExpectedSessions);
        CollectionAssert.AreEqual(new[] { "2026-12-08" }, partial.MissingDates);
        Assert.AreEqual(100m, partial.MovePct);
        Assert.IsTrue(partial.IsCandidate);
        Assert.AreEqual(1, result.Coverage.StatusCounts["partial_history"]);
    }

    [TestMethod]
    public void CalendarsAreExchangeSpecific()
    {
        var bse = Company(2); bse.Exchange = "BSE";
        var result = WeeklyMoversEngine.Run(new[] { Candle(0, 10m, 11m), Candle(1, 10m, 11m),
            Candle(0, 10m, 11m, 2), Candle(2, 10m, 11m, 2) }, new[] { Company(), bse }, Config());
        Assert.IsTrue(result.Stocks.All(s => s.MissingDates.Length == 0));
    }

    [DataTestMethod]
    [DataRow(100000, "large")]
    [DataRow(99999, "mid")]
    [DataRow(20000, "mid")]
    [DataRow(19999, "small")]
    [DataRow(2000, "small")]
    [DataRow(1999, "micro")]
    [DataRow(0, "unknown")]
    public void MarketCapBoundariesUseExistingSavedSnapshotRules(int value, string expected)
    {
        var result = WeeklyMoversEngine.Run(Array.Empty<GreenWeeksCandle>(), new[] { Company(cap: value) }, Config());
        Assert.AreEqual(expected, result.Stocks.Single().CapGroup);
        Assert.AreEqual(5m, result.DefaultThresholds["large"]);
        Assert.AreEqual(10m, result.DefaultThresholds["mid"]);
        Assert.AreEqual(10m, result.DefaultThresholds["small"]);
        Assert.AreEqual(15m, result.DefaultThresholds["micro"]);
    }

    [TestMethod]
    public void RejectsDuplicateUnknownHeldAndInvalidOhlcRows()
    {
        Assert.ThrowsExactly<ArgumentException>(() => Stock(Candle(0, 10m, 20m), Candle(0, 11m, 21m)));
        Assert.ThrowsExactly<ArgumentException>(() => Stock(Candle(0, 10m, 20m, 2)));
        Assert.ThrowsExactly<ArgumentException>(() => WeeklyMoversEngine.Run(new[] { Candle(0, 10m, 20m) }, new[] { Company(eligible: false) }, Config()));
        Assert.ThrowsExactly<ArgumentException>(() => Stock(Candle(0, 0m, 20m)));
        Assert.ThrowsExactly<ArgumentException>(() => Stock(new GreenWeeksCandle(1, Monday, 5m, 4m, 3m, 5m)));
    }

    [TestMethod]
    public void RejectsOutsideDatesAndCrossWeekConfigurations()
    {
        Assert.ThrowsExactly<ArgumentException>(() => Stock(Candle(-1, 10m, 20m)));
        Assert.ThrowsExactly<ArgumentException>(() => Stock(Candle(5, 10m, 20m)));
        Assert.ThrowsExactly<ArgumentException>(() => WeeklyMoversEngine.Run(Array.Empty<GreenWeeksCandle>(), new[] { Company() }, new() { SnapshotFrom = Monday.AddDays(1), SnapshotTo = Monday.AddDays(4) }));
        Assert.ThrowsExactly<ArgumentException>(() => WeeklyMoversEngine.Run(Array.Empty<GreenWeeksCandle>(), new[] { Company() }, new() { SnapshotFrom = Monday, SnapshotTo = Monday.AddDays(7) }));
    }

    [TestMethod]
    public void NonpositiveAndUnknownCapsStayDistinctAndRanksAreDeterministic()
    {
        var companies = new[] { Company(1, null), Company(2, 2000m), Company(3, 100000m) };
        var result = WeeklyMoversEngine.Run(companies.SelectMany(c => new[] { Candle(0, 50m, 60m, c.InstrumentId), Candle(1, 60m, 100m, c.InstrumentId) }), companies, Config());
        CollectionAssert.AreEqual(new[] { 1, 2, 3 }, result.Stocks.Select(s => s.InstrumentId).ToArray());
        Assert.AreEqual("unknown", result.Stocks[0].CapGroup);
        Assert.IsNull(result.Stocks[0].MarketCapInrCrore);
    }

    [TestMethod]
    public void FrozenRunnerReplaysWithoutSqlAndRetainsDateOnlyOutput()
    {
        WithFixture(directory =>
        {
            WeeklyMoversQueryRunner.Run(directory);
            using var summary = JsonDocument.Parse(File.ReadAllText(Path.Combine(directory, "summary.json")));
            Assert.AreEqual("2026-12-07", summary.RootElement.GetProperty("week_from").GetString());
            var stock = summary.RootElement.GetProperty("stocks")[0];
            Assert.AreEqual(20m, stock.GetProperty("move_pct").GetDecimal());
            Assert.AreEqual("2026-12-07", stock.GetProperty("min_date").GetString());
            Assert.AreEqual("2026-12-08", stock.GetProperty("max_date").GetString());
            Assert.ThrowsExactly<IOException>(() => WeeklyMoversQueryRunner.Run(directory));
        });
    }

    [DataTestMethod]
    [DataRow("snapshot")]
    [DataRow("companies")]
    [DataRow("bounds")]
    [DataRow("count")]
    public void FrozenRunnerRejectsTamperedInputsBeforeSql(string kind)
    {
        WithFixture(directory =>
        {
            if (kind == "snapshot") File.AppendAllText(Path.Combine(directory, "candles.csv.gz"), "changed");
            if (kind == "companies") File.AppendAllText(Path.Combine(directory, "companies.json"), " ");
            if (kind is "bounds" or "count")
            {
                var file = Path.Combine(directory, "snapshot.json");
                var text = File.ReadAllText(file);
                File.WriteAllText(file, kind == "bounds" ? text.Replace("2026-12-11", "2026-12-10") : text.Replace("\"row_count\":2", "\"row_count\":3"));
            }
            Assert.ThrowsExactly<InvalidDataException>(() => WeeklyMoversQueryRunner.Run(directory));
            Assert.IsFalse(File.Exists(Path.Combine(directory, "summary.json")));
        });
    }

    private static void WithFixture(Action<string> action)
    {
        var basePath = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar);
        var directory = Path.Combine(basePath, "dreamalpha-weekly-movers-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            File.WriteAllText(Path.Combine(directory, "query.json"), "{\"snapshot_from\":\"2026-12-07\",\"snapshot_to\":\"2026-12-11\"}");
            File.WriteAllText(Path.Combine(directory, "companies.json"), "[{\"instrument_id\":1,\"instrument_token\":100,\"exchange_token\":200,\"symbol\":\"TEST\",\"name\":\"Test\",\"exchange\":\"NSE\",\"backfill_eligible\":true,\"market_cap_inr_crore\":100000,\"cap_group\":\"large\"}]");
            var snapshot = Path.Combine(directory, "candles.csv.gz");
            using (var file = File.Create(snapshot))
            using (var gzip = new GZipStream(file, CompressionLevel.Optimal))
            using (var writer = new StreamWriter(gzip, new UTF8Encoding(false)))
                writer.Write("instrument_id,date,open,high,low,close\n1,2026-12-07,105,110,100,105\n1,2026-12-08,110,120,105,115\n");
            string Hash(string file) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file))).ToLowerInvariant();
            File.WriteAllText(Path.Combine(directory, "snapshot.json"), JsonSerializer.Serialize(new
            {
                producer = "DreamAlpha.WeeklyMovers.ReadOnlySnapshot/v1", gzip_sha256 = Hash(snapshot),
                companies_sha256 = Hash(Path.Combine(directory, "companies.json")),
                requested_from = "2026-12-07", requested_to = "2026-12-11", row_count = 2
            }));
            action(directory);
        }
        finally
        {
            var absolute = Path.GetFullPath(directory);
            if (!absolute.StartsWith(basePath + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
                !Path.GetFileName(absolute).StartsWith("dreamalpha-weekly-movers-test-", StringComparison.Ordinal))
                throw new InvalidOperationException("Temporary fixture cleanup target is outside the owned test directory.");
            Directory.Delete(absolute, recursive: true);
        }
    }
}
