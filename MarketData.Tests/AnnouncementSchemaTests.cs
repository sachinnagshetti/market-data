using KiteConnectSample;
using KiteConnectSample.Models;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MarketData.Tests;

[TestClass]
public class AnnouncementSchemaTests
{
    public static readonly string[] Providers = { "DIRECT", "TRUEDATA", "DRISHTI/MANASIJA" };

    [TestMethod]
    public void SqlServerModelDefinesApprovedIndexesOffsetsDefaultsAndClientNoActionRelationships()
    {
        using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlServer("Server=localhost;Database=MarketData;Integrated Security=true").Options);
        var model = db.GetService<IDesignTimeModel>().Model;
        var provider = model.FindEntityType(typeof(AnnouncementProvider))!;
        var symbols = model.FindEntityType(typeof(CompanySymbol))!;
        var announcements = model.FindEntityType(typeof(Announcement))!;
        var analyses = model.FindEntityType(typeof(AnnouncementAiSummary))!;
        CollectionAssert.AreEquivalent(Providers, provider.GetSeedData().Select(row => (string)row["ProviderCode"]!).ToArray());
        Assert.AreEqual(typeof(long), symbols.FindProperty("Id")!.ClrType);
        Assert.AreEqual(typeof(long), announcements.FindProperty("AnnouncementId")!.ClrType);
        Assert.AreEqual(typeof(long?), announcements.FindProperty("StockSymbolId")!.ClrType);
        Assert.AreEqual(typeof(long), analyses.FindProperty("AnalysisId")!.ClrType);
        Assert.IsFalse(symbols.GetIndexes().Any(index => index.IsUnique));
        AssertIndex(announcements, "announcements_published_at_idx", "PublishedAt");
        AssertIndex(announcements, "announcements_symbol_date_idx", "StockSymbolId", "PublishedAt");
        AssertIndex(analyses, "announcement_ai_summaries_announcement_idx", "AnnouncementId", "CreatedAt");
        var foreignKeys = announcements.GetForeignKeys().Concat(analyses.GetForeignKeys()).ToArray();
        Assert.AreEqual(3, foreignKeys.Length);
        Assert.IsTrue(foreignKeys.All(fk => fk.DeleteBehavior == DeleteBehavior.ClientNoAction));
        Assert.IsFalse(announcements.GetForeignKeys().Single(fk => fk.PrincipalEntityType.ClrType == typeof(CompanySymbol)).IsRequired);
        Assert.IsTrue(announcements.GetForeignKeys().Single(fk => fk.PrincipalEntityType.ClrType == typeof(AnnouncementProvider)).IsRequired);
        Assert.IsTrue(analyses.GetForeignKeys().Single().IsRequired);
        foreach (var property in new[] { announcements.FindProperty("CreatedAt")!, announcements.FindProperty("UpdatedAt")!, analyses.FindProperty("CreatedAt")! })
        {
            Assert.AreEqual("datetimeoffset(7)", property.GetColumnType());
            Assert.IsFalse(property.IsNullable);
            StringAssert.Contains(property.GetDefaultValueSql()!, "SYSUTCDATETIME()");
            StringAssert.Contains(property.GetDefaultValueSql()!, "+00:00");
        }
        Assert.IsTrue(announcements.FindProperty("PublishedAt")!.IsNullable);
        Assert.IsTrue(analyses.FindProperty("CompletedAt")!.IsNullable);
        Assert.AreEqual(ValueGenerated.OnAddOrUpdate, announcements.FindProperty("UpdatedAt")!.ValueGenerated);
        Assert.IsTrue(announcements.GetDeclaredTriggers().Any(trigger => trigger.ModelName == "TR_announcements_updated_at"));
        Assert.IsFalse(announcements.IsSqlOutputClauseUsed());
        Assert.AreEqual("pending", analyses.FindProperty("Status")!.GetDefaultValue());
        Assert.IsFalse(analyses.FindProperty("Status")!.IsNullable);
        foreach (var name in new[] { "Status", "ImpactDirection", "ImpactLevel" })
            Assert.AreEqual("Latin1_General_100_BIN2", analyses.FindProperty(name)!.GetCollation());
        foreach (var name in new[] { "ImpactDirection", "ImpactLevel" }) Assert.IsTrue(analyses.FindProperty(name)!.IsNullable);
        Assert.AreEqual("nvarchar(max)", announcements.FindProperty("RawPayload")!.GetColumnType());
        Assert.AreEqual("nvarchar(max)", analyses.FindProperty("AnalysisJson")!.GetColumnType());
        Assert.AreEqual("nvarchar(max)", analyses.FindProperty("ImpactDirection")!.GetColumnType());
        Assert.IsNull(analyses.FindProperty("ImpactDirection")!.GetMaxLength());
        Assert.IsFalse(analyses.GetCheckConstraints().Any(check => check.Name == "CK_announcement_ai_summaries_impact_direction"));
        CollectionAssert.AreEquivalent(new[] { "CK_announcement_ai_summaries_analysis_json", "CK_announcement_ai_summaries_impact_level", "CK_announcement_ai_summaries_status" }, analyses.GetCheckConstraints().Select(check => check.Name).ToArray());
        Assert.AreEqual(System.Data.ConnectionState.Closed, db.Database.GetDbConnection().State);
    }

    [TestMethod]
    public void NullableFieldsDuplicateSymbolsAndMultipleAnalysesPreserveTheirSeparateIdentities()
    {
        using var fixture = new SqliteFixture();
        using var db = fixture.Create();
        CollectionAssert.AreEquivalent(Providers, db.AnnouncementProviders.Select(p => p.ProviderCode).ToArray());
        var first = new CompanySymbol { Symbol = "DUPLICATE" };
        var second = new CompanySymbol { Symbol = "DUPLICATE" };
        db.CompanySymbols.AddRange(first, second);
        var announcement = NewAnnouncement();
        announcement.StockSymbol = first;
        var unassigned = NewAnnouncement();
        db.Announcements.AddRange(announcement, unassigned);
        db.SaveChanges();
        db.AnnouncementAiSummaries.AddRange(new AnnouncementAiSummary { AnnouncementId = announcement.AnnouncementId },
            new AnnouncementAiSummary { AnnouncementId = announcement.AnnouncementId, Status = "succeeded", ImpactDirection = "mixed", ImpactLevel = "material" });
        db.SaveChanges(); db.ChangeTracker.Clear();
        Assert.AreNotEqual(first.Id, second.Id);
        Assert.AreEqual(2, db.CompanySymbols.Count(s => s.Symbol == "DUPLICATE"));
        var stored = db.Announcements.Include(a => a.StockSymbol).Include(a => a.AiSummaries).Single(a => a.AnnouncementId == announcement.AnnouncementId);
        Assert.AreEqual(first.Id, stored.StockSymbolId);
        Assert.AreEqual("DUPLICATE", stored.StockSymbol!.Symbol);
        Assert.AreEqual(2, stored.AiSummaries.Count);
        Assert.AreEqual(2, stored.AiSummaries.Select(s => s.AnalysisId).Distinct().Count());
        Assert.AreEqual("pending", stored.AiSummaries.Single(s => s.Status == "pending").Status);
        var nullable = db.Announcements.Single(a => a.AnnouncementId == unassigned.AnnouncementId);
        Assert.IsNull(nullable.StockSymbolId); Assert.IsNull(nullable.PublishedAt); Assert.IsNull(nullable.RawPayload);
        Assert.IsNull(nullable.Publisher); Assert.IsNull(nullable.ErrorMessage); Assert.IsNull(nullable.Headline);
        Assert.IsNull(nullable.AnnouncementCategory); Assert.IsNull(nullable.AnnouncementBodyText); Assert.IsNull(nullable.AnnouncementLink);
        // SQLite has no deployment trigger; only the generated-value model contract is asserted here.
        var design = db.GetService<IDesignTimeModel>().Model.FindEntityType(typeof(Announcement))!;
        Assert.AreEqual(ValueGenerated.OnAddOrUpdate, design.FindProperty("UpdatedAt")!.ValueGenerated);
    }

    [DataTestMethod]
    [DataRow("{\"unknown\":\"नमस्ते ₹\",\"nested\":[1,null,true,{\"x\":\"yes\"}]}")]
    [DataRow("[1,\"unchanged\",null]")]
    [DataRow("\"scalar string\"")]
    [DataRow("123.456")]
    [DataRow("true")]
    [DataRow("null")]
    public void JsonTextAcceptsObjectsArraysScalarsAndPreservesEveryCharacter(string json)
    {
        using var fixture = new SqliteFixture(); using var db = fixture.Create();
        var announcement = NewAnnouncement(); announcement.RawPayload = json;
        announcement.AiSummaries.Add(new AnnouncementAiSummary { AnalysisJson = json });
        db.Announcements.Add(announcement); db.SaveChanges(); db.ChangeTracker.Clear();
        var stored = db.Announcements.Include(a => a.AiSummaries).Single();
        Assert.AreEqual(json, stored.RawPayload); Assert.AreEqual(json, stored.AiSummaries.Single().AnalysisJson);
    }

    [DataTestMethod]
    [DataRow("raw", "not json")]
    [DataRow("raw", "")]
    [DataRow("analysis", "{broken}")]
    [DataRow("analysis", "NaN")]
    public void MalformedJsonIsRejectedByDatabaseConstraints(string target, string json)
    {
        using var fixture = new SqliteFixture(); using var db = fixture.Create();
        var announcement = NewAnnouncement();
        if (target == "raw") announcement.RawPayload = json;
        else announcement.AiSummaries.Add(new AnnouncementAiSummary { AnalysisJson = json });
        db.Announcements.Add(announcement);
        Assert.ThrowsExactly<DbUpdateException>(() => db.SaveChanges());
    }

    [DataTestMethod]
    [DataRow("pending")]
    [DataRow("running")]
    [DataRow("succeeded")]
    [DataRow("unavailable")]
    [DataRow("failed")]
    public void ApprovedLowercaseStatusesAreStored(string status)
    {
        using var fixture = new SqliteFixture(); using var db = fixture.Create();
        var announcement = NewAnnouncement(); announcement.AiSummaries.Add(new AnnouncementAiSummary { Status = status });
        db.Announcements.Add(announcement); db.SaveChanges();
        Assert.AreEqual(status, db.AnnouncementAiSummaries.Single().Status);
    }

    [DataTestMethod]
    [DataRow("status", "Pending")]
    [DataRow("status", "pending ")]
    [DataRow("status", "")]
    [DataRow("level", "Major")]
    [DataRow("level", "major ")]
    [DataRow("level", "")]
    public void EnumCaseWhitespaceAndUnknownValuesAreRejected(string target, string value)
    {
        using var fixture = new SqliteFixture(); using var db = fixture.Create();
        var analysis = new AnnouncementAiSummary();
        if (target == "status") analysis.Status = value;
        else if (target == "direction") analysis.ImpactDirection = value;
        else analysis.ImpactLevel = value;
        var announcement = NewAnnouncement(); announcement.AiSummaries.Add(analysis);
        db.Announcements.Add(announcement); Assert.ThrowsExactly<DbUpdateException>(() => db.SaveChanges());
    }

    [TestMethod]
    public void NullableImpactsAndJsonAreAllowedButExplicitNullStatusIsNot()
    {
        using var fixture = new SqliteFixture(); using var db = fixture.Create();
        var announcement = NewAnnouncement(); announcement.AiSummaries.Add(new AnnouncementAiSummary());
        db.Announcements.Add(announcement); db.SaveChanges();
        var summary = db.AnnouncementAiSummaries.Single();
        Assert.IsNull(summary.ImpactDirection); Assert.IsNull(summary.ImpactLevel); Assert.IsNull(summary.AnalysisJson);
        Assert.ThrowsExactly<SqliteException>(() => db.Database.ExecuteSqlRaw(
            "INSERT INTO announcement_ai_summaries(announcement_id,status) VALUES ({0},NULL)", announcement.AnnouncementId));
    }

    [DataTestMethod]
    [DataRow("Neutral")]
    [DataRow("Positive")]
    [DataRow("positive ")]
    [DataRow("Neutral to Mildly Negative")]
    [DataRow("[Positive] Significant Growth!")]
    [DataRow("Disappointing")]
    [DataRow("")]
    public void RawDirectionLabelsPreserveTheirCaseWhitespaceAndProviderVerbiage(string label)
    {
        using var fixture = new SqliteFixture(); using var db = fixture.Create();
        var announcement = NewAnnouncement();
        announcement.AiSummaries.Add(new AnnouncementAiSummary { ImpactDirection = label });
        db.Announcements.Add(announcement); db.SaveChanges(); db.ChangeTracker.Clear();
        Assert.AreEqual(label, db.AnnouncementAiSummaries.Single().ImpactDirection);
    }

    [TestMethod]
    public void RawDirectionLabelsLongerThanFourThousandCharactersRemainUnmodified()
    {
        using var fixture = new SqliteFixture(); using var db = fixture.Create();
        string label = string.Concat(Enumerable.Repeat("Neutral to Mildly Negative — provider 原文 ₹ ", 200));
        Assert.IsTrue(label.Length > 4000);
        var announcement = NewAnnouncement();
        announcement.AiSummaries.Add(new AnnouncementAiSummary { ImpactDirection = label });
        db.Announcements.Add(announcement); db.SaveChanges(); db.ChangeTracker.Clear();
        Assert.AreEqual(label, db.AnnouncementAiSummaries.Single().ImpactDirection);
    }

    [DataTestMethod]
    [DataRow("symbol", false)] [DataRow("symbol", true)]
    [DataRow("provider", false)] [DataRow("provider", true)]
    [DataRow("announcement", false)] [DataRow("announcement", true)]
    public void ReferencedParentsCannotBeDeletedWithLoadedOrUnloadedDependents(string parent, bool loaded)
    {
        using var fixture = new SqliteFixture(); long id, symbolId;
        using (var setup = fixture.Create())
        {
            var symbol = new CompanySymbol { Symbol = "FKTEST" };
            var announcement = NewAnnouncement(); announcement.StockSymbol = symbol;
            announcement.AiSummaries.Add(new AnnouncementAiSummary());
            setup.Announcements.Add(announcement); setup.SaveChanges(); id = announcement.AnnouncementId; symbolId = symbol.Id;
        }
        using var db = fixture.Create();
        if (parent == "symbol") { var target = db.CompanySymbols.Single(s => s.Id == symbolId); if (loaded) db.Announcements.Where(a => a.StockSymbolId == symbolId).Load(); db.Remove(target); }
        else if (parent == "provider") { var target = db.AnnouncementProviders.Single(p => p.ProviderCode == "DIRECT"); if (loaded) db.Announcements.Where(a => a.ProviderCode == "DIRECT").Load(); db.Remove(target); }
        else { var target = db.Announcements.Single(a => a.AnnouncementId == id); if (loaded) db.AnnouncementAiSummaries.Where(a => a.AnnouncementId == id).Load(); db.Remove(target); }
        Assert.ThrowsExactly<DbUpdateException>(() => db.SaveChanges()); db.ChangeTracker.Clear();
        Assert.AreEqual(1, db.Announcements.Count()); Assert.AreEqual(1, db.AnnouncementAiSummaries.Count());
        Assert.AreEqual(symbolId, db.Announcements.Single().StockSymbolId);
    }

    private static void AssertIndex(IEntityType entity, string name, params string[] keys)
    {
        var index = entity.GetIndexes().Single(i => i.GetDatabaseName() == name);
        CollectionAssert.AreEqual(keys, index.Properties.Select(p => p.Name).ToArray());
        Assert.IsFalse(index.IsUnique); Assert.IsTrue(index.IsDescending is null || index.IsDescending.All(descending => !descending));
    }
    internal static Announcement NewAnnouncement() => new() { CompanyName = "Offline company ₹ नमस्ते", ProviderCode = "DIRECT" };
    private sealed class SqliteFixture : IDisposable
    {
        private readonly SqliteConnection connection = new("Data Source=:memory:;Foreign Keys=True");
        private readonly DbContextOptions<AppDbContext> options;
        public SqliteFixture() { connection.Open(); options = new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connection).Options; using var db = Create(); db.Database.EnsureCreated(); }
        public AppDbContext Create() => new(options);
        public void Dispose() => connection.Dispose();
    }
}
