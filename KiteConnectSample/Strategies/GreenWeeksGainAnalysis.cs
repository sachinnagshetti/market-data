using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.EntityFrameworkCore;
using OfficeOpenXml;
using KiteConnectSample.Models;
using KiteConnectSample.Helpers.Reader;

namespace KiteConnectSample.Strategies
{
    /// <summary>
    /// Temporary analysis: reads the ConsecutiveGreenWeeks Excel file,
    /// checks if there was at least 10% price increase in the next 6 months
    /// after each 4-consecutive-green-weeks occurrence.
    /// </summary>
    public class GreenWeeksGainAnalysis
    {
        public static void Run(string excelFilePath)
        {
            ExcelPackage.License.SetNonCommercialOrganization("KiteConnectSample");

            // 1. Read results from Excel
            var greenWeekResults = ReadExcel(excelFilePath);
            Console.WriteLine($"Read {greenWeekResults.Count} entries from Excel.\n");

            // 2. Get unique instrument keys to query DB efficiently
            // Workbook IDs are resolved below before querying candle history.

            // 3. Load historical data for those instruments from DB
            Dictionary<int, List<StocksHistoricalData>> historicalByInstrument;
            using (var db = new AppDbContext())
            {
                var master = db.KiteInstruments.AsNoTracking().ToList();
                foreach (var entry in greenWeekResults)
                    entry.InstrumentId = InstrumentTokenReader.ResolveWorkbookInstrument(master, entry.StockName, entry.InstrumentationKey, entry.InstrumentId).Id;
                var instrumentIds = greenWeekResults.Select(r => r.InstrumentId.Value).Distinct().ToList();
                var allData = db.StocksHistoricalData
                    .AsNoTracking()
                    .Where(s => instrumentIds.Contains(s.InstrumentId))
                    .Select(s => new StocksHistoricalData
                    {
                        InstrumentId = s.InstrumentId,
                        InstrumentationKey = s.Instrument.InstrumentToken.ToString(),
                        StockName = s.Instrument.TradingSymbol,
                        TimeStamp = s.TimeStamp,
                        Open = s.Open,
                        Close = s.Close,
                        Low = s.Low
                    })
                    .OrderBy(s => s.TimeStamp)
                    .ToList();

                historicalByInstrument = allData.GroupBy(s => s.InstrumentId)
                    .ToDictionary(g => g.Key, g => g.ToList());
            }

            // 4. Analyse each green week result
            var analysisResults = new List<AnalysisResult>();
            int gainCount = 0;
            int[] lookbackMonths = { 6, 12, 24, 36, 48, 60 };
            string[] lookbackLabels = { "6M", "1Y", "2Y", "3Y", "4Y", "5Y" };

            foreach (var entry in greenWeekResults)
            {
                if (!historicalByInstrument.TryGetValue(entry.InstrumentId.Value, out var history))
                    continue;

                DateTime startWeek = entry.StartWeek;
                DateTime endWeek = entry.EndWeek;
                DateTime sixMonthsLater = endWeek.AddMonths(6);

                // Get the open price of the first trading day of the start week
                var startWeekCandle = history
                    .Where(h => h.TimeStamp >= startWeek)
                    .OrderBy(h => h.TimeStamp)
                    .FirstOrDefault();

                if (startWeekCandle == null) continue;

                decimal openPrice = startWeekCandle.Open;

                // Get close price on the end week (last trading day of that week or nearest)
                var endWeekCandle = history
                    .Where(h => h.TimeStamp <= endWeek)
                    .OrderByDescending(h => h.TimeStamp)
                    .FirstOrDefault();

                if (endWeekCandle == null) continue;

                decimal basePrice = endWeekCandle.Close;

                // Get all candles in the next 6 months
                var futureCandles = history
                    .Where(h => h.TimeStamp > endWeek && h.TimeStamp <= sixMonthsLater)
                    .ToList();

                if (futureCandles.Count == 0) continue;

                decimal maxClose = futureCandles.Max(h => h.Close);
                decimal percentChange = ((maxClose - basePrice) / basePrice) * 100;
                bool hit10Percent = percentChange >= 10;

                if (hit10Percent) gainCount++;

                // Calculate lookback lows for each period
                var lookbackLows = new decimal?[lookbackMonths.Length];
                var lookbackPcts = new decimal?[lookbackMonths.Length];

                for (int lb = 0; lb < lookbackMonths.Length; lb++)
                {
                    DateTime lookbackStart = startWeek.AddMonths(-lookbackMonths[lb]);
                    var pastCandles = history
                        .Where(h => h.TimeStamp >= lookbackStart && h.TimeStamp < startWeek)
                        .ToList();

                    if (pastCandles.Count > 0)
                    {
                        decimal lowestLow = pastCandles.Min(h => h.Low);
                        lookbackLows[lb] = lowestLow;
                        lookbackPcts[lb] = ((openPrice - lowestLow) / lowestLow) * 100;
                    }
                }

                analysisResults.Add(new AnalysisResult
                {
                    InstrumentId = entry.InstrumentId,
                    StockName = entry.StockName,
                    InstrumentationKey = entry.InstrumentationKey,
                    StartWeek = entry.StartWeek,
                    EndWeek = entry.EndWeek,
                    OpenPriceAtStart = openPrice,
                    BasePriceAtEnd = basePrice,
                    MaxCloseIn6Months = maxClose,
                    PercentChange = percentChange,
                    Hit10Percent = hit10Percent,
                    LookbackLows = lookbackLows,
                    LookbackPcts = lookbackPcts
                });
            }

            // 5. Print results
            Console.WriteLine(string.Format("{0,-15} {1,-12} {2,10} {3,10} {4,10} {5,6} {6,10} {7,8} {8,8} {9,8} {10,8} {11,8} {12,8}",
                "Stock", "StartWeek", "Open", "Base Price", "Max 6M", "10%+?",
                "Low 6M", "% 6M", "% 1Y", "% 2Y", "% 3Y", "% 4Y", "% 5Y"));
            Console.WriteLine(new string('-', 145));

            foreach (var r in analysisResults)
            {
                Console.WriteLine(string.Format("{0,-15} {1,-12} {2,10:F2} {3,10:F2} {4,10:F2} {5,6} {6,10} {7,8} {8,8} {9,8} {10,8} {11,8} {12,8}",
                    r.StockName,
                    r.StartWeek.ToString("yyyy-MM-dd"),
                    r.OpenPriceAtStart,
                    r.BasePriceAtEnd,
                    r.MaxCloseIn6Months,
                    r.Hit10Percent ? "YES" : "NO",
                    r.LookbackLows[0].HasValue ? r.LookbackLows[0].Value.ToString("F2") : "N/A",
                    r.LookbackPcts[0].HasValue ? r.LookbackPcts[0].Value.ToString("F1") + "%" : "N/A",
                    r.LookbackPcts[1].HasValue ? r.LookbackPcts[1].Value.ToString("F1") + "%" : "N/A",
                    r.LookbackPcts[2].HasValue ? r.LookbackPcts[2].Value.ToString("F1") + "%" : "N/A",
                    r.LookbackPcts[3].HasValue ? r.LookbackPcts[3].Value.ToString("F1") + "%" : "N/A",
                    r.LookbackPcts[4].HasValue ? r.LookbackPcts[4].Value.ToString("F1") + "%" : "N/A",
                    r.LookbackPcts[5].HasValue ? r.LookbackPcts[5].Value.ToString("F1") + "%" : "N/A"));
            }

            Console.WriteLine($"\n--- Summary ---");
            Console.WriteLine($"Total entries analysed: {analysisResults.Count}");
            Console.WriteLine($"Hit 10%+ gain in 6 months: {gainCount} ({(analysisResults.Count > 0 ? (gainCount * 100.0 / analysisResults.Count).ToString("F1") : "0")}%)");
            Console.WriteLine($"Did not hit 10%: {analysisResults.Count - gainCount}");

            // 6. Export to Excel
            ExportToExcel(analysisResults, gainCount);
        }

        private static List<GreenWeekEntry> ReadExcel(string path)
        {
            var results = new List<GreenWeekEntry>();
            var file = new FileInfo(path);

            if (!file.Exists)
            {
                Console.WriteLine($"File not found: {path}");
                return results;
            }

            using (var package = new ExcelPackage(file))
            {
                var ws = package.Workbook.Worksheets[0];
                if (ws.Dimension == null)
                {
                    Console.WriteLine("Excel worksheet is empty.");
                    return results;
                }
                int rowCount = ws.Dimension.Rows;

                for (int row = 2; row <= rowCount; row++)
                {
                    if (!DateTime.TryParse(ws.Cells[row, 3].Text, out var startWeek) ||
                        !DateTime.TryParse(ws.Cells[row, 4].Text, out var endWeek))
                        continue;

                    results.Add(new GreenWeekEntry
                    {
                        StockName = ws.Cells[row, 1].Text,
                        InstrumentId = ReadInstrumentId(ws, row),
                        InstrumentationKey = ws.Cells[row, 2].Text,
                        StartWeek = startWeek,
                        EndWeek = endWeek
                    });
                }
            }

            return results;
        }

        private static void ExportToExcel(List<AnalysisResult> results, int gainCount)
        {
            string outputDir = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "output", "GreenWeeksGainAnalysis");
            Directory.CreateDirectory(outputDir);
            string fileName = Path.Combine(outputDir, $"GreenWeeksGainAnalysis_{DateTime.Now:yyyyMMdd_HHmmss}.xlsx");
            var file = new FileInfo(fileName);
            string[] lookbackLabels = { "6M", "1Y", "2Y", "3Y", "4Y", "5Y" };

            using (var package = new ExcelPackage(file))
            {
                var ws = package.Workbook.Worksheets.Add("Analysis");

                ws.Cells[1, 1].Value = "Stock Name";
                ws.Cells[1, 2].Value = "Instrumentation Key";
                ws.Cells[1, 3].Value = "Start Week";
                ws.Cells[1, 4].Value = "End Week";
                ws.Cells[1, 5].Value = "Open Price (Start)";
                ws.Cells[1, 6].Value = "Base Price (End)";
                ws.Cells[1, 7].Value = "Max Close (6M Future)";
                ws.Cells[1, 8].Value = "% Change (Future)";
                ws.Cells[1, 9].Value = "10%+ Gain?";

                // Lookback columns: Low and % for each period
                int col = 10;
                for (int lb = 0; lb < lookbackLabels.Length; lb++)
                {
                    ws.Cells[1, col].Value = $"Low {lookbackLabels[lb]} Ago";
                    ws.Cells[1, col + 1].Value = $"% Rise from {lookbackLabels[lb]} Low";
                    col += 2;
                }

                ws.Cells[1, col].Value = "Instrument ID";
                int totalCols = col;
                using (var header = ws.Cells[1, 1, 1, totalCols])
                {
                    header.Style.Font.Bold = true;
                }

                for (int i = 0; i < results.Count; i++)
                {
                    int row = i + 2;
                    ws.Cells[row, 1].Value = results[i].StockName;
                    ws.Cells[row, 2].Value = results[i].InstrumentationKey;
                    ws.Cells[row, 3].Value = results[i].StartWeek.ToString("yyyy-MM-dd");
                    ws.Cells[row, 4].Value = results[i].EndWeek.ToString("yyyy-MM-dd");
                    ws.Cells[row, 5].Value = (double)results[i].OpenPriceAtStart;
                    ws.Cells[row, 6].Value = (double)results[i].BasePriceAtEnd;
                    ws.Cells[row, 7].Value = (double)results[i].MaxCloseIn6Months;
                    ws.Cells[row, 8].Value = (double)results[i].PercentChange;
                    ws.Cells[row, 9].Value = results[i].Hit10Percent ? "YES" : "NO";

                    col = 10;
                    for (int lb = 0; lb < lookbackLabels.Length; lb++)
                    {
                        if (results[i].LookbackLows[lb].HasValue)
                        {
                            ws.Cells[row, col].Value = (double)results[i].LookbackLows[lb].Value;
                            ws.Cells[row, col + 1].Value = (double)results[i].LookbackPcts[lb].Value;
                        }
                        else
                        {
                            ws.Cells[row, col].Value = "N/A";
                            ws.Cells[row, col + 1].Value = "N/A";
                        }
                        col += 2;
                    }
                    ws.Cells[row, col].Value = results[i].InstrumentId;
                }

                // Summary sheet
                var summary = package.Workbook.Worksheets.Add("Summary");
                summary.Cells[1, 1].Value = "Total Entries";
                summary.Cells[1, 2].Value = results.Count;
                summary.Cells[2, 1].Value = "10%+ Gain Count";
                summary.Cells[2, 2].Value = gainCount;
                summary.Cells[3, 1].Value = "Success Rate (%)";
                summary.Cells[3, 2].Value = results.Count > 0 ? Math.Round(gainCount * 100.0 / results.Count, 1) : 0;
                summary.Cells[1, 1, 3, 1].Style.Font.Bold = true;

                ws.Cells.AutoFitColumns();
                summary.Cells.AutoFitColumns();
                package.Save();
            }

            Console.WriteLine($"\nAnalysis exported to: {file.FullName}");
        }

        private class GreenWeekEntry
        {
            public int? InstrumentId { get; set; }
            public string StockName { get; set; }
            public string InstrumentationKey { get; set; }
            public DateTime StartWeek { get; set; }
            public DateTime EndWeek { get; set; }
        }

        private class AnalysisResult
        {
            public int? InstrumentId { get; set; }
            public string StockName { get; set; }
            public string InstrumentationKey { get; set; }
            public DateTime StartWeek { get; set; }
            public DateTime EndWeek { get; set; }
            public decimal OpenPriceAtStart { get; set; }
            public decimal BasePriceAtEnd { get; set; }
            public decimal MaxCloseIn6Months { get; set; }
            public decimal PercentChange { get; set; }
            public bool Hit10Percent { get; set; }
            public decimal?[] LookbackLows { get; set; }
            public decimal?[] LookbackPcts { get; set; }
        }

        /// <summary>
        /// Reads the GreenWeeksGainAnalysis Excel and shows distribution:
        /// Filter: previous 6M gain <= 10% AND previous 1Y gain <= 20%
        /// Then check how many hit 10%+ gain in next 6 months.
        /// </summary>
        public static void RunDistributionAnalysis(string analysisExcelPath)
        {
            ExcelPackage.License.SetNonCommercialOrganization("KiteConnectSample");

            var file = new FileInfo(analysisExcelPath);
            if (!file.Exists)
            {
                Console.WriteLine($"File not found: {analysisExcelPath}");
                return;
            }

            var allRows = new List<DistributionRow>();

            using (var package = new ExcelPackage(file))
            {
                var ws = package.Workbook.Worksheets["Analysis"];
                if (ws == null || ws.Dimension == null)
                {
                    Console.WriteLine("'Analysis' worksheet not found or is empty.");
                    return;
                }
                int rowCount = ws.Dimension.Rows;

                // Columns: 1=Stock, 2=InstrKey, 3=StartWeek, 4=EndWeek, 5=OpenPrice, 6=BasePrice,
                //          7=MaxClose6M, 8=%Change, 9=10%+Gain?,
                //          10=Low6M, 11=%Rise6M, 12=Low1Y, 13=%Rise1Y, ...
                for (int row = 2; row <= rowCount; row++)
                {
                    var r = new DistributionRow
                    {
                        StockName = ws.Cells[row, 1].Text,
                        InstrumentId = ReadInstrumentId(ws, row),
                        InstrumentationKey = ws.Cells[row, 2].Text,
                        StartWeek = ws.Cells[row, 3].Text,
                        EndWeek = ws.Cells[row, 4].Text,
                        OpenPrice = ParseDecimal(ws.Cells[row, 5]),
                        BasePrice = ParseDecimal(ws.Cells[row, 6]),
                        MaxClose6M = ParseDecimal(ws.Cells[row, 7]),
                        FuturePercentChange = ParseDecimal(ws.Cells[row, 8]),
                        Hit10Percent = ws.Cells[row, 9].Text == "YES",
                        Rise6MPct = ParseNullableDecimal(ws.Cells[row, 11]),
                        Rise1YPct = ParseNullableDecimal(ws.Cells[row, 13])
                    };
                    allRows.Add(r);
                }
            }

            Console.WriteLine($"Total rows in analysis: {allRows.Count}\n");

            // Filter: previous 6M rise <= 10% AND previous 1Y rise <= 20%
            var filtered = allRows
                .Where(r => r.Rise6MPct.HasValue && r.Rise1YPct.HasValue
                         && r.Rise6MPct.Value <= 10
                         && r.Rise1YPct.Value <= 20)
                .ToList();

            int totalFiltered = filtered.Count;
            int hitCount = filtered.Count(r => r.Hit10Percent);
            int missCount = totalFiltered - hitCount;

            Console.WriteLine("=== FILTER: 6M lookback rise <= 10% AND 1Y lookback rise <= 20% ===\n");
            Console.WriteLine($"Entries matching filter: {totalFiltered} (out of {allRows.Count})");
            Console.WriteLine($"Hit 10%+ gain in next 6 months: {hitCount} ({(totalFiltered > 0 ? (hitCount * 100.0 / totalFiltered).ToString("F1") : "0")}%)");
            Console.WriteLine($"Did not hit 10%: {missCount} ({(totalFiltered > 0 ? (missCount * 100.0 / totalFiltered).ToString("F1") : "0")}%)");

            // Distribution of future % change for filtered entries
            Console.WriteLine("\n--- Distribution of future % change (filtered entries) ---\n");

            var brackets = new[] { -100, -10, 0, 5, 10, 15, 20, 30, 50, 100, 500, 10000 };
            var bracketLabels = new[] { "< -10%", "-10% to 0%", "0% to 5%", "5% to 10%", "10% to 15%", "15% to 20%", "20% to 30%", "30% to 50%", "50% to 100%", "100% to 500%", "> 500%" };

            Console.WriteLine(string.Format("{0,-18} {1,8} {2,8}", "Range", "Count", "% of Total"));
            Console.WriteLine(new string('-', 38));

            for (int i = 0; i < bracketLabels.Length; i++)
            {
                int lower = brackets[i];
                int upper = brackets[i + 1];
                int count = filtered.Count(r => r.FuturePercentChange >= lower && r.FuturePercentChange < upper);
                double pct = totalFiltered > 0 ? count * 100.0 / totalFiltered : 0;
                Console.WriteLine(string.Format("{0,-18} {1,8} {2,7:F1}%", bracketLabels[i], count, pct));
            }

            // Show the matching entries
            Console.WriteLine($"\n--- Filtered Entries (6M rise <= 10%, 1Y rise <= 20%) ---\n");
            Console.WriteLine(string.Format("{0,-15} {1,-12} {2,10} {3,10} {4,10} {5,8} {6,8} {7,6}",
                "Stock", "StartWeek", "Open", "Base", "Max 6M", "6M Rise", "1Y Rise", "10%+?"));
            Console.WriteLine(new string('-', 90));

            foreach (var r in filtered)
            {
                Console.WriteLine(string.Format("{0,-15} {1,-12} {2,10:F2} {3,10:F2} {4,10:F2} {5,7:F1}% {6,7:F1}% {7,6}",
                    r.StockName, r.StartWeek, r.OpenPrice, r.BasePrice, r.MaxClose6M,
                    r.Rise6MPct ?? 0, r.Rise1YPct ?? 0, r.Hit10Percent ? "YES" : "NO"));
            }

            // Days above/below base price analysis
            Console.WriteLine("\n--- Days Above/Below Base Price (closing price at 4th week) ---\n");

            // Resolve each reference by stable ID or an unambiguous legacy symbol/token pair.
            Dictionary<int, List<StocksHistoricalData>> histByInstrument;
            using (var db = new AppDbContext())
            {
                var master = db.KiteInstruments.AsNoTracking().ToList();
                foreach (var entry in filtered)
                    entry.InstrumentId = InstrumentTokenReader.ResolveWorkbookInstrument(master, entry.StockName, entry.InstrumentationKey, entry.InstrumentId).Id;
                var instrumentIds = filtered.Select(r => r.InstrumentId.Value).Distinct().ToList();
                var allHist = db.StocksHistoricalData
                    .AsNoTracking()
                    .Where(s => instrumentIds.Contains(s.InstrumentId))
                    .Select(s => new StocksHistoricalData
                    {
                        InstrumentId = s.InstrumentId,
                        InstrumentationKey = s.Instrument.InstrumentToken.ToString(),
                        TimeStamp = s.TimeStamp,
                        Close = s.Close
                    })
                    .OrderBy(s => s.TimeStamp)
                    .ToList();

                histByInstrument = allHist.GroupBy(s => s.InstrumentId)
                    .ToDictionary(g => g.Key, g => g.ToList());
            }

            int totalDaysAbove = 0, totalDaysBelow = 0, totalDaysEqual = 0;
            Console.WriteLine(string.Format("{0,-15} {1,-12} {2,10} {3,8} {4,8} {5,8} {6,8}",
                "Stock", "EndWeek", "Base", "Days", "Above%", "Below%", "10%+?"));
            Console.WriteLine(new string('-', 80));

            foreach (var r in filtered)
            {
                if (!histByInstrument.TryGetValue(r.InstrumentId.Value, out var history))
                    continue;

                DateTime endWeek = DateTime.Parse(r.EndWeek);
                DateTime sixMonthsLater = endWeek.AddMonths(6);

                var futureDays = history
                    .Where(h => h.TimeStamp > endWeek && h.TimeStamp <= sixMonthsLater)
                    .ToList();

                if (futureDays.Count == 0) continue;

                int daysAbove = futureDays.Count(d => d.Close > r.BasePrice);
                int daysBelow = futureDays.Count(d => d.Close < r.BasePrice);
                int daysEqual = futureDays.Count(d => d.Close == r.BasePrice);
                double abovePct = daysAbove * 100.0 / futureDays.Count;
                double belowPct = daysBelow * 100.0 / futureDays.Count;

                totalDaysAbove += daysAbove;
                totalDaysBelow += daysBelow;
                totalDaysEqual += daysEqual;

                Console.WriteLine(string.Format("{0,-15} {1,-12} {2,10:F2} {3,8} {4,7:F1}% {5,7:F1}% {6,8}",
                    r.StockName, r.EndWeek, r.BasePrice, futureDays.Count, abovePct, belowPct,
                    r.Hit10Percent ? "YES" : "NO"));
            }

            int grandTotal = totalDaysAbove + totalDaysBelow + totalDaysEqual;
            Console.WriteLine($"\n--- Aggregate Days Above/Below ---");
            Console.WriteLine($"Total trading days analysed: {grandTotal}");
            Console.WriteLine($"Days above base price: {totalDaysAbove} ({(grandTotal > 0 ? (totalDaysAbove * 100.0 / grandTotal).ToString("F1") : "0")}%)");
            Console.WriteLine($"Days below base price: {totalDaysBelow} ({(grandTotal > 0 ? (totalDaysBelow * 100.0 / grandTotal).ToString("F1") : "0")}%)");
            Console.WriteLine($"Days equal to base price: {totalDaysEqual} ({(grandTotal > 0 ? (totalDaysEqual * 100.0 / grandTotal).ToString("F1") : "0")}%)");
        }

        /// <summary>
        /// Same filter as RunDistributionAnalysis (6M rise ≤ 10% AND 1Y rise ≤ 20%)
        /// but checks gain distribution over next 1 YEAR instead of 6 months.
        /// Reports: ≥10%, ≥5%, mid (0-5%), negative return counts.
        /// </summary>
        public static void RunDistributionAnalysis1Y(string analysisExcelPath)
        {
            ExcelPackage.License.SetNonCommercialOrganization("KiteConnectSample");

            var file = new FileInfo(analysisExcelPath);
            if (!file.Exists)
            {
                Console.WriteLine($"File not found: {analysisExcelPath}");
                return;
            }

            var allRows = new List<DistributionRow>();

            using (var package = new ExcelPackage(file))
            {
                var ws = package.Workbook.Worksheets["Analysis"];
                if (ws == null || ws.Dimension == null)
                {
                    Console.WriteLine("'Analysis' worksheet not found or is empty.");
                    return;
                }
                int rowCount = ws.Dimension.Rows;

                for (int row = 2; row <= rowCount; row++)
                {
                    var r = new DistributionRow
                    {
                        StockName = ws.Cells[row, 1].Text,
                        InstrumentId = ReadInstrumentId(ws, row),
                        InstrumentationKey = ws.Cells[row, 2].Text,
                        StartWeek = ws.Cells[row, 3].Text,
                        EndWeek = ws.Cells[row, 4].Text,
                        OpenPrice = ParseDecimal(ws.Cells[row, 5]),
                        BasePrice = ParseDecimal(ws.Cells[row, 6]),
                        MaxClose6M = ParseDecimal(ws.Cells[row, 7]),
                        FuturePercentChange = ParseDecimal(ws.Cells[row, 8]),
                        Hit10Percent = ws.Cells[row, 9].Text == "YES",
                        Rise6MPct = ParseNullableDecimal(ws.Cells[row, 11]),
                        Rise1YPct = ParseNullableDecimal(ws.Cells[row, 13])
                    };
                    allRows.Add(r);
                }
            }

            Console.WriteLine($"Total rows in analysis: {allRows.Count}\n");

            // Filter: previous 6M rise <= 10% AND previous 1Y rise <= 20%
            var filtered = allRows
                .Where(r => r.Rise6MPct.HasValue && r.Rise1YPct.HasValue
                         && r.Rise6MPct.Value <= 10
                         && r.Rise1YPct.Value <= 20)
                .ToList();

            int totalFiltered = filtered.Count;
            Console.WriteLine("=== FILTER: 6M lookback rise <= 10% AND 1Y lookback rise <= 20% ===");
            Console.WriteLine($"=== FORWARD PERIOD: Next 1 YEAR (max close in 1 year) ===\n");
            Console.WriteLine($"Entries matching filter: {totalFiltered} (out of {allRows.Count})\n");

            // Load historical data from DB to compute 1-year forward max close
            // Resolve each reference by stable ID or an unambiguous legacy symbol/token pair.
            Dictionary<int, List<StocksHistoricalData>> histByInstrument;
            using (var db = new AppDbContext())
            {
                var master = db.KiteInstruments.AsNoTracking().ToList();
                foreach (var entry in filtered)
                    entry.InstrumentId = InstrumentTokenReader.ResolveWorkbookInstrument(master, entry.StockName, entry.InstrumentationKey, entry.InstrumentId).Id;
                var instrumentIds = filtered.Select(r => r.InstrumentId.Value).Distinct().ToList();
                var allHist = db.StocksHistoricalData
                    .AsNoTracking()
                    .Where(s => instrumentIds.Contains(s.InstrumentId))
                    .Select(s => new StocksHistoricalData
                    {
                        InstrumentId = s.InstrumentId,
                        InstrumentationKey = s.Instrument.InstrumentToken.ToString(),
                        StockName = s.Instrument.TradingSymbol,
                        TimeStamp = s.TimeStamp,
                        Close = s.Close
                    })
                    .OrderBy(s => s.TimeStamp)
                    .ToList();

                histByInstrument = allHist.GroupBy(s => s.InstrumentId)
                    .ToDictionary(g => g.Key, g => g.ToList());
            }

            // Compute 1-year forward returns
            var results1Y = new List<(string Stock, string StartWeek, string EndWeek,
                decimal BasePrice, decimal MaxClose1Y, decimal PctChange1Y,
                decimal Rise6M, decimal Rise1Y, int FutureDays)>();

            foreach (var r in filtered)
            {
                if (!histByInstrument.TryGetValue(r.InstrumentId.Value, out var history))
                    continue;

                DateTime endWeek = DateTime.Parse(r.EndWeek);
                DateTime oneYearLater = endWeek.AddYears(1);

                var futureDays = history
                    .Where(h => h.TimeStamp > endWeek && h.TimeStamp <= oneYearLater)
                    .ToList();

                if (futureDays.Count == 0) continue;

                decimal maxClose = futureDays.Max(d => d.Close);
                decimal pctChange = ((maxClose - r.BasePrice) / r.BasePrice) * 100;

                results1Y.Add((r.StockName, r.StartWeek, r.EndWeek,
                    r.BasePrice, maxClose, pctChange,
                    r.Rise6MPct ?? 0, r.Rise1YPct ?? 0, futureDays.Count));
            }

            // Category counts
            int hit10Plus = results1Y.Count(r => r.PctChange1Y >= 10);
            int hit5to10 = results1Y.Count(r => r.PctChange1Y >= 5 && r.PctChange1Y < 10);
            int hit0to5 = results1Y.Count(r => r.PctChange1Y >= 0 && r.PctChange1Y < 5);
            int negative = results1Y.Count(r => r.PctChange1Y < 0);
            int total1Y = results1Y.Count;

            Console.WriteLine($"Entries with 1Y forward data: {total1Y}\n");

            Console.WriteLine("=== RETURN CATEGORIES (Max close in next 1 year vs Base Price) ===\n");
            Console.WriteLine(string.Format("{0,-25} {1,8} {2,10}", "Category", "Count", "% of Total"));
            Console.WriteLine(new string('-', 45));
            Console.WriteLine(string.Format("{0,-25} {1,8} {2,9:F1}%", ">= 10% return", hit10Plus, total1Y > 0 ? hit10Plus * 100.0 / total1Y : 0));
            Console.WriteLine(string.Format("{0,-25} {1,8} {2,9:F1}%", "5% to <10% return", hit5to10, total1Y > 0 ? hit5to10 * 100.0 / total1Y : 0));
            Console.WriteLine(string.Format("{0,-25} {1,8} {2,9:F1}%", "0% to <5% return", hit0to5, total1Y > 0 ? hit0to5 * 100.0 / total1Y : 0));
            Console.WriteLine(string.Format("{0,-25} {1,8} {2,9:F1}%", "Negative return", negative, total1Y > 0 ? negative * 100.0 / total1Y : 0));
            Console.WriteLine(new string('-', 45));
            Console.WriteLine(string.Format("{0,-25} {1,8}", "TOTAL", total1Y));

            // Positive vs negative summary
            int positiveCount = hit10Plus + hit5to10 + hit0to5;
            Console.WriteLine($"\nPositive outcomes: {positiveCount} ({(total1Y > 0 ? (positiveCount * 100.0 / total1Y).ToString("F1") : "0")}%)");
            Console.WriteLine($"Negative outcomes: {negative} ({(total1Y > 0 ? (negative * 100.0 / total1Y).ToString("F1") : "0")}%)");

            // Statistics
            if (total1Y > 0)
            {
                decimal avgReturn = results1Y.Average(r => r.PctChange1Y);
                decimal medianReturn = results1Y.OrderBy(r => r.PctChange1Y).ElementAt(total1Y / 2).PctChange1Y;
                decimal maxReturn = results1Y.Max(r => r.PctChange1Y);
                decimal minReturn = results1Y.Min(r => r.PctChange1Y);

                Console.WriteLine($"\nAverage max return (1Y): {avgReturn:F1}%");
                Console.WriteLine($"Median max return (1Y):  {medianReturn:F1}%");
                Console.WriteLine($"Best return:             {maxReturn:F1}%");
                Console.WriteLine($"Worst return:            {minReturn:F1}%");
            }

            // Detailed distribution buckets
            Console.WriteLine("\n--- Detailed Distribution of 1Y max % change ---\n");

            var brackets = new[] { -100, -10, -5, 0, 5, 10, 15, 20, 30, 50, 75, 100, 200, 500, 10000 };
            var bracketLabels = new[] { "< -10%", "-10% to -5%", "-5% to 0%", "0% to 5%", "5% to 10%",
                "10% to 15%", "15% to 20%", "20% to 30%", "30% to 50%", "50% to 75%",
                "75% to 100%", "100% to 200%", "200% to 500%", "> 500%" };

            Console.WriteLine(string.Format("{0,-18} {1,8} {2,10} {3}", "Range", "Count", "% of Total", "  Bar"));
            Console.WriteLine(new string('-', 60));

            for (int i = 0; i < bracketLabels.Length; i++)
            {
                int lower = brackets[i];
                int upper = brackets[i + 1];
                int count = results1Y.Count(r => r.PctChange1Y >= lower && r.PctChange1Y < upper);
                double pct = total1Y > 0 ? count * 100.0 / total1Y : 0;
                string bar = new string('█', (int)Math.Round(pct / 2));
                Console.WriteLine(string.Format("{0,-18} {1,8} {2,9:F1}%  {3}", bracketLabels[i], count, pct, bar));
            }

            // Show all filtered entries with 1Y data
            Console.WriteLine($"\n--- Filtered Entries with 1Y Forward Return ---\n");
            Console.WriteLine(string.Format("{0,-15} {1,-12} {2,10} {3,10} {4,10} {5,8} {6,8} {7,8} {8,6}",
                "Stock", "StartWeek", "Base", "Max 1Y", "1Y Chg%", "6M Rise", "1Y Rise", "Days", "Cat"));
            Console.WriteLine(new string('-', 100));

            foreach (var r in results1Y.OrderByDescending(r => r.PctChange1Y))
            {
                string category = r.PctChange1Y >= 10 ? "10%+" :
                                  r.PctChange1Y >= 5 ? "5-10%" :
                                  r.PctChange1Y >= 0 ? "0-5%" : "NEG";

                Console.WriteLine(string.Format("{0,-15} {1,-12} {2,10:F2} {3,10:F2} {4,9:F1}% {5,7:F1}% {6,7:F1}% {7,8} {8,6}",
                    r.Stock, r.StartWeek, r.BasePrice, r.MaxClose1Y, r.PctChange1Y,
                    r.Rise6M, r.Rise1Y, r.FutureDays, category));
            }

            // Show negative return entries specifically
            var negEntries = results1Y.Where(r => r.PctChange1Y < 0).OrderBy(r => r.PctChange1Y).ToList();
            if (negEntries.Count > 0)
            {
                Console.WriteLine($"\n--- Negative Return Entries ({negEntries.Count}) ---\n");
                Console.WriteLine(string.Format("{0,-15} {1,-12} {2,10} {3,10} {4,10}",
                    "Stock", "StartWeek", "Base", "Max 1Y", "1Y Chg%"));
                Console.WriteLine(new string('-', 62));
                foreach (var r in negEntries)
                {
                    Console.WriteLine(string.Format("{0,-15} {1,-12} {2,10:F2} {3,10:F2} {4,9:F1}%",
                        r.Stock, r.StartWeek, r.BasePrice, r.MaxClose1Y, r.PctChange1Y));
                }
            }
        }

        private static int? ReadInstrumentId(ExcelWorksheet worksheet, int row)
        {
            for (int col = 1; col <= worksheet.Dimension.Columns; col++)
            {
                if (!string.Equals(worksheet.Cells[1, col].Text, "Instrument ID", StringComparison.Ordinal)) continue;
                if (!int.TryParse(worksheet.Cells[row, col].Text, out var id) || id <= 0)
                    throw new InvalidDataException($"Invalid stable instrument ID in workbook row {row}.");
                return id;
            }
            return null; // Legacy workbooks must match both symbol and current provider token unambiguously.
        }

        private static decimal ParseDecimal(ExcelRange cell)
        {
            if (cell.Value is double d) return (decimal)d;
            if (decimal.TryParse(cell.Text, out var v)) return v;
            return 0;
        }

        private static decimal? ParseNullableDecimal(ExcelRange cell)
        {
            if (cell.Text == "N/A" || string.IsNullOrWhiteSpace(cell.Text)) return null;
            if (cell.Value is double d) return (decimal)d;
            if (decimal.TryParse(cell.Text, out var v)) return v;
            return null;
        }

        private class DistributionRow
        {
            public int? InstrumentId { get; set; }
            public string StockName { get; set; }
            public string InstrumentationKey { get; set; }
            public string StartWeek { get; set; }
            public string EndWeek { get; set; }
            public decimal OpenPrice { get; set; }
            public decimal BasePrice { get; set; }
            public decimal MaxClose6M { get; set; }
            public decimal FuturePercentChange { get; set; }
            public bool Hit10Percent { get; set; }
            public decimal? Rise6MPct { get; set; }
            public decimal? Rise1YPct { get; set; }
        }
    }
}
