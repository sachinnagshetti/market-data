using KiteConnectSample;
using KiteConnectSample.Helpers;
using KiteConnectSample.Models;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MarketData.Tests;

/// <summary>Opt-in integration checks. No migrations; every fixture is rolled back.</summary>
[TestClass]
[DoNotParallelize]
public class AnnouncementSqlServerTests
{
    private FileStream acquisitionLease;

    [TestInitialize]
    public void AcquireSharedAcquisitionLeaseOnlyForExplicitSqlOptIn()
    {
        if (Environment.GetEnvironmentVariable("MARKETDATA_SQL_TESTS") != "1") return;
        string path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "DreamAlpha", "MarketData", ".daily-backfill-acquisition.lock");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        try { acquisitionLease = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException ex) when ((ex.HResult & 0xffff) is 32 or 33)
        { Assert.Inconclusive("Acquisition or another SQL test owns the shared MarketData lease; no SQL test was started."); }
    }

    [TestCleanup]
    public void ReleaseSharedAcquisitionLease() { acquisitionLease?.Dispose(); acquisitionLease = null; }

    [TestMethod]
    public void DeployedSchemaHasApprovedProviderSeedsIndexesOffsetsDefaultsAndTrustedNoActionFks()
    {
        using var fixture = SqlFixture.Open(); var db = fixture.Db;
        CollectionAssert.AreEquivalent(AnnouncementSchemaTests.Providers, db.AnnouncementProviders.Select(p => p.ProviderCode).ToArray());
        var indexes = db.Database.SqlQueryRaw<IndexColumn>(@"
SELECT t.name AS TableName,i.name AS IndexName,c.name AS ColumnName,CAST(ic.key_ordinal AS int) AS KeyOrdinal,
 i.is_unique AS IsUnique,ic.is_descending_key AS IsDescending,i.is_disabled AS IsDisabled
FROM sys.tables t JOIN sys.schemas s ON s.schema_id=t.schema_id JOIN sys.indexes i ON i.object_id=t.object_id
JOIN sys.index_columns ic ON ic.object_id=i.object_id AND ic.index_id=i.index_id JOIN sys.columns c ON c.object_id=ic.object_id AND c.column_id=ic.column_id
WHERE s.name='dbo' AND t.name IN('announcements','announcement_ai_summaries') AND ic.key_ordinal>0").ToList();
        AssertIndex(indexes, "announcements", "announcements_published_at_idx", "published_at");
        AssertIndex(indexes, "announcements", "announcements_symbol_date_idx", "stock_symbol_id", "published_at");
        AssertIndex(indexes, "announcement_ai_summaries", "announcement_ai_summaries_announcement_idx", "announcement_id", "created_at");
        var columns = db.Database.SqlQueryRaw<ColumnDefinition>(@"
SELECT t.name AS TableName,c.name AS ColumnName,ty.name AS SqlType,CAST(c.scale AS int) AS Scale,CAST(c.max_length AS int) AS MaxLength,c.is_nullable AS IsNullable,
 COALESCE(c.collation_name,'') AS Collation,COALESCE(dc.definition,'') AS DefaultSql
FROM sys.tables t JOIN sys.schemas s ON s.schema_id=t.schema_id JOIN sys.columns c ON c.object_id=t.object_id
JOIN sys.types ty ON ty.user_type_id=c.user_type_id LEFT JOIN sys.default_constraints dc ON dc.object_id=c.default_object_id
WHERE s.name='dbo' AND t.name IN('announcements','announcement_ai_summaries')").ToList();
        foreach (var pair in new[] { ("announcements", "created_at"), ("announcements", "updated_at"), ("announcement_ai_summaries", "created_at") })
        {
            var column = columns.Single(c => c.TableName == pair.Item1 && c.ColumnName == pair.Item2);
            Assert.AreEqual("datetimeoffset", column.SqlType); Assert.AreEqual(7, column.Scale); Assert.IsFalse(column.IsNullable);
            StringAssert.Contains(column.DefaultSql.ToUpperInvariant(), "SYSUTCDATETIME"); StringAssert.Contains(column.DefaultSql, "+00:00");
        }
        Assert.IsTrue(columns.Single(c => c.TableName == "announcements" && c.ColumnName == "published_at").IsNullable);
        Assert.IsTrue(columns.Single(c => c.TableName == "announcement_ai_summaries" && c.ColumnName == "completed_at").IsNullable);
        var status = columns.Single(c => c.TableName == "announcement_ai_summaries" && c.ColumnName == "status");
        Assert.IsFalse(status.IsNullable); StringAssert.Contains(status.DefaultSql, "pending");
        foreach (var name in new[] { "status", "impact_direction", "impact_level" })
            Assert.AreEqual("Latin1_General_100_BIN2", columns.Single(c => c.TableName == "announcement_ai_summaries" && c.ColumnName == name).Collation);
        var direction = columns.Single(c => c.TableName == "announcement_ai_summaries" && c.ColumnName == "impact_direction");
        Assert.AreEqual("nvarchar", direction.SqlType); Assert.AreEqual(-1, direction.MaxLength); Assert.IsTrue(direction.IsNullable);
        var fks = db.Database.SqlQueryRaw<ForeignKeyDefinition>(@"
SELECT f.name AS Name,f.is_disabled AS IsDisabled,f.is_not_trusted AS IsNotTrusted,f.delete_referential_action_desc AS DeleteAction
FROM sys.foreign_keys f WHERE f.parent_object_id IN(OBJECT_ID('dbo.announcements'),OBJECT_ID('dbo.announcement_ai_summaries'))").ToList();
        Assert.AreEqual(3, fks.Count);
        Assert.IsTrue(fks.All(fk => !fk.IsDisabled && !fk.IsNotTrusted && fk.DeleteAction == "NO_ACTION"));
        var checks = db.Database.SqlQueryRaw<CheckDefinition>(@"
SELECT c.name AS Name,c.is_disabled AS IsDisabled,c.is_not_trusted AS IsNotTrusted
FROM sys.check_constraints c WHERE c.parent_object_id IN(OBJECT_ID('dbo.announcements'),OBJECT_ID('dbo.announcement_ai_summaries'))").ToList();
        Assert.AreEqual(4, checks.Count);
        Assert.IsFalse(checks.Any(check => check.Name == "CK_announcement_ai_summaries_impact_direction"));
        foreach (var name in new[] { "CK_announcements_raw_payload_json", "CK_announcement_ai_summaries_analysis_json", "CK_announcement_ai_summaries_impact_level", "CK_announcement_ai_summaries_status" })
        { var check = checks.Single(c => c.Name == name); Assert.IsFalse(check.IsDisabled); Assert.IsFalse(check.IsNotTrusted); }
        Assert.AreEqual(1, db.Database.SqlQueryRaw<int>("SELECT CAST(COUNT(*) AS int) AS [Value] FROM sys.triggers WHERE parent_id=OBJECT_ID('dbo.announcements') AND name='TR_announcements_updated_at' AND is_disabled=0").Single());
    }

    [TestMethod]
    public void TriggerRefreshesTrackedUpdatedAtAndHandlesDirectSqlAndMultirowUpdatesWithoutChangingCreatedAt()
    {
        using var fixture = SqlFixture.Open(); var db = fixture.Db;
        var first = fixture.AddAnnouncement(); var second = fixture.AddAnnouncement();
        var firstCreated = first.CreatedAt; var secondCreated = second.CreatedAt;
        var initialFirstUpdated = first.UpdatedAt; var initialSecondUpdated = second.UpdatedAt;
        Assert.AreEqual(TimeSpan.Zero, firstCreated.Offset); Assert.AreEqual(TimeSpan.Zero, first.UpdatedAt.Offset);
        db.Database.ExecuteSqlRaw("WAITFOR DELAY '00:00:00.050'");
        first.Headline = "normal tracked EF update"; db.SaveChanges();
        Assert.IsTrue(first.UpdatedAt > initialFirstUpdated, "EF should read the trigger-generated value back without Reload.");
        Assert.AreEqual(firstCreated, first.CreatedAt);
        Assert.AreEqual(db.Announcements.AsNoTracking().Single(a => a.AnnouncementId == first.AnnouncementId).UpdatedAt, first.UpdatedAt);
        db.Database.ExecuteSqlRaw("WAITFOR DELAY '00:00:00.050'");
        db.Database.ExecuteSqlInterpolated($"UPDATE dbo.announcements SET headline={"direct SQL update"} WHERE announcement_id={second.AnnouncementId}");
        var afterDirect = db.Announcements.AsNoTracking().Single(a => a.AnnouncementId == second.AnnouncementId);
        Assert.IsTrue(afterDirect.UpdatedAt > initialSecondUpdated); Assert.AreEqual(secondCreated, afterDirect.CreatedAt);
        var beforeMulti = new Dictionary<long, DateTimeOffset> { [first.AnnouncementId] = first.UpdatedAt, [second.AnnouncementId] = afterDirect.UpdatedAt };
        db.Database.ExecuteSqlRaw("WAITFOR DELAY '00:00:00.050'");
        db.Database.ExecuteSqlRaw("UPDATE dbo.announcements SET headline=N'multirow update' WHERE announcement_id IN ({0},{1})", first.AnnouncementId, second.AnnouncementId);
        var ids = beforeMulti.Keys.ToArray();
        var afterMulti = db.Announcements.AsNoTracking().Where(a => ids.Contains(a.AnnouncementId)).ToList();
        Assert.AreEqual(2, afterMulti.Count);
        Assert.IsTrue(afterMulti.All(a => a.UpdatedAt > beforeMulti[a.AnnouncementId] && a.UpdatedAt.Offset == TimeSpan.Zero));
        Assert.AreEqual(firstCreated, afterMulti.Single(a => a.AnnouncementId == first.AnnouncementId).CreatedAt);
        Assert.AreEqual(secondCreated, afterMulti.Single(a => a.AnnouncementId == second.AnnouncementId).CreatedAt);
    }

    [TestMethod]
    public void UnicodeOffsetsNullableFieldsDuplicateSymbolsAndMultipleAnalysesRoundtripExactly()
    {
        using var fixture = SqlFixture.Open(); var db = fixture.Db;
        string symbolText = "DBTEST_" + Guid.NewGuid().ToString("N");
        var firstSymbol = new CompanySymbol { Symbol = symbolText }; var secondSymbol = new CompanySymbol { Symbol = symbolText };
        db.CompanySymbols.AddRange(firstSymbol, secondSymbol);
        var published = new DateTimeOffset(2026, 12, 5, 9, 15, 0, TimeSpan.FromMinutes(330));
        var complete = new DateTimeOffset(2026, 12, 5, 10, 0, 0, TimeSpan.FromMinutes(330));
        var announcement = fixture.NewAnnouncement(); announcement.StockSymbol = firstSymbol; announcement.PublishedAt = published;
        announcement.AnnouncementBodyText = string.Concat(Enumerable.Repeat("मूल सूचना ₹ — full source\n", 1000));
        announcement.RawPayload = "{\"unknown\":[1,null,true],\"source\":\"नमस्ते ₹\"}";
        announcement.AiSummaries.Add(new AnnouncementAiSummary());
        announcement.AiSummaries.Add(new AnnouncementAiSummary { Status = "succeeded", AiSummary = "Provider wording ₹", ImpactDirection = "mixed", ImpactLevel = "material", AnalysisJson = "[1,\"unknown\",null]", CompletedAt = complete });
        var unassigned = fixture.NewAnnouncement(); db.Announcements.AddRange(announcement, unassigned); db.SaveChanges();
        var stored = db.Announcements.AsNoTracking().Include(a => a.AiSummaries).Single(a => a.AnnouncementId == announcement.AnnouncementId);
        Assert.AreEqual(announcement.AnnouncementBodyText, stored.AnnouncementBodyText); Assert.AreEqual(announcement.RawPayload, stored.RawPayload);
        Assert.AreEqual(published, stored.PublishedAt); Assert.AreEqual(published.Offset, stored.PublishedAt!.Value.Offset);
        Assert.AreNotEqual(firstSymbol.Id, secondSymbol.Id);
        Assert.AreEqual(2, stored.AiSummaries.Count); Assert.AreEqual(2, stored.AiSummaries.Select(s => s.AnalysisId).Distinct().Count());
        var successful = stored.AiSummaries.Single(s => s.Status == "succeeded");
        Assert.AreEqual(complete, successful.CompletedAt); Assert.AreEqual(complete.Offset, successful.CompletedAt!.Value.Offset);
        Assert.AreEqual("pending", stored.AiSummaries.Single(s => s.Status == "pending").Status);
        Assert.IsNull(unassigned.StockSymbolId); Assert.IsNull(unassigned.PublishedAt); Assert.IsNull(unassigned.RawPayload);
        Assert.AreEqual(TimeSpan.Zero, successful.CreatedAt.Offset);
    }

    [DataTestMethod]
    [DataRow("{\"unknown\":\"नमस्ते ₹\",\"nested\":[1,null,true]}")]
    [DataRow("[1,\"exact\",null]")]
    [DataRow("\"scalar\"")]
    [DataRow("123.456")]
    [DataRow("true")]
    [DataRow("null")]
    public void JsonValueConstraintsPermitAllValidJsonRootsAndPreserveText(string json)
    {
        using var fixture = SqlFixture.Open(); var db = fixture.Db;
        var announcement = fixture.NewAnnouncement(); announcement.RawPayload = json;
        announcement.AiSummaries.Add(new AnnouncementAiSummary { AnalysisJson = json });
        db.Announcements.Add(announcement); db.SaveChanges();
        var stored = db.Announcements.AsNoTracking().Include(a => a.AiSummaries).Single(a => a.AnnouncementId == announcement.AnnouncementId);
        Assert.AreEqual(json, stored.RawPayload); Assert.AreEqual(json, stored.AiSummaries.Single().AnalysisJson);
    }

    [DataTestMethod]
    [DataRow("status", "Pending")]
    [DataRow("status", "pending ")]
    [DataRow("status", "")]
    [DataRow("status", null)]
    [DataRow("level", "Major")]
    [DataRow("level", "major ")]
    [DataRow("level", "")]
    public void SqlChecksRejectEnumCaseWhitespaceUnknownValuesAndExplicitNullStatus(string target, string value)
    {
        using var fixture = SqlFixture.Open(); var announcement = fixture.AddAnnouncement();
        string status = target == "status" ? value : "pending", direction = target == "direction" ? value : null, level = target == "level" ? value : null;
        Assert.ThrowsExactly<SqlException>(() => fixture.Db.Database.ExecuteSqlInterpolated($@"
INSERT dbo.announcement_ai_summaries(announcement_id,status,impact_direction,impact_level)
VALUES ({announcement.AnnouncementId},{status},{direction},{level})"));
    }

    [TestMethod]
    public void SqlRawDirectionLabelsRoundtripBeyondFourThousandCharactersWithoutCaseOrWhitespaceChanges()
    {
        using var fixture = SqlFixture.Open(); var db = fixture.Db;
        var announcement = fixture.AddAnnouncement();
        string longLabel = string.Concat(Enumerable.Repeat("Neutral to Mildly Negative — provider 原文 ₹ ", 200));
        Assert.IsTrue(longLabel.Length > 4000);
        var labels = new[] { "Neutral", "Positive", "positive ", "[Positive] Significant Growth!", "Disappointing", "", longLabel };
        foreach (string label in labels) db.AnnouncementAiSummaries.Add(new AnnouncementAiSummary { AnnouncementId = announcement.AnnouncementId, ImpactDirection = label });
        db.SaveChanges(); db.ChangeTracker.Clear();
        CollectionAssert.AreEqual(labels, db.AnnouncementAiSummaries.AsNoTracking().Where(row => row.AnnouncementId == announcement.AnnouncementId).OrderBy(row => row.AnalysisId).Select(row => row.ImpactDirection).ToArray());
    }

    [DataTestMethod]
    [DataRow("Neutral")]
    [DataRow("positive ")]
    [DataRow("Neutral to Mildly Negative")]
    public void SqlRollbackGuardRefusesRawLabelsWithoutChangingTheirContents(string label)
    {
        using var fixture = SqlFixture.Open(); var db = fixture.Db;
        var announcement = fixture.AddAnnouncement();
        db.AnnouncementAiSummaries.Add(new AnnouncementAiSummary { AnnouncementId = announcement.AnnouncementId, ImpactDirection = label });
        db.SaveChanges();
        string guard = KiteConnectSample.Migrations.PreserveAnnouncementImpactDirection.LegacyDirectionGuardSql;
        var error = Assert.ThrowsExactly<SqlException>(() => db.Database.ExecuteSqlRaw(guard));
        Assert.AreEqual(51043, error.Number);
        Assert.AreEqual(label, db.AnnouncementAiSummaries.AsNoTracking().Single(row => row.AnnouncementId == announcement.AnnouncementId).ImpactDirection);
    }

    [DataTestMethod]
    [DataRow("raw", "{broken}")]
    [DataRow("raw", "")]
    [DataRow("analysis", "not-json")]
    [DataRow("analysis", "NaN")]
    public void SqlRejectsMalformedJsonInsteadOfSilentlyDroppingProviderFields(string target, string invalidJson)
    {
        using var fixture = SqlFixture.Open(); var announcement = fixture.AddAnnouncement();
        if (target == "raw") Assert.ThrowsExactly<SqlException>(() => fixture.Db.Database.ExecuteSqlInterpolated($"UPDATE dbo.announcements SET raw_payload={invalidJson} WHERE announcement_id={announcement.AnnouncementId}"));
        else Assert.ThrowsExactly<SqlException>(() => fixture.Db.Database.ExecuteSqlInterpolated($"INSERT dbo.announcement_ai_summaries(announcement_id,analysis_json) VALUES ({announcement.AnnouncementId},{invalidJson})"));
    }

    [DataTestMethod]
    [DataRow("symbol", false)] [DataRow("symbol", true)]
    [DataRow("provider", false)] [DataRow("provider", true)]
    [DataRow("announcement", false)] [DataRow("announcement", true)]
    public void SqlFksRejectLoadedAndUnloadedParentDeletionWithoutClientNullingOrCascade(string parent, bool loaded)
    {
        using var fixture = SqlFixture.Open(); var db = fixture.Db;
        var symbol = new CompanySymbol { Symbol = "DBTEST_" + Guid.NewGuid().ToString("N") };
        var announcement = fixture.NewAnnouncement(); announcement.StockSymbol = symbol; announcement.AiSummaries.Add(new AnnouncementAiSummary());
        db.Announcements.Add(announcement); db.SaveChanges();
        long id = announcement.AnnouncementId, symbolId = symbol.Id;
        db.ChangeTracker.Clear();
        if (parent == "symbol") { var target = db.CompanySymbols.Single(s => s.Id == symbolId); if (loaded) db.Announcements.Where(a => a.AnnouncementId == id).Load(); db.Remove(target); }
        else if (parent == "provider") { var target = db.AnnouncementProviders.Single(p => p.ProviderCode == "DIRECT"); if (loaded) db.Announcements.Where(a => a.AnnouncementId == id).Load(); db.Remove(target); }
        else { var target = db.Announcements.Single(a => a.AnnouncementId == id); if (loaded) db.AnnouncementAiSummaries.Where(s => s.AnnouncementId == id).Load(); db.Remove(target); }
        Assert.ThrowsExactly<DbUpdateException>(() => db.SaveChanges()); db.ChangeTracker.Clear();
        Assert.AreEqual(symbolId, db.Announcements.AsNoTracking().Single(a => a.AnnouncementId == id).StockSymbolId);
        Assert.AreEqual(1, db.AnnouncementAiSummaries.Count(s => s.AnnouncementId == id));
    }

    private static void AssertIndex(List<IndexColumn> indexes, string table, string name, params string[] keys)
    {
        var rows = indexes.Where(i => i.TableName == table && i.IndexName == name).OrderBy(i => i.KeyOrdinal).ToArray();
        CollectionAssert.AreEqual(keys, rows.Select(i => i.ColumnName).ToArray());
        Assert.IsTrue(rows.All(i => !i.IsUnique && !i.IsDescending && !i.IsDisabled));
    }

    private sealed class SqlFixture : IDisposable
    {
        public AppDbContext Db { get; }
        private readonly IDbContextTransaction transaction;
        private SqlFixture(AppDbContext db) { Db = db; transaction = db.Database.BeginTransaction(); }
        public static SqlFixture Open()
        {
            if (Environment.GetEnvironmentVariable("MARKETDATA_SQL_TESTS") != "1") Assert.Inconclusive("Set MARKETDATA_SQL_TESTS=1 only after the approved announcement deployment.");
            var connection = new SqlConnectionStringBuilder(AppConfig.ConnectionString);
            Assert.AreEqual("MarketData", connection.InitialCatalog, true);
            Assert.IsTrue(connection.DataSource.Equals(@".\SQLEXPRESS", StringComparison.OrdinalIgnoreCase) || connection.DataSource.Equals(@"RINAI\SQLEXPRESS", StringComparison.OrdinalIgnoreCase));
            connection.ConnectTimeout = Math.Max(30, connection.ConnectTimeout); connection.ApplicationName = "DreamAlpha.MarketData.AnnouncementTests";
            var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseSqlServer(connection.ConnectionString, sql => sql.CommandTimeout(90)).Options);
            try
            {
                db.Database.OpenConnection();
                var identity = db.Database.SqlQueryRaw<ServerIdentity>("SELECT CONVERT(nvarchar(128),SERVERPROPERTY('ServerName')) AS ServerName,CONVERT(nvarchar(128),DB_NAME()) AS DatabaseName").Single();
                Assert.AreEqual(@"RINAI\SQLEXPRESS", identity.ServerName, true); Assert.AreEqual("MarketData", identity.DatabaseName, true);
                if (db.Database.GetPendingMigrations().Any()) Assert.Inconclusive("Pending migrations must be deployed by the approved backup/deployment workflow; these tests never migrate.");
                if (db.Database.SqlQueryRaw<int>("SELECT CAST(COUNT(*) AS int) AS [Value] FROM sys.tables WHERE schema_id=SCHEMA_ID('dbo') AND name IN('announcement_providers','company_symbols','announcements','announcement_ai_summaries')").Single() != 4)
                    Assert.Inconclusive("The approved announcement tables are not deployed; no fixture was written.");
                return new SqlFixture(db);
            }
            catch { db.Dispose(); throw; }
        }
        public Announcement NewAnnouncement() => new() { CompanyName = "DBTEST_" + Guid.NewGuid().ToString("N") + " ₹ नमस्ते", ProviderCode = "DIRECT" };
        public Announcement AddAnnouncement() { var value = NewAnnouncement(); Db.Announcements.Add(value); Db.SaveChanges(); return value; }
        public void Dispose() { try { transaction.Rollback(); } finally { transaction.Dispose(); Db.Dispose(); } }
    }
    private sealed class ServerIdentity { public string ServerName { get; set; } = ""; public string DatabaseName { get; set; } = ""; }
    private sealed class IndexColumn { public string TableName { get; set; } = ""; public string IndexName { get; set; } = ""; public string ColumnName { get; set; } = ""; public int KeyOrdinal { get; set; } public bool IsUnique { get; set; } public bool IsDescending { get; set; } public bool IsDisabled { get; set; } }
    private sealed class ColumnDefinition { public string TableName { get; set; } = ""; public string ColumnName { get; set; } = ""; public string SqlType { get; set; } = ""; public int Scale { get; set; } public int MaxLength { get; set; } public bool IsNullable { get; set; } public string Collation { get; set; } = ""; public string DefaultSql { get; set; } = ""; }
    private sealed class ForeignKeyDefinition { public string Name { get; set; } = ""; public bool IsDisabled { get; set; } public bool IsNotTrusted { get; set; } public string DeleteAction { get; set; } = ""; }
    private sealed class CheckDefinition { public string Name { get; set; } = ""; public bool IsDisabled { get; set; } public bool IsNotTrusted { get; set; } }
}
