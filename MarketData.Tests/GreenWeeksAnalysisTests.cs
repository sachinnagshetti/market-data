using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using KiteConnectSample.Analysers;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MarketData.Tests;

[TestClass]
public class GreenWeeksAnalysisTests
{
    private static readonly DateTime Start = new(2023, 12, 4);
    private static readonly DateTime End = new(2026, 12, 4);
    private static readonly DateTime PatternMonday = new(2024, 3, 11);

    private static GreenWeeksConfig Config(DateTime? end = null) => new()
    {
        SnapshotFrom = Start, SnapshotTo = end ?? End, SignalFrom = new(2024, 3, 1),
        SignalTo = new(2026, 9, 30), BootstrapDraws = 40, BootstrapSeed = 42
    };
    private static GreenWeeksCompany Company(int id = 1, decimal? cap = 1000m) => new()
    {
        InstrumentId = id, Symbol = $"STOCK{id}", Name = $"Stock {id}", Exchange = "NSE", MarketCapInrCrore = cap,
        CapGroup = GreenWeeksEngine.ClassifyMarketCap(cap)
    };
    private static List<GreenWeeksCandle> Days(int id = 1, DateTime? to = null)
    {
        var rows = new List<GreenWeeksCandle>();
        for (var date = Start; date <= (to ?? End); date = date.AddDays(1))
            if (date.DayOfWeek != DayOfWeek.Saturday && date.DayOfWeek != DayOfWeek.Sunday)
                rows.Add(new(id, date, 100m, 104m, 99m, 100m));
        return rows;
    }
    private static void Green(List<GreenWeeksCandle> rows, int weeks = 4, DateTime? first = null)
    {
        var monday = first ?? PatternMonday;
        for (var w = 0; w < weeks; w++)
        {
            var friday = monday.AddDays(7 * w + 4);
            var index = rows.FindIndex(r => r.Date == friday);
            rows[index] = rows[index] with { Close = 103m };
        }
    }
    private static GreenWeeksAnalysisResult Run(List<GreenWeeksCandle> rows, GreenWeeksConfig? config = null,
        params GreenWeeksCompany[] companies) => GreenWeeksEngine.Run(rows,
            companies.Length == 0 ? new[] { Company() } : companies, config ?? Config());

    [TestMethod]
    public void FirstFourthWeekOnlyAndNewStreakAfterDoji()
    {
        var rows = Days();
        Green(rows, 6);
        Green(rows, 4, PatternMonday.AddDays(7 * 7));
        var result = Run(rows);
        Assert.AreEqual(2, result.Events.Count);
        Assert.AreEqual(PatternMonday.AddDays(25), result.Events[0].SignalDate);
        Assert.AreEqual(PatternMonday.AddDays(74), result.Events[1].SignalDate);
        Assert.AreEqual(270, result.Cells.Count);
    }

    [TestMethod]
    public void StreakBeforeSignalFromIsCountedButNotReissuedInsideRange()
    {
        var rows = Days();
        Green(rows, 6, new DateTime(2024, 1, 29));
        Assert.AreEqual(0, Run(rows).Events.Count);
        rows = Days(); Green(rows, 4, new DateTime(2024, 2, 19));
        var e = Run(rows).Events.Single();
        Assert.AreEqual(new DateTime(2024, 2, 19), e.PatternStart);
        Assert.AreEqual(new DateTime(2024, 3, 15), e.SignalDate);
    }

    [TestMethod]
    public void MarketHolidayUsesLastAvailableWeekday()
    {
        var rows = Days();
        Green(rows);
        var friday = PatternMonday.AddDays(25);
        rows.RemoveAll(r => r.Date == friday);
        var thursday = rows.FindIndex(r => r.Date == friday.AddDays(-1));
        rows[thursday] = rows[thursday] with { Close = 103m };
        var result = Run(rows);
        Assert.AreEqual(1, result.Events.Count);
        Assert.AreEqual(friday.AddDays(-1), result.Events[0].SignalDate);
        Assert.AreEqual(friday.AddDays(3), result.Events[0].Outcomes["3"].EntryDate);
    }

    [TestMethod]
    public void MissingWholeWeekCannotBridgeGreenStreak()
    {
        var rows = Days();
        Green(rows, 5);
        rows.RemoveAll(r => r.Date >= PatternMonday.AddDays(14) && r.Date <= PatternMonday.AddDays(18));
        var marketCalendar = Days(2);
        rows.AddRange(marketCalendar);
        var result = Run(rows, null, Company(), Company(2));
        Assert.AreEqual(0, result.Events.Count);
        Assert.IsTrue(result.Coverage.Companies.Single(c => c.InstrumentId == 1).IncompleteWeeks > 0);
    }

    [TestMethod]
    public void PartialInitialAndFinalWeeksDoNotCount()
    {
        var from = new DateTime(2024, 3, 12);
        var to = new DateTime(2024, 4, 4);
        var rows = Days(to: to);
        Green(rows, 3);
        var thursday = rows.FindIndex(r => r.Date == to);
        rows[thursday] = rows[thursday] with { Close = 103m };
        rows.RemoveAll(r => r.Date < from);
        var config = Config(to); config.SnapshotFrom = from;
        Assert.AreEqual(0, Run(rows, config).Events.Count);
    }

    [TestMethod]
    public void EntireHighLowRangeIncludesPatternAndUsesLowAsDenominator()
    {
        var rows = Days(); Green(rows);
        var highIndex = rows.FindIndex(r => r.Date == PatternMonday.AddDays(8));
        rows[highIndex] = rows[highIndex] with { High = 120m, Low = 100m };
        var e = Run(rows).Events.Single();
        Assert.AreEqual("complete", e.Lookbacks["3"].Status);
        Assert.AreEqual(100m * (120m / 99m - 1m), e.Lookbacks["3"].RangePct);
        Assert.AreEqual("insufficient_history", e.Lookbacks["6"].Status);
        Assert.AreEqual("insufficient_history", e.Lookbacks["12"].Status);
    }

    [TestMethod]
    public void LookbackIncludesBothEndpointsAndExcludesPriorDay()
    {
        var rows = Days(); Green(rows);
        var start = PatternMonday.AddDays(25).AddMonths(-3);
        var first = rows.FindIndex(r => r.Date == start);
        var previous = rows.FindIndex(r => r.Date == start.AddDays(-1));
        rows[first] = rows[first] with { Low = 50m, High = 150m };
        rows[previous] = rows[previous] with { Low = 1m, High = 1000m };
        Assert.AreEqual(200m, Run(rows).Events.Single().Lookbacks["3"].RangePct);
    }

    [TestMethod]
    public void EntryIsNextSessionAndReturnIsEndingCloseNotMaximum()
    {
        var rows = Days(); Green(rows);
        var signal = PatternMonday.AddDays(25);
        var entry = signal.AddDays(3);
        var entryIndex = rows.FindIndex(r => r.Date == entry);
        rows[entryIndex] = rows[entryIndex] with { Open = 110m, High = 112m, Close = 110m };
        var peak = rows.FindIndex(r => r.Date == entry.AddDays(1));
        rows[peak] = rows[peak] with { High = 200m, Close = 150m };
        var exitIndex = rows.FindIndex(r => r.Date == entry.AddMonths(3));
        rows[exitIndex] = rows[exitIndex] with { Close = 121m, High = 122m };
        var e = Run(rows).Events.Single();
        var outcome = e.Outcomes["3"];
        Assert.AreEqual(entry, outcome.EntryDate);
        Assert.AreEqual(110m, outcome.EntryPrice);
        Assert.AreEqual("mature", outcome.Status);
        Assert.AreEqual(10m, outcome.ReturnPct);
        Assert.AreEqual(100m * (200m / 110m - 1m), outcome.MfePct);
        Assert.IsTrue(outcome.MaePct < 0);
        Assert.IsTrue(outcome.MaxDrawdownPct < -30m);
    }

    [TestMethod]
    public void WeekendTargetRollsToNextExchangeSessionAndSpecialEntrySessionIsUsed()
    {
        var rows = Days(); Green(rows);
        var saturdayEntry = PatternMonday.AddDays(26);
        rows.Add(new(1, saturdayEntry, 100m, 104m, 99m, 100m));
        var result = Run(rows);
        var o = result.Events.Single().Outcomes["3"];
        Assert.AreEqual(saturdayEntry, o.EntryDate);
        Assert.AreEqual(new DateTime(2024, 7, 6), o.TargetDate);
        Assert.AreEqual(new DateTime(2024, 7, 8), o.ExitDate);
    }

    [TestMethod]
    public void ImmatureFutureRemainsPendingWithNullReturn()
    {
        var to = new DateTime(2024, 6, 28);
        var rows = Days(to: to); Green(rows);
        var result = Run(rows, Config(to));
        var e = result.Events.Single();
        Assert.AreEqual("pending", e.Outcomes["3"].Status);
        Assert.IsNull(e.Outcomes["3"].ReturnPct);
        var cell = result.Cells.Single(c => c.CapGroup == "all" && c.LookbackMonths == 3 && c.ThresholdPct == 10 && c.HorizonMonths == 3);
        Assert.AreEqual(1, cell.PendingCount);
        Assert.AreEqual(0, cell.MatureCount);
        Assert.IsNull(cell.WinRatePct);
    }

    [TestMethod]
    public void MissingLookbackSessionIsExplicitAndCannotQualify()
    {
        var rows = Days(); Green(rows);
        rows.RemoveAll(r => r.Date == new DateTime(2024, 2, 1));
        rows.AddRange(Days(2));
        var result = Run(rows, null, Company(), Company(2));
        var e = result.Events.Single();
        Assert.AreEqual("missing_sessions", e.Lookbacks["3"].Status);
        Assert.IsNull(e.Lookbacks["3"].RangePct);
        Assert.AreEqual(1, e.Lookbacks["3"].MissingSessions);
        Assert.IsTrue(result.Cells.Where(c => c.CapGroup == "all").All(c => c.MatureCount == 0));
    }

    [TestMethod]
    public void MissingEntryEndpointAndIntermediateSessionAreSeparate()
    {
        var rows = Days(); Green(rows);
        var signal = PatternMonday.AddDays(25);
        var entry = signal.AddDays(3);
        rows.RemoveAll(r => r.Date == entry);
        rows.AddRange(Days(2));
        Assert.AreEqual("missing_entry", Run(rows, null, Company(), Company(2)).Events.Single().Outcomes["3"].Status);

        rows = Days(); Green(rows);
        rows.RemoveAll(r => r.Date == entry.AddMonths(3)); rows.AddRange(Days(2));
        var endpoint = Run(rows, null, Company(), Company(2)).Events.Single().Outcomes["3"];
        Assert.AreEqual("missing_endpoint", endpoint.Status); Assert.IsNull(endpoint.ReturnPct);

        rows = Days(); Green(rows);
        rows.RemoveAll(r => r.Date == entry.AddDays(2)); rows.AddRange(Days(2));
        var gap = Run(rows, null, Company(), Company(2)).Events.Single().Outcomes["3"];
        Assert.AreEqual("missing_sessions", gap.Status); Assert.IsNull(gap.ReturnPct);
    }

    [TestMethod]
    public void ThresholdsAreInclusiveAndCumulative()
    {
        var rows = Days().Select(r => r with { High = 110m, Low = 100m }).ToList(); Green(rows);
        var result = Run(rows);
        var cells = result.Cells.Where(c => c.CapGroup == "all" && c.LookbackMonths == 3 && c.HorizonMonths == 3).ToArray();
        Assert.IsTrue(cells.All(c => c.EligibleEvents == 1));
        Assert.IsTrue(cells.All(c => c.MatureCount == 1));
        Assert.AreEqual(0m, result.Events.Single().Outcomes["3"].ReturnPct);
        Assert.IsTrue(cells.All(c => c.ZeroCount == 1));
    }

    [DataTestMethod]
    [DataRow("0", -1)] [DataRow("5", 0)] [DataRow("5.000001", 1)]
    [DataRow("-5", 0)] [DataRow("-100", 19)] [DataRow("200", 39)] [DataRow("200.000001", 40)]
    public void ExactReturnBinBoundaries(string value, int expected) => Assert.AreEqual(expected,
        GreenWeeksEngine.ReturnBin(decimal.Parse(value, System.Globalization.CultureInfo.InvariantCulture)));

    [DataTestMethod]
    [DataRow("0", "unknown")] [DataRow("499", "micro")] [DataRow("1999.99", "micro")]
    [DataRow("2000", "small")] [DataRow("20000", "mid")] [DataRow("100000", "large")]
    public void CapBoundaries(string value, string expected) => Assert.AreEqual(expected,
        GreenWeeksEngine.ClassifyMarketCap(decimal.Parse(value, System.Globalization.CultureInfo.InvariantCulture)));

    [TestMethod]
    public void BaselineUsesSameDatesCohortAndRangeWithoutGreenRequirement()
    {
        var rows = Days(); Green(rows);
        var second = Days(2);
        var exit = second.FindIndex(r => r.Date == PatternMonday.AddDays(28).AddMonths(3));
        second[exit] = second[exit] with { Close = 103m };
        rows.AddRange(second);
        var result = Run(rows, null, Company(), Company(2));
        var c = result.Cells.Single(c => c.CapGroup == "micro" && c.LookbackMonths == 3 && c.ThresholdPct == 10m && c.HorizonMonths == 3);
        Assert.AreEqual(1, c.MatureCount);
        Assert.AreEqual(2, c.Baseline.MatureCount);
        Assert.AreEqual(50d, c.Baseline.WinRatePct);
        Assert.AreEqual(c.MatureCount, c.GainBins.Sum() + c.LossBins.Sum() + c.ZeroCount);
    }

    [TestMethod]
    public void BootstrapAndOutputAreDeterministicAndUnknownIsIncluded()
    {
        var rows = Days(); Green(rows); var second = Days(2); Green(second); rows.AddRange(second);
        var companySet = new[] { Company(), Company(2, null) };
        var first = Run(rows, null, companySet);
        var again = Run(rows.AsEnumerable().Reverse().ToList(), null, companySet.Reverse().ToArray());
        Assert.AreEqual(JsonSerializer.Serialize(first), JsonSerializer.Serialize(again));
        var all = first.Cells.Single(c => c.CapGroup == "all" && c.LookbackMonths == 3 && c.ThresholdPct == 10m && c.HorizonMonths == 3);
        Assert.IsNotNull(all.WinRateCi.LowerPct);
        Assert.IsTrue(all.LimitedEvidence);
        Assert.AreEqual(1, first.Cells.Single(c => c.CapGroup == "unknown" && c.LookbackMonths == 3 && c.ThresholdPct == 10m && c.HorizonMonths == 3).MatureCount);
    }

    [TestMethod]
    public void HoldsAndEmptyCompaniesStayInCoverageWithoutEvents()
    {
        var held = Company(2); held.BackfillEligible = false;
        var rows = Days(); Green(rows);
        var result = Run(rows, null, Company(), held, Company(3));
        Assert.AreEqual(1, result.Coverage.IdentityHolds);
        Assert.AreEqual(1, result.Coverage.EmptyCompanies);
        Assert.AreEqual(1, result.Coverage.IncludedCompanies);
    }

    [TestMethod]
    public void DuplicateAndInvalidRowsAreRejectedRatherThanAltered()
    {
        var rows = Days(); rows.Add(rows[0]);
        Assert.ThrowsException<ArgumentException>(() => Run(rows));
        rows = Days(); rows[0] = rows[0] with { Low = 0m };
        Assert.ThrowsException<ArgumentException>(() => Run(rows));
    }
}
