using KiteConnectSample;
using KiteConnectSample.Migrations;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MarketData.Tests;

[TestClass]
public class AiModelMigrationTests
{
    private const string Previous = "20261205183023_PreserveAnnouncementImpactDirection";
    private const string Current = "20261212102810_AddAiModels";

    [TestMethod]
    public void UpgradeAddsOnlyCatalogTableAndScopedUniqueIndex()
    {
        var migration = new AddAiModels();
        Assert.AreEqual(2, migration.UpOperations.Count);
        var table = (CreateTableOperation)migration.UpOperations[0];
        Assert.AreEqual("ai_models", table.Name);
        CollectionAssert.AreEquivalent(new[] { "id", "provider", "model_name", "model_version", "model_id", "display_name", "credential_profile_id", "billing_route", "raw_metadata_json", "is_current", "last_seen_at_utc" },
            table.Columns.Select(column => column.Name).ToArray());
        Assert.AreEqual("bigint", table.Columns.Single(column => column.Name == "id").ColumnType);
        Assert.AreEqual("1, 1", table.Columns.Single(column => column.Name == "id")["SqlServer:Identity"]);
        Assert.AreEqual("Latin1_General_100_BIN2", table.Columns.Single(column => column.Name == "model_id").Collation);
        Assert.AreEqual("nvarchar(max)", table.Columns.Single(column => column.Name == "raw_metadata_json").ColumnType);
        Assert.AreEqual(0, table.ForeignKeys.Count);
        CollectionAssert.AreEquivalent(new[] { "CK_ai_models_billing_route", "CK_ai_models_metadata_json" },
            table.CheckConstraints.Select(constraint => constraint.Name).ToArray());
        var index = (CreateIndexOperation)migration.UpOperations[1];
        Assert.AreEqual("ai_models", index.Table);
        Assert.IsTrue(index.IsUnique);
        CollectionAssert.AreEqual(new[] { "credential_profile_id", "billing_route", "provider", "model_id" }, index.Columns);
        Assert.IsFalse(migration.UpOperations.Any(operation => operation is InsertDataOperation or SqlOperation or AlterColumnOperation or DropTableOperation));
    }

    [TestMethod]
    public void DowngradeDropsOnlyNewCatalog()
    {
        var migration = new AddAiModels();
        Assert.AreEqual(1, migration.DownOperations.Count);
        Assert.AreEqual("ai_models", ((DropTableOperation)migration.DownOperations.Single()).Name);
    }

    [TestMethod]
    public void SnapshotAndIdempotentSqlHaveNoPendingOrLegacyChangesWithoutOpeningSql()
    {
        using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlServer("Server=localhost;Database=MarketData;Integrated Security=true;TrustServerCertificate=true").Options);
        Assert.IsFalse(db.Database.HasPendingModelChanges());
        var migrator = db.GetService<IMigrator>();
        string upgrade = migrator.GenerateScript(Previous, Current, MigrationsSqlGenerationOptions.Idempotent);
        StringAssert.Contains(upgrade, "IF NOT EXISTS (");
        StringAssert.Contains(upgrade, Current);
        StringAssert.Contains(upgrade, "CREATE TABLE [ai_models]");
        StringAssert.Contains(upgrade, "[model_id] nvarchar(256) COLLATE Latin1_General_100_BIN2 NOT NULL");
        StringAssert.Contains(upgrade, "CREATE UNIQUE INDEX [ai_models_scope_route_provider_model_idx]");
        StringAssert.Contains(upgrade, "ISJSON([raw_metadata_json], VALUE) = 1");
        Assert.IsFalse(upgrade.Contains("ALTER TABLE", StringComparison.OrdinalIgnoreCase));
        Assert.IsFalse(upgrade.Contains("DROP TABLE", StringComparison.OrdinalIgnoreCase));
        Assert.IsFalse(upgrade.Contains("INSERT INTO [ai_models]", StringComparison.OrdinalIgnoreCase));
        foreach (string legacy in new[] { "StocksHistoricalData", "StocksIntradayData", "KiteInstruments", "announcements", "announcement_ai_summaries", "company_symbols", "announcement_providers", "TR_announcements_updated_at" })
            Assert.IsFalse(upgrade.Contains("[" + legacy + "]", StringComparison.Ordinal), "Unexpected legacy schema operation: " + legacy);
        string downgrade = migrator.GenerateScript(Current, Previous);
        StringAssert.Contains(downgrade, "DROP TABLE [ai_models]");
        Assert.IsFalse(downgrade.Contains("ALTER TABLE", StringComparison.OrdinalIgnoreCase));
        Assert.IsFalse(downgrade.Contains("CREATE TABLE", StringComparison.OrdinalIgnoreCase));
        Assert.AreEqual(System.Data.ConnectionState.Closed, db.Database.GetDbConnection().State);
    }
}
