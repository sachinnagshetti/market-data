using KiteConnectSample;
using KiteConnectSample.Models;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MarketData.Tests;

[TestClass]
public class AiModelSchemaTests
{
    [TestMethod]
    public void SqlServerCatalogUsesAccountAndBillingScopedIdentityWithoutCredentials()
    {
        using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlServer("Server=localhost;Database=MarketData;Integrated Security=true;TrustServerCertificate=true").Options);
        var entity = db.GetService<IDesignTimeModel>().Model.FindEntityType(typeof(AiModel))!;
        Assert.AreEqual("ai_models", entity.GetTableName());
        Assert.AreEqual(typeof(long), entity.FindProperty(nameof(AiModel.Id))!.ClrType);
        Assert.AreEqual(SqlServerValueGenerationStrategy.IdentityColumn,
            SqlServerPropertyExtensions.GetValueGenerationStrategy(entity.FindProperty(nameof(AiModel.Id))!));
        Assert.AreEqual("nvarchar(32)", entity.FindProperty(nameof(AiModel.Provider))!.GetColumnType());
        foreach (var name in new[] { nameof(AiModel.ModelName), nameof(AiModel.ModelVersion), nameof(AiModel.ModelId), nameof(AiModel.DisplayName) })
        {
            Assert.AreEqual(256, entity.FindProperty(name)!.GetMaxLength());
            Assert.AreEqual("nvarchar(256)", entity.FindProperty(name)!.GetColumnType());
        }
        Assert.IsTrue(entity.FindProperty(nameof(AiModel.ModelVersion))!.IsNullable);
        Assert.AreEqual("Latin1_General_100_BIN2", entity.FindProperty(nameof(AiModel.ModelId))!.GetCollation());
        Assert.AreEqual("Latin1_General_100_BIN2", entity.FindProperty(nameof(AiModel.Provider))!.GetCollation());
        Assert.AreEqual("varchar(32)", entity.FindProperty(nameof(AiModel.BillingRoute))!.GetColumnType());
        Assert.AreEqual("nvarchar(max)", entity.FindProperty(nameof(AiModel.RawMetadataJson))!.GetColumnType());
        Assert.IsFalse(entity.FindProperty(nameof(AiModel.RawMetadataJson))!.IsNullable);
        Assert.AreEqual(typeof(Guid), entity.FindProperty(nameof(AiModel.CredentialProfileId))!.ClrType);
        Assert.AreEqual("datetimeoffset(7)", entity.FindProperty(nameof(AiModel.LastSeenAtUtc))!.GetColumnType());
        StringAssert.Contains(entity.FindProperty(nameof(AiModel.LastSeenAtUtc))!.GetDefaultValueSql()!, "SYSUTCDATETIME()");
        var index = entity.GetIndexes().Single();
        Assert.IsTrue(index.IsUnique);
        Assert.AreEqual("ai_models_scope_route_provider_model_idx", index.GetDatabaseName());
        CollectionAssert.AreEqual(new[] { "CredentialProfileId", "BillingRoute", "Provider", "ModelId" },
            index.Properties.Select(property => property.Name).ToArray());
        CollectionAssert.AreEquivalent(new[] { "CK_ai_models_metadata_json", "CK_ai_models_billing_route" },
            entity.GetCheckConstraints().Select(check => check.Name).ToArray());
        StringAssert.Contains(entity.GetCheckConstraints().Single(check => check.Name == "CK_ai_models_metadata_json").Sql, "ISJSON([raw_metadata_json], VALUE) = 1");
        Assert.AreEqual(0, entity.GetSeedData().Count());
        Assert.AreEqual(0, entity.GetForeignKeys().Count());
        CollectionAssert.AreEquivalent(new[] { "Id", "Provider", "ModelName", "ModelVersion", "ModelId", "DisplayName", "CredentialProfileId", "BillingRoute", "RawMetadataJson", "IsCurrent", "LastSeenAtUtc" },
            entity.GetProperties().Select(property => property.Name).ToArray());
        Assert.AreEqual(System.Data.ConnectionState.Closed, db.Database.GetDbConnection().State);
    }

    [TestMethod]
    public void ExactDuplicateIsRejectedWithinAnAccountRouteAndProvider()
    {
        using var fixture = new SqliteFixture();
        using var db = fixture.Create();
        var original = NewModel();
        db.AiModels.Add(original); db.SaveChanges(); db.ChangeTracker.Clear();
        db.AiModels.Add(NewModel(original.CredentialProfileId));
        Assert.ThrowsExactly<DbUpdateException>(() => db.SaveChanges());
    }

    [TestMethod]
    public void SameModelIdCanBelongToSeparateAccountsRoutesProvidersAndCaseSensitiveIds()
    {
        using var fixture = new SqliteFixture();
        using var db = fixture.Create();
        var account = Guid.NewGuid();
        var models = new[] { NewModel(account), NewModel(), NewModel(account), NewModel(account), NewModel(account) };
        models[2].BillingRoute = "api";
        models[3].Provider = "Anthropic";
        models[4].ModelId = "GPT-example";
        db.AiModels.AddRange(models); db.SaveChanges(); db.ChangeTracker.Clear();
        Assert.AreEqual(5, db.AiModels.Count());
        Assert.AreEqual(5, db.AiModels.Select(model => model.Id).Distinct().Count());
        Assert.AreEqual(1, db.AiModels.Count(model => model.ModelId == "GPT-example"));
        Assert.AreEqual(4, db.AiModels.Count(model => model.ModelId == "gpt-example"));
    }

    [TestMethod]
    public void LongUnicodeMetadataAndOriginalWhitespaceRoundTripWithoutRewriting()
    {
        using var fixture = new SqliteFixture();
        using var db = fixture.Create();
        string json = "{\r\n  \"id\":\"gpt-example\", \"unknown\": {\"label\":\"नमस्ते • ₹ 原文\", \"values\":[null, true, 123.456, \"line1\\r\\nline2\"]},\r\n  \"long\":\""
            + new string('語', 12000) + "\"\r\n}";
        var model = NewModel(); model.RawMetadataJson = json;
        model.ModelVersion = null;
        model.LastSeenAtUtc = new DateTimeOffset(2026, 12, 12, 18, 25, 33, TimeSpan.FromMinutes(330));
        db.AiModels.Add(model); db.SaveChanges(); db.ChangeTracker.Clear();
        var actual = db.AiModels.Single();
        Assert.AreEqual(json, actual.RawMetadataJson);
        Assert.IsNull(actual.ModelVersion);
        Assert.AreEqual(model.LastSeenAtUtc, actual.LastSeenAtUtc);
    }

    [TestMethod]
    [DataRow("{broken}")]
    [DataRow("")]
    [DataRow("NaN")]
    public void InvalidMetadataIsRejected(string json)
    {
        using var fixture = new SqliteFixture(); using var db = fixture.Create();
        var model = NewModel(); model.RawMetadataJson = json;
        db.AiModels.Add(model);
        Assert.ThrowsExactly<DbUpdateException>(() => db.SaveChanges());
    }

    [TestMethod]
    public void NullMetadataIsRejected()
    {
        using var fixture = new SqliteFixture(); using var db = fixture.Create();
        var model = NewModel(); model.RawMetadataJson = null!;
        db.AiModels.Add(model);
        Assert.ThrowsExactly<DbUpdateException>(() => db.SaveChanges());
    }

    [TestMethod]
    [DataRow("chatgpt_allowance")]
    [DataRow("api")]
    public void SupportedBillingRoutesCanBeStored(string route)
    {
        using var fixture = new SqliteFixture(); using var db = fixture.Create();
        var model = NewModel(); model.BillingRoute = route;
        db.AiModels.Add(model); db.SaveChanges(); db.ChangeTracker.Clear();
        Assert.AreEqual(route, db.AiModels.Single().BillingRoute);
    }

    [TestMethod]
    [DataRow("API")]
    [DataRow("api ")]
    [DataRow("chatgpt_allowance ")]
    [DataRow("")]
    [DataRow("subscription")]
    public void UnknownOrInexactBillingRoutesAreRejected(string route)
    {
        using var fixture = new SqliteFixture(); using var db = fixture.Create();
        var model = NewModel(); model.BillingRoute = route;
        db.AiModels.Add(model);
        Assert.ThrowsExactly<DbUpdateException>(() => db.SaveChanges());
    }

    [TestMethod]
    public void DiscontinuedModelCanBePreservedAndRelistedWithoutChangingIdentity()
    {
        using var fixture = new SqliteFixture(); using var db = fixture.Create();
        var model = NewModel(); model.IsCurrent = false;
        db.AiModels.Add(model); db.SaveChanges(); db.ChangeTracker.Clear();
        var stored = db.AiModels.Single();
        Assert.IsFalse(stored.IsCurrent);
        Assert.AreNotEqual(default, stored.LastSeenAtUtc);
        long id = stored.Id;
        stored.IsCurrent = true; stored.ModelVersion = "2026-12-12";
        db.SaveChanges(); db.ChangeTracker.Clear();
        var relisted = db.AiModels.Single();
        Assert.AreEqual(id, relisted.Id);
        Assert.IsTrue(relisted.IsCurrent);
        Assert.AreEqual("2026-12-12", relisted.ModelVersion);
    }

    private static AiModel NewModel(Guid? profile = null) => new()
    {
        CredentialProfileId = profile ?? Guid.NewGuid(), Provider = "OpenAI", BillingRoute = "chatgpt_allowance",
        ModelName = "GPT", ModelId = "gpt-example", DisplayName = "GPT example", RawMetadataJson = "{\"id\":\"gpt-example\"}"
    };

    private sealed class SqliteFixture : IDisposable
    {
        private readonly SqliteConnection connection = new("Data Source=:memory:;Foreign Keys=True");
        private readonly DbContextOptions<AppDbContext> options;
        public SqliteFixture()
        {
            connection.Open();
            options = new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connection).Options;
            using var db = Create(); db.Database.EnsureCreated();
        }
        public AppDbContext Create() => new(options);
        public void Dispose() => connection.Dispose();
    }
}
