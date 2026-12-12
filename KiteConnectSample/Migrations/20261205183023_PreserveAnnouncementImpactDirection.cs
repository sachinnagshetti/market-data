using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace KiteConnectSample.Migrations
{
    public partial class PreserveAnnouncementImpactDirection : Migration
    {
        // Hold the validated range until the surrounding migration transaction
        // finishes. Never narrow or normalize a provider label during rollback.
        public const string LegacyDirectionGuardSql = """
IF EXISTS (
    SELECT 1
    FROM [dbo].[announcement_ai_summaries] WITH (UPDLOCK, HOLDLOCK)
    WHERE [impact_direction] IS NOT NULL AND NOT (
        ([impact_direction] COLLATE Latin1_General_100_BIN2 = N'positive' AND DATALENGTH([impact_direction]) = DATALENGTH(N'positive')) OR
        ([impact_direction] COLLATE Latin1_General_100_BIN2 = N'negative' AND DATALENGTH([impact_direction]) = DATALENGTH(N'negative')) OR
        ([impact_direction] COLLATE Latin1_General_100_BIN2 = N'mixed' AND DATALENGTH([impact_direction]) = DATALENGTH(N'mixed')) OR
        ([impact_direction] COLLATE Latin1_General_100_BIN2 = N'neutral' AND DATALENGTH([impact_direction]) = DATALENGTH(N'neutral')) OR
        ([impact_direction] COLLATE Latin1_General_100_BIN2 = N'unknown' AND DATALENGTH([impact_direction]) = DATALENGTH(N'unknown'))
    )
)
    THROW 51043, 'Rollback blocked: raw impact_direction labels cannot be represented by the former lowercase nvarchar(16) contract. Review and preserve them before any downgrade.', 1;
""";

        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_announcement_ai_summaries_impact_direction",
                table: "announcement_ai_summaries");

            migrationBuilder.AlterColumn<string>(
                name: "impact_direction",
                table: "announcement_ai_summaries",
                type: "nvarchar(max)",
                nullable: true,
                collation: "Latin1_General_100_BIN2",
                oldClrType: typeof(string),
                oldType: "nvarchar(16)",
                oldMaxLength: 16,
                oldNullable: true,
                oldCollation: "Latin1_General_100_BIN2");
        }

        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(LegacyDirectionGuardSql);

            migrationBuilder.AlterColumn<string>(
                name: "impact_direction",
                table: "announcement_ai_summaries",
                type: "nvarchar(16)",
                maxLength: 16,
                nullable: true,
                collation: "Latin1_General_100_BIN2",
                oldClrType: typeof(string),
                oldType: "nvarchar(max)",
                oldNullable: true,
                oldCollation: "Latin1_General_100_BIN2");

            migrationBuilder.AddCheckConstraint(
                name: "CK_announcement_ai_summaries_impact_direction",
                table: "announcement_ai_summaries",
                sql: "[impact_direction] IS NULL OR ([impact_direction] IN ('positive', 'negative', 'mixed', 'neutral', 'unknown') AND DATALENGTH([impact_direction]) = DATALENGTH(RTRIM([impact_direction])))");
        }
    }
}
