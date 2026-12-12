#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;

namespace KiteConnectSample.Analysers;

/// <summary>Pure, deterministic calculations over a frozen daily-price snapshot. No SQL or network access.</summary>
public static class GreenWeeksEngine
{
    public static readonly int[] Lookbacks = { 3, 6, 12 };
    public static readonly decimal[] Thresholds = { 10m, 20m, 30m, 40m, 50m };
    public static readonly decimal[] DrawdownBandUppers = { 10m, 20m, 30m, 40m, 50m, 100m };
    public static readonly int[] Horizons = { 3, 6, 12 };
    public static readonly string[] CapGroups = { "all", "large", "mid", "small", "micro", "unknown" };

    public static string ClassifyMarketCap(decimal? value) => value switch
    {
        >= 100000m => "large", >= 20000m => "mid", >= 2000m => "small", > 0m => "micro", _ => "unknown"
    };

    /// <summary>Zero is separate (-1); (0,5] is bin 0, (195,200] bin 39, >200 bin 40.</summary>
    public static int ReturnBin(decimal value)
    {
        if (value == 0m) return -1;
        var magnitude = Math.Abs(value);
        return magnitude > 200m ? 40 : (int)Math.Ceiling(magnitude / 5m) - 1;
    }

    public static GreenWeeksAnalysisResult Run(IEnumerable<GreenWeeksCandle> input,
        IReadOnlyList<GreenWeeksCompany> companies, GreenWeeksConfig config)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(companies);
        ArgumentNullException.ThrowIfNull(config);
        if (config.SignalFrom > config.SignalTo || config.SnapshotFrom > config.SnapshotTo)
            throw new ArgumentException("Date ranges must be ascending.");
        if (config.BootstrapDraws < 0) throw new ArgumentException("Bootstrap draws cannot be negative.");
        if (config.PastMetric != "price_range" && config.PastMetric != "ordered_drawdown")
            throw new ArgumentException("PastMetric must be price_range or ordered_drawdown.");
        if (config.FutureMetric != "ending_return" && config.FutureMetric != "peak_from_signal_close")
            throw new ArgumentException("FutureMetric must be ending_return or peak_from_signal_close.");
        if (companies.Select(c => c.InstrumentId).Distinct().Count() != companies.Count)
            throw new ArgumentException("Company instrument IDs must be unique.");
        var companyMap = companies.ToDictionary(c => c.InstrumentId);
        var candles = new Dictionary<int, List<GreenWeeksCandle>>();
        var calendarSets = new Dictionary<string, SortedSet<DateTime>>(StringComparer.OrdinalIgnoreCase);
        long rowCount = 0;
        foreach (var row in input)
        {
            if (!companyMap.TryGetValue(row.InstrumentId, out var company))
                throw new ArgumentException($"Snapshot contains unknown instrument {row.InstrumentId}.");
            if (row.Date.TimeOfDay != TimeSpan.Zero || row.Date < config.SnapshotFrom.Date || row.Date > config.SnapshotTo.Date)
                throw new ArgumentException($"Snapshot date outside declared bounds: {row.InstrumentId}/{row.Date:yyyy-MM-dd}.");
            if (row.Open <= 0 || row.High <= 0 || row.Low <= 0 || row.Close <= 0
                || row.Low > Math.Min(row.Open, row.Close) || row.High < Math.Max(row.Open, row.Close) || row.High < row.Low)
                throw new ArgumentException($"Invalid OHLC for {row.InstrumentId}/{row.Date:yyyy-MM-dd}.");
            if (!candles.TryGetValue(row.InstrumentId, out var stock)) candles[row.InstrumentId] = stock = new();
            stock.Add(row);
            if (!calendarSets.TryGetValue(company.Exchange, out var dates)) calendarSets[company.Exchange] = dates = new();
            dates.Add(row.Date.Date);
            rowCount++;
        }
        var calendars = calendarSets.ToDictionary(p => p.Key, p => p.Value.ToArray(), StringComparer.OrdinalIgnoreCase);
        foreach (var pair in candles)
        {
            pair.Value.Sort((a, b) => a.Date.CompareTo(b.Date));
            for (var i = 1; i < pair.Value.Count; i++)
                if (pair.Value[i - 1].Date == pair.Value[i].Date)
                    throw new ArgumentException($"Duplicate snapshot key {pair.Key}/{pair.Value[i].Date:yyyy-MM-dd}.");
        }
        var result = new GreenWeeksAnalysisResult();
        var coverage = result.Coverage;
        coverage.SnapshotRows = rowCount;
        coverage.SnapshotFrom = config.SnapshotFrom.Date;
        coverage.SnapshotTo = config.SnapshotTo.Date;
        coverage.SignalFrom = config.SignalFrom.Date;
        coverage.SignalTo = config.SignalTo.Date;
        coverage.TotalCompanies = companies.Count;
        coverage.CalendarBasis = "Union of saved dates by exchange; full observed-session coverage required. Week signals exclude Saturday/Sunday; entry and outcomes include saved special sessions.";
        coverage.CalendarSessions = calendars.ToDictionary(p => p.Key, p => p.Value.Length);
        coverage.Companies = new();
        foreach (var company in companies.OrderBy(c => c.InstrumentId))
        {
            var cap = ClassifyMarketCap(company.MarketCapInrCrore);
            if (!string.IsNullOrWhiteSpace(company.CapGroup) && company.CapGroup != cap)
                throw new ArgumentException($"Cap group disagrees with saved value for {company.InstrumentId}.");
            var companyCoverage = new GreenWeeksCompanyCoverage
            {
                InstrumentId = company.InstrumentId, Symbol = company.Symbol, Exchange = company.Exchange,
                CapGroup = cap, CandleCount = candles.TryGetValue(company.InstrumentId, out var rows) ? rows.Count : 0,
                Status = !company.BackfillEligible ? "identity_hold" : rows == null || rows.Count == 0 ? "empty_history" : "included"
            };
            coverage.Companies.Add(companyCoverage);
            if (companyCoverage.Status != "included") continue;
            var series = new Series(company, rows!, calendars[company.Exchange], config);
            companyCoverage.FirstDate = rows![0].Date;
            companyCoverage.LastDate = rows[^1].Date;
            var streak = 0;
            DateTime? previousWeek = null;
            DateTime patternStart = default;
            decimal patternOpen = 0;
            foreach (var week in series.Weeks())
            {
                if (previousWeek.HasValue && week.Monday != previousWeek.Value.AddDays(7)) streak = 0;
                previousWeek = week.Monday;
                if (!week.Complete)
                {
                    companyCoverage.IncompleteWeeks++;
                    streak = 0;
                    continue;
                }
                if (week.Close <= week.Open) { streak = 0; continue; }
                if (streak == 0) { patternStart = week.FirstDate; patternOpen = week.Open; }
                streak++;
                if (streak != 4 || week.LastDate < config.SignalFrom.Date || week.Monday.AddDays(4) > config.SignalTo.Date) continue;
                var entry = series.BuildEvent(week.LastDate, patternStart, patternOpen);
                result.Events.Add(entry);
                companyCoverage.Events++;
            }
        }
        result.Events = result.Events.OrderBy(e => e.SignalDate).ThenBy(e => e.InstrumentId).ToList();
        var states = new List<CellState>();
        foreach (var cap in CapGroups)
            foreach (var lookback in Lookbacks)
                foreach (var threshold in config.PastMetric == "ordered_drawdown" ? DrawdownBandUppers : Thresholds)
                    foreach (var horizon in Horizons)
                    {
                        var state = new CellState(cap, lookback, threshold, horizon, config.PastMetric, config.FutureMetric);
                        foreach (var e in result.Events)
                        {
                            if (cap != "all" && cap != e.CapGroup) continue;
                            var feature = e.Lookbacks[lookback.ToString()];
                            if (feature.Status != "complete")
                            {
                                if (feature.Status == "insufficient_history") state.Cell.InsufficientCount++;
                                else state.Cell.LookbackMissingCount++;
                                continue;
                            }
                            if (!IsEligible(feature, state.Cell)) continue;
                            state.Cell.EligibleEvents++;
                            var outcome = e.Outcomes[horizon.ToString()];
                            if (outcome.Status == "mature")
                            {
                                state.Mature.Add(e);
                                state.MatureDates.Add(e.SignalDate);
                            }
                            else if (outcome.Status == "pending") state.Cell.PendingCount++;
                            else state.Cell.MissingCount++;
                        }
                        states.Add(state);
                    }

        // Controls are all completed weekly endpoints on the SAME dates used by a cell's mature signals,
        // in the same cap cohort, with the same trailing-metric eligibility and maturity checks.
        foreach (var company in companies.Where(c => c.BackfillEligible).OrderBy(c => c.InstrumentId))
        {
            if (!candles.TryGetValue(company.InstrumentId, out var rows) || rows.Count == 0) continue;
            var cap = ClassifyMarketCap(company.MarketCapInrCrore);
            var relevant = states.Where(s => (s.Cell.CapGroup == "all" || s.Cell.CapGroup == cap) && s.MatureDates.Count > 0).ToArray();
            if (relevant.Length == 0) continue;
            var usefulDates = relevant.SelectMany(s => s.MatureDates).ToHashSet();
            var series = new Series(company, rows, calendars[company.Exchange], config);
            foreach (var week in series.Weeks())
            {
                if (!week.Complete || !usefulDates.Contains(week.LastDate)) continue;
                var dateStates = relevant.Where(s => s.MatureDates.Contains(week.LastDate)).ToArray();
                var features = dateStates.Select(s => s.Cell.LookbackMonths).Distinct().ToDictionary(m => m, m => series.Lookback(week.LastDate, m));
                var outcomes = dateStates.Select(s => s.Cell.HorizonMonths).Distinct().ToDictionary(m => m, m => series.Outcome(week.LastDate, m));
                foreach (var state in dateStates)
                {
                    var feature = features[state.Cell.LookbackMonths];
                    var outcome = outcomes[state.Cell.HorizonMonths];
                    if (feature.Status == "complete" && IsEligible(feature, state.Cell) && outcome.Status == "mature")
                        state.AddBaseline(company.InstrumentId, outcome.ReturnPct!.Value);
                }
            }
        }
        var cellIndex = 0;
        foreach (var state in states)
        {
            Finish(state, config, cellIndex++);
            result.Cells.Add(state.Cell);
        }
        coverage.IncludedCompanies = coverage.Companies.Count(c => c.Status == "included");
        coverage.EmptyCompanies = coverage.Companies.Count(c => c.Status == "empty_history");
        coverage.IdentityHolds = coverage.Companies.Count(c => c.Status == "identity_hold");
        coverage.TotalEvents = result.Events.Count;
        coverage.LookbackStatuses = result.Events.SelectMany(e => e.Lookbacks.Values).GroupBy(f => f.Status).ToDictionary(g => g.Key, g => g.Count());
        coverage.OutcomeStatuses = result.Events.SelectMany(e => e.Outcomes.Values).GroupBy(f => f.Status).ToDictionary(g => g.Key, g => g.Count());
        return result;
    }

    private static void Finish(CellState state, GreenWeeksConfig config, int index)
    {
        var cell = state.Cell;
        var mature = state.Mature;
        var returns = mature.Select(e => e.Outcomes[cell.HorizonMonths.ToString()].ReturnPct!.Value).OrderBy(x => x).ToArray();
        cell.MatureCount = returns.Length;
        cell.UniqueStocks = mature.Select(e => e.InstrumentId).Distinct().Count();
        cell.LimitedEvidence = cell.MatureCount < 30 || cell.UniqueStocks < 10;
        FillStats(cell, returns);
        cell.MedianMfePct = Median(mature.Select(e => e.Outcomes[cell.HorizonMonths.ToString()].MfePct!.Value));
        cell.MedianMaePct = Median(mature.Select(e => e.Outcomes[cell.HorizonMonths.ToString()].MaePct!.Value));
        cell.MedianMaxDrawdownPct = Median(mature.Select(e => e.Outcomes[cell.HorizonMonths.ToString()].MaxDrawdownPct!.Value));
        cell.Baseline.UniqueStocks = state.BaselineStockIds.Count;
        if (cell.Baseline.MatureCount > 0)
        {
            // Preserve exact decimal bin comparisons while keeping only doubles for baseline
            // quantiles. This avoids duplicating a decimal + instrument ID for millions of controls.
            var baselineReturns = state.BaselineReturns.ToArray();
            Array.Sort(baselineReturns);
            cell.Baseline.WinRatePct = 100d * state.BaselineWins / baselineReturns.Length;
            cell.Baseline.GainAtLeast5Pct = 100d * state.BaselineAtLeast5 / baselineReturns.Length;
            cell.Baseline.GainAtLeast10Pct = 100d * state.BaselineAtLeast10 / baselineReturns.Length;
            cell.Baseline.GainAtLeast20Pct = 100d * state.BaselineAtLeast20 / baselineReturns.Length;
            cell.Baseline.MedianReturnPct = Quantile(baselineReturns, .5);
            cell.Baseline.MeanReturnPct = baselineReturns.Average();
            cell.Baseline.P10ReturnPct = Quantile(baselineReturns, .1);
            cell.Baseline.P90ReturnPct = Quantile(baselineReturns, .9);
        }
        cell.Baseline.Method = "All complete weekly endpoints on this cell's mature signal dates, same cap cohort and "
            + (cell.PastMetric == "ordered_drawdown" ? "same trailing maximum-fall band" : "trailing range")
            + ", without requiring four green weeks. Pattern observations may also belong to controls; descriptive comparison, not a causal effect.";
        cell.WinRateLiftPp = cell.WinRatePct.HasValue && cell.Baseline.WinRatePct.HasValue ? cell.WinRatePct - cell.Baseline.WinRatePct : null;
        cell.Years = mature.GroupBy(e => e.SignalDate.Year).OrderBy(g => g.Key).Select(g =>
        {
            var r = g.Select(e => e.Outcomes[cell.HorizonMonths.ToString()].ReturnPct!.Value).OrderBy(x => x).ToArray();
            return new GreenWeeksYear { Year = g.Key, MatureCount = r.Length, UniqueStocks = g.Select(e => e.InstrumentId).Distinct().Count(), WinRatePct = r.Length == 0 ? null : 100d * r.Count(x => x > 0) / r.Length, MedianReturnPct = Median(r) };
        }).ToList();
        var clusters = mature.GroupBy(e => e.InstrumentId).Select(g => new
        {
            Count = g.Count(), Wins = g.Count(e => e.Outcomes[cell.HorizonMonths.ToString()].ReturnPct > 0)
        }).ToArray();
        cell.WinRateCi = new GreenWeeksInterval { Draws = config.BootstrapDraws, Method = "95% percentile interval, resampling whole stocks with replacement; preserves within-stock overlapping outcomes, but not cross-stock market dependence. Exploratory historical frequency only." };
        if (clusters.Length >= 2 && config.BootstrapDraws > 0)
        {
            var random = new Random(unchecked(config.BootstrapSeed + index * 7919));
            var rates = new double[config.BootstrapDraws];
            for (var draw = 0; draw < rates.Length; draw++)
            {
                long count = 0, wins = 0;
                for (var j = 0; j < clusters.Length; j++) { var c = clusters[random.Next(clusters.Length)]; count += c.Count; wins += c.Wins; }
                rates[draw] = 100d * wins / count;
            }
            Array.Sort(rates);
            cell.WinRateCi.LowerPct = Quantile(rates, .025);
            cell.WinRateCi.UpperPct = Quantile(rates, .975);
        }
    }

    private static bool IsEligible(GreenWeeksLookback feature, GreenWeeksCell cell)
    {
        if (cell.PastMetric == "price_range") return feature.RangePct.HasValue && feature.RangePct.Value <= cell.ThresholdPct;
        var fall = feature.MaxDrawdownPct;
        return fall.HasValue && fall.Value <= cell.PastBandUpperPct
            && (cell.PastBandLowerPct == 0m ? fall.Value >= 0m : fall.Value > cell.PastBandLowerPct);
    }

    private static void FillStats(GreenWeeksDistribution stats, decimal[] returns)
    {
        if (returns.Length == 0) return;
        stats.WinRatePct = 100d * returns.Count(x => x > 0) / returns.Length;
        stats.GainAtLeast5Pct = 100d * returns.Count(x => x >= 5) / returns.Length;
        stats.GainAtLeast10Pct = 100d * returns.Count(x => x >= 10) / returns.Length;
        stats.GainAtLeast20Pct = 100d * returns.Count(x => x >= 20) / returns.Length;
        stats.MedianReturnPct = Median(returns);
        stats.MeanReturnPct = (double)returns.Average();
        stats.P10ReturnPct = Quantile(returns.Select(x => (double)x).ToArray(), .1);
        stats.P90ReturnPct = Quantile(returns.Select(x => (double)x).ToArray(), .9);
        foreach (var r in returns)
        {
            if (r < -100m) throw new InvalidOperationException("A positive-price, unlevered return cannot lose more than 100%.");
            if (r == 0) stats.ZeroCount++;
            else if (r > 0) stats.GainBins[ReturnBin(r)]++;
            else stats.LossBins[ReturnBin(r)]++;
        }
    }
    private static double? Median(IEnumerable<decimal> values)
    {
        var array = values.OrderBy(x => x).ToArray();
        return array.Length == 0 ? null : array.Length % 2 == 1 ? (double)array[array.Length / 2] : (double)((array[array.Length / 2 - 1] + array[array.Length / 2]) / 2m);
    }
    private static double Quantile(double[] sorted, double p)
    {
        if (sorted.Length == 1) return sorted[0];
        var position = (sorted.Length - 1) * p;
        var lower = (int)Math.Floor(position);
        return sorted[lower] + (position - lower) * (sorted[Math.Min(lower + 1, sorted.Length - 1)] - sorted[lower]);
    }

    private sealed class CellState
    {
        public GreenWeeksCell Cell;
        public List<GreenWeeksEvent> Mature = new();
        public HashSet<DateTime> MatureDates = new();
        public List<double> BaselineReturns = new();
        public HashSet<int> BaselineStockIds = new();
        public int BaselineWins, BaselineAtLeast5, BaselineAtLeast10, BaselineAtLeast20;
        public CellState(string cap, int lookback, decimal threshold, int horizon, string pastMetric, string futureMetric) => Cell = new()
        {
            CapGroup = cap, LookbackMonths = lookback, ThresholdPct = threshold, HorizonMonths = horizon,
            FutureMetric = futureMetric,
            PastMetric = pastMetric, PastBandLowerPct = pastMetric == "ordered_drawdown" ? threshold == 100m ? 50m : threshold - 10m : 0m,
            PastBandUpperPct = threshold,
            PastBandLabel = pastMetric == "ordered_drawdown" ? threshold == 100m ? ">50%" : $"{threshold - 10m:0}–{threshold:0}%" : $"≤{threshold:0}%"
        };
        public void AddBaseline(int instrumentId, decimal value)
        {
            if (value < -100m) throw new InvalidOperationException("A positive-price, unlevered return cannot lose more than 100%.");
            BaselineReturns.Add((double)value);
            BaselineStockIds.Add(instrumentId);
            Cell.Baseline.MatureCount++;
            if (value > 0) { BaselineWins++; Cell.Baseline.GainBins[ReturnBin(value)]++; }
            else if (value < 0) Cell.Baseline.LossBins[ReturnBin(value)]++;
            else Cell.Baseline.ZeroCount++;
            if (value >= 5) BaselineAtLeast5++;
            if (value >= 10) BaselineAtLeast10++;
            if (value >= 20) BaselineAtLeast20++;
        }
    }
    private readonly record struct Week(DateTime Monday, DateTime FirstDate, DateTime LastDate, decimal Open, decimal Close, bool Complete);

    private sealed class Series
    {
        private readonly GreenWeeksCompany company;
        private readonly List<GreenWeeksCandle> rows;
        private readonly DateTime[] calendar;
        private readonly GreenWeeksConfig config;
        private readonly Dictionary<DateTime, int> rowIndexes;
        private readonly int[] missingPrefix;
        private readonly Dictionary<DateTime, int> calendarIndexes;

        public Series(GreenWeeksCompany company, List<GreenWeeksCandle> rows, DateTime[] calendar, GreenWeeksConfig config)
        {
            this.company = company; this.rows = rows; this.calendar = calendar; this.config = config;
            rowIndexes = rows.Select((r, i) => (r.Date, i)).ToDictionary(x => x.Date, x => x.i);
            calendarIndexes = calendar.Select((d, i) => (d, i)).ToDictionary(x => x.d, x => x.i);
            missingPrefix = new int[calendar.Length + 1];
            for (var i = 0; i < calendar.Length; i++) missingPrefix[i + 1] = missingPrefix[i] + (rowIndexes.ContainsKey(calendar[i]) ? 0 : 1);
        }
        public IEnumerable<Week> Weeks()
        {
            foreach (var group in calendar.Where(d => d.DayOfWeek != DayOfWeek.Saturday && d.DayOfWeek != DayOfWeek.Sunday).GroupBy(Monday))
            {
                var monday = group.Key;
                var expected = group.ToArray();
                var actual = expected.Where(rowIndexes.ContainsKey).Select(d => rows[rowIndexes[d]]).ToArray();
                var complete = monday >= config.SnapshotFrom.Date && monday.AddDays(4) <= config.SnapshotTo.Date && actual.Length == expected.Length && expected.Length > 0;
                if (actual.Length == 0) yield return new Week(monday, expected[0], expected[^1], 0, 0, false);
                else yield return new Week(monday, actual[0].Date, actual[^1].Date, actual[0].Open, actual[^1].Close, complete);
            }
        }
        public GreenWeeksEvent BuildEvent(DateTime signal, DateTime patternStart, decimal patternOpen)
        {
            var entry = new GreenWeeksEvent
            {
                EventId = $"{company.InstrumentId}-{signal:yyyyMMdd}", InstrumentId = company.InstrumentId,
                Symbol = company.Symbol, Name = company.Name, Exchange = company.Exchange, Isin = company.Isin,
                CapGroup = ClassifyMarketCap(company.MarketCapInrCrore), MarketCapInrCrore = company.MarketCapInrCrore,
                SignalDate = signal, SignalClose = rows[rowIndexes[signal]].Close,
                PatternStart = patternStart, FourWeekReturnPct = 100m * (rows[rowIndexes[signal]].Close / patternOpen - 1m)
            };
            foreach (var m in Lookbacks) entry.Lookbacks[m.ToString()] = Lookback(signal, m);
            foreach (var m in Horizons) entry.Outcomes[m.ToString()] = Outcome(signal, m);
            return entry;
        }
        public GreenWeeksLookback Lookback(DateTime signal, int months)
        {
            var start = signal.AddMonths(-months);
            var feature = new GreenWeeksLookback { WindowStart = start, WindowEnd = signal };
            if (start < config.SnapshotFrom.Date)
            {
                feature.Status = "insufficient_history"; return feature;
            }
            var first = LowerBound(calendar, start);
            var last = calendarIndexes[signal];
            if (rows[0].Date > calendar[first])
            {
                // A stock may have begun trading later than the common snapshot. Do not certify
                // a full trailing window merely because other companies supplied the calendar.
                feature.Status = "insufficient_history"; return feature;
            }
            feature.MissingSessions = missingPrefix[last + 1] - missingPrefix[first];
            if (feature.MissingSessions > 0) { feature.Status = "missing_sessions"; return feature; }
            if (config.PastMetric == "ordered_drawdown")
            {
                // Daily OHLC does not reveal whether its high preceded its low. Only compare
                // a day's low with highs on strictly earlier sessions, then update the peak.
                var peak = 0m;
                DateTime? peakDate = null;
                var fall = 0m;
                for (var i = first; i <= last; i++)
                {
                    var r = rows[rowIndexes[calendar[i]]];
                    if (peakDate.HasValue)
                    {
                        var candidate = 100m * (peak - r.Low) / peak;
                        if (candidate > fall)
                        {
                            fall = candidate;
                            feature.PeakDate = peakDate;
                            feature.TroughDate = r.Date;
                            feature.PeakPrice = peak;
                            feature.TroughPrice = r.Low;
                        }
                    }
                    // Strict comparisons retain the earliest peak and earliest tied trough.
                    if (r.High > peak) { peak = r.High; peakDate = r.Date; }
                }
                feature.MaxDrawdownPct = fall;
            }
            else
            {
                var low = decimal.MaxValue;
                var high = decimal.MinValue;
                for (var i = first; i <= last; i++) { var r = rows[rowIndexes[calendar[i]]]; low = Math.Min(low, r.Low); high = Math.Max(high, r.High); }
                feature.RangePct = 100m * (high / low - 1m);
            }
            feature.Status = "complete";
            return feature;
        }
        public GreenWeeksOutcome Outcome(DateTime signal, int months)
            => config.FutureMetric == "peak_from_signal_close" ? PeakOutcome(signal, months) : EndingOutcome(signal, months);

        private GreenWeeksOutcome PeakOutcome(DateTime signal, int months)
        {
            var referencePrice = rows[rowIndexes[signal]].Close;
            var target = signal.AddMonths(months);
            var outcome = new GreenWeeksOutcome
            {
                FutureMetric = "peak_from_signal_close", ReferenceDate = signal,
                ReferencePrice = referencePrice, TargetDate = target
            };
            var next = calendarIndexes[signal] + 1;
            var hasEntrySession = next < calendar.Length && calendar[next] <= target;
            var entryIndex = -1;
            if (hasEntrySession)
            {
                outcome.WindowStart = outcome.EntryDate = calendar[next];
                if (rowIndexes.TryGetValue(calendar[next], out var savedEntryIndex))
                {
                    entryIndex = savedEntryIndex;
                    outcome.EntryPrice = rows[entryIndex].Open;
                }
            }
            // A partial future high is never a completed outcome, even if a saved entry is missing.
            if (target > config.SnapshotTo.Date) { outcome.Status = "pending"; return outcome; }
            if (!hasEntrySession || entryIndex < 0) { outcome.Status = "missing_entry"; return outcome; }
            // Upper-bound rather than lower-bound: the anniversary's following session is
            // outside this horizon. The signal day's high is excluded by starting at next.
            var end = LowerBound(calendar, target);
            if (end == calendar.Length || calendar[end] > target) end--;
            var exitDate = calendar[end];
            outcome.WindowEnd = outcome.ExitDate = exitDate;
            if (!rowIndexes.TryGetValue(exitDate, out var exitIndex)) { outcome.Status = "missing_endpoint"; return outcome; }
            outcome.ExitPrice = rows[exitIndex].Close;
            outcome.MissingSessions = missingPrefix[end + 1] - missingPrefix[next];
            if (outcome.MissingSessions > 0) { outcome.Status = "missing_sessions"; return outcome; }
            var high = decimal.MinValue;
            var low = decimal.MaxValue;
            var closePeak = rows[entryIndex].Close;
            var drawdown = 0m;
            for (var i = next; i <= end; i++)
            {
                var r = rows[rowIndexes[calendar[i]]];
                // Strict comparison retains the earliest session if the peak high is tied.
                if (r.High > high) { high = r.High; outcome.PeakDate = r.Date; }
                low = Math.Min(low, r.Low);
                closePeak = Math.Max(closePeak, r.Close);
                drawdown = Math.Min(drawdown, 100m * (r.Close / closePeak - 1m));
            }
            outcome.PeakPrice = high;
            outcome.ReturnPct = outcome.MfePct = 100m * (high / referencePrice - 1m);
            outcome.MaePct = 100m * (low / referencePrice - 1m);
            outcome.MaxDrawdownPct = drawdown;
            outcome.Status = "mature";
            return outcome;
        }

        private GreenWeeksOutcome EndingOutcome(DateTime signal, int months)
        {
            var outcome = new GreenWeeksOutcome();
            var next = calendarIndexes[signal] + 1;
            if (next >= calendar.Length) { outcome.Status = "pending"; return outcome; }
            var entryDate = calendar[next];
            outcome.EntryDate = entryDate;
            outcome.TargetDate = entryDate.AddMonths(months);
            if (!rowIndexes.TryGetValue(entryDate, out var entryIndex)) { outcome.Status = "missing_entry"; return outcome; }
            var entryPrice = rows[entryIndex].Open;
            outcome.EntryPrice = entryPrice;
            var end = LowerBound(calendar, outcome.TargetDate.Value);
            if (outcome.TargetDate > config.SnapshotTo.Date || end == calendar.Length) { outcome.Status = "pending"; return outcome; }
            var exitDate = calendar[end];
            outcome.ExitDate = exitDate;
            if (!rowIndexes.TryGetValue(exitDate, out var exitIndex)) { outcome.Status = "missing_endpoint"; return outcome; }
            outcome.ExitPrice = rows[exitIndex].Close;
            outcome.MissingSessions = missingPrefix[end + 1] - missingPrefix[next];
            if (outcome.MissingSessions > 0) { outcome.Status = "missing_sessions"; return outcome; }
            var high = decimal.MinValue;
            var low = decimal.MaxValue;
            var peak = rows[entryIndex].Close;
            var drawdown = 0m;
            for (var i = next; i <= end; i++)
            {
                var r = rows[rowIndexes[calendar[i]]];
                high = Math.Max(high, r.High); low = Math.Min(low, r.Low);
                peak = Math.Max(peak, r.Close);
                drawdown = Math.Min(drawdown, 100m * (r.Close / peak - 1m));
            }
            outcome.ReturnPct = 100m * (rows[exitIndex].Close / entryPrice - 1m);
            outcome.MfePct = 100m * (high / entryPrice - 1m);
            outcome.MaePct = 100m * (low / entryPrice - 1m);
            outcome.MaxDrawdownPct = drawdown;
            outcome.Status = "mature";
            return outcome;
        }
        private static DateTime Monday(DateTime date) => date.AddDays(-(((int)date.DayOfWeek + 6) % 7));
        private static int LowerBound(DateTime[] dates, DateTime target)
        {
            var low = 0; var high = dates.Length;
            while (low < high) { var middle = low + (high - low) / 2; if (dates[middle] < target) low = middle + 1; else high = middle; }
            return low;
        }
    }
}

public sealed record GreenWeeksCandle(int InstrumentId, DateTime Date, decimal Open, decimal High, decimal Low, decimal Close);
public sealed class GreenWeeksCompany
{
    public int InstrumentId { get; set; }
    public string Symbol { get; set; } = "";
    public string Name { get; set; } = "";
    public string Exchange { get; set; } = "NSE";
    public string? Isin { get; set; }
    public decimal? MarketCapInrCrore { get; set; }
    public string CapGroup { get; set; } = "";
    public bool BackfillEligible { get; set; } = true;
}
public sealed class GreenWeeksConfig
{
    public string PastMetric { get; set; } = "price_range";
    public string FutureMetric { get; set; } = "ending_return";
    public DateTime SignalFrom { get; set; } = new(2024, 3, 1);
    public DateTime SignalTo { get; set; } = new(2026, 9, 30);
    public DateTime SnapshotFrom { get; set; } = new(2023, 12, 5);
    public DateTime SnapshotTo { get; set; } = new(2026, 12, 4);
    public int BootstrapDraws { get; set; } = 2000;
    public int BootstrapSeed { get; set; } = 602026;
}
public sealed class GreenWeeksAnalysisResult
{
    public List<GreenWeeksEvent> Events { get; set; } = new();
    public List<GreenWeeksCell> Cells { get; set; } = new();
    public GreenWeeksCoverage Coverage { get; set; } = new();
}
public sealed class GreenWeeksEvent
{
    public string EventId { get; set; } = "";
    public int InstrumentId { get; set; }
    public string Symbol { get; set; } = "";
    public string Name { get; set; } = "";
    public string Exchange { get; set; } = "";
    public string? Isin { get; set; }
    public string CapGroup { get; set; } = "";
    public decimal? MarketCapInrCrore { get; set; }
    public DateTime SignalDate { get; set; }
    public decimal SignalClose { get; set; }
    public DateTime PatternStart { get; set; }
    public decimal FourWeekReturnPct { get; set; }
    public Dictionary<string, GreenWeeksLookback> Lookbacks { get; set; } = new();
    public Dictionary<string, GreenWeeksOutcome> Outcomes { get; set; } = new();
}
public sealed class GreenWeeksLookback
{
    public string Status { get; set; } = "";
    public DateTime WindowStart { get; set; }
    public DateTime WindowEnd { get; set; }
    public int MissingSessions { get; set; }
    public decimal? RangePct { get; set; }
    public decimal? MaxDrawdownPct { get; set; }
    public DateTime? PeakDate { get; set; }
    public DateTime? TroughDate { get; set; }
    public decimal? PeakPrice { get; set; }
    public decimal? TroughPrice { get; set; }
}
public sealed class GreenWeeksOutcome
{
    public string Status { get; set; } = "";
    public string FutureMetric { get; set; } = "ending_return";
    public DateTime? ReferenceDate { get; set; }
    public decimal? ReferencePrice { get; set; }
    public DateTime? PeakDate { get; set; }
    public decimal? PeakPrice { get; set; }
    public DateTime? WindowStart { get; set; }
    public DateTime? WindowEnd { get; set; }
    public DateTime? EntryDate { get; set; }
    public decimal? EntryPrice { get; set; }
    public DateTime? TargetDate { get; set; }
    public DateTime? ExitDate { get; set; }
    public decimal? ExitPrice { get; set; }
    public decimal? ReturnPct { get; set; }
    public decimal? MfePct { get; set; }
    public decimal? MaePct { get; set; }
    public decimal? MaxDrawdownPct { get; set; }
    public int MissingSessions { get; set; }
}
public class GreenWeeksDistribution
{
    public int MatureCount { get; set; }
    public int UniqueStocks { get; set; }
    public double? WinRatePct { get; set; }
    public double? MedianReturnPct { get; set; }
    public double? MeanReturnPct { get; set; }
    public double? P10ReturnPct { get; set; }
    public double? P90ReturnPct { get; set; }
    public double? GainAtLeast5Pct { get; set; }
    public double? GainAtLeast10Pct { get; set; }
    public double? GainAtLeast20Pct { get; set; }
    public int[] GainBins { get; set; } = new int[41];
    public int[] LossBins { get; set; } = new int[41];
    public int ZeroCount { get; set; }
}
public sealed class GreenWeeksCell : GreenWeeksDistribution
{
    public string CapGroup { get; set; } = "";
    public string PastMetric { get; set; } = "price_range";
    public string FutureMetric { get; set; } = "ending_return";
    public decimal PastBandLowerPct { get; set; }
    public decimal PastBandUpperPct { get; set; }
    public string PastBandLabel { get; set; } = "";
    public int LookbackMonths { get; set; }
    public decimal ThresholdPct { get; set; }
    public int HorizonMonths { get; set; }
    public int EligibleEvents { get; set; }
    public int PendingCount { get; set; }
    public int MissingCount { get; set; }
    public int InsufficientCount { get; set; }
    public int LookbackMissingCount { get; set; }
    public bool LimitedEvidence { get; set; }
    public double? MedianMfePct { get; set; }
    public double? MedianMaePct { get; set; }
    public double? MedianMaxDrawdownPct { get; set; }
    public double? WinRateLiftPp { get; set; }
    public GreenWeeksBaseline Baseline { get; set; } = new();
    public List<GreenWeeksYear> Years { get; set; } = new();
    public GreenWeeksInterval WinRateCi { get; set; } = new();
}
public sealed class GreenWeeksBaseline : GreenWeeksDistribution { public string Method { get; set; } = ""; }
public sealed class GreenWeeksInterval
{
    public double? LowerPct { get; set; }
    public double? UpperPct { get; set; }
    public int Draws { get; set; }
    public string Method { get; set; } = "";
}
public sealed class GreenWeeksYear
{
    public int Year { get; set; }
    public int MatureCount { get; set; }
    public int UniqueStocks { get; set; }
    public double? WinRatePct { get; set; }
    public double? MedianReturnPct { get; set; }
}
public sealed class GreenWeeksCoverage
{
    public long SnapshotRows { get; set; }
    public DateTime SnapshotFrom { get; set; }
    public DateTime SnapshotTo { get; set; }
    public DateTime SignalFrom { get; set; }
    public DateTime SignalTo { get; set; }
    public int TotalCompanies { get; set; }
    public int IncludedCompanies { get; set; }
    public int EmptyCompanies { get; set; }
    public int IdentityHolds { get; set; }
    public int TotalEvents { get; set; }
    public string CalendarBasis { get; set; } = "";
    public Dictionary<string, int> CalendarSessions { get; set; } = new();
    public Dictionary<string, int> LookbackStatuses { get; set; } = new();
    public Dictionary<string, int> OutcomeStatuses { get; set; } = new();
    public List<GreenWeeksCompanyCoverage> Companies { get; set; } = new();
}
public sealed class GreenWeeksCompanyCoverage
{
    public int InstrumentId { get; set; }
    public string Symbol { get; set; } = "";
    public string Exchange { get; set; } = "";
    public string CapGroup { get; set; } = "";
    public string Status { get; set; } = "";
    public int CandleCount { get; set; }
    public int Events { get; set; }
    public int IncompleteWeeks { get; set; }
    public DateTime? FirstDate { get; set; }
    public DateTime? LastDate { get; set; }
}
