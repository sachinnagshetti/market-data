#nullable enable
using System;
using System.Collections.Generic;
using System.Data;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.SqlClient;

namespace KiteConnectSample.Analysers;

/// <summary>SELECT-only frozen weekly snapshot, then deterministic offline calculations.</summary>
public static class WeeklyMoversQueryRunner
{
    private const string Producer = "DreamAlpha.WeeklyMovers.ReadOnlySnapshot/v1";
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        PropertyNameCaseInsensitive = true
    };

    public static void Run(string directory)
    {
        directory = Path.GetFullPath(directory);
        var config = JsonSerializer.Deserialize<WeeklyMoversConfig>(File.ReadAllText(Path.Combine(directory, "query.json")), JsonOptions)
            ?? throw new InvalidDataException("Missing weekly-movers query configuration.");
        WeeklyMoversEngine.ValidateConfig(config);
        var companies = JsonSerializer.Deserialize<List<GreenWeeksCompany>>(File.ReadAllText(Path.Combine(directory, "companies.json")), JsonOptions)
            ?? throw new InvalidDataException("Missing weekly-movers company selection.");
        if (File.Exists(Path.Combine(directory, "summary.json")) || File.Exists(Path.Combine(directory, "coverage.json")))
            throw new IOException("Weekly results already exist; create a new saved query rather than overwrite them.");
        var snapshot = Path.Combine(directory, "candles.csv.gz");
        if (!File.Exists(snapshot)) Capture(directory, config, companies);
        using var receipt = JsonDocument.Parse(File.ReadAllText(Path.Combine(directory, "snapshot.json")));
        var source = receipt.RootElement;
        if (source.GetProperty("producer").GetString() != Producer ||
            source.GetProperty("gzip_sha256").GetString() != Hash(snapshot) ||
            source.GetProperty("companies_sha256").GetString() != Hash(Path.Combine(directory, "companies.json")) ||
            source.GetProperty("requested_from").GetString() != Date(config.SnapshotFrom) ||
            source.GetProperty("requested_to").GetString() != Date(config.SnapshotTo))
            throw new InvalidDataException("Frozen weekly snapshot producer, hashes or date bounds do not match.");
        var candles = GreenWeeksQueryRunner.ReadCandles(snapshot).ToList();
        if (candles.Count != source.GetProperty("row_count").GetInt64())
            throw new InvalidDataException("Frozen weekly candle count does not match its receipt.");
        var result = WeeklyMoversEngine.Run(candles, companies, config);
        GreenWeeksQueryRunner.WriteJson(Path.Combine(directory, "summary.json"), result);
        GreenWeeksQueryRunner.WriteJson(Path.Combine(directory, "coverage.json"), result.Coverage);
        Console.WriteLine($"Weekly movers: {result.CandleCount:N0} saved candles, {result.Stocks.Count(s => s.IsCandidate):N0} positive ordered moves; calculations complete.");
    }

    private static void Capture(string directory, WeeklyMoversConfig config, IReadOnlyList<GreenWeeksCompany> companies)
    {
        if (companies.Count == 0 || companies.Select(c => c.InstrumentId).Distinct().Count() != companies.Count || companies.Any(c => c.InstrumentId <= 0))
            throw new InvalidDataException("The frozen company selection requires unique valid stable IDs.");
        var eligible = companies.Where(c => c.BackfillEligible).ToDictionary(c => c.InstrumentId);
        if (eligible.Count == 0) throw new InvalidDataException("No eligible company identities were selected.");
        var leasePath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DreamAlpha", "MarketData", ".daily-backfill-acquisition.lock");
        Directory.CreateDirectory(Path.GetDirectoryName(leasePath)!);
        using var lease = new FileStream(leasePath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var builder = new SqlConnectionStringBuilder(AppConfig.ConnectionString)
        {
            ConnectTimeout = 30, ApplicationName = "DreamAlpha.WeeklyMovers.ReadOnlySnapshot", ApplicationIntent = ApplicationIntent.ReadOnly
        };
        if (!string.Equals(builder.InitialCatalog, "MarketData", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Weekly analysis only reads MarketData.");
        using var connection = new SqlConnection(builder.ConnectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandTimeout = 180;
        command.CommandText = "SELECT CONVERT(nvarchar(128),SERVERPROPERTY('ServerName'))";
        if (!string.Equals(Convert.ToString(command.ExecuteScalar()), @"RINAI\SQLEXPRESS", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Unexpected SQL Server instance for weekly analysis.");
        using var universeDocument = JsonDocument.Parse(File.ReadAllText(Path.Combine(directory, "companies.json")));
        var identities = universeDocument.RootElement.EnumerateArray().Where(r => r.GetProperty("backfill_eligible").GetBoolean())
            .ToDictionary(r => r.GetProperty("instrument_id").GetInt32(), r => r.Clone());
        command.Parameters.Add("@ids", SqlDbType.NVarChar, -1).Value = JsonSerializer.Serialize(eligible.Keys);
        command.CommandText = "SELECT i.Id,i.Exchange,i.TradingSymbol,i.InstrumentToken,i.ExchangeToken,i.IsActive FROM dbo.KiteInstruments i JOIN OPENJSON(@ids) j ON i.Id=TRY_CONVERT(int,j.[value])";
        var checkedIds = new HashSet<int>();
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
            {
                var id = reader.GetInt32(0);
                var row = identities[id];
                if (!checkedIds.Add(id) || reader.GetString(1) != row.GetProperty("exchange").GetString() ||
                    reader.GetString(2) != row.GetProperty("symbol").GetString() ||
                    reader.GetInt64(3) != row.GetProperty("instrument_token").GetInt64() ||
                    reader.GetInt32(4) != row.GetProperty("exchange_token").GetInt64() || !reader.GetBoolean(5))
                    throw new InvalidDataException("Frozen current company/SQL identity mismatch for stable ID " + id);
            }
        }
        if (checkedIds.Count != eligible.Count) throw new InvalidDataException("An eligible current company is absent from SQL.");
        command.Parameters.Add("@from", SqlDbType.Date).Value = config.SnapshotFrom.Date;
        command.Parameters.Add("@to", SqlDbType.Date).Value = config.SnapshotTo.Date;
        const string fingerprintSql = "SELECT COUNT_BIG(*),CHECKSUM_AGG(BINARY_CHECKSUM(InstrumentId,TimeStamp,[Open],High,Low,[Close],Volume,OI,Interval)) FROM dbo.StocksHistoricalData WHERE Interval='day' AND TimeStamp>=@from AND TimeStamp<=@to";
        (long Count, int? Checksum) Fingerprint()
        {
            command.CommandText = fingerprintSql;
            using var reader = command.ExecuteReader(); reader.Read();
            return (reader.GetInt64(0), reader.IsDBNull(1) ? null : reader.GetInt32(1));
        }
        var before = Fingerprint();
        long rows = 0, outside = 0;
        DateTime? first = null, last = null;
        var includedIds = new HashSet<int>();
        var partial = Path.Combine(directory, "candles.csv.gz.partial");
        command.CommandText = "SELECT InstrumentId,TimeStamp,[Open],High,Low,[Close] FROM dbo.StocksHistoricalData WHERE Interval='day' AND TimeStamp>=@from AND TimeStamp<=@to ORDER BY InstrumentId,TimeStamp";
        using (var reader = command.ExecuteReader(CommandBehavior.SequentialAccess))
        using (var file = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        using (var gzip = new GZipStream(file, CompressionLevel.Optimal))
        using (var writer = new StreamWriter(gzip, new UTF8Encoding(false)))
        {
            writer.NewLine = "\n";
            writer.WriteLine("instrument_id,date,open,high,low,close");
            while (reader.Read())
            {
                var id = reader.GetInt32(0);
                if (!eligible.ContainsKey(id)) { outside++; continue; }
                var date = reader.GetDateTime(1);
                writer.Write(id.ToString(CultureInfo.InvariantCulture)); writer.Write(','); writer.Write(Date(date));
                for (var i = 2; i < 6; i++) { writer.Write(','); writer.Write(reader.GetDecimal(i).ToString(CultureInfo.InvariantCulture)); }
                writer.WriteLine(); rows++; includedIds.Add(id);
                first = first == null || date < first ? date : first;
                last = last == null || date > last ? date : last;
            }
        }
        var after = Fingerprint();
        if (before != after) throw new InvalidDataException("Daily data changed during the read-only weekly snapshot; retain evidence and create a new query.");
        var snapshot = Path.Combine(directory, "candles.csv.gz");
        File.Move(partial, snapshot);
        GreenWeeksQueryRunner.WriteJson(Path.Combine(directory, "snapshot.json"), new
        {
            producer = Producer, captured_at_utc = DateTimeOffset.UtcNow,
            server = @"RINAI\SQLEXPRESS", database = "MarketData", table = "dbo.StocksHistoricalData", interval = "day",
            requested_from = Date(config.SnapshotFrom), requested_to = Date(config.SnapshotTo),
            first_date = first.HasValue ? Date(first.Value) : null, last_date = last.HasValue ? Date(last.Value) : null,
            row_count = rows, instrument_count = includedIds.Count, excluded_outside_frozen_eligible_universe = outside,
            source_count_before = before.Count, source_count_after = after.Count,
            source_checksum_before = before.Checksum, source_checksum_after = after.Checksum,
            identity_count_verified = checkedIds.Count,
            gzip_sha256 = Hash(snapshot), companies_sha256 = Hash(Path.Combine(directory, "companies.json")),
            query_sha256 = Hash(Path.Combine(directory, "query.json")),
            statement = "SELECT-only capture under the existing exclusive candle lease. Stable IDs, current tokens, exchange codes, symbols and active flags verified. No SQL writes, schema changes or provider requests. SQL checksums supplement immutable snapshot SHA256; they are not cryptographic row-equality proofs."
        });
        Console.WriteLine($"Weekly snapshot verified: {rows:N0} candles, {includedIds.Count:N0} current companies.");
    }

    private static string Date(DateTime value) => value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    private static string Hash(string file) { using var stream = File.OpenRead(file); return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant(); }
}
