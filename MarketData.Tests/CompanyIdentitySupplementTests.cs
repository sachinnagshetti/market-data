using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using KiteConnectSample.Helpers;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MarketData.Tests;

[TestClass]
public class CompanyIdentitySupplementTests
{
    private const string Isin = "INE009A01021";

    [TestMethod]
    public void ExactIsinSeriesTransitionKeepsCapsAndFrozenSourceUnchanged()
    {
        using var f = new Fixture();
        f.Prepare();
        string hash = f.HashBase();
        var result = f.Run();
        Assert.AreEqual(1, result.FullCount);
        Assert.AreEqual(1, result.SupplementCount);
        Assert.AreEqual(0, result.HeldCount);
        Assert.AreEqual(hash, f.HashBase());
        var row = f.Full()[0]!;
        Assert.AreEqual(11, row["instrument_id"]!.GetValue<int>());
        Assert.AreEqual("ALPHA-BE", row["symbol"]!.GetValue<string>());
        Assert.AreEqual(123.45m, row["market_cap_inr_crore"]!.GetValue<decimal>());
        Assert.AreEqual("2026-11-24", row["market_cap_metadata"]!["captured_at"]!.GetValue<string>());
        Assert.AreEqual(1, row["identity_transition"]!["old_mapping"]!["instrument_id"]!.GetValue<int>());
        Assert.IsTrue(row["backfill_eligible"]!.GetValue<bool>());
    }

    [TestMethod]
    public void BseRenameRequiresExactSameIsinCodeAndCurrentKiteSymbol()
    {
        using var f = new Fixture { Exchange = "BSE", OldSymbol = "OLDNAME", NewSymbol = "NEWNAME" };
        var result = f.Run();
        Assert.AreEqual(1, result.SupplementCount);
        Assert.AreEqual("NEWNAME", f.Full()[0]!["symbol"]!.GetValue<string>());
    }

    [TestMethod]
    public void NseRenameCanBridgeLaggingOfficialSymbolOnlyByUnchangedIsin()
    {
        using var f = new Fixture { OldSymbol = "ALPHA", NewSymbol = "NEWNAME", BrokerSymbol = "NEWNAME" };
        Assert.AreEqual(1, f.Run().SupplementCount);
        Assert.AreEqual(Isin, f.Full()[0]!["isin"]!.GetValue<string>());
    }

    [TestMethod]
    public void UnresolvedCurrentIdentityIsHeldAndNeverEntersSupplement()
    {
        using var f = new Fixture { Resolve = false };
        var result = f.Run();
        Assert.AreEqual(1, result.HeldCount);
        Assert.AreEqual(0, result.SupplementCount);
        Assert.IsFalse(f.Full()[0]!["backfill_eligible"]!.GetValue<bool>());
    }

    [TestMethod]
    public void ChangedIsinCannotBeAdoptedEvenWhenNameAndBrokerTokenAgree()
    {
        using var f = new Fixture { ProposedIsin = "INE467B01029" };
        Assert.ThrowsExactly<InvalidDataException>(() => f.Run());
        Assert.IsFalse(File.Exists(f.FullPath));
    }

    [TestMethod]
    public void WrongCashSegmentOrBrokerSymbolCannotBeResolvedByTokenAlone()
    {
        using var nonCash = new Fixture { Segment = "INDICES" };
        Assert.ThrowsExactly<InvalidDataException>(() => nonCash.Run());
        using var wrongSymbol = new Fixture { BrokerSymbol = "DIFFERENT" };
        Assert.ThrowsExactly<InvalidDataException>(() => wrongSymbol.Run());
    }

    [TestMethod]
    public void ChangedFreshReferenceInvalidatesItsImmutableReviewReceipt()
    {
        using var f = new Fixture();
        f.Prepare();
        File.AppendAllText(Path.Combine(f.References, "upstox-NSE.json"), " ");
        Assert.ThrowsExactly<InvalidDataException>(() => f.Run());
        Assert.IsFalse(File.Exists(f.FullPath));
    }

    [TestMethod]
    public void BseFallbackIsBlockedWhenFreshNseOfficialIdentityExists()
    {
        using var f = new Fixture { Exchange = "BSE", OldSymbol = "OLDNAME", NewSymbol = "NEWNAME", ForceOfficialNse = true };
        Assert.ThrowsExactly<InvalidDataException>(() => f.Run());
    }

    [TestMethod]
    public void OutputCannotReplaceSourceAndUnrecognisedExistingOutputIsProtected()
    {
        using var f = new Fixture(); f.Prepare();
        Assert.ThrowsExactly<ArgumentException>(() => CompanyIdentitySupplementExporter.Run(f.BasePath, f.ReportPath, f.KeysPath, f.BasePath, f.SupplementPath));
        File.WriteAllText(f.FullPath, "user data");
        Assert.ThrowsExactly<IOException>(() => f.Run());
        Assert.AreEqual("user data", File.ReadAllText(f.FullPath));
    }

    [TestMethod]
    public void FullAndSupplementArtifactNamesCannotOverlap()
    {
        using var f = new Fixture(); f.Prepare();
        Assert.ThrowsExactly<ArgumentException>(() => CompanyIdentitySupplementExporter.Run(f.BasePath, f.ReportPath, f.KeysPath, f.FullPath, f.FullPath + ".manifest.json"));
        Assert.IsFalse(File.Exists(f.FullPath));
    }

    [TestMethod]
    public void ChangedTickMetadataRefreshesOnlyTheSeparateCurrentView()
    {
        using var f = new Fixture { NoDecision = true, KeepOriginalCurrentIdentity = true, CurrentTick = .1m, NewSymbol = "ALPHA" };
        f.Prepare(); string before = f.HashBase();
        var result = f.Run();
        Assert.AreEqual(0, result.SupplementCount);
        Assert.AreEqual(.1m, f.Full()[0]!["tick_size"]!.GetValue<decimal>());
        Assert.AreEqual(.05m, f.Full()[0]!["trading_metadata_refresh"]!["previous"]!["tick_size"]!.GetValue<decimal>());
        Assert.AreEqual(before, f.HashBase());
    }

    private sealed class Fixture : IDisposable
    {
        private readonly string root = Path.Combine(Path.GetTempPath(), "MarketData-identity-supplement-" + Guid.NewGuid().ToString("N"));
        private bool prepared;
        public string Exchange = "NSE", OldSymbol = "ALPHA", NewSymbol = "ALPHA-BE", Segment = "NSE", BrokerSymbol = "ALPHA", ProposedIsin = Isin;
        public bool Resolve = true, ForceOfficialNse, NoDecision, KeepOriginalCurrentIdentity;
        public decimal CurrentTick = .05m;
        public string References => Path.Combine(root, "references");
        public string BasePath => Path.Combine(root, "base.json");
        public string KeysPath => Path.Combine(root, "keys", "instrument-keys.csv");
        public string ReportPath => Path.Combine(References, "identity-review.json");
        public string FullPath => Path.Combine(root, "current.json");
        public string SupplementPath => Path.Combine(root, "supplement.json");
        public Fixture() { Directory.CreateDirectory(References); Directory.CreateDirectory(Path.GetDirectoryName(KeysPath)!); }
        public void Prepare()
        {
            if (prepared) return;
            var old = JsonSerializer.SerializeToNode(new StockUniverseEntry(1, 1001, 100, OldSymbol, "Alpha Limited", Exchange, Isin, 1, .05m))!;
            var baseline = old.DeepClone().AsObject(); baseline["backfill_eligible"] = true; baseline["backfill_review_reason"] = null;
            baseline["market_cap_inr_crore"] = 123.45m; baseline["market_cap_metadata"] = new JsonObject { ["captured_at"] = "2026-11-24", ["observation_date"] = null, ["snapshot_status"] = "incomplete" };
            Write(BasePath, new JsonArray(baseline)); Write(BasePath + ".review.json", new { note = "base" });
            Write(BasePath + ".manifest.json", new { producer = "DreamAlpha.MarketData.CompanyUniverseExporter/v1", status = "passed_with_review", output_sha256 = Hash(BasePath), review_sha256 = Hash(BasePath + ".review.json") });
            string actualSegment = Exchange == "BSE" && Segment == "NSE" ? "BSE" : Segment;
            int currentId = KeepOriginalCurrentIdentity ? 1 : 11, currentToken = KeepOriginalCurrentIdentity ? 1001 : 1011, currentCode = KeepOriginalCurrentIdentity ? 100 : 101;
            File.WriteAllText(KeysPath, "InstrumentId,InstrumentToken,ExchangeToken,Exchange,TradingSymbol,Name,Segment,InstrumentType,LotSize,TickSize,IsActive\n" + $"{currentId},{currentToken},{currentCode},{Exchange},{NewSymbol},Alpha Limited,{actualSegment},EQ,1,{CurrentTick.ToString(CultureInfo.InvariantCulture)},True\n");
            string importPath = Path.Combine(Path.GetDirectoryName(KeysPath)!, "import-verification.json");
            Write(importPath, new { Status = "passed", InstrumentKeysSha256 = Hash(KeysPath) });
            var broker = new { segment = Exchange + "_EQ", exchange = Exchange, exchange_token = currentCode.ToString(CultureInfo.InvariantCulture), trading_symbol = Exchange == "BSE" && BrokerSymbol == "ALPHA" ? NewSymbol : BrokerSymbol, name = "Alpha Limited", isin = ProposedIsin, instrument_type = Exchange == "NSE" ? "BE" : "XT" };
            Write(Path.Combine(References, "upstox-NSE.json"), Exchange == "NSE" ? new object[] { broker } : Array.Empty<object>());
            Write(Path.Combine(References, "upstox-BSE.json"), Exchange == "BSE" ? new object[] { broker } : Array.Empty<object>());
            File.WriteAllText(Path.Combine(References, "nse-equities.csv"), "SYMBOL,ISIN NUMBER,SERIES\n" + (Exchange == "NSE" || ForceOfficialNse ? $"ALPHA,{Isin},EQ\n" : ""));
            File.WriteAllText(Path.Combine(References, "nse-sme.csv"), "SYMBOL,ISIN_NUMBER,SERIES\n");
            var receipts = new List<object>();
            foreach (string name in new[] { "upstox-NSE.json.gz", "upstox-BSE.json.gz", "nse-equities.csv", "nse-sme.csv" })
            {
                string path = Path.Combine(References, name);
                if (name.EndsWith(".gz")) File.WriteAllText(path, "captured compressed fixture bytes");
                object receipt = name.EndsWith(".gz")
                    ? new { path, sha256 = Hash(path), status = 200, url = "https://example.com/" + name, decoded_path = path[..^3], decoded_sha256 = Hash(path[..^3]) }
                    : new { path, sha256 = Hash(path), status = 200, url = "https://example.com/" + name };
                Write(path + ".receipt.json", receipt); receipts.Add(receipt);
            }
            var proposed = JsonSerializer.SerializeToNode(new StockUniverseEntry(11, 1011, 101, NewSymbol, "Alpha Limited", Exchange, ProposedIsin, 1, .05m));
            var decision = new { old_instrument = old, proposed_current_instrument = Resolve ? proposed : null, reason = Resolve ? "Exact ISIN verified" : "Current identity unavailable" };
            var sources = new[] { BasePath, KeysPath, importPath, Path.Combine(References, "upstox-NSE.json"), Path.Combine(References, "upstox-BSE.json"), Path.Combine(References, "nse-equities.csv"), Path.Combine(References, "nse-sme.csv") }.Select(path => new { path, sha256 = Hash(path) }).ToArray();
            Write(ReportPath, new { producer = "DreamAlpha.MarketData.HeldIdentityReview/v1", generated_at_utc = "2026-12-05T12:00:00Z", sources, public_capture_receipts = receipts, missing_current_identity_reviews = NoDecision ? Array.Empty<object>() : new object[] { decision }, nse_roster_hold_reviews = Array.Empty<object>() });
            Write(ReportPath + ".receipt.json", new { producer = "DreamAlpha.MarketData.HeldIdentityReview/v1", sha256 = Hash(ReportPath) });
            prepared = true;
        }
        public CompanyIdentitySupplementExportResult Run() { Prepare(); return CompanyIdentitySupplementExporter.Run(BasePath, ReportPath, KeysPath, FullPath, SupplementPath); }
        public JsonArray Full() => JsonNode.Parse(File.ReadAllText(FullPath))!.AsArray();
        public string HashBase() => Hash(BasePath);
        private static string Hash(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant();
        private static void Write(string path, object value) => File.WriteAllText(path, JsonSerializer.Serialize(value));
        public void Dispose() => Directory.Delete(root, true);
    }
}
