using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace KiteConnectSample.Migrations
{
    /// <inheritdoc />
    public partial class AnnouncementSchema : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(@"
IF DB_NAME() <> N'MarketData' OR CONVERT(nvarchar(128), SERVERPROPERTY('ServerName')) <> N'RINAI\SQLEXPRESS'
    THROW 51020, 'Announcement schema migrations only target MarketData on RINAI\SQLEXPRESS.', 1;
");
            migrationBuilder.CreateTable(
                name: "announcement_providers",
                columns: table => new
                {
                    provider_code = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_announcement_providers", x => x.provider_code);
                });

            migrationBuilder.CreateTable(
                name: "company_symbols",
                columns: table => new
                {
                    id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    symbol = table.Column<string>(type: "nvarchar(max)", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_company_symbols", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "announcements",
                columns: table => new
                {
                    announcement_id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    company_name = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    stock_symbol_id = table.Column<long>(type: "bigint", nullable: true),
                    publisher = table.Column<string>(type: "nvarchar(max)", nullable: true),
                    provider_code = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
                    error_message = table.Column<string>(type: "nvarchar(max)", nullable: true),
                    headline = table.Column<string>(type: "nvarchar(max)", nullable: true),
                    announcement_category = table.Column<string>(type: "nvarchar(max)", nullable: true),
                    announcement_body_text = table.Column<string>(type: "nvarchar(max)", nullable: true),
                    raw_payload = table.Column<string>(type: "nvarchar(max)", nullable: true),
                    published_at = table.Column<DateTimeOffset>(type: "datetimeoffset(7)", nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "datetimeoffset(7)", nullable: false, defaultValueSql: "TODATETIMEOFFSET(SYSUTCDATETIME(), '+00:00')"),
                    updated_at = table.Column<DateTimeOffset>(type: "datetimeoffset(7)", nullable: false, defaultValueSql: "TODATETIMEOFFSET(SYSUTCDATETIME(), '+00:00')"),
                    announcement_link = table.Column<string>(type: "nvarchar(max)", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_announcements", x => x.announcement_id);
                    table.CheckConstraint("CK_announcements_raw_payload_json", "[raw_payload] IS NULL OR ISJSON([raw_payload], VALUE) = 1");
                    table.ForeignKey(
                        name: "FK_announcements_announcement_providers_provider_code",
                        column: x => x.provider_code,
                        principalTable: "announcement_providers",
                        principalColumn: "provider_code");
                    table.ForeignKey(
                        name: "FK_announcements_company_symbols_stock_symbol_id",
                        column: x => x.stock_symbol_id,
                        principalTable: "company_symbols",
                        principalColumn: "id");
                });

            migrationBuilder.CreateTable(
                name: "announcement_ai_summaries",
                columns: table => new
                {
                    analysis_id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    announcement_id = table.Column<long>(type: "bigint", nullable: false),
                    ai_summary = table.Column<string>(type: "nvarchar(max)", nullable: true),
                    impact_direction = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: true, collation: "Latin1_General_100_BIN2"),
                    impact_level = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: true, collation: "Latin1_General_100_BIN2"),
                    analysis_json = table.Column<string>(type: "nvarchar(max)", nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "datetimeoffset(7)", nullable: false, defaultValueSql: "TODATETIMEOFFSET(SYSUTCDATETIME(), '+00:00')"),
                    completed_at = table.Column<DateTimeOffset>(type: "datetimeoffset(7)", nullable: true),
                    error_message = table.Column<string>(type: "nvarchar(max)", nullable: true),
                    status = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: false, defaultValue: "pending", collation: "Latin1_General_100_BIN2")
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_announcement_ai_summaries", x => x.analysis_id);
                    table.CheckConstraint("CK_announcement_ai_summaries_analysis_json", "[analysis_json] IS NULL OR ISJSON([analysis_json], VALUE) = 1");
                    table.CheckConstraint("CK_announcement_ai_summaries_impact_direction", "[impact_direction] IS NULL OR ([impact_direction] IN ('positive', 'negative', 'mixed', 'neutral', 'unknown') AND DATALENGTH([impact_direction]) = DATALENGTH(RTRIM([impact_direction])))");
                    table.CheckConstraint("CK_announcement_ai_summaries_impact_level", "[impact_level] IS NULL OR ([impact_level] IN ('limited', 'material', 'major', 'unknown') AND DATALENGTH([impact_level]) = DATALENGTH(RTRIM([impact_level])))");
                    table.CheckConstraint("CK_announcement_ai_summaries_status", "[status] IN ('pending', 'running', 'succeeded', 'unavailable', 'failed') AND DATALENGTH([status]) = DATALENGTH(RTRIM([status]))");
                    table.ForeignKey(
                        name: "FK_announcement_ai_summaries_announcements_announcement_id",
                        column: x => x.announcement_id,
                        principalTable: "announcements",
                        principalColumn: "announcement_id");
                });

            migrationBuilder.InsertData(
                table: "announcement_providers",
                column: "provider_code",
                values: new object[]
                {
                    "DIRECT",
                    "DRISHTI/MANASIJA",
                    "TRUEDATA"
                });

            migrationBuilder.CreateIndex(
                name: "announcement_ai_summaries_announcement_idx",
                table: "announcement_ai_summaries",
                columns: new[] { "announcement_id", "created_at" });

            migrationBuilder.CreateIndex(
                name: "announcements_published_at_idx",
                table: "announcements",
                column: "published_at");

            migrationBuilder.CreateIndex(
                name: "announcements_symbol_date_idx",
                table: "announcements",
                columns: new[] { "stock_symbol_id", "published_at" });

            migrationBuilder.CreateIndex(
                name: "IX_announcements_provider_code",
                table: "announcements",
                column: "provider_code");

            // EXEC keeps CREATE TRIGGER in its own batch, including when EF wraps
            // this migration inside an idempotent IF NOT EXISTS block.
            migrationBuilder.Sql(@"
EXEC(N'CREATE OR ALTER TRIGGER [dbo].[TR_announcements_updated_at]
ON [dbo].[announcements]
AFTER UPDATE
AS
BEGIN
    IF ROWCOUNT_BIG() = 0 RETURN;
    SET NOCOUNT ON;
    IF TRIGGER_NESTLEVEL(OBJECT_ID(N''dbo.TR_announcements_updated_at''), ''AFTER'', ''DML'') > 1 RETURN;
    DECLARE @utc_now datetimeoffset(7) = TODATETIMEOFFSET(SYSUTCDATETIME(), ''+00:00'');
    UPDATE target
       SET [updated_at] = @utc_now
      FROM [dbo].[announcements] AS target
      INNER JOIN inserted AS changed ON changed.[announcement_id] = target.[announcement_id];
END;');
");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(@"
IF DB_NAME() <> N'MarketData' OR CONVERT(nvarchar(128), SERVERPROPERTY('ServerName')) <> N'RINAI\SQLEXPRESS'
    THROW 51020, 'Announcement schema migrations only target MarketData on RINAI\SQLEXPRESS.', 1;
DROP TRIGGER IF EXISTS [dbo].[TR_announcements_updated_at];
");
            migrationBuilder.DropTable(
                name: "announcement_ai_summaries");

            migrationBuilder.DropTable(
                name: "announcements");

            migrationBuilder.DropTable(
                name: "announcement_providers");

            migrationBuilder.DropTable(
                name: "company_symbols");
        }
    }
}
