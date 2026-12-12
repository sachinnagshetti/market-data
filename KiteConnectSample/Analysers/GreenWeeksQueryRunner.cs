#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.SqlClient;

namespace KiteConnectSample.Analysers;

/// <summary>Read-only SQL snapshot followed by deterministic offline research. No migrations or broker access.</summary>
public static class GreenWeeksQueryRunner
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        PropertyNameCaseInsensitive = true,
        WriteIndented = false
    };

    public static void Run(string directory)
    {
        directory = Path.GetFullPath(directory);
        var config = JsonSerializer.Deserialize<GreenWeeksConfig>(File.ReadAllText(Path.Combine(directory, "query.json")), JsonOptions)
            ?? throw new InvalidDataException("Missing query configuration.");
        var companies = JsonSerializer.Deserialize<List<GreenWeeksCompany>>(File.ReadAllText(Path.Combine(directory, "companies.json")), JsonOptions)
            ?? throw new InvalidDataException("Missing enriched companies.");
        if (File.Exists(Path.Combine(directory, "summary.json"))) throw new IOException("Results already exist. Create a new numbered query to rerun.");
        if (config.SnapshotFrom > config.SnapshotTo || config.SignalFrom > config.SignalTo || config.SignalTo > config.SnapshotTo)
            throw new InvalidDataException("Invalid frozen date bounds.");
        string snapshot = Path.Combine(directory, "candles.csv.gz");
        if (!File.Exists(snapshot)) Capture(directory, config, companies);
        using var receipt = JsonDocument.Parse(File.ReadAllText(Path.Combine(directory, "snapshot.json")));
        string expected = receipt.RootElement.GetProperty("gzip_sha256").GetString()!;
        if (Hash(snapshot) != expected) throw new InvalidDataException("Frozen candle snapshot hash mismatch.");
        if (Hash(Path.Combine(directory, "companies.json")) != receipt.RootElement.GetProperty("companies_sha256").GetString())
            throw new InvalidDataException("Frozen company selection hash mismatch.");
        if (receipt.RootElement.GetProperty("requested_from").GetString() != config.SnapshotFrom.ToString("yyyy-MM-dd")
            || receipt.RootElement.GetProperty("requested_to").GetString() != config.SnapshotTo.ToString("yyyy-MM-dd"))
            throw new InvalidDataException("Frozen snapshot date bounds disagree with the query.");
        Console.WriteLine("Reading verified frozen candles; all further calculations are offline.");
        var candles = ReadCandles(snapshot).ToList();
        if (candles.Count != receipt.RootElement.GetProperty("row_count").GetInt64()) throw new InvalidDataException("Frozen snapshot row count mismatch.");
        var result = GreenWeeksEngine.Run(candles, companies, config);
        WriteJson(Path.Combine(directory, "events.json"), result.Events);
        WriteJson(Path.Combine(directory, "summary.json"), new
        {
            producer = "DreamAlpha.GreenWeeksAnalysis/v2",
            generated_at_utc = DateTimeOffset.UtcNow,
            cells = result.Cells,
            methodology = new
            {
                week = "Monday-Friday, first open to last close; once at fourth green week",
                past_metric = config.PastMetric,
                future_metric = config.FutureMetric,
                range = config.PastMetric == "ordered_drawdown" ? "Maximum 100*(earlier daily high - strictly later daily low)/earlier daily high; same-day pairs excluded; trailing months through signal date" : "100 * (maximum daily high - minimum daily low) / minimum daily low; trailing calendar months through signal date",
                entry = config.FutureMetric == "peak_from_signal_close" ? "Reference is fourth-green-week close; future search starts at first observed session strictly after signal" : "Next observed exchange session open",
                exit = config.FutureMetric == "peak_from_signal_close" ? "Highest daily high strictly after signal through signal plus calendar months inclusive; no session beyond anniversary and no assumed trade exit" : "First observed exchange session on or after entry plus horizon calendar months",
                price_basis = "Frozen downloaded Zerodha provider prices; no additional adjustment, dividend reinvestment, costs or taxes",
                source_explanation = "https://kite.trade/forum/discussion/15971/getting-the-right-closing-prices-adjusted-for-corporate-actions",
                cap_basis = "Saved snapshot groups; observation dates may be unknown. Not point-in-time historic classification.",
                selection_bias = "Current saved universe omits some delisted or unavailable companies; retrospective cap groups have survivorship and selection bias.",
                probability_basis = "Descriptive historical event frequencies, not calibrated future investment probabilities. Different streak outcomes may overlap.",
                calendar_basis = "Observed exchange-wide saved daily dates; not independently certified official exchange-session completeness.",
                threshold_groups = config.PastMetric == "ordered_drawdown" ? "Mutually exclusive maximum-fall bands [0,10],(10,20],(20,30],(30,40],(40,50],(50,100]. Complete longer-window drawdown cannot be smaller than a nested shorter-window drawdown; band membership may change." : "Cumulative and overlapping; do not add counts across thresholds."
            }
        });
        WriteJson(Path.Combine(directory, "coverage.json"), result.Coverage);
        Console.WriteLine($"Analysis complete: {result.Events.Count:N0} streak events, {result.Cells.Count:N0} comparison cells.");
    }

    private static void Capture(string directory, GreenWeeksConfig config, IReadOnlyList<GreenWeeksCompany> companies)
    {
        string leasePath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DreamAlpha", "MarketData", ".daily-backfill-acquisition.lock");
        Directory.CreateDirectory(Path.GetDirectoryName(leasePath)!);
        using var lease = new FileStream(leasePath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        Console.WriteLine("Acquired candle lease for read-only snapshot; announcement writer is unaffected.");
        var builder = new SqlConnectionStringBuilder(AppConfig.ConnectionString)
        {
            ConnectTimeout = 30, ApplicationName = "DreamAlpha.GreenWeeks.ReadOnlySnapshot", ApplicationIntent = ApplicationIntent.ReadOnly
        };
        using var connection = new SqlConnection(builder.ConnectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandTimeout = 180;
        command.CommandText = "SELECT CONVERT(nvarchar(128),SERVERPROPERTY('ServerName'))";
        if (!string.Equals(Convert.ToString(command.ExecuteScalar()), @"RINAI\SQLEXPRESS", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Unexpected SQL Server instance.");
        var eligible = companies.Where(c => c.BackfillEligible).ToDictionary(c => c.InstrumentId);
        using var universeDocument = JsonDocument.Parse(File.ReadAllText(Path.Combine(directory, "companies.json")));
        var identityRows = universeDocument.RootElement.EnumerateArray().Where(r => r.GetProperty("backfill_eligible").GetBoolean())
            .ToDictionary(r => r.GetProperty("instrument_id").GetInt32(), r => r.Clone());
        command.CommandText = "SELECT Id, Exchange, TradingSymbol, InstrumentToken FROM dbo.KiteInstruments";
        int identities = 0;
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
            {
                int id = reader.GetInt32(0);
                if (!identityRows.TryGetValue(id, out var row)) continue;
                if (reader.GetString(1) != row.GetProperty("exchange").GetString() || reader.GetString(2) != row.GetProperty("symbol").GetString()
                    || reader.GetInt64(3) != row.GetProperty("instrument_token").GetInt64())
                    throw new InvalidDataException("Frozen universe/SQL identity mismatch for stable ID " + id);
                identities++;
            }
        }
        if (identities != eligible.Count) throw new InvalidDataException("Missing frozen eligible SQL identities.");
        command.Parameters.AddWithValue("@from", config.SnapshotFrom.Date);
        command.Parameters.AddWithValue("@to", config.SnapshotTo.Date);
        const string fingerprintSql = "SELECT COUNT_BIG(*), CHECKSUM_AGG(BINARY_CHECKSUM(InstrumentId,TimeStamp,[Open],High,Low,[Close],Volume,OI,Interval)) FROM dbo.StocksHistoricalData WHERE Interval='day' AND TimeStamp>=@from AND TimeStamp<=@to";
        (long Count, int? Checksum) Fingerprint()
        {
            command.CommandText = fingerprintSql;
            using var r = command.ExecuteReader(); r.Read();
            return (r.GetInt64(0), r.IsDBNull(1) ? null : r.GetInt32(1));
        }
        var before = Fingerprint();
        long rows = 0, outside = 0;
        DateTime? first = null, last = null;
        var instruments = new HashSet<int>();
        string partial = Path.Combine(directory, "candles.csv.gz.partial");
        command.CommandText = "SELECT InstrumentId,TimeStamp,[Open],High,Low,[Close] FROM dbo.StocksHistoricalData WHERE Interval='day' AND TimeStamp>=@from AND TimeStamp<=@to ORDER BY InstrumentId,TimeStamp";
        using (var reader = command.ExecuteReader(System.Data.CommandBehavior.SequentialAccess))
        using (var file = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        using (var gzip = new GZipStream(file, CompressionLevel.Optimal))
        using (var writer = new StreamWriter(gzip, new UTF8Encoding(false)))
        {
            writer.NewLine = "\n";
            writer.WriteLine("instrument_id,date,open,high,low,close");
            while (reader.Read())
            {
                int id = reader.GetInt32(0);
                if (!eligible.ContainsKey(id)) { outside++; continue; }
                DateTime date = reader.GetDateTime(1);
                writer.Write(id.ToString(CultureInfo.InvariantCulture)); writer.Write(',');
                writer.Write(date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
                for (int i = 2; i < 6; i++) { writer.Write(','); writer.Write(reader.GetDecimal(i).ToString(CultureInfo.InvariantCulture)); }
                writer.WriteLine(); rows++; instruments.Add(id);
                first = first == null || date < first ? date : first;
                last = last == null || date > last ? date : last;
                if (rows % 500000 == 0) Console.WriteLine($"Frozen {rows:N0} candle rows...");
            }
        }
        var after = Fingerprint();
        if (before != after) throw new InvalidDataException("Daily source changed during snapshot. Retain partial evidence and prepare a new query.");
        File.Move(partial, Path.Combine(directory, "candles.csv.gz"));
        WriteJson(Path.Combine(directory, "snapshot.json"), new
        {
            producer = "DreamAlpha.GreenWeeks.ReadOnlySnapshot/v1", captured_at_utc = DateTimeOffset.UtcNow,
            server = @"RINAI\SQLEXPRESS", database = "MarketData", table = "dbo.StocksHistoricalData", interval = "day",
            requested_from = config.SnapshotFrom.ToString("yyyy-MM-dd"), requested_to = config.SnapshotTo.ToString("yyyy-MM-dd"),
            first_date = first?.ToString("yyyy-MM-dd"), last_date = last?.ToString("yyyy-MM-dd"),
            row_count = rows, instrument_count = instruments.Count, excluded_outside_frozen_eligible_universe = outside,
            source_count_before = before.Count, source_count_after = after.Count,
            source_checksum_before = before.Checksum, source_checksum_after = after.Checksum,
            identity_count_verified = identities, gzip_sha256 = Hash(Path.Combine(directory, "candles.csv.gz")),
            companies_sha256 = Hash(Path.Combine(directory, "companies.json")),
            query_sha256 = Hash(Path.Combine(directory, "query.json")),
            statement = "SELECT-only extraction under exclusive existing candle OS lease; no database changes, broker calls or announcement locks. Checksums supplement immutable snapshot SHA256 and are not cryptographic source-row equality proofs."
        });
        Console.WriteLine($"Snapshot verified: {rows:N0} rows, {instruments.Count:N0} companies.");
    }

    public static IEnumerable<GreenWeeksCandle> ReadCandles(string path)
    {
        using var file = File.OpenRead(path);
        using var gzip = new GZipStream(file, CompressionMode.Decompress);
        using var reader = new StreamReader(gzip);
        if (reader.ReadLine() != "instrument_id,date,open,high,low,close") throw new InvalidDataException("Unexpected candle snapshot columns.");
        string? line;
        while ((line = reader.ReadLine()) != null)
        {
            var c = line.Split(',');
            if (c.Length != 6) throw new InvalidDataException("Invalid snapshot row.");
            yield return new GreenWeeksCandle(int.Parse(c[0], CultureInfo.InvariantCulture), DateTime.ParseExact(c[1], "yyyy-MM-dd", CultureInfo.InvariantCulture),
                decimal.Parse(c[2], CultureInfo.InvariantCulture), decimal.Parse(c[3], CultureInfo.InvariantCulture), decimal.Parse(c[4], CultureInfo.InvariantCulture), decimal.Parse(c[5], CultureInfo.InvariantCulture));
        }
    }

    public static void WriteJson(string path, object value)
    {
        string temp = path + ".partial";
        using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        { JsonSerializer.Serialize(stream, value, JsonOptions); stream.Flush(true); }
        File.Move(temp, path);
    }
    private static string Hash(string path) { using var f = File.OpenRead(path); return Convert.ToHexString(SHA256.HashData(f)).ToLowerInvariant(); }
}
