using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace KiteConnectSample.Migrations
{
    /// <inheritdoc />
    public partial class addperdaycolumn : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "isDayInterval",
                table: "StocksHistoricalData",
                type: "bit",
                nullable: false,
                defaultValue: false);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "isDayInterval",
                table: "StocksHistoricalData");
        }
    }
}
