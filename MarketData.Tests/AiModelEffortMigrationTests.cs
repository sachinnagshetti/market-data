using KiteConnectSample;
using KiteConnectSample.Migrations;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MarketData.Tests;

[TestClass]
public class AiModelEffortMigrationTests
{
    public const string Previous = "20261212102810_AddAiModels";
    public const string Current = "20261212131230_AddAiModelEffortLevels";

    [TestMethod]
    public void UpgradeCreatesOnlyEffortTableWithNoActionForeignKeyAndTwoUniqueIndexes()
    {
        var migration = new AddAiModelEffortLevels();
        Assert.AreEqual(3, migration.UpOperations.Count);
        var table = (CreateTableOperation)migration.UpOperations[0];
        Assert.AreEqual("ai_model_effort_levels", table.Name);
        CollectionAssert.AreEquivalent(new[] { "id", "ai_model_id", "effort_code", "display_name", "sort_order", "is_default", "is_current" }, table.Columns.Select(column => column.Name).ToArray());
        Assert.AreEqual("1, 1", table.Columns.Single(column => column.Name == "id")["SqlServer:Identity"]);
        Assert.AreEqual("Latin1_General_100_BIN2", table.Columns.Single(column => column.Name == "effort_code").Collation);
        Assert.AreEqual(1, table.ForeignKeys.Count);
        var fk = table.ForeignKeys.Single();
        Assert.AreEqual("ai_models", fk.PrincipalTable);
        Assert.AreEqual(ReferentialAction.NoAction, fk.OnDelete);
        Assert.IsTrue(migration.UpOperations.Skip(1).All(operation => operation is CreateIndexOperation { IsUnique: true, Table: "ai_model_effort_levels" }));
        Assert.AreEqual(1, migration.DownOperations.Count);
        Assert.AreEqual("ai_model_effort_levels", ((DropTableOperation)migration.DownOperations.Single()).Name);
    }

    [TestMethod]
    public void SnapshotAndSqlAreAdditiveWithoutSeededModelsOrAnEffortEnum()
    {
        using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlServer("Server=localhost;Database=MarketData;Integrated Security=true;TrustServerCertificate=true").Options);
        Assert.IsFalse(db.Database.HasPendingModelChanges());
        var sql = db.GetService<IMigrator>().GenerateScript(Previous, Current, MigrationsSqlGenerationOptions.Idempotent);
        StringAssert.Contains(sql, "CREATE TABLE [ai_model_effort_levels]");
        StringAssert.Contains(sql, "REFERENCES [ai_models] ([id])");
        StringAssert.Contains(sql, "WHERE [is_default] = 1 AND [is_current] = 1");
        Assert.IsFalse(sql.Contains("ALTER TABLE", StringComparison.OrdinalIgnoreCase));
        Assert.IsFalse(sql.Contains("DROP TABLE", StringComparison.OrdinalIgnoreCase));
        Assert.IsFalse(sql.Contains("INSERT INTO [ai_model_effort_levels]", StringComparison.OrdinalIgnoreCase));
        Assert.IsFalse(sql.Contains("CHECK", StringComparison.OrdinalIgnoreCase));
        foreach (var legacy in new[] { "StocksHistoricalData", "StocksIntradayData", "KiteInstruments", "announcements", "announcement_ai_summaries", "company_symbols", "announcement_providers" })
            Assert.IsFalse(sql.Contains("[" + legacy + "]", StringComparison.Ordinal), legacy);
        Assert.AreEqual(System.Data.ConnectionState.Closed, db.Database.GetDbConnection().State);
    }
}
