using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace KiteConnectSample.Migrations
{
    /// <inheritdoc />
    public partial class AddAiModels : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "ai_models",
                columns: table => new
                {
                    id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    provider = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false, collation: "Latin1_General_100_BIN2"),
                    model_name = table.Column<string>(type: "nvarchar(256)", maxLength: 256, nullable: false),
                    model_version = table.Column<string>(type: "nvarchar(256)", maxLength: 256, nullable: true),
                    model_id = table.Column<string>(type: "nvarchar(256)", maxLength: 256, nullable: false, collation: "Latin1_General_100_BIN2"),
                    display_name = table.Column<string>(type: "nvarchar(256)", maxLength: 256, nullable: false),
                    credential_profile_id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    billing_route = table.Column<string>(type: "varchar(32)", unicode: false, maxLength: 32, nullable: false, collation: "Latin1_General_100_BIN2"),
                    raw_metadata_json = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    is_current = table.Column<bool>(type: "bit", nullable: false, defaultValue: true),
                    last_seen_at_utc = table.Column<DateTimeOffset>(type: "datetimeoffset(7)", nullable: false, defaultValueSql: "TODATETIMEOFFSET(SYSUTCDATETIME(), '+00:00')")
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ai_models", x => x.id);
                    table.CheckConstraint("CK_ai_models_billing_route", "[billing_route] IN ('chatgpt_allowance', 'api') AND DATALENGTH([billing_route]) = DATALENGTH(RTRIM([billing_route]))");
                    table.CheckConstraint("CK_ai_models_metadata_json", "ISJSON([raw_metadata_json], VALUE) = 1");
                });

            migrationBuilder.CreateIndex(
                name: "ai_models_scope_route_provider_model_idx",
                table: "ai_models",
                columns: new[] { "credential_profile_id", "billing_route", "provider", "model_id" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ai_models");
        }
    }
}
