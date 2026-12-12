using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace KiteConnectSample.Migrations
{
    /// <inheritdoc />
    public partial class AddAiModelEffortLevels : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "ai_model_effort_levels",
                columns: table => new
                {
                    id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    ai_model_id = table.Column<long>(type: "bigint", nullable: false),
                    effort_code = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false, collation: "Latin1_General_100_BIN2"),
                    display_name = table.Column<string>(type: "nvarchar(128)", maxLength: 128, nullable: false),
                    sort_order = table.Column<int>(type: "int", nullable: false),
                    is_default = table.Column<bool>(type: "bit", nullable: false, defaultValue: false),
                    is_current = table.Column<bool>(type: "bit", nullable: false, defaultValue: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ai_model_effort_levels", x => x.id);
                    table.ForeignKey(
                        name: "FK_ai_model_effort_levels_ai_models_ai_model_id",
                        column: x => x.ai_model_id,
                        principalTable: "ai_models",
                        principalColumn: "id");
                });

            migrationBuilder.CreateIndex(
                name: "ai_model_effort_levels_current_default_idx",
                table: "ai_model_effort_levels",
                column: "ai_model_id",
                unique: true,
                filter: "[is_default] = 1 AND [is_current] = 1");

            migrationBuilder.CreateIndex(
                name: "ai_model_effort_levels_model_code_idx",
                table: "ai_model_effort_levels",
                columns: new[] { "ai_model_id", "effort_code" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ai_model_effort_levels");
        }
    }
}
