using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace KiteConnectSample.Migrations
{
    /// <inheritdoc />
    public partial class kiteinstruments : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "KiteInstruments",
                columns: table => new
                {
                    Id = table.Column<int>(type: "int", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    InstrumentToken = table.Column<long>(type: "bigint", nullable: false),
                    ExchangeToken = table.Column<int>(type: "int", nullable: false),
                    TradingSymbol = table.Column<string>(type: "nvarchar(max)", nullable: true),
                    Name = table.Column<string>(type: "nvarchar(max)", nullable: true),
                    LastPrice = table.Column<decimal>(type: "decimal(18,2)", nullable: false),
                    Expiry = table.Column<DateTime>(type: "datetime2", nullable: false),
                    Strike = table.Column<decimal>(type: "decimal(18,2)", nullable: false),
                    TickSize = table.Column<decimal>(type: "decimal(18,2)", nullable: false),
                    LotSize = table.Column<int>(type: "int", nullable: false),
                    InstrumentType = table.Column<string>(type: "nvarchar(max)", nullable: true),
                    Segment = table.Column<string>(type: "nvarchar(max)", nullable: true),
                    Exchange = table.Column<string>(type: "nvarchar(max)", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_KiteInstruments", x => x.Id);
                });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "KiteInstruments");
        }
    }
}
