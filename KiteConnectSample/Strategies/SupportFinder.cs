using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.EntityFrameworkCore;
using KiteConnectSample.Models;
using KiteConnectSample.Helpers.Reader;

namespace KiteConnectSample.Strategies
{
    public class SupportFinder : IStrategy
    {
        public string Name => "Support Level Finder";

        public void Execute()
        {
            Console.Write("Enter trading symbol (e.g., NSE:INFY, TATASTEEL): ");
            string stockName = Console.ReadLine()?.Trim().ToUpperInvariant();

            if (string.IsNullOrEmpty(stockName))
            {
                Console.WriteLine("No stock name provided.");
                return;
            }

            Console.Write("Lookback period in months (default 12): ");
            string input = Console.ReadLine()?.Trim();
            int months = 12;
            if (!string.IsNullOrEmpty(input) && int.TryParse(input, out int m) && m > 0)
                months = m;

            FindSupports(stockName, months);
        }

        public static void FindSupports(string stockName, int lookbackMonths = 12, string exchange = null)
        {
            if (lookbackMonths <= 0) throw new ArgumentOutOfRangeException(nameof(lookbackMonths));
            DateTime cutoff = DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(5.5)).Date.AddMonths(-lookbackMonths);
            List<StocksHistoricalData> dailyData;
            using (var db = new AppDbContext())
            {
                // Resolve one exact identity before reading any prices; a partial match must never mix stocks.
                var instrument = InstrumentTokenReader.ResolveSymbol(db, stockName, exchange);
                stockName = $"{instrument.Exchange}:{instrument.TradingSymbol}";
                dailyData = db.StocksHistoricalData.AsNoTracking()
                    .Where(s => s.InstrumentId == instrument.Id && s.TimeStamp >= cutoff)
                    .OrderBy(s => s.TimeStamp).ToList();
            }
            if (dailyData.Count == 0)
            {
                Console.WriteLine($"No daily data found for '{stockName}'.");
                return;
            }

            decimal currentPrice = dailyData.Last().Close;
            DateTime latestDate = dailyData.Last().TimeStamp;

            Console.WriteLine($"\n{'=',-60}");
            Console.WriteLine($"  SUPPORT LEVELS for {stockName}");
            Console.WriteLine($"  Current Price: {currentPrice:F2} (as of {latestDate:yyyy-MM-dd})");
            Console.WriteLine($"  Lookback: {lookbackMonths} months ({dailyData.Count} trading days)");
            Console.WriteLine($"{'=',-60}\n");

            // 1. Swing Lows (local minima using Low prices)
            var swingLows = FindSwingLows(dailyData, windowSize: 5);
            Console.WriteLine($"--- Swing Lows (local minima, window=5 days each side) ---\n");
            Console.WriteLine(string.Format("{0,-12} {1,10} {2,10} {3,10}",
                "Date", "Low", "Close", "% from CMP"));
            Console.WriteLine(new string('-', 46));

            foreach (var sl in swingLows.OrderBy(s => s.TimeStamp))
            {
                decimal pctFromCurrent = ((currentPrice - sl.Low) / sl.Low) * 100;
                Console.WriteLine(string.Format("{0,-12} {1,10:F2} {2,10:F2} {3,9:F1}%",
                    sl.TimeStamp.ToString("yyyy-MM-dd"), sl.Low, sl.Close, pctFromCurrent));
            }

            // 2. Cluster swing lows into support zones (within 2% of each other)
            var supportZones = ClusterSupports(swingLows.Select(s => s.Low).ToList(), tolerancePct: 2.0m);
            Console.WriteLine($"\n--- Support Zones (clustered within 2%) ---\n");
            Console.WriteLine(string.Format("{0,10} {1,10} {2,8} {3,10} {4,10}",
                "Zone Low", "Zone High", "Touches", "Avg Price", "% from CMP"));
            Console.WriteLine(new string('-', 52));

            foreach (var zone in supportZones.OrderByDescending(z => z.AvgPrice))
            {
                decimal pctFromCurrent = ((currentPrice - zone.AvgPrice) / zone.AvgPrice) * 100;
                Console.WriteLine(string.Format("{0,10:F2} {1,10:F2} {2,8} {3,10:F2} {4,9:F1}%",
                    zone.Low, zone.High, zone.TouchCount, zone.AvgPrice, pctFromCurrent));
            }

            // 3. Key support levels below current price
            var supportsBelow = supportZones
                .Where(z => z.AvgPrice < currentPrice)
                .OrderByDescending(z => z.AvgPrice)
                .ToList();

            Console.WriteLine($"\n--- Key Supports BELOW Current Price ({currentPrice:F2}) ---\n");
            if (supportsBelow.Count == 0)
            {
                Console.WriteLine("  No support levels found below current price.");
            }
            else
            {
                Console.WriteLine(string.Format("{0,-6} {1,10} {2,8} {3,10} {4,10}",
                    "Level", "Price", "Touches", "Distance%", "Strength"));
                Console.WriteLine(new string('-', 48));

                for (int i = 0; i < supportsBelow.Count; i++)
                {
                    var zone = supportsBelow[i];
                    decimal distance = ((currentPrice - zone.AvgPrice) / currentPrice) * 100;
                    string strength = zone.TouchCount >= 3 ? "STRONG" :
                                      zone.TouchCount == 2 ? "MODERATE" : "WEAK";

                    Console.WriteLine(string.Format("{0,-6} {1,10:F2} {2,8} {3,9:F1}% {4,10}",
                        $"S{i + 1}", zone.AvgPrice, zone.TouchCount, distance, strength));
                }
            }

            // 4. Moving average supports
            Console.WriteLine($"\n--- Moving Average Levels ---\n");
            int[] maPeriods = { 20, 50, 100, 200 };
            foreach (int period in maPeriods)
            {
                if (dailyData.Count >= period)
                {
                    decimal ma = dailyData.TakeLast(period).Average(d => d.Close);
                    decimal pctFromCurrent = ((currentPrice - ma) / ma) * 100;
                    string relation = currentPrice > ma ? "ABOVE" : "BELOW";
                    Console.WriteLine(string.Format("  {0,3}-day MA: {1,10:F2}  ({2,6:F1}% {3})",
                        period, ma, Math.Abs(pctFromCurrent), relation));
                }
                else
                {
                    Console.WriteLine($"  {period,3}-day MA: Insufficient data ({dailyData.Count} days available)");
                }
            }

            // 5. Recent high and Fibonacci levels
            decimal periodHigh = dailyData.Max(d => d.High);
            decimal periodLow = dailyData.Min(d => d.Low);

            Console.WriteLine($"\n--- Fibonacci Retracement Levels (High: {periodHigh:F2}, Low: {periodLow:F2}) ---\n");
            decimal range = periodHigh - periodLow;
            decimal[] fibLevels = { 0.236m, 0.382m, 0.500m, 0.618m, 0.786m };
            string[] fibLabels = { "23.6%", "38.2%", "50.0%", "61.8%", "78.6%" };

            for (int i = 0; i < fibLevels.Length; i++)
            {
                decimal level = periodHigh - (range * fibLevels[i]);
                decimal pctFromCurrent = ((currentPrice - level) / level) * 100;
                string relation = currentPrice > level ? "above" : "below";
                Console.WriteLine(string.Format("  Fib {0}: {1,10:F2}  (CMP {2,6:F1}% {3})",
                    fibLabels[i], level, Math.Abs(pctFromCurrent), relation));
            }

            // 6. Volume-weighted support (VWAP-like levels at lows)
            Console.WriteLine($"\n--- Volume Profile Support (high volume low-price areas) ---\n");
            var volumeSupports = FindVolumeSupports(dailyData, currentPrice, bucketCount: 20);
            if (volumeSupports.Count > 0)
            {
                Console.WriteLine(string.Format("{0,12} {1,12} {2,12} {3,10}",
                    "Price Range", "to", "Avg Volume", "% from CMP"));
                Console.WriteLine(new string('-', 50));

                foreach (var vs in volumeSupports.Take(5))
                {
                    decimal midPrice = (vs.LowBound + vs.HighBound) / 2;
                    decimal pctFromCurrent = ((currentPrice - midPrice) / midPrice) * 100;
                    Console.WriteLine(string.Format("{0,12:F2} {1,12:F2} {2,12:N0} {3,9:F1}%",
                        vs.LowBound, vs.HighBound, vs.AvgVolume, pctFromCurrent));
                }
            }

            // 7. Summary of all support levels
            Console.WriteLine($"\n{'=',-60}");
            Console.WriteLine($"  SUMMARY: All support levels for {stockName}");
            Console.WriteLine($"  Current Price: {currentPrice:F2}");
            Console.WriteLine($"{'=',-60}\n");

            var allSupports = new List<(string Type, decimal Price)>();

            foreach (var zone in supportsBelow)
                allSupports.Add(("Swing Low Zone", zone.AvgPrice));

            foreach (int period in maPeriods)
            {
                if (dailyData.Count >= period)
                {
                    decimal ma = dailyData.TakeLast(period).Average(d => d.Close);
                    if (ma < currentPrice)
                        allSupports.Add(($"{period}-day MA", ma));
                }
            }

            for (int i = 0; i < fibLevels.Length; i++)
            {
                decimal level = periodHigh - (range * fibLevels[i]);
                if (level < currentPrice)
                    allSupports.Add(($"Fib {fibLabels[i]}", level));
            }

            var sorted = allSupports.OrderByDescending(s => s.Price).ToList();
            Console.WriteLine(string.Format("{0,-20} {1,10} {2,10}",
                "Type", "Price", "Distance%"));
            Console.WriteLine(new string('-', 42));

            foreach (var s in sorted)
            {
                decimal dist = ((currentPrice - s.Price) / currentPrice) * 100;
                Console.WriteLine(string.Format("{0,-20} {1,10:F2} {2,9:F1}%",
                    s.Type, s.Price, dist));
            }
        }

        private static List<StocksHistoricalData> FindSwingLows(List<StocksHistoricalData> data, int windowSize)
        {
            var swingLows = new List<StocksHistoricalData>();

            for (int i = windowSize; i < data.Count - windowSize; i++)
            {
                decimal currentLow = data[i].Low;
                bool isSwingLow = true;

                for (int j = i - windowSize; j <= i + windowSize; j++)
                {
                    if (j == i) continue;
                    if (data[j].Low < currentLow)
                    {
                        isSwingLow = false;
                        break;
                    }
                }

                if (isSwingLow)
                    swingLows.Add(data[i]);
            }

            return swingLows;
        }

        private static List<SupportZone> ClusterSupports(List<decimal> prices, decimal tolerancePct)
        {
            if (prices.Count == 0) return new List<SupportZone>();

            var sorted = prices.OrderBy(p => p).ToList();
            var zones = new List<SupportZone>();
            var currentCluster = new List<decimal> { sorted[0] };

            for (int i = 1; i < sorted.Count; i++)
            {
                decimal pctDiff = ((sorted[i] - currentCluster.Average()) / currentCluster.Average()) * 100;

                if (Math.Abs(pctDiff) <= tolerancePct)
                {
                    currentCluster.Add(sorted[i]);
                }
                else
                {
                    zones.Add(new SupportZone
                    {
                        Low = currentCluster.Min(),
                        High = currentCluster.Max(),
                        AvgPrice = currentCluster.Average(),
                        TouchCount = currentCluster.Count
                    });
                    currentCluster = new List<decimal> { sorted[i] };
                }
            }

            zones.Add(new SupportZone
            {
                Low = currentCluster.Min(),
                High = currentCluster.Max(),
                AvgPrice = currentCluster.Average(),
                TouchCount = currentCluster.Count
            });

            return zones;
        }

        private static List<VolumeBucket> FindVolumeSupports(List<StocksHistoricalData> data,
            decimal currentPrice, int bucketCount)
        {
            decimal minPrice = data.Min(d => d.Low);
            decimal maxPrice = data.Max(d => d.High);
            decimal bucketSize = (maxPrice - minPrice) / bucketCount;

            if (bucketSize == 0) return new List<VolumeBucket>();

            var buckets = new List<VolumeBucket>();
            for (int i = 0; i < bucketCount; i++)
            {
                decimal low = minPrice + (i * bucketSize);
                decimal high = low + bucketSize;

                var daysInBucket = data.Where(d => d.Low <= high && d.High >= low).ToList();
                if (daysInBucket.Count > 0)
                {
                    buckets.Add(new VolumeBucket
                    {
                        LowBound = low,
                        HighBound = high,
                        AvgVolume = (decimal)daysInBucket.Average(d => (decimal)d.Volume),
                        DayCount = daysInBucket.Count
                    });
                }
            }

            // Return buckets below current price sorted by highest volume
            return buckets
                .Where(b => b.HighBound < currentPrice)
                .OrderByDescending(b => b.AvgVolume)
                .ToList();
        }

        private class SupportZone
        {
            public decimal Low { get; set; }
            public decimal High { get; set; }
            public decimal AvgPrice { get; set; }
            public int TouchCount { get; set; }
        }

        private class VolumeBucket
        {
            public decimal LowBound { get; set; }
            public decimal HighBound { get; set; }
            public decimal AvgVolume { get; set; }
            public int DayCount { get; set; }
        }
    }
}
