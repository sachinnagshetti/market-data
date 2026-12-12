using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using KiteConnectSample.Analysers;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MarketData.Tests;

[TestClass]
public class GreenWeeksPeakGainTests
{
    private static readonly DateTime Start = new(2023, 1, 1);
    private static readonly DateTime End = new(2026, 6, 1);
    private static readonly DateTime PatternMonday = new(2024, 1, 8);
    private static readonly DateTime Signal = new(2024, 2, 2);
    private static readonly DateTime FirstFuture = new(2024, 2, 5);

    private static GreenWeeksCompany Company(int id) => new()
    {
        InstrumentId = id, Symbol = $"PEAK{id}", Exchange = "NSE", MarketCapInrCrore = 1000m
    };

    private static GreenWeeksConfig Config(DateTime? snapshotTo = null) => new()
    {
        SnapshotFrom = Start, SnapshotTo = snapshotTo ?? End,
        SignalFrom = new(2023, 1, 1), SignalTo = new(2025, 12, 31),
        PastMetric = "ordered_drawdown", FutureMetric = "peak_from_signal_close", BootstrapDraws = 10
    };

    private static List<GreenWeeksCandle> Days(int id = 1, bool pattern = true,
        DateTime? monday = null, decimal price = 100m)
    {
        var rows = new List<GreenWeeksCandle>();
        for (var date = Start; date <= End; date = date.AddDays(1))
            if (date.DayOfWeek != DayOfWeek.Saturday && date.DayOfWeek != DayOfWeek.Sunday)
                rows.Add(new(id, date, price, price, price, price));
        if (pattern)
            for (var week = 0; week < 4; week++)
                Change(rows, (monday ?? PatternMonday).AddDays(7 * week), r => r with { Open = price - 1m, Low = price - 1m });
        return rows;
    }

    private static void Change(List<GreenWeeksCandle> rows, DateTime date,
        Func<GreenWeeksCandle, GreenWeeksCandle> change)
    {
        var index = rows.FindIndex(r => r.Date == date);
        Assert.IsTrue(index >= 0, $"Missing fixture date {date:yyyy-MM-dd}");
        rows[index] = change(rows[index]);
    }

    private static GreenWeeksAnalysisResult Run(List<GreenWeeksCandle> rows, GreenWeeksConfig? config = null,
        params GreenWeeksCompany[] companies) => GreenWeeksEngine.Run(rows,
        companies.Length == 0 ? new[] { Company(1) } : companies, config ?? Config());

    private static GreenWeeksEvent Event(GreenWeeksAnalysisResult result, DateTime? signal = null) =>
        result.Events.Single(e => e.InstrumentId == 1 && e.SignalDate == (signal ?? Signal));

    private static GreenWeeksOutcome Outcome(List<GreenWeeksCandle> rows, int months = 3,
        GreenWeeksConfig? config = null, params GreenWeeksCompany[] companies) =>
        Event(Run(rows, config, companies)).Outcomes[months.ToString()];

    [TestMethod]
    public void PeakUsesFutureDailyHighAndFourthWeekCloseExcludingSignalDayAndEntryGap()
    {
        var rows = Days();
        Change(rows, Signal, r => r with { High = 999m });
        Change(rows, FirstFuture, r => r with { Open = 110m, High = 120m, Low = 100m, Close = 115m });
        var target = Signal.AddMonths(3);
        Change(rows, target, r => r with { High = 140m, Close = 105m });
        Change(rows, target.AddDays(1), r => r with { High = 1000m });
        var e = Event(Run(rows));
        var o = e.Outcomes["3"];
        Assert.AreEqual("mature", o.Status);
        Assert.AreEqual("peak_from_signal_close", o.FutureMetric);
        Assert.AreEqual(100m, e.SignalClose);
        Assert.AreEqual(Signal, o.ReferenceDate);
        Assert.AreEqual(100m, o.ReferencePrice);
        Assert.AreEqual(FirstFuture, o.EntryDate);
        Assert.AreEqual(110m, o.EntryPrice);
        Assert.AreEqual(target, o.TargetDate);
        Assert.AreEqual(FirstFuture, o.WindowStart);
        Assert.AreEqual(target, o.WindowEnd);
        Assert.AreEqual(target, o.ExitDate);
        Assert.AreEqual(105m, o.ExitPrice);
        Assert.AreEqual(target, o.PeakDate);
        Assert.AreEqual(140m, o.PeakPrice);
        Assert.AreEqual(40m, o.ReturnPct);
        Assert.AreEqual(40m, o.MfePct);
        Assert.AreEqual(100m * (100m / 99m - 1m), e.FourWeekReturnPct);
    }

    [TestMethod]
    public void AllFutureHighsBelowSignalCloseProduceANegativePeakOutcome()
    {
        var rows = Days();
        for (var i = 0; i < rows.Count; i++)
            if (rows[i].Date > Signal) rows[i] = rows[i] with { Open = 80m, High = 90m, Low = 70m, Close = 80m };
        var o = Outcome(rows);
        Assert.AreEqual(-10m, o.ReturnPct);
        Assert.AreEqual(-10m, o.MfePct);
        Assert.AreEqual(-30m, o.MaePct);
        Assert.AreEqual(0m, o.MaxDrawdownPct);
        Assert.AreEqual(FirstFuture, o.PeakDate);
    }

    [TestMethod]
    public void ReferenceConsistentPathMetricsUseOnlyTheFutureWindow()
    {
        var rows = Days();
        Change(rows, FirstFuture, r => r with { Open = 110m, High = 130m, Low = 105m, Close = 120m });
        Change(rows, FirstFuture.AddDays(1), r => r with { Open = 90m, High = 100m, Low = 80m, Close = 90m });
        var o = Outcome(rows);
        Assert.AreEqual(30m, o.ReturnPct);
        Assert.AreEqual(30m, o.MfePct);
        Assert.AreEqual(-20m, o.MaePct);
        Assert.AreEqual(-25m, o.MaxDrawdownPct);
    }

    [TestMethod]
    public void EarliestPeakDateWinsTies()
    {
        var rows = Days();
        Change(rows, FirstFuture, r => r with { High = 150m });
        Change(rows, FirstFuture.AddDays(1), r => r with { High = 150m });
        var o = Outcome(rows);
        Assert.AreEqual(FirstFuture, o.PeakDate);
        Assert.AreEqual(150m, o.PeakPrice);
    }

    [TestMethod]
    public void PartialHighIsPendingUntilTheCalendarAnniversaryHasPassed()
    {
        var rows = Days();
        Change(rows, FirstFuture, r => r with { High = 1000m });
        var end = Signal.AddMonths(3).AddDays(-1);
        rows.RemoveAll(r => r.Date > end);
        var o = Outcome(rows, config: Config(end));
        Assert.AreEqual("pending", o.Status);
        Assert.AreEqual(Signal.AddMonths(3), o.TargetDate);
        Assert.AreEqual(FirstFuture, o.WindowStart);
        Assert.AreEqual(100m, o.EntryPrice);
        Assert.IsNull(o.WindowEnd); Assert.IsNull(o.ExitDate); Assert.IsNull(o.ExitPrice);
        Assert.IsNull(o.PeakDate); Assert.IsNull(o.PeakPrice);
        Assert.IsNull(o.ReturnPct); Assert.IsNull(o.MfePct); Assert.IsNull(o.MaePct);
        Assert.IsNull(o.MaxDrawdownPct);
    }

    [TestMethod]
    public void IncompleteHorizonIsPendingEvenIfTheFirstFutureStockRowIsMissing()
    {
        var rows = Days();
        rows.RemoveAll(r => r.Date == FirstFuture);
        rows.AddRange(Days(2, pattern: false));
        var end = Signal.AddMonths(3).AddDays(-1);
        rows.RemoveAll(r => r.Date > end);
        var o = Outcome(rows, config: Config(end), companies: new[] { Company(1), Company(2) });
        Assert.AreEqual("pending", o.Status);
        Assert.AreEqual(FirstFuture, o.EntryDate);
        Assert.IsNull(o.EntryPrice); Assert.IsNull(o.ReturnPct); Assert.IsNull(o.WindowEnd);
    }

    [TestMethod]
    public void MissingFirstFutureObservedSessionIsMissingEntry()
    {
        var rows = Days();
        rows.RemoveAll(r => r.Date == FirstFuture);
        rows.AddRange(Days(2, pattern: false));
        var o = Outcome(rows, companies: new[] { Company(1), Company(2) });
        Assert.AreEqual("missing_entry", o.Status);
        Assert.AreEqual(FirstFuture, o.WindowStart);
        Assert.IsNull(o.EntryPrice); Assert.IsNull(o.WindowEnd); Assert.IsNull(o.ReturnPct);
    }

    [TestMethod]
    public void MissingLastFutureObservedSessionIsMissingEndpoint()
    {
        var rows = Days();
        var target = Signal.AddMonths(3);
        rows.RemoveAll(r => r.Date == target);
        rows.AddRange(Days(2, pattern: false));
        var o = Outcome(rows, companies: new[] { Company(1), Company(2) });
        Assert.AreEqual("missing_endpoint", o.Status);
        Assert.AreEqual(target, o.ExitDate);
        Assert.AreEqual(target, o.WindowEnd);
        Assert.IsNull(o.ExitPrice); Assert.IsNull(o.ReturnPct); Assert.IsNull(o.PeakPrice);
    }

    [TestMethod]
    public void InteriorMissingSessionCannotCertifyACompletedPeak()
    {
        var rows = Days();
        rows.RemoveAll(r => r.Date == FirstFuture.AddDays(1));
        rows.AddRange(Days(2, pattern: false));
        var o = Outcome(rows, companies: new[] { Company(1), Company(2) });
        Assert.AreEqual("missing_sessions", o.Status);
        Assert.AreEqual(1, o.MissingSessions);
        Assert.IsNotNull(o.ExitPrice); Assert.IsNull(o.ReturnPct); Assert.IsNull(o.PeakPrice);
    }

    [TestMethod]
    public void NonTradingAnniversaryUsesLastPriorSessionAndExcludesTheFollowingSession()
    {
        var monday = new DateTime(2024, 8, 5);
        var signal = new DateTime(2024, 8, 30);
        var target = new DateTime(2024, 11, 30); // Saturday
        var prior = target.AddDays(-1);
        var rows = Days(monday: monday);
        Change(rows, prior, r => r with { High = 130m });
        Change(rows, new DateTime(2024, 12, 2), r => r with { High = 900m });
        var o = Event(Run(rows), signal).Outcomes["3"];
        Assert.AreEqual(target, o.TargetDate);
        Assert.AreEqual(prior, o.WindowEnd);
        Assert.AreEqual(prior, o.ExitDate);
        Assert.AreEqual(prior, o.PeakDate);
        Assert.AreEqual(30m, o.ReturnPct);
    }

    [TestMethod]
    public void CalendarMonthArithmeticIncludesLeapDayAndClipsMonthEnd()
    {
        // Friday 1 December was an exchange holiday in this synthetic calendar.
        var monday = new DateTime(2023, 11, 6);
        var signal = new DateTime(2023, 11, 30);
        var target = new DateTime(2024, 2, 29);
        var rows = Days(monday: monday);
        rows.RemoveAll(r => r.Date == new DateTime(2023, 12, 1));
        Change(rows, target, r => r with { High = 125m });
        var o = Event(Run(rows), signal).Outcomes["3"];
        Assert.AreEqual(target, o.TargetDate);
        Assert.AreEqual(target, o.ExitDate);
        Assert.AreEqual(target, o.PeakDate);
        Assert.AreEqual(25m, o.ReturnPct);

        monday = new DateTime(2024, 11, 4);
        signal = new DateTime(2024, 11, 29);
        target = new DateTime(2025, 2, 28);
        rows = Days(monday: monday);
        Change(rows, target, r => r with { High = 135m });
        o = Event(Run(rows), signal).Outcomes["3"];
        Assert.AreEqual(target, o.TargetDate);
        Assert.AreEqual(target, o.ExitDate);
        Assert.AreEqual(35m, o.ReturnPct);
    }

    [TestMethod]
    public void ObservedSpecialWeekendSessionCanBeTheFirstFutureSession()
    {
        var rows = Days();
        var saturday = Signal.AddDays(1);
        rows.Add(new(1, saturday, 105m, 120m, 100m, 110m));
        var o = Outcome(rows);
        Assert.AreEqual(saturday, o.EntryDate);
        Assert.AreEqual(saturday, o.WindowStart);
        Assert.AreEqual(saturday, o.PeakDate);
        Assert.AreEqual(20m, o.ReturnPct);
    }

    [TestMethod]
    public void BaselineUsesEachWeeklyEndpointsCloseAndTheSameFuturePeakMetric()
    {
        var rows = Days();
        Change(rows, FirstFuture, r => r with { High = 120m });
        var other = Days(2, pattern: false, price: 200m);
        Change(other, FirstFuture, r => r with { High = 300m });
        rows.AddRange(other);
        var result = Run(rows, companies: new[] { Company(1), Company(2) });
        Assert.AreEqual(324, result.Cells.Count);
        Assert.IsTrue(result.Cells.All(c => c.FutureMetric == "peak_from_signal_close"));
        var cell = result.Cells.Single(c => c.CapGroup == "all" && c.LookbackMonths == 3
            && c.ThresholdPct == 10m && c.HorizonMonths == 3);
        Assert.AreEqual(1, cell.MatureCount);
        Assert.AreEqual(2, cell.Baseline.MatureCount);
        Assert.AreEqual(20d, cell.MedianReturnPct);
        Assert.AreEqual(35d, cell.Baseline.MedianReturnPct);
        Assert.AreEqual(1, cell.Baseline.GainBins[3]); // (15,20]
        Assert.AreEqual(1, cell.Baseline.GainBins[9]); // (45,50]
    }

    [TestMethod]
    public void LongerCompleteHorizonsCannotHaveSmallerPeakGains()
    {
        var rows = Days();
        Change(rows, FirstFuture, r => r with { High = 110m });
        Change(rows, new DateTime(2024, 6, 3), r => r with { High = 120m });
        Change(rows, new DateTime(2024, 12, 2), r => r with { High = 150m });
        var outcomes = Event(Run(rows)).Outcomes;
        Assert.AreEqual(10m, outcomes["3"].ReturnPct);
        Assert.AreEqual(20m, outcomes["6"].ReturnPct);
        Assert.AreEqual(50m, outcomes["12"].ReturnPct);
    }

    [TestMethod]
    public void ZeroPeakGainIsSeparateFromPositiveAndNegativeBins()
    {
        var result = Run(Days());
        Assert.AreEqual(0m, Event(result).Outcomes["3"].ReturnPct);
        var cell = result.Cells.Single(c => c.CapGroup == "all" && c.LookbackMonths == 3
            && c.ThresholdPct == 10m && c.HorizonMonths == 3);
        Assert.AreEqual(1, cell.ZeroCount);
        Assert.AreEqual(0, cell.GainBins.Sum());
        Assert.AreEqual(0, cell.LossBins.Sum());
    }

    [TestMethod]
    public void DefaultFutureMetricPreservesEndingReturnAndEntryBasedAnniversary()
    {
        var rows = Days();
        Change(rows, FirstFuture, r => r with { Open = 110m, High = 120m, Low = 100m, Close = 115m });
        var legacyEndpoint = new DateTime(2024, 5, 6); // Entry + 3 months is Sunday 5 May.
        Change(rows, legacyEndpoint, r => r with { High = 140m, Close = 125m });
        var config = Config();
        config.FutureMetric = new GreenWeeksConfig().FutureMetric;
        var result = Run(rows, config);
        var o = Event(result).Outcomes["3"];
        Assert.AreEqual("ending_return", o.FutureMetric);
        Assert.AreEqual(FirstFuture.AddMonths(3), o.TargetDate);
        Assert.AreEqual(legacyEndpoint, o.ExitDate);
        Assert.AreEqual(100m * (125m / 110m - 1m), o.ReturnPct);
        Assert.IsTrue(result.Cells.All(c => c.FutureMetric == "ending_return"));
        config.FutureMetric = "ending_return";
        Assert.AreEqual(JsonSerializer.Serialize(result), JsonSerializer.Serialize(Run(rows, config)));
    }

    [TestMethod]
    public void PastFeaturesAndSignalOccurrencesAreIndependentOfFutureMetric()
    {
        var rows = Days();
        Change(rows, new DateTime(2023, 11, 6), r => r with { High = 200m });
        var peak = Run(rows);
        var legacyConfig = Config(); legacyConfig.FutureMetric = "ending_return";
        var legacy = Run(rows, legacyConfig);
        Assert.AreEqual(JsonSerializer.Serialize(legacy.Events.Select(e => e.EventId)),
            JsonSerializer.Serialize(peak.Events.Select(e => e.EventId)));
        Assert.AreEqual(JsonSerializer.Serialize(Event(legacy).Lookbacks), JsonSerializer.Serialize(Event(peak).Lookbacks));
        Assert.AreEqual(Event(legacy).FourWeekReturnPct, Event(peak).FourWeekReturnPct);
    }

    [TestMethod]
    public void PeakResultsAreDeterministicWhenInputOrderChanges()
    {
        var rows = Days();
        Change(rows, FirstFuture, r => r with { High = 125m });
        Assert.AreEqual(JsonSerializer.Serialize(Run(rows)), JsonSerializer.Serialize(Run(rows.AsEnumerable().Reverse().ToList())));
    }

    [TestMethod]
    public void UnknownFutureMetricIsRejected()
    {
        var config = Config(); config.FutureMetric = "max-future-close";
        Assert.ThrowsException<ArgumentException>(() => Run(Days(), config));
    }
}
