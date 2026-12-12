using KiteConnectSample;
using KiteConnectSample.Models;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MarketData.Tests;

[TestClass]
public class AiModelEffortSchemaTests
{
    [TestMethod]
    public void SqlDesignLinksEachEffortToAnExactModelAndRetainsProviderSpecificCodes()
    {
        using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlServer("Server=localhost;Database=MarketData;Integrated Security=true;TrustServerCertificate=true").Options);
        var entity = db.GetService<IDesignTimeModel>().Model.FindEntityType(typeof(AiModelEffortLevel))!;
        Assert.AreEqual("ai_model_effort_levels", entity.GetTableName());
        Assert.AreEqual("Latin1_General_100_BIN2", entity.FindProperty(nameof(AiModelEffortLevel.EffortCode))!.GetCollation());
        Assert.AreEqual(64, entity.FindProperty(nameof(AiModelEffortLevel.EffortCode))!.GetMaxLength());
        Assert.AreEqual(128, entity.FindProperty(nameof(AiModelEffortLevel.DisplayName))!.GetMaxLength());
        Assert.AreEqual(DeleteBehavior.ClientNoAction, entity.GetForeignKeys().Single().DeleteBehavior);
        Assert.AreEqual(typeof(AiModel), entity.GetForeignKeys().Single().PrincipalEntityType.ClrType);
        Assert.IsTrue(entity.GetIndexes().All(index => index.IsUnique));
        var currentDefault = entity.GetIndexes().Single(index => index.GetDatabaseName() == "ai_model_effort_levels_current_default_idx");
        Assert.AreEqual("[is_default] = 1 AND [is_current] = 1", currentDefault.GetFilter());
        Assert.AreEqual(0, entity.GetSeedData().Count());
        Assert.AreEqual(0, entity.GetCheckConstraints().Count(), "Effort values must not be restricted to one provider's enum.");
        CollectionAssert.AreEquivalent(new[] { "Id", "AiModelId", "EffortCode", "DisplayName", "SortOrder", "IsDefault", "IsCurrent" }, entity.GetProperties().Select(property => property.Name).ToArray());
        Assert.AreEqual(System.Data.ConnectionState.Closed, db.Database.GetDbConnection().State);
    }

    [TestMethod]
    public void DifferentProviderModelsHaveDifferentEffortsAndJoinTheirOriginalNames()
    {
        using var fixture = new Fixture(); using var db = fixture.Create();
        var openAi = Model("OpenAI", "gpt-luna"); var anthropic = Model("Anthropic", "claude-example");
        db.AiModels.AddRange(openAi, anthropic); db.SaveChanges();
        db.AiModelEffortLevels.AddRange(Level(openAi.Id, "none", 0), Level(openAi.Id, "high", 1), Level(anthropic.Id, "adaptive", 0), Level(anthropic.Id, "provider-custom-level", 1));
        db.SaveChanges(); db.ChangeTracker.Clear();
        var joined = db.AiModelEffortLevels.Include(level => level.AiModel).OrderBy(level => level.AiModelId).ThenBy(level => level.SortOrder).ToList();
        CollectionAssert.AreEqual(new[] { "none", "high", "adaptive", "provider-custom-level" }, joined.Select(level => level.EffortCode).ToArray());
        Assert.AreEqual("OpenAI", joined[0].AiModel.Provider);
        Assert.AreEqual("gpt-luna", joined[0].AiModel.ModelId);
        Assert.AreEqual("Anthropic", joined[2].AiModel.Provider);
        Assert.AreEqual(2, db.AiModels.Count());
    }

    [TestMethod]
    public void DuplicateEffortIsRejectedOnlyWithinTheSameModel()
    {
        using var fixture = new Fixture(); using var db = fixture.Create();
        var first = Model(); var second = Model(); db.AiModels.AddRange(first, second); db.SaveChanges();
        db.AiModelEffortLevels.AddRange(Level(first.Id, "high"), Level(second.Id, "high")); db.SaveChanges(); db.ChangeTracker.Clear();
        db.AiModelEffortLevels.Add(Level(first.Id, "high"));
        Assert.ThrowsExactly<DbUpdateException>(() => db.SaveChanges());
    }

    [TestMethod]
    public void EffortCodesRemainCaseSensitiveAndDisplayNamesPreserveUnicode()
    {
        using var fixture = new Fixture(); using var db = fixture.Create(); var model = Model();
        db.AiModels.Add(model); db.SaveChanges();
        var lower = Level(model.Id, "high"); lower.DisplayName = "विश्लेषण — 高い";
        db.AiModelEffortLevels.AddRange(lower, Level(model.Id, "High")); db.SaveChanges(); db.ChangeTracker.Clear();
        Assert.AreEqual(2, db.AiModelEffortLevels.Count());
        Assert.AreEqual(lower.DisplayName, db.AiModelEffortLevels.Single(level => level.EffortCode == "high").DisplayName);
    }

    [TestMethod]
    public void OnlyOneCurrentDefaultCanExistPerModelWhileHistoricalDefaultsRemain()
    {
        using var fixture = new Fixture(); using var db = fixture.Create(); var model = Model();
        db.AiModels.Add(model); db.SaveChanges();
        var old = Level(model.Id, "max"); old.IsDefault = true; old.IsCurrent = false;
        var current = Level(model.Id, "high"); current.IsDefault = true;
        db.AiModelEffortLevels.AddRange(old, current); db.SaveChanges(); db.ChangeTracker.Clear();
        Assert.IsFalse(db.AiModelEffortLevels.Single(level => level.EffortCode == "max").IsCurrent);
        var duplicateDefault = Level(model.Id, "medium"); duplicateDefault.IsDefault = true;
        db.AiModelEffortLevels.Add(duplicateDefault);
        Assert.ThrowsExactly<DbUpdateException>(() => db.SaveChanges());
    }

    [TestMethod]
    public void SeparateModelsCanEachHaveTheirOwnCurrentDefault()
    {
        using var fixture = new Fixture(); using var db = fixture.Create(); var first = Model(); var second = Model();
        db.AiModels.AddRange(first, second); db.SaveChanges();
        var high = Level(first.Id, "high"); high.IsDefault = true;
        var adaptive = Level(second.Id, "adaptive"); adaptive.IsDefault = true;
        db.AiModelEffortLevels.AddRange(high, adaptive); db.SaveChanges();
        Assert.AreEqual(2, db.AiModelEffortLevels.Count(level => level.IsCurrent && level.IsDefault));
    }

    [TestMethod]
    public void UnknownModelLinkIsRejected()
    {
        using var fixture = new Fixture(); using var db = fixture.Create();
        db.AiModelEffortLevels.Add(Level(long.MaxValue, "high"));
        Assert.ThrowsExactly<DbUpdateException>(() => db.SaveChanges());
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void LinkedModelsCannotBeDeletedWithLoadedOrUnloadedEfforts(bool loaded)
    {
        using var fixture = new Fixture(); using var db = fixture.Create(); var model = Model();
        db.AiModels.Add(model); db.SaveChanges(); db.AiModelEffortLevels.Add(Level(model.Id, "high")); db.SaveChanges(); db.ChangeTracker.Clear();
        var parent = loaded ? db.AiModels.Include(item => item.EffortLevels).Single() : db.AiModels.Single();
        db.AiModels.Remove(parent);
        Assert.ThrowsExactly<DbUpdateException>(() => db.SaveChanges());
        using var check = fixture.Create(); Assert.AreEqual(1, check.AiModels.Count()); Assert.AreEqual(1, check.AiModelEffortLevels.Count());
    }

    [TestMethod]
    [DataRow("code")]
    [DataRow("display")]
    public void RequiredEffortFieldsCannotBeNull(string field)
    {
        using var fixture = new Fixture(); using var db = fixture.Create(); var model = Model(); db.AiModels.Add(model); db.SaveChanges();
        var level = Level(model.Id, "high"); if (field == "code") level.EffortCode = null!; else level.DisplayName = null!;
        db.AiModelEffortLevels.Add(level);
        Assert.ThrowsExactly<DbUpdateException>(() => db.SaveChanges());
    }

    private static AiModel Model(string provider = "OpenAI", string id = "gpt-example") => new()
    { CredentialProfileId = Guid.NewGuid(), Provider = provider, ModelId = id, ModelName = provider == "OpenAI" ? "GPT" : "Claude", DisplayName = id, RawMetadataJson = "{}" };
    private static AiModelEffortLevel Level(long model, string code, int order = 0) => new()
    { AiModelId = model, EffortCode = code, DisplayName = code, SortOrder = order };
    private sealed class Fixture : IDisposable
    {
        private readonly SqliteConnection connection = new("Data Source=:memory:;Foreign Keys=True");
        private readonly DbContextOptions<AppDbContext> options;
        public Fixture() { connection.Open(); options = new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connection).Options; using var db = Create(); db.Database.EnsureCreated(); }
        public AppDbContext Create() => new(options);
        public void Dispose() => connection.Dispose();
    }
}
