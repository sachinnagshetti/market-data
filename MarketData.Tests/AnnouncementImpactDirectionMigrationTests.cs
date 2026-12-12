using KiteConnectSample;
using KiteConnectSample.Migrations;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MarketData.Tests;

[TestClass]
public class AnnouncementImpactDirectionMigrationTests
{
    private const string Previous = "20261205171441_AnnouncementSchema";
    private const string Current = "20261205183023_PreserveAnnouncementImpactDirection";

    [TestMethod]
    public void UpgradeChangesOnlyDirectionWidthAndItsFormerConstraint()
    {
        var migration = new PreserveAnnouncementImpactDirection();
        Assert.AreEqual(2, migration.UpOperations.Count);
        var drop = (DropCheckConstraintOperation)migration.UpOperations[0];
        Assert.AreEqual("announcement_ai_summaries", drop.Table);
        Assert.AreEqual("CK_announcement_ai_summaries_impact_direction", drop.Name);
        var alter = (AlterColumnOperation)migration.UpOperations[1];
        Assert.AreEqual("announcement_ai_summaries", alter.Table);
        Assert.AreEqual("impact_direction", alter.Name);
        Assert.AreEqual("nvarchar(max)", alter.ColumnType);
        Assert.IsTrue(alter.IsNullable);
        Assert.IsNull(alter.MaxLength);
        Assert.AreEqual("nvarchar(16)", alter.OldColumn.ColumnType);
        Assert.AreEqual(16, alter.OldColumn.MaxLength);
        Assert.AreEqual(alter.OldColumn.Collation, alter.Collation);
    }

    [TestMethod]
    public void DowngradeChecksExactOldRepresentabilityBeforeAnyNarrowing()
    {
        var migration = new PreserveAnnouncementImpactDirection();
        Assert.AreEqual(3, migration.DownOperations.Count);
        var guard = (SqlOperation)migration.DownOperations[0];
        Assert.AreEqual(PreserveAnnouncementImpactDirection.LegacyDirectionGuardSql, guard.Sql);
        StringAssert.Contains(guard.Sql, "THROW 51043");
        StringAssert.Contains(guard.Sql, "UPDLOCK, HOLDLOCK");
        StringAssert.Contains(guard.Sql, "COLLATE Latin1_General_100_BIN2");
        StringAssert.Contains(guard.Sql, "DATALENGTH([impact_direction]) = DATALENGTH(N'positive')");
        Assert.IsFalse(guard.SuppressTransaction);
        var alter = (AlterColumnOperation)migration.DownOperations[1];
        Assert.AreEqual("impact_direction", alter.Name);
        Assert.AreEqual("nvarchar(16)", alter.ColumnType);
        Assert.AreEqual(16, alter.MaxLength);
        var check = (AddCheckConstraintOperation)migration.DownOperations[2];
        Assert.AreEqual("CK_announcement_ai_summaries_impact_direction", check.Name);
        Assert.IsFalse(guard.Sql.Contains("UPDATE ", StringComparison.OrdinalIgnoreCase));
        Assert.IsFalse(guard.Sql.Contains("LEFT(", StringComparison.OrdinalIgnoreCase));
    }

    [TestMethod]
    public void ModelSnapshotAndGeneratedSqlMatchTheOneColumnContractWithoutOpeningSql()
    {
        using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlServer("Server=localhost;Database=MarketData;Integrated Security=true;TrustServerCertificate=true").Options);
        Assert.IsFalse(db.Database.HasPendingModelChanges());
        var migrator = db.GetService<IMigrator>();
        string upgrade = migrator.GenerateScript(Previous, Current, MigrationsSqlGenerationOptions.Idempotent);
        StringAssert.Contains(upgrade, "DROP CONSTRAINT [CK_announcement_ai_summaries_impact_direction]");
        StringAssert.Contains(upgrade, "ALTER COLUMN [impact_direction] nvarchar(max)");
        Assert.IsFalse(upgrade.Contains("DROP TABLE", StringComparison.OrdinalIgnoreCase));
        Assert.IsFalse(upgrade.Contains("CREATE TABLE", StringComparison.OrdinalIgnoreCase));
        Assert.IsFalse(upgrade.Contains("StocksHistoricalData", StringComparison.Ordinal));
        Assert.IsFalse(upgrade.Contains("KiteInstruments", StringComparison.Ordinal));
        string downgrade = migrator.GenerateScript(Current, Previous);
        int guard = downgrade.IndexOf("THROW 51043", StringComparison.Ordinal);
        int narrowing = downgrade.IndexOf("ALTER COLUMN [impact_direction] nvarchar(16)", StringComparison.Ordinal);
        Assert.IsTrue(guard >= 0 && narrowing > guard);
        Assert.AreEqual(System.Data.ConnectionState.Closed, db.Database.GetDbConnection().State);
    }
}
