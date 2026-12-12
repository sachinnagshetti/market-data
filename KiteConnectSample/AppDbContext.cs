using KiteConnectSample.Models;
using Microsoft.EntityFrameworkCore;
using System;

namespace KiteConnectSample
{
    public class AppDbContext : DbContext
    {
        public AppDbContext() { }
        public AppDbContext(DbContextOptions<AppDbContext> options) : base(options) { }

        public DbSet<StocksHistoricalData> StocksHistoricalData => Set<StocksHistoricalData>();
        public DbSet<StocksIntradayData> StocksIntradayData => Set<StocksIntradayData>();
        public DbSet<KiteInstrument> KiteInstruments => Set<KiteInstrument>();
        public DbSet<AnnouncementProvider> AnnouncementProviders => Set<AnnouncementProvider>();
        public DbSet<CompanySymbol> CompanySymbols => Set<CompanySymbol>();
        public DbSet<Announcement> Announcements => Set<Announcement>();
        public DbSet<AnnouncementAiSummary> AnnouncementAiSummaries => Set<AnnouncementAiSummary>();
        public DbSet<AiModel> AiModels => Set<AiModel>();
        public DbSet<AiModelEffortLevel> AiModelEffortLevels => Set<AiModelEffortLevel>();

        protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
        {
            if (!optionsBuilder.IsConfigured)
                optionsBuilder.UseSqlServer(AppConfig.ConnectionString);
        }

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            bool sqlite = Database.ProviderName == "Microsoft.EntityFrameworkCore.Sqlite";
            string utcDefault = sqlite ? "CURRENT_TIMESTAMP" : "SYSUTCDATETIME()";

            var instruments = modelBuilder.Entity<KiteInstrument>();
            instruments.ToTable("KiteInstruments");
            instruments.HasKey(x => x.Id);
            instruments.Property(x => x.Exchange).HasMaxLength(16).IsRequired();
            instruments.Property(x => x.TradingSymbol).HasMaxLength(128).IsRequired();
            instruments.Property(x => x.Name).HasMaxLength(256).IsRequired();
            instruments.Property(x => x.InstrumentType).HasMaxLength(32).IsRequired();
            instruments.Property(x => x.Segment).HasMaxLength(32).IsRequired();
            instruments.Property(x => x.Expiry).HasColumnType(sqlite ? "TEXT" : "date");
            instruments.Property(x => x.LastPrice).HasPrecision(19, 6);
            instruments.Property(x => x.Strike).HasPrecision(19, 6);
            instruments.Property(x => x.TickSize).HasPrecision(19, 6);
            instruments.Property(x => x.IsActive).HasDefaultValue(true);
            instruments.HasIndex(x => new { x.Exchange, x.TradingSymbol }).IsUnique();
            instruments.HasIndex(x => x.InstrumentToken).IsUnique().HasFilter("[IsActive] = 1");

            var daily = modelBuilder.Entity<StocksHistoricalData>();
            daily.ToTable("StocksHistoricalData", table =>
                table.HasCheckConstraint("CK_StocksHistoricalData_Interval", "[Interval] = 'day'"));
            daily.HasKey(x => x.Id);
            daily.Property(x => x.Interval).HasMaxLength(16).IsUnicode(false).IsRequired().HasDefaultValue("day");
            daily.Property(x => x.TimeStamp).HasColumnType(sqlite ? "TEXT" : "date");
            daily.Property(x => x.Open).HasPrecision(19, 6);
            daily.Property(x => x.High).HasPrecision(19, 6);
            daily.Property(x => x.Low).HasPrecision(19, 6);
            daily.Property(x => x.Close).HasPrecision(19, 6);
            daily.Property(x => x.Volume).HasColumnType("decimal(20,0)");
            daily.Property(x => x.OI).HasColumnType("decimal(20,0)");
            daily.Property(x => x.createdDateTime).HasDefaultValueSql(utcDefault)
                .HasConversion(value => value, value => DateTime.SpecifyKind(value, DateTimeKind.Utc));
            daily.HasOne(x => x.Instrument).WithMany().HasForeignKey(x => x.InstrumentId)
                .OnDelete(DeleteBehavior.NoAction);
            daily.HasIndex(x => new { x.InstrumentId, x.TimeStamp }).IsUnique()
                .IncludeProperties(x => new { x.Open, x.High, x.Low, x.Close, x.Volume, x.OI });
            daily.HasIndex(x => new { x.TimeStamp, x.InstrumentId })
                .IncludeProperties(x => new { x.Open, x.High, x.Low, x.Close });

            var intraday = modelBuilder.Entity<StocksIntradayData>();
            intraday.ToTable("StocksIntradayData", table => table.HasCheckConstraint(
                "CK_StocksIntradayData_Interval",
                "[Interval] IN ('1second', 'minute', '3minute', '5minute', '10minute', '15minute', '30minute', '60minute')"));
            intraday.HasKey(x => x.Id);
            intraday.Property(x => x.Interval).HasMaxLength(16).IsUnicode(false).IsRequired();
            intraday.Property(x => x.TimeStamp).HasColumnType(sqlite ? "TEXT" : "datetimeoffset(0)");
            intraday.Property(x => x.Open).HasPrecision(19, 6);
            intraday.Property(x => x.High).HasPrecision(19, 6);
            intraday.Property(x => x.Low).HasPrecision(19, 6);
            intraday.Property(x => x.Close).HasPrecision(19, 6);
            intraday.Property(x => x.Volume).HasColumnType("decimal(20,0)");
            intraday.Property(x => x.OI).HasColumnType("decimal(20,0)");
            intraday.Property(x => x.createdDateTime).HasDefaultValueSql(utcDefault)
                .HasConversion(value => value, value => DateTime.SpecifyKind(value, DateTimeKind.Utc));
            intraday.HasOne(x => x.Instrument).WithMany().HasForeignKey(x => x.InstrumentId)
                .OnDelete(DeleteBehavior.NoAction);
            intraday.HasIndex(x => new { x.InstrumentId, x.Interval, x.TimeStamp }).IsUnique()
                .IncludeProperties(x => new { x.Open, x.High, x.Low, x.Close, x.Volume, x.OI });

            if (sqlite)
            {
                // SQLite is an offline test provider. TEXT keeps decimal/ulong values lossless.
                instruments.Property(x => x.LastPrice).HasColumnType("TEXT");
                instruments.Property(x => x.Strike).HasColumnType("TEXT");
                instruments.Property(x => x.TickSize).HasColumnType("TEXT");
                daily.Property(x => x.Open).HasColumnType("TEXT");
                daily.Property(x => x.High).HasColumnType("TEXT");
                daily.Property(x => x.Low).HasColumnType("TEXT");
                daily.Property(x => x.Close).HasColumnType("TEXT");
                daily.Property(x => x.Volume).HasConversion<string>().HasColumnType("TEXT");
                daily.Property(x => x.OI).HasConversion<string>().HasColumnType("TEXT");
                intraday.Property(x => x.Open).HasColumnType("TEXT");
                intraday.Property(x => x.High).HasColumnType("TEXT");
                intraday.Property(x => x.Low).HasColumnType("TEXT");
                intraday.Property(x => x.Close).HasColumnType("TEXT");
                intraday.Property(x => x.Volume).HasConversion<string>().HasColumnType("TEXT");
                intraday.Property(x => x.OI).HasConversion<string>().HasColumnType("TEXT");
            }

            ConfigureAnnouncementTables(modelBuilder, sqlite);
            ConfigureAiModels(modelBuilder, sqlite);
            ConfigureAiModelEffortLevels(modelBuilder, sqlite);
        }

        private static void ConfigureAiModelEffortLevels(ModelBuilder modelBuilder, bool sqlite)
        {
            var levels = modelBuilder.Entity<AiModelEffortLevel>();
            levels.ToTable("ai_model_effort_levels");
            levels.HasKey(x => x.Id);
            levels.Property(x => x.Id).HasColumnName("id").ValueGeneratedOnAdd();
            if (!sqlite) levels.Property(x => x.Id).UseIdentityColumn();
            levels.Property(x => x.AiModelId).HasColumnName("ai_model_id").IsRequired();
            levels.Property(x => x.EffortCode).HasColumnName("effort_code").HasMaxLength(64)
                .UseCollation(sqlite ? "BINARY" : "Latin1_General_100_BIN2").IsRequired();
            levels.Property(x => x.DisplayName).HasColumnName("display_name").HasMaxLength(128).IsRequired();
            levels.Property(x => x.SortOrder).HasColumnName("sort_order").IsRequired();
            levels.Property(x => x.IsDefault).HasColumnName("is_default").HasDefaultValue(false);
            levels.Property(x => x.IsCurrent).HasColumnName("is_current").HasDefaultValue(true);
            levels.HasOne(x => x.AiModel).WithMany(x => x.EffortLevels).HasForeignKey(x => x.AiModelId)
                .OnDelete(DeleteBehavior.ClientNoAction);
            levels.HasIndex(x => new { x.AiModelId, x.EffortCode }).IsUnique()
                .HasDatabaseName("ai_model_effort_levels_model_code_idx");
            levels.HasIndex(x => x.AiModelId).IsUnique().HasFilter("[is_default] = 1 AND [is_current] = 1")
                .HasDatabaseName("ai_model_effort_levels_current_default_idx");
        }

        private static void ConfigureAiModels(ModelBuilder modelBuilder, bool sqlite)
        {
            string binaryCollation = sqlite ? "BINARY" : "Latin1_General_100_BIN2";
            var models = modelBuilder.Entity<AiModel>();
            models.ToTable("ai_models", table =>
            {
                table.HasCheckConstraint("CK_ai_models_metadata_json", sqlite
                    ? "json_valid([raw_metadata_json]) = 1"
                    : "ISJSON([raw_metadata_json], VALUE) = 1");
                table.HasCheckConstraint("CK_ai_models_billing_route", sqlite
                    ? "[billing_route] IN ('chatgpt_allowance', 'api')"
                    : "[billing_route] IN ('chatgpt_allowance', 'api') AND DATALENGTH([billing_route]) = DATALENGTH(RTRIM([billing_route]))");
            });
            models.HasKey(x => x.Id);
            models.Property(x => x.Id).HasColumnName("id").ValueGeneratedOnAdd();
            if (!sqlite) models.Property(x => x.Id).UseIdentityColumn();
            models.Property(x => x.Provider).HasColumnName("provider").HasMaxLength(32).UseCollation(binaryCollation).IsRequired();
            models.Property(x => x.ModelName).HasColumnName("model_name").HasMaxLength(256).IsRequired();
            models.Property(x => x.ModelVersion).HasColumnName("model_version").HasMaxLength(256).IsRequired(false);
            models.Property(x => x.ModelId).HasColumnName("model_id").HasMaxLength(256).UseCollation(binaryCollation).IsRequired();
            models.Property(x => x.DisplayName).HasColumnName("display_name").HasMaxLength(256).IsRequired();
            models.Property(x => x.CredentialProfileId).HasColumnName("credential_profile_id").IsRequired();
            models.Property(x => x.BillingRoute).HasColumnName("billing_route").HasMaxLength(32).IsUnicode(false)
                .HasColumnType(sqlite ? "TEXT" : "varchar(32)").UseCollation(binaryCollation).IsRequired();
            models.Property(x => x.RawMetadataJson).HasColumnName("raw_metadata_json")
                .HasColumnType(sqlite ? "TEXT" : "nvarchar(max)").IsRequired();
            models.Property(x => x.IsCurrent).HasColumnName("is_current").HasDefaultValue(true);
            models.Property(x => x.LastSeenAtUtc).HasColumnName("last_seen_at_utc")
                .HasColumnType(sqlite ? "TEXT" : "datetimeoffset(7)")
                .HasDefaultValueSql(sqlite ? "CURRENT_TIMESTAMP" : "TODATETIMEOFFSET(SYSUTCDATETIME(), '+00:00')");
            models.HasIndex(x => new { x.CredentialProfileId, x.BillingRoute, x.Provider, x.ModelId })
                .IsUnique().HasDatabaseName("ai_models_scope_route_provider_model_idx");
        }

        private static void ConfigureAnnouncementTables(ModelBuilder modelBuilder, bool sqlite)
        {
            string textType = sqlite ? "TEXT" : "nvarchar(max)";
            string timestampType = sqlite ? "TEXT" : "datetimeoffset(7)";
            string utcDefault = sqlite ? "CURRENT_TIMESTAMP" : "TODATETIMEOFFSET(SYSUTCDATETIME(), '+00:00')";
            string enumCollation = sqlite ? "BINARY" : "Latin1_General_100_BIN2";

            string JsonCheck(string column) => sqlite
                ? $"[{column}] IS NULL OR json_valid([{column}]) = 1"
                : $"[{column}] IS NULL OR ISJSON([{column}], VALUE) = 1";
            string EnumCheck(string column, string values, bool nullable)
            {
                string predicate = $"[{column}] IN ({values})";
                if (!sqlite)
                    predicate += $" AND DATALENGTH([{column}]) = DATALENGTH(RTRIM([{column}]))";
                return nullable ? $"[{column}] IS NULL OR ({predicate})" : predicate;
            }

            var providers = modelBuilder.Entity<AnnouncementProvider>();
            providers.ToTable("announcement_providers");
            providers.HasKey(x => x.ProviderCode);
            providers.Property(x => x.ProviderCode).HasColumnName("provider_code").HasMaxLength(32).IsRequired();
            providers.HasData(
                new AnnouncementProvider { ProviderCode = "DIRECT" },
                new AnnouncementProvider { ProviderCode = "TRUEDATA" },
                new AnnouncementProvider { ProviderCode = "DRISHTI/MANASIJA" });

            var symbols = modelBuilder.Entity<CompanySymbol>();
            symbols.ToTable("company_symbols");
            symbols.HasKey(x => x.Id);
            symbols.Property(x => x.Id).HasColumnName("id").ValueGeneratedOnAdd();
            symbols.Property(x => x.Symbol).HasColumnName("symbol").HasColumnType(textType).IsRequired();

            var announcements = modelBuilder.Entity<Announcement>();
            announcements.ToTable("announcements", table =>
            {
                table.HasCheckConstraint("CK_announcements_raw_payload_json", JsonCheck("raw_payload"));
                if (!sqlite)
                {
                    table.HasTrigger("TR_announcements_updated_at");
                    table.UseSqlOutputClause(false);
                }
            });
            announcements.HasKey(x => x.AnnouncementId);
            announcements.Property(x => x.AnnouncementId).HasColumnName("announcement_id").ValueGeneratedOnAdd();
            announcements.Property(x => x.CompanyName).HasColumnName("company_name").HasColumnType(textType).IsRequired();
            announcements.Property(x => x.StockSymbolId).HasColumnName("stock_symbol_id").IsRequired(false);
            announcements.Property(x => x.Publisher).HasColumnName("publisher").HasColumnType(textType).IsRequired(false);
            announcements.Property(x => x.ProviderCode).HasColumnName("provider_code").HasMaxLength(32).IsRequired();
            announcements.Property(x => x.ErrorMessage).HasColumnName("error_message").HasColumnType(textType).IsRequired(false);
            announcements.Property(x => x.Headline).HasColumnName("headline").HasColumnType(textType).IsRequired(false);
            announcements.Property(x => x.AnnouncementCategory).HasColumnName("announcement_category").HasColumnType(textType).IsRequired(false);
            announcements.Property(x => x.AnnouncementBodyText).HasColumnName("announcement_body_text").HasColumnType(textType).IsRequired(false);
            announcements.Property(x => x.RawPayload).HasColumnName("raw_payload").HasColumnType(textType).IsRequired(false);
            announcements.Property(x => x.PublishedAt).HasColumnName("published_at").HasColumnType(timestampType).IsRequired(false);
            announcements.Property(x => x.CreatedAt).HasColumnName("created_at").HasColumnType(timestampType).HasDefaultValueSql(utcDefault);
            announcements.Property(x => x.UpdatedAt).HasColumnName("updated_at").HasColumnType(timestampType)
                .HasDefaultValueSql(utcDefault).ValueGeneratedOnAddOrUpdate();
            announcements.Property(x => x.AnnouncementLink).HasColumnName("announcement_link").HasColumnType(textType).IsRequired(false);
            announcements.HasOne(x => x.StockSymbol).WithMany(x => x.Announcements).HasForeignKey(x => x.StockSymbolId)
                .OnDelete(DeleteBehavior.ClientNoAction);
            announcements.HasOne(x => x.Provider).WithMany(x => x.Announcements).HasForeignKey(x => x.ProviderCode)
                .OnDelete(DeleteBehavior.ClientNoAction);
            announcements.HasIndex(x => x.PublishedAt).HasDatabaseName("announcements_published_at_idx");
            announcements.HasIndex(x => new { x.StockSymbolId, x.PublishedAt }).HasDatabaseName("announcements_symbol_date_idx");

            var summaries = modelBuilder.Entity<AnnouncementAiSummary>();
            summaries.ToTable("announcement_ai_summaries", table =>
            {
                table.HasCheckConstraint("CK_announcement_ai_summaries_analysis_json", JsonCheck("analysis_json"));
                table.HasCheckConstraint("CK_announcement_ai_summaries_impact_level", EnumCheck("impact_level",
                    "'limited', 'material', 'major', 'unknown'", nullable: true));
                table.HasCheckConstraint("CK_announcement_ai_summaries_status", EnumCheck("status",
                    "'pending', 'running', 'succeeded', 'unavailable', 'failed'", nullable: false));
            });
            summaries.HasKey(x => x.AnalysisId);
            summaries.Property(x => x.AnalysisId).HasColumnName("analysis_id").ValueGeneratedOnAdd();
            summaries.Property(x => x.AnnouncementId).HasColumnName("announcement_id");
            summaries.Property(x => x.AiSummary).HasColumnName("ai_summary").HasColumnType(textType).IsRequired(false);
            summaries.Property(x => x.ImpactDirection).HasColumnName("impact_direction").HasColumnType(textType)
                .UseCollation(enumCollation).IsRequired(false);
            summaries.Property(x => x.ImpactLevel).HasColumnName("impact_level").HasMaxLength(16)
                .UseCollation(enumCollation).IsRequired(false);
            summaries.Property(x => x.AnalysisJson).HasColumnName("analysis_json").HasColumnType(textType).IsRequired(false);
            summaries.Property(x => x.CreatedAt).HasColumnName("created_at").HasColumnType(timestampType).HasDefaultValueSql(utcDefault);
            summaries.Property(x => x.CompletedAt).HasColumnName("completed_at").HasColumnType(timestampType).IsRequired(false);
            summaries.Property(x => x.ErrorMessage).HasColumnName("error_message").HasColumnType(textType).IsRequired(false);
            summaries.Property(x => x.Status).HasColumnName("status").HasMaxLength(16).UseCollation(enumCollation)
                .IsRequired().HasDefaultValue("pending");
            summaries.HasOne(x => x.Announcement).WithMany(x => x.AiSummaries).HasForeignKey(x => x.AnnouncementId)
                .OnDelete(DeleteBehavior.ClientNoAction);
            summaries.HasIndex(x => new { x.AnnouncementId, x.CreatedAt })
                .HasDatabaseName("announcement_ai_summaries_announcement_idx");

            if (!sqlite)
            {
                symbols.Property(x => x.Id).UseIdentityColumn();
                announcements.Property(x => x.AnnouncementId).UseIdentityColumn();
                summaries.Property(x => x.AnalysisId).UseIdentityColumn();
            }
        }
    }
}
