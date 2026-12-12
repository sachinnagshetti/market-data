using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Threading;
using KiteConnectSample.Constants;
using KiteConnectSample.Helpers;
using KiteConnectSample.Helpers.Reader.ZerodhaReader;
using KiteConnectSample.Strategies;
using Microsoft.EntityFrameworkCore;

namespace KiteConnectSample
{
    class Program
    {
        static async Task Main(string[] args)
        {
            if (args.Length > 0 && args[0] == "--analyse-weekly-movers")
            {
                try
                {
                    if (args.Length != 2) throw new ArgumentException("Usage: --analyse-weekly-movers <prepared-query-directory>");
                    Analysers.WeeklyMoversQueryRunner.Run(args[1]);
                }
                catch (Exception exception)
                {
                    Console.Error.WriteLine("Weekly movers analysis failed: " + exception.Message);
                    Environment.ExitCode = 1;
                }
                return;
            }
            if (args.Length > 0 && args[0] == "--analyse-green-weeks")
            {
                try
                {
                    if (args.Length != 2) throw new ArgumentException("Usage: --analyse-green-weeks <prepared-query-directory>");
                    Analysers.GreenWeeksQueryRunner.Run(args[1]);
                }
                catch (Exception exception)
                {
                    Console.Error.WriteLine("Green-week analysis failed: " + exception.Message);
                    Environment.ExitCode = 1;
                }
                return;
            }
            if (args.Length > 0 && args[0] == "--export-reviewed-companies")
            {
                try
                {
                    if (args.Length != 6)
                        throw new ArgumentException("Usage: --export-reviewed-companies <base-companies.json> <identity-review.json> <current-instrument-keys.csv> <current-companies.json> <supplement-companies.json>");
                    var result = CompanyIdentitySupplementExporter.Run(args[1], args[2], args[3], args[4], args[5]);
                    Console.WriteLine($"Reviewed companies: {result.FullCount:N0}; supplement: {result.SupplementCount:N0}; remaining identity holds: {result.HeldCount:N0}.");
                    Console.WriteLine("Current company JSON: " + result.FullOutputPath);
                    Console.WriteLine("Supplement JSON: " + result.SupplementOutputPath);
                }
                catch (Exception exception)
                {
                    Console.Error.WriteLine("Reviewed-company export failed: " + exception.Message);
                    Environment.ExitCode = 1;
                }
                return;
            }
            if (args.Length > 0 && args[0] == "--export-companies")
            {
                try
                {
                    if (args.Length is < 4 or > 5)
                        throw new ArgumentException("Usage: --export-companies <stocks.json> <tijori-root> <companies.json> [frozen-identity-universe.json]");
                    var result = CompanyUniverseExporter.Run(args[1], args[2], args[3], args.Length == 5 ? args[4] : null);
                    Console.WriteLine($"Company export complete: {result.Count:N0} entries, {result.MarketCapCount:N0} market caps, {result.HeldCount:N0} held for identity review.");
                    Console.WriteLine("Company JSON: " + result.OutputPath);
                }
                catch (Exception exception)
                {
                    Console.Error.WriteLine("Company export failed: " + exception.Message);
                    Environment.ExitCode = 1;
                }
                return;
            }
            if (args.Length > 0 && args[0] == "--backfill-daily")
            {
                using var cancellation = new CancellationTokenSource();
                ConsoleCancelEventHandler stop = (_, eventArgs) => { eventArgs.Cancel = true; cancellation.Cancel(); };
                Console.CancelKeyPress += stop;
                try
                {
                    if (args.Length < 5)
                        throw new ArgumentException("Usage: --backfill-daily <companies.json> <from-yyyy-MM-dd> <to-yyyy-MM-dd> <batch-directory> [--max-stocks N] [--retry-failed]");
                    bool retryFailed = false;
                    int? maxStocks = null;
                    for (int index = 5; index < args.Length; index++)
                    {
                        if (args[index] == "--retry-failed" && !retryFailed) retryFailed = true;
                        else if (args[index] == "--max-stocks" && maxStocks == null && index + 1 < args.Length
                            && int.TryParse(args[++index], out int count) && count > 0) maxStocks = count;
                        else throw new ArgumentException("Unknown or invalid daily-backfill option.");
                    }
                    var report = DailyBackfill.Run(args[1], args[2], args[3], args[4], retryFailed, maxStocks, cancellation.Token);
                    Console.WriteLine("Daily backfill status: " + report.Status);
                    Environment.ExitCode = report.ExitCode;
                }
                catch (Exception exception)
                {
                    Console.Error.WriteLine("Daily backfill stopped (" + exception.GetType().Name + "). Inspect the batch checkpoint; committed data are retained.");
                    if (exception is IOException or UnauthorizedAccessException)
                        Console.Error.WriteLine("Local file operation: " + exception.Message + " (code " + exception.HResult.ToString("X8") + ").");
                    if (exception is Microsoft.Data.SqlClient.SqlException sqlException)
                        foreach (Microsoft.Data.SqlClient.SqlError error in sqlException.Errors)
                            Console.Error.WriteLine($"SQL error {error.Number}, state {error.State}, severity {error.Class}: {error.Message}");
                    Environment.ExitCode = 1;
                }
                finally { Console.CancelKeyPress -= stop; }
                return;
            }
            if (args.Length > 0 && args[0] == "--capture-instruments")
            {
                try
                {
                    if (args.Length != 2) throw new ArgumentException("Usage: --capture-instruments <new-output-directory>");
                    await InstrumentMasterCapture.RunAsync(args[1]);
                }
                catch (Exception exception)
                {
                    Console.Error.WriteLine("Instrument capture failed (" + exception.GetType().Name + "). Existing snapshots and SQL are retained.");
                    Environment.ExitCode = 1;
                }
                return;
            }
            if (args.Length > 0 && args[0] == "--export-stocks")
            {
                try
                {
                    if (args.Length != 4)
                        throw new ArgumentException("Usage: --export-stocks <instrument-keys.csv> <reference-directory> <output.json>");
                    StockUniverseExporter.Run(args[1], args[2], args[3]);
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine("Stock universe export failed: " + ex.Message);
                    Environment.ExitCode = 1;
                }
                return;
            }
            if (args.Length > 0 && args[0] == "--import-instruments")
            {
                try
                {
                    if (args.Length < 2 || args.Length > 4 || (args.Length >= 3 && args[2] != "--complete-snapshot")
                        || (args.Length == 4 && args[3] != "--retire-missing-identities"))
                        throw new ArgumentException("Usage: --import-instruments <csv-path> [--complete-snapshot [--retire-missing-identities]]");
                    InstrumentMasterImport.Run(args[1], args.Length >= 3, retireMissingIdentities: args.Length == 4);
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine("Instrument import failed: " + ex.Message);
                    Environment.ExitCode = 1;
                }
                return;
            }
            if (args.Length == 1 && args[0] == "--auth-status")
            {
                var session = KiteAuthStore.Load();
                Console.WriteLine("Kite access token available locally: " + !string.IsNullOrWhiteSpace(AppConfig.AccessToken));
                if (session != null)
                    Console.WriteLine("Stored session expiry (IST): " + session.ExpiresAtUtc.ToOffset(TimeSpan.FromMinutes(330)).ToString("yyyy-MM-dd HH:mm zzz"));
                Console.WriteLine("No network requests made.");
                return;
            }
            if (args.Length == 1 && (args[0] == "--login" || args[0] == "--login-url"))
            {
                try
                {
                    var loginService = new KiteService();
                    Console.WriteLine(loginService.Kite.GetLoginURL());
                    if (args[0] == "--login")
                    {
                        Console.WriteLine("After signing in, paste the request token or full redirect URL (input hidden):");
                        loginService.LoginWithRequestToken(KiteService.ReadTokenInput());
                        Console.WriteLine("Kite session saved encrypted for this Windows user. No instrument or candle download started.");
                    }
                }
                catch (Exception)
                {
                    Console.Error.WriteLine("Kite login failed. Check your local API key/secret and obtain a fresh unused request token.");
                    Environment.ExitCode = 1;
                }
                return;
            }
            if (args.Length == 1 && args[0] == "--migrate")
            {
                try
                {
                    using var db = new AppDbContext();
                    // The administrator bootstrap owns creation and D: file placement.
                    // Open first so EF cannot fall back to creating a database in C: defaults.
                    await db.Database.OpenConnectionAsync();
                    await db.Database.MigrateAsync();
                    Console.WriteLine("MarketData migrations applied.");
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine("MarketData migration failed. Run scripts/Bootstrap-MarketData.sql in an administrator SQL session first.");
                    Console.Error.WriteLine(ex.Message);
                    Environment.ExitCode = 1;
                }
                return;
            }
            try
            {
                Console.WriteLine("Select an option:");
                Console.WriteLine("1 - Fetch historical data");
                Console.WriteLine("1i - Fetch intraday candles (explicit interval and date range)");
                Console.WriteLine("2 - Analyse data (run strategy)");
                Console.WriteLine("  2a - Hello Strategy");
                Console.WriteLine("  2b - 4 Consecutive Green Weekly Candles");
                Console.WriteLine("  2c - Analyse Green Weeks 10% Gain (6 months)");
                Console.WriteLine("  2d - Distribution Analysis (6M/1Y filter, 6M forward)");
                Console.WriteLine("  2e - Distribution Analysis (6M/1Y filter, 1Y forward)");
                Console.WriteLine("  2f - Find Support Levels for a Stock");
                Console.WriteLine("3 - Update Instrument List (from CSV)");
                string choice = Console.ReadLine();

                switch (choice)
                {
                    case "1":
                        var kiteService = new KiteService();

                        try
                        {
                            await kiteService.InitSessionAsync();
                        }
                        catch (Exception e)
                        {
                            Console.WriteLine(e.Message);
                            Environment.ExitCode = 1;
                            return;
                        }

                        try
                        {
                            HistoricalStockDataGetter.GetHistoricalDataForAllStocks(kiteService.Kite, InstrumentTokens.All);
                        }
                        finally
                        {
                            kiteService.Ticker?.Close();
                        }
                        break;

                    case "1i":
                        Console.Write("Interval (minute, 3minute, 5minute, 10minute, 15minute, 30minute, 60minute): ");
                        string interval = Console.ReadLine()?.Trim();
                        var intervalInfo = HistoricalIntervals.Get(interval);
                        if (interval == "day" || interval == "1second")
                            throw new ArgumentException("Choose a supported historical intraday interval.");
                        Console.Write("From, including offset (yyyy-MM-ddTHH:mm:ss+05:30): ");
                        var from = DateTimeOffset.ParseExact(Console.ReadLine(), "yyyy-MM-dd'T'HH:mm:sszzz", System.Globalization.CultureInfo.InvariantCulture);
                        Console.Write("To, including offset (yyyy-MM-ddTHH:mm:ss+05:30): ");
                        var to = DateTimeOffset.ParseExact(Console.ReadLine(), "yyyy-MM-dd'T'HH:mm:sszzz", System.Globalization.CultureInfo.InvariantCulture);
                        if (to < from) throw new ArgumentException("To must not precede From.");
                        Console.Write("Instrument IDs from KiteInstruments, separated by commas: ");
                        var ids = Console.ReadLine().Split(',').Select(int.Parse).Distinct().ToArray();
                        var intradayService = new KiteService();
                        await intradayService.InitSessionAsync();
                        var report = HistoricalStockDataGetter.GetHistoricalData(intradayService.Kite, ids, interval, from, to);
                        foreach (var window in report.Windows)
                            Console.WriteLine($"{window.Request.Instrument.Exchange}:{window.Request.Instrument.TradingSymbol} {interval} {window.Request.FromInclusive:O}..{window.Request.ToInclusive:O}: {window.Status}, {window.Candles} candles. {window.Error}");
                        Console.WriteLine(report.Succeeded ? "Requested windows completed." : "Some requested windows failed; inspect the reported ranges.");
                        if (!report.Succeeded) Environment.ExitCode = 1;
                        break;

                    case "2a":
                        new HelloStrategy().Execute();
                        break;

                    case "2b":
                        new ConsecutiveGreenWeeksStrategy().Execute();
                        break;

                    case "2c":
                        var cgwFile = FindLatestFile("ConsecutiveGreenWeeks", "ConsecutiveGreenWeeks");
                        if (cgwFile != null)
                            GreenWeeksGainAnalysis.Run(cgwFile);
                        break;

                    case "2d":
                        var gaFile = FindLatestFile("GreenWeeksGainAnalysis", "GreenWeeksGainAnalysis");
                        if (gaFile != null)
                            GreenWeeksGainAnalysis.RunDistributionAnalysis(gaFile);
                        break;

                    case "2e":
                        var ga1yFile = FindLatestFile("GreenWeeksGainAnalysis", "GreenWeeksGainAnalysis");
                        if (ga1yFile != null)
                            GreenWeeksGainAnalysis.RunDistributionAnalysis1Y(ga1yFile);
                        break;

                    case "2f":
                        new SupportFinder().Execute();
                        break;

                    case "3":
                        Console.Write("Enter CSV file path (or press Enter for default): ");
                        string csvPath = Console.ReadLine()?.Trim();
                        if (string.IsNullOrEmpty(csvPath))
                            csvPath = null;
                        ZerodhaInstrumentsReader.ReadAndInsertFromCsv(csvPath);
                        break;

                    default:
                        Console.WriteLine("Invalid option.");
                        break;
                }
            }
            catch (Exception ex)
            {
                Environment.ExitCode = 1;
                Console.WriteLine($"\nError: {ex.Message}");
                Console.WriteLine(ex.StackTrace);
            }

            Console.WriteLine("\nProcessing completed. Press any key to exit.");
            Console.ReadKey();
        }

        private static string FindLatestFile(string subfolder, string prefix)
        {
            string outputDir = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "output", subfolder);
            if (!Directory.Exists(outputDir))
            {
                Console.WriteLine($"Output folder not found: {outputDir}");
                return null;
            }

            var latest = Directory.GetFiles(outputDir, $"{prefix}_*.xlsx")
                .OrderByDescending(f => f)
                .FirstOrDefault();

            if (latest == null)
            {
                Console.WriteLine($"No {prefix}_*.xlsx files found in {outputDir}");
                return null;
            }

            Console.WriteLine($"Using: {Path.GetFileName(latest)}");
            return latest;
        }
    }
}
