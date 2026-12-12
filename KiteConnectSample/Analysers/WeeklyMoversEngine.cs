#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;

namespace KiteConnectSample.Analysers;

/// <summary>Maximum rise between a strictly earlier daily low and a later daily high.</summary>
public static class WeeklyMoversEngine
{
    public static void ValidateConfig(WeeklyMoversConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        if (config.SnapshotFrom == default || config.SnapshotTo == default ||
            config.SnapshotFrom.TimeOfDay != TimeSpan.Zero || config.SnapshotTo.TimeOfDay != TimeSpan.Zero ||
            config.SnapshotFrom.DayOfWeek != DayOfWeek.Monday || config.SnapshotTo < config.SnapshotFrom ||
            config.SnapshotTo > config.SnapshotFrom.AddDays(4))
            throw new ArgumentException("Weekly movers require a Monday start and an ascending cutoff within that Monday-Friday week.");
    }

    public static WeeklyMoversResult Run(IEnumerable<GreenWeeksCandle> input,
        IReadOnlyList<GreenWeeksCompany> companies, WeeklyMoversConfig config)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(companies);
        ValidateConfig(config);
        if (companies.Count == 0 || companies.Any(c => c.InstrumentId <= 0 || string.IsNullOrWhiteSpace(c.Symbol) ||
            c.Exchange is not ("NSE" or "BSE")) || companies.Select(c => c.InstrumentId).Distinct().Count() != companies.Count)
            throw new ArgumentException("The company universe must have unique stable IDs and exact NSE/BSE symbols.");
        var byId = companies.ToDictionary(c => c.InstrumentId);
        var prices = new Dictionary<int, List<GreenWeeksCandle>>();
        var calendars = new Dictionary<string, SortedSet<DateTime>>(StringComparer.Ordinal);
        long totalRows = 0;
        foreach (var candle in input)
        {
            if (!byId.TryGetValue(candle.InstrumentId, out var company) || !company.BackfillEligible)
                throw new ArgumentException("Snapshot contains an unknown or held instrument: " + candle.InstrumentId);
            if (candle.Date.TimeOfDay != TimeSpan.Zero || candle.Date < config.SnapshotFrom || candle.Date > config.SnapshotTo)
                throw new ArgumentException("Snapshot candle is outside the frozen week bounds.");
            if (candle.Open <= 0 || candle.High <= 0 || candle.Low <= 0 || candle.Close <= 0 ||
                candle.Low > Math.Min(candle.Open, candle.Close) || candle.High < Math.Max(candle.Open, candle.Close))
                throw new ArgumentException("Invalid weekly-movers OHLC: " + candle.InstrumentId);
            if (!prices.TryGetValue(candle.InstrumentId, out var stock)) prices[candle.InstrumentId] = stock = new();
            stock.Add(candle);
            if (!calendars.TryGetValue(company.Exchange, out var calendar)) calendars[company.Exchange] = calendar = new();
            calendar.Add(candle.Date);
            totalRows++;
        }
        var result = new WeeklyMoversResult
        {
            WeekFrom = Date(config.SnapshotFrom), WeekTo = Date(config.SnapshotTo),
            TotalCompanies = companies.Count, EligibleCompanies = companies.Count(c => c.BackfillEligible),
            CandleCount = totalRows,
            LatestCandleDate = calendars.Values.SelectMany(c => c).Select(Date).OrderDescending().FirstOrDefault()
        };
        foreach (var company in companies.OrderBy(c => c.InstrumentId))
        {
            var cap = GreenWeeksEngine.ClassifyMarketCap(company.MarketCapInrCrore);
            if (!string.IsNullOrEmpty(company.CapGroup) && company.CapGroup != cap)
                throw new ArgumentException("Saved cap group disagrees with its value: " + company.InstrumentId);
            var rows = prices.GetValueOrDefault(company.InstrumentId) ?? new();
            rows.Sort((a, b) => a.Date.CompareTo(b.Date));
            for (var i = 1; i < rows.Count; i++)
                if (rows[i - 1].Date == rows[i].Date)
                    throw new ArgumentException("Duplicate daily candle for stable instrument ID " + company.InstrumentId);
            var observed = calendars.GetValueOrDefault(company.Exchange) ?? new();
            var dates = rows.Select(c => c.Date).ToHashSet();
            var missing = observed.Where(d => !dates.Contains(d)).Select(Date).ToArray();
            var item = new WeeklyMoversStock
            {
                InstrumentId = company.InstrumentId, Symbol = company.Symbol, Name = company.Name,
                Exchange = company.Exchange, Isin = company.Isin, CapGroup = cap,
                MarketCapInrCrore = company.MarketCapInrCrore, Eligible = company.BackfillEligible,
                CandleCount = rows.Count, ExpectedSessions = observed.Count, MissingDates = missing,
                Status = !company.BackfillEligible ? "identity_hold" : rows.Count == 0 ? "empty_history" :
                    rows.Count < 2 ? "insufficient_sessions" : missing.Length > 0 ? "partial_history" : "included",
                FirstDate = rows.Count > 0 ? Date(rows[0].Date) : null,
                LastDate = rows.Count > 0 ? Date(rows[^1].Date) : null,
                WeekOpen = rows.Count > 0 ? rows[0].Open : null,
                WeekClose = rows.Count > 0 ? rows[^1].Close : null,
                WeekChangePct = rows.Count > 0 ? 100m * (rows[^1].Close / rows[0].Open - 1m) : null,
                Daily = rows.Select(c => new WeeklyMoversDay(Date(c.Date), c.Open, c.High, c.Low, c.Close)).ToArray()
            };
            if (rows.Count >= 2)
            {
                var earlierLow = rows[0];
                decimal? best = null;
                for (var i = 1; i < rows.Count; i++)
                {
                    // Evaluate before considering this day's low: no same-day ordering is inferred.
                    var change = 100m * (rows[i].High / earlierLow.Low - 1m);
                    if (!best.HasValue || change > best.Value)
                    {
                        best = change;
                        item.MinDate = Date(earlierLow.Date); item.MinPrice = earlierLow.Low;
                        item.MaxDate = Date(rows[i].Date); item.MaxPrice = rows[i].High;
                    }
                    if (rows[i].Low < earlierLow.Low) earlierLow = rows[i];
                }
                item.MovePct = best;
                item.IsCandidate = company.BackfillEligible && best > 0m;
            }
            result.Stocks.Add(item);
        }
        result.Stocks = result.Stocks.OrderByDescending(s => s.MovePct.HasValue)
            .ThenByDescending(s => s.MovePct).ThenBy(s => s.Symbol, StringComparer.Ordinal)
            .ThenBy(s => s.InstrumentId).ToList();
        result.Coverage = new WeeklyMoversCoverage
        {
            WeekFrom = result.WeekFrom, WeekTo = result.WeekTo, SnapshotRows = totalRows,
            TotalCompanies = companies.Count, EligibleCompanies = result.EligibleCompanies,
            CalendarSessions = calendars.ToDictionary(p => p.Key, p => p.Value.Select(Date).ToArray()),
            StatusCounts = result.Stocks.GroupBy(s => s.Status).ToDictionary(g => g.Key, g => g.Count()),
            Companies = result.Stocks.Select(s => new WeeklyMoversCompanyCoverage
            {
                InstrumentId = s.InstrumentId, Symbol = s.Symbol, Exchange = s.Exchange,
                CapGroup = s.CapGroup, Status = s.Status, CandleCount = s.CandleCount,
                ExpectedSessions = s.ExpectedSessions, MissingDates = s.MissingDates
            }).OrderBy(s => s.InstrumentId).ToList()
        };
        return result;
    }

    private static string Date(DateTime value) => value.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
}

public sealed class WeeklyMoversConfig
{
    public DateTime SnapshotFrom { get; set; }
    public DateTime SnapshotTo { get; set; }
}
public sealed class WeeklyMoversResult
{
    public string Producer { get; set; } = "DreamAlpha.WeeklyMovers/v1";
    public DateTimeOffset GeneratedAtUtc { get; set; } = DateTimeOffset.UtcNow;
    public string WeekFrom { get; set; } = "";
    public string WeekTo { get; set; } = "";
    public string? LatestCandleDate { get; set; }
    public string Formula { get; set; } = "Maximum 100*(later daily High / strictly earlier daily Low - 1) within the frozen week";
    public string Ordering { get; set; } = "Low date must be strictly before high date. Same-day high/low sequence is unknown and excluded.";
    public string CapDefinitions { get; set; } = "INR crore: large>=100000; mid>=20000 and<100000; small>=2000 and<20000; micro>0 and<2000; unknown otherwise. Saved snapshot cohorts, not official AMFI classifications or historical caps.";
    public Dictionary<string, decimal> DefaultThresholds { get; set; } = new() { ["large"] = 5m, ["mid"] = 10m, ["small"] = 10m, ["micro"] = 15m, ["unknown"] = 10m };
    public int TotalCompanies { get; set; }
    public int EligibleCompanies { get; set; }
    public long CandleCount { get; set; }
    public List<WeeklyMoversStock> Stocks { get; set; } = new();
    public WeeklyMoversCoverage Coverage { get; set; } = new();
}
public sealed class WeeklyMoversStock
{
    public int InstrumentId { get; set; }
    public string Symbol { get; set; } = "";
    public string Name { get; set; } = "";
    public string Exchange { get; set; } = "";
    public string? Isin { get; set; }
    public string CapGroup { get; set; } = "";
    public decimal? MarketCapInrCrore { get; set; }
    public bool Eligible { get; set; }
    public string Status { get; set; } = "";
    public string CoverageStatus => Status;
    public bool IsCandidate { get; set; }
    public int CandleCount { get; set; }
    public int ExpectedSessions { get; set; }
    public string[] MissingDates { get; set; } = Array.Empty<string>();
    public string? FirstDate { get; set; }
    public string? LastDate { get; set; }
    public string? MinDate { get; set; }
    public decimal? MinPrice { get; set; }
    public string? MaxDate { get; set; }
    public decimal? MaxPrice { get; set; }
    public decimal? MovePct { get; set; }
    public decimal? WeekOpen { get; set; }
    public decimal? WeekClose { get; set; }
    public decimal? WeekChangePct { get; set; }
    public WeeklyMoversDay[] Daily { get; set; } = Array.Empty<WeeklyMoversDay>();
}
public sealed record WeeklyMoversDay(string Date, decimal Open, decimal High, decimal Low, decimal Close);
public sealed class WeeklyMoversCoverage
{
    public string WeekFrom { get; set; } = "";
    public string WeekTo { get; set; } = "";
    public long SnapshotRows { get; set; }
    public int TotalCompanies { get; set; }
    public int EligibleCompanies { get; set; }
    public string CalendarBasis { get; set; } = "Union of observed saved dates by exchange inside the frozen Monday-Friday window; not an independent official exchange-calendar completeness certificate.";
    public string PartialHistoryNote { get; set; } = "Ordered rises use observed valid pairs only. Missing sessions can understate the actual week's maximum rise; partial histories remain labelled and are never forward-filled.";
    public Dictionary<string, string[]> CalendarSessions { get; set; } = new();
    public Dictionary<string, int> StatusCounts { get; set; } = new();
    public List<WeeklyMoversCompanyCoverage> Companies { get; set; } = new();
}
public sealed class WeeklyMoversCompanyCoverage
{
    public int InstrumentId { get; set; }
    public string Symbol { get; set; } = "";
    public string Exchange { get; set; } = "";
    public string CapGroup { get; set; } = "";
    public string Status { get; set; } = "";
    public int CandleCount { get; set; }
    public int ExpectedSessions { get; set; }
    public string[] MissingDates { get; set; } = Array.Empty<string>();
}
