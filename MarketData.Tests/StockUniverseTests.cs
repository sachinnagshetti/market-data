using System.Globalization;
using System.Text;
using System.Text.Json;
using CsvHelper;
using KiteConnectSample.Helpers;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MarketData.Tests;

[TestClass]
public class StockUniverseTests
{
    private const string Ordinary = "INE009A01021";
    private const string Other = "INE467B01029";
    private const string Dvr = "IN9621L01015";

    [TestMethod]
    public void PrefersNsePerSecurityAndRetainsBseOnlyAcrossAllBseGroups()
    {
        using var fixture = new UniverseFixture();
        fixture.Add("NSE", "ALPHA", 10, Ordinary, "EQ", "Broker Alpha");
        fixture.Add("BSE", "ALPHA", 20, Ordinary, "A", "BSE Alpha");
        fixture.Add("BSE", "BETA", 30, Other, "XT", "Beta Limited");
        fixture.Main.Add(new("ALPHA", "Alpha Official Limited", "EQ", Ordinary));
        var result = fixture.Run();
        var rows = fixture.ReadOutput();
        Assert.AreEqual(2, result.Count);
        Assert.AreEqual(1, result.NseCount);
        Assert.AreEqual(1, result.BseCount);
        Assert.AreEqual("NSE", rows[0].Exchange);
        Assert.AreEqual("Alpha Official Limited", rows[0].Name);
        Assert.AreEqual("BETA", rows[1].Symbol);
        using var review = JsonDocument.Parse(File.ReadAllText(result.ReviewPath));
        Assert.AreEqual(1, review.RootElement.GetProperty("removed_bse_duplicates").GetArrayLength());
    }

    [TestMethod]
    public void DistinctShareClassesAndSmesSurviveButFundsDebtRightsAndPartlyPaidDoNot()
    {
        using var fixture = new UniverseFixture();
        fixture.Add("NSE", "SHARE", 10, Ordinary, "EQ", "Same issuer");
        fixture.Add("NSE", "SHAREDVR", 20, Dvr, "BZ", "Same issuer");
        fixture.Add("NSE", "SMECOMP", 30, Other, "SM", "SME company");
        fixture.Add("NSE", "FUND", 40, "INF204KB14I2", "EQ");
        fixture.Add("BSE", "BOND", 50, "INE009A07021", "F");
        fixture.Add("NSE", "SHARE-RE1", 60, "INE009A20013", "BE");
        fixture.Add("NSE", "SHAREPP", 70, "INE009A01039", "E1");
        fixture.Main.Add(new("SHARE", "Same issuer", "EQ", Ordinary));
        fixture.Main.Add(new("SHAREDVR", "Same issuer", "BZ", Dvr));
        fixture.Sme.Add(new("SMECOMP", "SME Full Official Name", "SM", Other));
        fixture.Sme.Add(new("SHARE-RE1", "Rights should not enter stock universe", "BE", "INE009A20013"));
        var result = fixture.Run();
        var rows = fixture.ReadOutput();
        Assert.AreEqual(3, result.Count);
        CollectionAssert.AreEquivalent(new[] { Ordinary, Dvr, Other }, rows.Select(r => r.Isin).ToArray());
        Assert.IsTrue(rows.Any(r => r.Symbol == "SMECOMP-SM" && r.Name == "SME Full Official Name"));
        Assert.AreEqual(2, rows.Count(r => r.Name == "Same issuer"));
    }

    [TestMethod]
    public void InstitutionalTradingPlatformOrdinaryEquityIsIncluded()
    {
        using var fixture = new UniverseFixture();
        fixture.Add("NSE", "ITPTEST", 80, Other, "IT", "Institutional trading platform company");
        var result = fixture.Run();
        var row = fixture.ReadOutput().Single();
        Assert.AreEqual(1, result.NseCount);
        Assert.AreEqual("ITPTEST-IT", row.Symbol);
        Assert.AreEqual(Other, row.Isin);
    }

    [TestMethod]
    public void OfficialNseMappingGapBlocksBseFallbackForThatIsin()
    {
        using var fixture = new UniverseFixture();
        fixture.Add("BSE", "ALPHA", 20, Ordinary, "X");
        fixture.Main.Add(new("ALPHA", "Official NSE listing", "EQ", Ordinary));
        var result = fixture.Run();
        Assert.AreEqual(0, result.Count);
        using var review = JsonDocument.Parse(File.ReadAllText(result.ReviewPath));
        Assert.AreEqual(1, review.RootElement.GetProperty("official_nse_mapping_gaps").GetArrayLength());
        Assert.AreEqual(1, review.RootElement.GetProperty("blocked_bse_fallbacks").GetArrayLength());
    }

    [TestMethod]
    public void NullIsinExceptionsRemainDistinctAndExplicitlyAttributed()
    {
        using var fixture = new UniverseFixture();
        fixture.AddKey("BSE", "ONE", 10);
        fixture.AddKey("BSE", "TWO", 20);
        fixture.Overrides = new
        {
            additionalEquities = new[]
            {
                new { exchange = "BSE", exchangeToken = 10, symbol = "ONE", name = "One company", isin = (string)null, sourceUrl = "https://example.com/primary-one", reason = "Reviewed ordinary BSE-only equity", confirmedBseOnly = true },
                new { exchange = "BSE", exchangeToken = 20, symbol = "TWO", name = "Two company", isin = (string)null, sourceUrl = "https://example.com/primary-two", reason = "Reviewed ordinary BSE-only equity", confirmedBseOnly = true }
            }
        };
        var result = fixture.Run();
        var rows = fixture.ReadOutput();
        Assert.AreEqual(2, result.Count);
        Assert.IsTrue(rows.All(r => r.Isin == null));
        Assert.AreEqual(2, rows.Select(r => r.InstrumentToken).Distinct().Count());
        using var review = JsonDocument.Parse(File.ReadAllText(result.ReviewPath));
        Assert.AreEqual(2, review.RootElement.GetProperty("code_only_exceptions").GetArrayLength());
    }

    [TestMethod]
    public void ExplicitCorporateAliasBridgesScheduledIsinAndOfficialSeriesDifferences()
    {
        using var fixture = new UniverseFixture();
        const string oldIsin = "INE00M901018", newIsin = "INE00M901026";
        fixture.Add("NSE", "INTERARCH", 10, newIsin, "BE", "Broker Interarch");
        fixture.Add("BSE", "INTERARCH", 20, newIsin, "B", "Broker Interarch");
        fixture.Main.Add(new("INTERARCH", "Interarch Official Full Name", "EQ", oldIsin));
        fixture.Overrides = new
        {
            isinChanges = new[] { new { exchange = "NSE", exchangeToken = 10, symbol = "INTERARCH-BE", oldIsin, newIsin, effectiveFrom = "2026-11-30", sourceUrl = "https://example.com/official-circular" } }
        };
        var result = fixture.Run();
        var row = fixture.ReadOutput().Single();
        Assert.AreEqual(1, result.Count);
        Assert.AreEqual(newIsin, row.Isin);
        Assert.AreEqual("NSE", row.Exchange);
        Assert.AreEqual("Interarch Official Full Name", row.Name);
        using var review = JsonDocument.Parse(File.ReadAllText(result.ReviewPath));
        Assert.IsTrue(review.RootElement.GetProperty("explicit_isin_changes")[0].GetProperty("scheduled_after_snapshot").GetBoolean());
        Assert.AreEqual(1, review.RootElement.GetProperty("official_broker_series_differences").GetArrayLength());
        Assert.AreEqual(0, review.RootElement.GetProperty("official_nse_mapping_gaps").GetArrayLength());
    }

    [TestMethod]
    public void ConflictingReferenceIsinsFailWithoutPublishingMainArray()
    {
        using var fixture = new UniverseFixture();
        fixture.Add("NSE", "ALPHA", 10, Ordinary, "EQ");
        fixture.Reference("NSE", "ALPHA", 10, Other, "EQ", "Conflicting name");
        Assert.ThrowsExactly<InvalidDataException>(() => fixture.Run());
        Assert.IsFalse(File.Exists(fixture.OutputPath));
        using var review = JsonDocument.Parse(File.ReadAllText(fixture.OutputPath + ".review.json"));
        Assert.AreEqual("failed", review.RootElement.GetProperty("status").GetString());
        Assert.AreEqual(1, review.RootElement.GetProperty("conflicting_reference_isins").GetArrayLength());
    }

    [TestMethod]
    public void IndicesWithOverlappingExchangeTokenCannotEnterCashJoin()
    {
        using var fixture = new UniverseFixture();
        fixture.Add("NSE", "ALPHA", 10, Ordinary, "EQ");
        fixture.AddKey("NSE", "ALPHA INDEX", 10, "INDICES");
        var result = fixture.Run();
        Assert.AreEqual(1, result.Count);
        Assert.AreEqual("ALPHA", fixture.ReadOutput().Single().Symbol);
        using var manifest = JsonDocument.Parse(File.ReadAllText(result.ManifestPath));
        Assert.AreEqual(1, manifest.RootElement.GetProperty("counts").GetProperty("captured_kite_cash_listings").GetInt32());
    }

    private sealed record OfficialRow(string Symbol, string Name, string Series, string Isin);
    private sealed record KeyRow(int Id, long Token, long Code, string Exchange, string Symbol, string Segment);
    private sealed class UniverseFixture : IDisposable
    {
        private readonly string directory = Path.Combine(Path.GetTempPath(), "MarketData-stock-test-" + Guid.NewGuid().ToString("N"));
        private readonly List<KeyRow> keys = new();
        private readonly List<object> nse = new(), bse = new();
        public List<OfficialRow> Main { get; } = new();
        public List<OfficialRow> Sme { get; } = new();
        public object Overrides { get; set; }
        public string OutputPath => Path.Combine(directory, "stocks.json");
        private string ReferenceDirectory => Path.Combine(directory, "20261129");
        public UniverseFixture() => Directory.CreateDirectory(ReferenceDirectory);
        public void AddKey(string exchange, string symbol, long code, string segment = null)
            => keys.Add(new KeyRow(keys.Count + 1, keys.Count + 1000, code, exchange, symbol, segment ?? exchange));
        public void Add(string exchange, string symbol, long code, string isin, string type, string name = "Broker name")
        {
            AddKey(exchange, exchange == "NSE" && type != "EQ" ? symbol + "-" + type : symbol, code);
            Reference(exchange, symbol, code, isin, type, name);
        }
        public void Reference(string exchange, string symbol, long code, string isin, string type, string name)
        {
            var value = new { segment = exchange + "_EQ", exchange_token = code.ToString(CultureInfo.InvariantCulture), trading_symbol = symbol, name, isin, instrument_type = type };
            (exchange == "NSE" ? nse : bse).Add(value);
        }
        public StockUniverseExportResult Run()
        {
            string keyPath = Path.Combine(directory, "instrument-keys.csv");
            using (var writer = new StreamWriter(keyPath, false, new UTF8Encoding(false)))
            using (var csv = new CsvWriter(writer, CultureInfo.InvariantCulture))
            {
                foreach (var header in new[] { "InstrumentId", "InstrumentToken", "ExchangeToken", "Exchange", "TradingSymbol", "Name", "Segment", "InstrumentType", "LotSize", "TickSize", "IsActive" }) csv.WriteField(header);
                csv.NextRecord();
                foreach (var key in keys)
                {
                    foreach (var value in new object[] { key.Id, key.Token, key.Code, key.Exchange, key.Symbol, "Kite name", key.Segment, "EQ", 1, 0.05m, true }) csv.WriteField(value);
                    csv.NextRecord();
                }
            }
            File.WriteAllText(Path.Combine(ReferenceDirectory, "upstox-NSE.json"), JsonSerializer.Serialize(nse));
            File.WriteAllText(Path.Combine(ReferenceDirectory, "upstox-BSE.json"), JsonSerializer.Serialize(bse));
            WriteOfficial(Path.Combine(ReferenceDirectory, "nse-equities.csv"), Main, "SYMBOL,NAME OF COMPANY, SERIES, ISIN NUMBER");
            WriteOfficial(Path.Combine(ReferenceDirectory, "nse-sme.csv"), Sme, "SYMBOL,NAME_OF_COMPANY,SERIES,ISIN_NUMBER");
            if (Overrides != null) File.WriteAllText(Path.Combine(ReferenceDirectory, "stock-overrides.json"), JsonSerializer.Serialize(Overrides));
            return StockUniverseExporter.Run(keyPath, ReferenceDirectory, OutputPath);
        }
        public List<StockUniverseEntry> ReadOutput() => JsonSerializer.Deserialize<List<StockUniverseEntry>>(File.ReadAllText(OutputPath))!;
        private static void WriteOfficial(string path, List<OfficialRow> rows, string header)
        {
            using var writer = new StreamWriter(path, false, new UTF8Encoding(false));
            writer.WriteLine(header);
            using var csv = new CsvWriter(writer, CultureInfo.InvariantCulture);
            foreach (var row in rows)
            {
                foreach (var value in new[] { row.Symbol, row.Name, row.Series, row.Isin }) csv.WriteField(value);
                csv.NextRecord();
            }
        }
        public void Dispose() => Directory.Delete(directory, true);
    }
}
