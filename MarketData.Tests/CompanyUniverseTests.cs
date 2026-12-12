using System.Security.Cryptography;
using System.Text.Json;
using KiteConnectSample.Helpers;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MarketData.Tests;

[TestClass]
public class CompanyUniverseTests
{
    private const string Ordinary = "INE009A01021";
    private const string Other = "INE467B01029";

    [TestMethod]
    public void RemovesOnlyThreeReviewedDvrClassesAndPreservesSourceBytes()
    {
        using var f = new Fixture();
        foreach (var pair in new[] { ("FEL", "INE623B01027", "FELDVR", "IN9623B01058"), ("GATECH", "INE224E01028", "GATECHDVR", "INE224E01036"), ("JISLJALEQS", "INE175A01038", "JISLDVREQS", "IN9175A01010") })
        {
            f.Add(pair.Item1, pair.Item2, "Same issuer");
            f.Add(pair.Item3, pair.Item4, "Same issuer");
        }
        f.Add("UNRELATED", Ordinary, "Same issuer");
        f.Prepare();
        string before = f.HashSource();
        var result = f.Run();
        Assert.AreEqual(4, result.Count);
        Assert.AreEqual(before, f.HashSource());
        using var output = f.Output();
        CollectionAssert.AreEquivalent(new[] { "FEL", "GATECH", "JISLJALEQS", "UNRELATED" }, output.RootElement.EnumerateArray().Select(r => r.GetProperty("symbol").GetString()).ToArray());
        using var review = JsonDocument.Parse(File.ReadAllBytes(result.ReviewPath));
        Assert.AreEqual(3, review.RootElement.GetProperty("removed_reviewed_dvr_classes").GetArrayLength());
    }

    [TestMethod]
    public void UnpairedReviewedDvrCannotBeSilentlyDropped()
    {
        using var f = new Fixture();
        f.Add("GATECHDVR", "INE224E01036");
        Assert.ThrowsExactly<InvalidDataException>(() => f.Run());
        Assert.IsFalse(File.Exists(f.OutputPath));
    }

    [TestMethod]
    public void LegacyAndRosterExceptionsAreRetainedOnHoldWhileBdrIsEligible()
    {
        using var f = new Fixture();
        f.Add("ADSDIAG", null, exchange: "BSE");
        f.Add("SKIL-BZ", "INE429F01012");
        f.Add("BDR-IT", "INE766Q01014");
        var result = f.Run();
        Assert.AreEqual(3, result.Count);
        Assert.AreEqual(2, result.HeldCount);
        using var output = f.Output();
        Assert.IsFalse(f.Row(output, "ADSDIAG").GetProperty("backfill_eligible").GetBoolean());
        Assert.IsFalse(f.Row(output, "SKIL-BZ").GetProperty("backfill_eligible").GetBoolean());
        Assert.IsTrue(f.Row(output, "BDR-IT").GetProperty("backfill_eligible").GetBoolean());
    }

    [TestMethod]
    public void UsesIndexedIncompleteSnapshotHeaderAndExplicitCroreMeasurement()
    {
        using var f = new Fixture();
        f.Add("ALPHA", Ordinary);
        f.Snapshot("alpha", "ALPHA", "₹1,234.56", anchorIsin: Ordinary, otherUnitIssue: true);
        f.Prepare();
        // An older promoted complete file must not replace the indexed latest attempt.
        File.WriteAllText(Path.Combine(f.CompanyData, "alpha", "latest.json"), "{}");
        var result = f.Run();
        Assert.AreEqual(1, result.MarketCapCount);
        using var output = f.Output();
        var row = f.Row(output, "ALPHA");
        Assert.AreEqual(1234.56m, row.GetProperty("market_cap_inr_crore").GetDecimal());
        var metadata = row.GetProperty("market_cap_metadata");
        Assert.AreEqual("incomplete", metadata.GetProperty("snapshot_status").GetString());
        Assert.AreEqual("2026-11-24T01:00:00Z", metadata.GetProperty("captured_at").GetString());
        Assert.AreEqual(JsonValueKind.Null, metadata.GetProperty("observation_date").ValueKind);
        Assert.IsTrue(metadata.GetProperty("identity_match").GetString()!.Contains("frozen_isin"));
        Assert.AreEqual(64, metadata.GetProperty("source_sha256").GetString()!.Length);
    }

    [TestMethod]
    public void OnlyReviewedExactBeAliasesAreUsedAndZeroRemainsAValue()
    {
        using var f = new Fixture();
        f.Add("HFCL-BE", Ordinary);
        f.Add("OTHER-BE", Other);
        f.Snapshot("hfcl", "HFCL", "₹0");
        f.Snapshot("other", "OTHER", "₹100");
        var result = f.Run();
        Assert.AreEqual(1, result.MarketCapCount);
        using var output = f.Output();
        Assert.AreEqual(0m, f.Row(output, "HFCL-BE").GetProperty("market_cap_inr_crore").GetDecimal());
        Assert.AreEqual(JsonValueKind.Null, f.Row(output, "OTHER-BE").GetProperty("market_cap_inr_crore").ValueKind);
    }

    [TestMethod]
    public void FrozenIsinConflictKeepsCandidateInReviewWithoutFillingCanonicalValue()
    {
        using var f = new Fixture();
        f.Add("ALPHA", Ordinary);
        f.Snapshot("alpha", "ALPHA", "₹200", anchorIsin: Other);
        var result = f.Run();
        Assert.AreEqual(0, result.MarketCapCount);
        using var output = f.Output();
        Assert.AreEqual(JsonValueKind.Null, f.Row(output, "ALPHA").GetProperty("market_cap_inr_crore").ValueKind);
        using var review = JsonDocument.Parse(File.ReadAllBytes(result.ReviewPath));
        var candidate = review.RootElement.GetProperty("market_cap_identity_or_candidate_reviews")[0];
        Assert.AreEqual("frozen_isin_conflicts_with_current_security", candidate.GetProperty("reason").GetString());
        Assert.AreEqual(200m, candidate.GetProperty("candidate").GetProperty("Amount").GetDecimal());
    }

    [TestMethod]
    public void UnitAmbiguityAndMarketCapSpecificQualityIssuesBlockEnrichment()
    {
        using var f = new Fixture();
        f.Add("ALPHA", Ordinary);
        f.Add("BETA", Other);
        f.Snapshot("alpha", "ALPHA", "₹200", scale: 1);
        f.Snapshot("beta", "BETA", "₹300", marketCapIssue: true);
        var result = f.Run();
        Assert.AreEqual(0, result.MarketCapCount);
        using var review = JsonDocument.Parse(File.ReadAllBytes(result.ReviewPath));
        CollectionAssert.AreEquivalent(new[] { "market_cap_unit_not_explicit_inr_crore", "market_cap_specific_quality_issue" }, review.RootElement.GetProperty("unmatched_or_rejected_tijori_attempts").EnumerateArray().Select(x => x.GetProperty("reason").GetString()).ToArray());
    }

    [TestMethod]
    public void DuplicateSavedCandidatesAreReviewedInsteadOfChoosingAnAmount()
    {
        using var f = new Fixture();
        f.Add("ALPHA", Ordinary);
        f.Snapshot("alpha", "ALPHA", "₹200");
        f.Snapshot("alpha-second", "ALPHA", "₹201");
        var result = f.Run();
        Assert.AreEqual(0, result.MarketCapCount);
        using var review = JsonDocument.Parse(File.ReadAllBytes(result.ReviewPath));
        Assert.AreEqual("multiple_saved_company_candidates", review.RootElement.GetProperty("market_cap_identity_or_candidate_reviews")[0].GetProperty("reason").GetString());
    }

    [TestMethod]
    public void InvalidIsinAndOutputInputCollisionFailBeforePublication()
    {
        using var f = new Fixture();
        f.Add("ALPHA", "INE009A01022");
        f.Prepare();
        Assert.ThrowsExactly<InvalidDataException>(() => f.Run());
        Assert.ThrowsExactly<ArgumentException>(() => CompanyUniverseExporter.Run(f.SourcePath, f.TijoriRoot, f.SourcePath, f.AnchorPath));
    }

    [TestMethod]
    public void RepeatOutputIsOwnedButUserChangesAreProtected()
    {
        using var f = new Fixture();
        f.Add("ALPHA", Ordinary);
        f.Run();
        f.Run();
        File.AppendAllText(f.OutputPath, " ");
        Assert.ThrowsExactly<IOException>(() => f.Run());
    }

    private sealed class Fixture : IDisposable
    {
        private readonly string root = Path.Combine(Path.GetTempPath(), "MarketData-company-test-" + Guid.NewGuid().ToString("N"));
        private readonly List<StockUniverseEntry> securities = new();
        private readonly Dictionary<string, object> index = new();
        private readonly List<object> anchors = new();
        private bool prepared;
        public string TijoriRoot => Path.Combine(root, "TijoriFinance");
        public string CompanyData => Path.Combine(TijoriRoot, "Data", "Individual stocks");
        public string SourcePath => Path.Combine(root, "stocks.json");
        public string OutputPath => Path.Combine(root, "companies.json");
        public string AnchorPath => Path.Combine(root, "frozen.json");
        public Fixture() => Directory.CreateDirectory(CompanyData);
        public void Add(string symbol, string isin, string name = "Company Limited", string exchange = "NSE")
        {
            int id = securities.Count + 1;
            securities.Add(new StockUniverseEntry(id, 1000 + id, 100 + id, symbol, name, exchange, isin, 1, .05m));
        }
        public void Snapshot(string slug, string symbol, string cap, string anchorIsin = null, int scale = 10000000, bool otherUnitIssue = false, bool marketCapIssue = false)
        {
            string directory = Path.Combine(CompanyData, slug, "snapshots");
            Directory.CreateDirectory(directory);
            string path = Path.Combine(directory, "attempt.json");
            var issues = new List<object>();
            if (otherUnitIssue) issues.Add(new { path = "overview.revenue_mix.capacity.measurement", reason = "Unrelated capacity scale" });
            if (marketCapIssue) issues.Add(new { path = "overview.market_snapshot.market_cap", reason = "Review this specific scale" });
            var snapshot = new { company = new { symbol }, as_of = "2026-11-24T01:00:00Z", overview = new { market_snapshot = new { market_cap = cap, measurements = new { market_cap = new { unit = "INR", scale, currency = "INR" } } } }, data_quality = new { status = "incomplete", unit_status = issues.Count == 0 ? "known" : "needs_review", unit_issues = issues } };
            File.WriteAllText(path, JsonSerializer.Serialize(snapshot));
            index.Add(slug, new { symbol, latest_attempt = new { path, status = "incomplete" } });
            if (anchorIsin != null) anchors.Add(new { id = slug, symbol, isin = anchorIsin });
        }
        public void Prepare()
        {
            if (prepared) return;
            File.WriteAllText(SourcePath, JsonSerializer.Serialize(securities));
            File.WriteAllText(Path.Combine(CompanyData, "index.json"), JsonSerializer.Serialize(new { companies = index }));
            File.WriteAllText(AnchorPath, JsonSerializer.Serialize(new { companies = anchors }));
            prepared = true;
        }
        public CompanyUniverseExportResult Run() { Prepare(); return CompanyUniverseExporter.Run(SourcePath, TijoriRoot, OutputPath, AnchorPath); }
        public string HashSource() => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(SourcePath)));
        public JsonDocument Output() => JsonDocument.Parse(File.ReadAllBytes(OutputPath));
        public JsonElement Row(JsonDocument output, string symbol) => output.RootElement.EnumerateArray().Single(x => x.GetProperty("symbol").GetString() == symbol);
        public void Dispose() => Directory.Delete(root, true);
    }
}
