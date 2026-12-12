using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using KiteConnectSample.Analysers;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MarketData.Tests;

[TestClass]
public class GreenWeeksDrawdownTests
{
    private static readonly DateTime Start = new(2024, 1, 1);
    private static readonly DateTime End = new(2026, 5, 5);
    private static readonly DateTime PatternMonday = new(2025, 3, 10);
    private static readonly DateTime Signal = PatternMonday.AddDays(25);

    private static GreenWeeksConfig Config(string metric = "ordered_drawdown") => new()
    {
        SnapshotFrom = Start, SnapshotTo = End, SignalFrom = new(2025, 1, 1), SignalTo = new(2025, 12, 31),
        BootstrapDraws = 20, BootstrapSeed = 42, PastMetric = metric
    };

    private static GreenWeeksCompany Company(int id) => new()
    {
        InstrumentId = id, Symbol = $"STOCK{id}", Exchange = "NSE", MarketCapInrCrore = 1000m
    };

    private static List<GreenWeeksCandle> Days(int id = 1, bool pattern = true)
    {
        var rows = new List<GreenWeeksCandle>();
        for (var date = Start; date <= End; date = date.AddDays(1))
            if (date.DayOfWeek != DayOfWeek.Saturday && date.DayOfWeek != DayOfWeek.Sunday)
                rows.Add(new(id, date, 100m, 100m, 100m, 100m));
        if (pattern)
            for (var week = 0; week < 4; week++)
                Change(rows, PatternMonday.AddDays(week * 7), r => r with { Open = 99m, Low = 99m });
        return rows;
    }

    private static void Change(List<GreenWeeksCandle> rows, DateTime date,
        Func<GreenWeeksCandle, GreenWeeksCandle> change)
    {
        var index = rows.FindIndex(r => r.Date == date);
        Assert.IsTrue(index >= 0, $"Missing fixture date {date:yyyy-MM-dd}");
        rows[index] = change(rows[index]);
    }

    private static GreenWeeksAnalysisResult Run(List<GreenWeeksCandle> rows, string metric = "ordered_drawdown",
        params GreenWeeksCompany[] companies) => GreenWeeksEngine.Run(rows,
        companies.Length == 0 ? new[] { Company(1) } : companies, Config(metric));

    private static GreenWeeksCell Cell(GreenWeeksAnalysisResult result, int months, decimal bandUpper) =>
        result.Cells.Single(c => c.CapGroup == "all" && c.LookbackMonths == months
            && c.ThresholdPct == bandUpper && c.HorizonMonths == 3);

    [TestMethod]
    public void EarlierPeakToLaterLowUsesPeakDenominatorAndLeavesFutureReturnsUnchanged()
    {
        var rows = Days();
        var peak = new DateTime(2025, 1, 6);
        var trough = peak.AddDays(1);
        Change(rows, trough, r => r with { Low = 60m });
        var result = Run(rows);
        var e = result.Events.Single();
        var f = e.Lookbacks["3"];
        Assert.AreEqual(40m, f.MaxDrawdownPct);
        Assert.AreEqual(peak, f.PeakDate);
        Assert.AreEqual(trough, f.TroughDate);
        Assert.AreEqual(100m, f.PeakPrice);
        Assert.AreEqual(60m, f.TroughPrice);
        Assert.IsNull(f.RangePct);
        Assert.AreEqual(324, result.Cells.Count);
        Assert.AreEqual("ordered_drawdown", Cell(result, 3, 40m).PastMetric);
        Assert.AreEqual("30–40%", Cell(result, 3, 40m).PastBandLabel);
        Assert.AreEqual(30m, Cell(result, 3, 40m).PastBandLowerPct);
        Assert.AreEqual(40m, Cell(result, 3, 40m).PastBandUpperPct);
        var legacy = Run(rows, "price_range");
        Assert.AreEqual(270, legacy.Cells.Count);
        Assert.AreEqual(JsonSerializer.Serialize(legacy.Events.Single().Outcomes), JsonSerializer.Serialize(e.Outcomes));
        Assert.AreEqual(legacy.Events.Single().FourWeekReturnPct, e.FourWeekReturnPct);
    }

    [TestMethod]
    public void LowBeforeHighDoesNotBecomeAnOrderedFall()
    {
        var rows = Days();
        Change(rows, new DateTime(2025, 1, 6), r => r with { Low = 40m });
        Change(rows, Signal, r => r with { High = 200m });
        var f = Run(rows).Events.Single().Lookbacks["3"];
        Assert.AreEqual(1m, f.MaxDrawdownPct);
        Assert.AreEqual(PatternMonday, f.TroughDate);
        Assert.AreEqual(100m, f.PeakPrice);
        Assert.AreEqual(99m, f.TroughPrice);
    }

    [TestMethod]
    public void SameDayHighCannotBeUsedBeforeThatDaysLow()
    {
        var rows = Days();
        Change(rows, Signal, r => r with { High = 200m, Low = 60m });
        var f = Run(rows).Events.Single().Lookbacks["3"];
        Assert.AreEqual(40m, f.MaxDrawdownPct);
        Assert.AreEqual(100m, f.PeakPrice);
        Assert.IsTrue(f.PeakDate < f.TroughDate);
    }

    [TestMethod]
    public void OlderLargerFallCanMoveOneYearIntoADifferentBand()
    {
        var rows = Days();
        Change(rows, new DateTime(2024, 6, 3), r => r with { High = 200m });
        Change(rows, new DateTime(2025, 2, 4), r => r with { Low = 70m });
        var result = Run(rows);
        var e = result.Events.Single();
        Assert.AreEqual(30m, e.Lookbacks["3"].MaxDrawdownPct);
        Assert.AreEqual(30m, e.Lookbacks["6"].MaxDrawdownPct);
        Assert.AreEqual(65m, e.Lookbacks["12"].MaxDrawdownPct);
        Assert.AreEqual(1, Cell(result, 6, 30m).EligibleEvents);
        Assert.AreEqual(0, Cell(result, 12, 40m).EligibleEvents);
        Assert.AreEqual(1, Cell(result, 12, 100m).EligibleEvents);
        Assert.AreEqual(">50%", Cell(result, 12, 100m).PastBandLabel);
    }

    [DataTestMethod]
    [DataRow("10", "10")] [DataRow("10.0001", "20")]
    [DataRow("20", "20")] [DataRow("20.0001", "30")]
    [DataRow("30", "30")] [DataRow("30.0001", "40")]
    [DataRow("40", "40")] [DataRow("40.0001", "50")]
    [DataRow("50", "50")] [DataRow("50.0001", "100")]
    [DataRow("99", "100")]
    public void ExactPastFallBandsAreDisjointAndIncludeTheirUpperBoundary(string fallText, string upperText)
    {
        var fall = decimal.Parse(fallText, CultureInfo.InvariantCulture);
        var upper = decimal.Parse(upperText, CultureInfo.InvariantCulture);
        var rows = Days();
        Change(rows, Signal, r => r with { Low = 100m - fall });
        var result = Run(rows);
        Assert.AreEqual(fall, result.Events.Single().Lookbacks["3"].MaxDrawdownPct);
        var cells = result.Cells.Where(c => c.CapGroup == "all" && c.LookbackMonths == 3 && c.HorizonMonths == 3).ToArray();
        Assert.AreEqual(1, cells.Sum(c => c.EligibleEvents));
        Assert.AreEqual(1, Cell(result, 3, upper).MatureCount);
        Assert.AreEqual(1, Cell(result, 3, upper).Baseline.MatureCount);
        Assert.AreEqual(1, Cell(result, 3, upper).GainBins.Sum() + Cell(result, 3, upper).LossBins.Sum() + Cell(result, 3, upper).ZeroCount);
    }

    [TestMethod]
    public void ZeroFallHasNoInventedPeakTroughPairAndBelongsToFirstBand()
    {
        var rows = Days(pattern: false);
        var price = 100m;
        for (var index = 0; index < rows.Count; index++)
        {
            var r = rows[index];
            if (r.Date >= PatternMonday && r.Date <= Signal) price += 1m;
            rows[index] = r with { Open = price, High = price, Low = price, Close = price };
        }
        var result = Run(rows);
        var f = result.Events.Single().Lookbacks["3"];
        Assert.AreEqual(0m, f.MaxDrawdownPct);
        Assert.IsNull(f.PeakDate); Assert.IsNull(f.TroughDate);
        Assert.IsNull(f.PeakPrice); Assert.IsNull(f.TroughPrice);
        Assert.AreEqual(1, Cell(result, 3, 10m).EligibleEvents);
        Assert.AreEqual(1, result.Cells.Where(c => c.CapGroup == "all" && c.LookbackMonths == 3 && c.HorizonMonths == 3).Sum(c => c.EligibleEvents));
    }

    [TestMethod]
    public void BaselineUsesSameDisjointFallBandRatherThanCumulativeLimit()
    {
        var rows = Days();
        Change(rows, Signal, r => r with { Low = 60m });
        var other = Days(2, pattern: false);
        Change(other, Signal, r => r with { Low = 70m });
        rows.AddRange(other);
        var result = Run(rows, "ordered_drawdown", Company(1), Company(2));
        var cell = Cell(result, 3, 40m);
        Assert.AreEqual(1, cell.MatureCount);
        Assert.AreEqual(1, cell.Baseline.MatureCount);
        StringAssert.Contains(cell.Baseline.Method, "same trailing maximum-fall band");
    }

    [TestMethod]
    public void NestedFullLookbacksAreMonotoneAndResultsAreDeterministic()
    {
        var rows = Days();
        Change(rows, new DateTime(2024, 6, 3), r => r with { High = 200m });
        Change(rows, new DateTime(2024, 11, 4), r => r with { High = 125m });
        Change(rows, new DateTime(2025, 2, 4), r => r with { Low = 90m });
        var result = Run(rows);
        var features = result.Events.Single().Lookbacks;
        Assert.IsTrue(features.Values.All(f => f.Status == "complete"));
        Assert.IsTrue(features["3"].MaxDrawdownPct <= features["6"].MaxDrawdownPct);
        Assert.IsTrue(features["6"].MaxDrawdownPct <= features["12"].MaxDrawdownPct);
        Assert.AreEqual(JsonSerializer.Serialize(result), JsonSerializer.Serialize(Run(rows.AsEnumerable().Reverse().ToList())));
        Assert.IsTrue(features.Values.All(f => f.PeakDate < f.TroughDate));
    }

    [TestMethod]
    public void UnknownPastMetricIsRejected()
    {
        Assert.ThrowsException<ArgumentException>(() => Run(Days(), "fall-ish"));
    }
}
