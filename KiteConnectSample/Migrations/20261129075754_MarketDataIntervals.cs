using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace KiteConnectSample.Migrations
{
    /// <inheritdoc />
    public partial class MarketDataIntervals : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(@"
IF DB_NAME() <> N'MarketData'
    THROW 51010, 'This migration only targets the fresh MarketData database.', 1;
IF EXISTS (SELECT 1 FROM [StocksHistoricalData]) OR EXISTS (SELECT 1 FROM [KiteInstruments])
    THROW 51011, 'Legacy rows exist. Import requires an explicit audited migration; no rows were changed.', 1;
");
            migrationBuilder.DropColumn(
                name: "InstrumentationKey",
                table: "StocksHistoricalData");

            migrationBuilder.DropColumn(
                name: "StockName",
                table: "StocksHistoricalData");

            migrationBuilder.DropColumn(
                name: "isDayInterval",
                table: "StocksHistoricalData");

            migrationBuilder.AlterColumn<DateTime>(
                name: "createdDateTime",
                table: "StocksHistoricalData",
                type: "datetime2",
                nullable: false,
                defaultValueSql: "SYSUTCDATETIME()",
                oldClrType: typeof(DateTime),
                oldType: "datetime2");

            migrationBuilder.AlterColumn<DateTime>(
                name: "TimeStamp",
                table: "StocksHistoricalData",
                type: "date",
                nullable: false,
                oldClrType: typeof(DateTime),
                oldType: "datetime2");

            migrationBuilder.AlterColumn<decimal>(
                name: "Open",
                table: "StocksHistoricalData",
                type: "decimal(19,6)",
                precision: 19,
                scale: 6,
                nullable: false,
                oldClrType: typeof(decimal),
                oldType: "decimal(18,2)");

            migrationBuilder.AlterColumn<decimal>(
                name: "OI",
                table: "StocksHistoricalData",
                type: "decimal(20,0)",
                nullable: true,
                oldClrType: typeof(decimal),
                oldType: "decimal(20,0)");

            migrationBuilder.AlterColumn<decimal>(
                name: "Low",
                table: "StocksHistoricalData",
                type: "decimal(19,6)",
                precision: 19,
                scale: 6,
                nullable: false,
                oldClrType: typeof(decimal),
                oldType: "decimal(18,2)");

            migrationBuilder.AlterColumn<decimal>(
                name: "High",
                table: "StocksHistoricalData",
                type: "decimal(19,6)",
                precision: 19,
                scale: 6,
                nullable: false,
                oldClrType: typeof(decimal),
                oldType: "decimal(18,2)");

            migrationBuilder.AlterColumn<decimal>(
                name: "Close",
                table: "StocksHistoricalData",
                type: "decimal(19,6)",
                precision: 19,
                scale: 6,
                nullable: false,
                oldClrType: typeof(decimal),
                oldType: "decimal(18,2)");

            migrationBuilder.AddColumn<int>(
                name: "InstrumentId",
                table: "StocksHistoricalData",
                type: "int",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<string>(
                name: "Interval",
                table: "StocksHistoricalData",
                type: "varchar(16)",
                unicode: false,
                maxLength: 16,
                nullable: false,
                defaultValue: "day");

            migrationBuilder.AlterColumn<string>(
                name: "TradingSymbol",
                table: "KiteInstruments",
                type: "nvarchar(128)",
                maxLength: 128,
                nullable: false,
                defaultValue: "",
                oldClrType: typeof(string),
                oldType: "nvarchar(max)",
                oldNullable: true);

            migrationBuilder.AlterColumn<decimal>(
                name: "TickSize",
                table: "KiteInstruments",
                type: "decimal(19,6)",
                precision: 19,
                scale: 6,
                nullable: false,
                oldClrType: typeof(decimal),
                oldType: "decimal(18,2)");

            migrationBuilder.AlterColumn<decimal>(
                name: "Strike",
                table: "KiteInstruments",
                type: "decimal(19,6)",
                precision: 19,
                scale: 6,
                nullable: false,
                oldClrType: typeof(decimal),
                oldType: "decimal(18,2)");

            migrationBuilder.AlterColumn<string>(
                name: "Segment",
                table: "KiteInstruments",
                type: "nvarchar(32)",
                maxLength: 32,
                nullable: false,
                defaultValue: "",
                oldClrType: typeof(string),
                oldType: "nvarchar(max)",
                oldNullable: true);

            migrationBuilder.AlterColumn<string>(
                name: "Name",
                table: "KiteInstruments",
                type: "nvarchar(256)",
                maxLength: 256,
                nullable: false,
                defaultValue: "",
                oldClrType: typeof(string),
                oldType: "nvarchar(max)",
                oldNullable: true);

            migrationBuilder.AlterColumn<decimal>(
                name: "LastPrice",
                table: "KiteInstruments",
                type: "decimal(19,6)",
                precision: 19,
                scale: 6,
                nullable: false,
                oldClrType: typeof(decimal),
                oldType: "decimal(18,2)");

            migrationBuilder.AlterColumn<string>(
                name: "InstrumentType",
                table: "KiteInstruments",
                type: "nvarchar(32)",
                maxLength: 32,
                nullable: false,
                defaultValue: "",
                oldClrType: typeof(string),
                oldType: "nvarchar(max)",
                oldNullable: true);

            migrationBuilder.AlterColumn<DateTime>(
                name: "Expiry",
                table: "KiteInstruments",
                type: "date",
                nullable: true,
                oldClrType: typeof(DateTime),
                oldType: "datetime2");

            migrationBuilder.AlterColumn<string>(
                name: "Exchange",
                table: "KiteInstruments",
                type: "nvarchar(16)",
                maxLength: 16,
                nullable: false,
                defaultValue: "",
                oldClrType: typeof(string),
                oldType: "nvarchar(max)",
                oldNullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "IsActive",
                table: "KiteInstruments",
                type: "bit",
                nullable: false,
                defaultValue: true);

            migrationBuilder.CreateTable(
                name: "StocksIntradayData",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    InstrumentId = table.Column<int>(type: "int", nullable: false),
                    Interval = table.Column<string>(type: "varchar(16)", unicode: false, maxLength: 16, nullable: false),
                    TimeStamp = table.Column<DateTimeOffset>(type: "datetimeoffset(0)", nullable: false),
                    Open = table.Column<decimal>(type: "decimal(19,6)", precision: 19, scale: 6, nullable: false),
                    High = table.Column<decimal>(type: "decimal(19,6)", precision: 19, scale: 6, nullable: false),
                    Low = table.Column<decimal>(type: "decimal(19,6)", precision: 19, scale: 6, nullable: false),
                    Close = table.Column<decimal>(type: "decimal(19,6)", precision: 19, scale: 6, nullable: false),
                    Volume = table.Column<decimal>(type: "decimal(20,0)", nullable: false),
                    OI = table.Column<decimal>(type: "decimal(20,0)", nullable: true),
                    createdDateTime = table.Column<DateTime>(type: "datetime2", nullable: false, defaultValueSql: "SYSUTCDATETIME()")
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_StocksIntradayData", x => x.Id);
                    table.CheckConstraint("CK_StocksIntradayData_Interval", "[Interval] IN ('1second', 'minute', '3minute', '5minute', '10minute', '15minute', '30minute', '60minute')");
                    table.ForeignKey(
                        name: "FK_StocksIntradayData_KiteInstruments_InstrumentId",
                        column: x => x.InstrumentId,
                        principalTable: "KiteInstruments",
                        principalColumn: "Id");
                });

            migrationBuilder.CreateIndex(
                name: "IX_StocksHistoricalData_InstrumentId_TimeStamp",
                table: "StocksHistoricalData",
                columns: new[] { "InstrumentId", "TimeStamp" },
                unique: true)
                .Annotation("SqlServer:Include", new[] { "Open", "High", "Low", "Close", "Volume", "OI" });

            migrationBuilder.CreateIndex(
                name: "IX_StocksHistoricalData_TimeStamp_InstrumentId",
                table: "StocksHistoricalData",
                columns: new[] { "TimeStamp", "InstrumentId" })
                .Annotation("SqlServer:Include", new[] { "Open", "High", "Low", "Close" });

            migrationBuilder.AddCheckConstraint(
                name: "CK_StocksHistoricalData_Interval",
                table: "StocksHistoricalData",
                sql: "[Interval] = 'day'");

            migrationBuilder.CreateIndex(
                name: "IX_KiteInstruments_Exchange_TradingSymbol",
                table: "KiteInstruments",
                columns: new[] { "Exchange", "TradingSymbol" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_KiteInstruments_InstrumentToken",
                table: "KiteInstruments",
                column: "InstrumentToken",
                unique: true,
                filter: "[IsActive] = 1");

            migrationBuilder.CreateIndex(
                name: "IX_StocksIntradayData_InstrumentId_Interval_TimeStamp",
                table: "StocksIntradayData",
                columns: new[] { "InstrumentId", "Interval", "TimeStamp" },
                unique: true)
                .Annotation("SqlServer:Include", new[] { "Open", "High", "Low", "Close", "Volume", "OI" });

            migrationBuilder.AddForeignKey(
                name: "FK_StocksHistoricalData_KiteInstruments_InstrumentId",
                table: "StocksHistoricalData",
                column: "InstrumentId",
                principalTable: "KiteInstruments",
                principalColumn: "Id");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(@"
IF EXISTS (SELECT 1 FROM [StocksHistoricalData]) OR EXISTS (SELECT 1 FROM [StocksIntradayData])
    OR EXISTS (SELECT 1 FROM [KiteInstruments])
    THROW 51012, 'Refusing to roll back populated MarketData tables.', 1;
");
            migrationBuilder.DropForeignKey(
                name: "FK_StocksHistoricalData_KiteInstruments_InstrumentId",
                table: "StocksHistoricalData");

            migrationBuilder.DropTable(
                name: "StocksIntradayData");

            migrationBuilder.DropIndex(
                name: "IX_StocksHistoricalData_InstrumentId_TimeStamp",
                table: "StocksHistoricalData");

            migrationBuilder.DropIndex(
                name: "IX_StocksHistoricalData_TimeStamp_InstrumentId",
                table: "StocksHistoricalData");

            migrationBuilder.DropCheckConstraint(
                name: "CK_StocksHistoricalData_Interval",
                table: "StocksHistoricalData");

            migrationBuilder.DropIndex(
                name: "IX_KiteInstruments_Exchange_TradingSymbol",
                table: "KiteInstruments");

            migrationBuilder.DropIndex(
                name: "IX_KiteInstruments_InstrumentToken",
                table: "KiteInstruments");

            migrationBuilder.DropColumn(
                name: "InstrumentId",
                table: "StocksHistoricalData");

            migrationBuilder.DropColumn(
                name: "Interval",
                table: "StocksHistoricalData");

            migrationBuilder.DropColumn(
                name: "IsActive",
                table: "KiteInstruments");

            migrationBuilder.AlterColumn<DateTime>(
                name: "createdDateTime",
                table: "StocksHistoricalData",
                type: "datetime2",
                nullable: false,
                oldClrType: typeof(DateTime),
                oldType: "datetime2",
                oldDefaultValueSql: "SYSUTCDATETIME()");

            migrationBuilder.AlterColumn<DateTime>(
                name: "TimeStamp",
                table: "StocksHistoricalData",
                type: "datetime2",
                nullable: false,
                oldClrType: typeof(DateTime),
                oldType: "date");

            migrationBuilder.AlterColumn<decimal>(
                name: "Open",
                table: "StocksHistoricalData",
                type: "decimal(18,2)",
                nullable: false,
                oldClrType: typeof(decimal),
                oldType: "decimal(19,6)",
                oldPrecision: 19,
                oldScale: 6);

            migrationBuilder.AlterColumn<decimal>(
                name: "OI",
                table: "StocksHistoricalData",
                type: "decimal(20,0)",
                nullable: false,
                defaultValue: 0m,
                oldClrType: typeof(decimal),
                oldType: "decimal(20,0)",
                oldNullable: true);

            migrationBuilder.AlterColumn<decimal>(
                name: "Low",
                table: "StocksHistoricalData",
                type: "decimal(18,2)",
                nullable: false,
                oldClrType: typeof(decimal),
                oldType: "decimal(19,6)",
                oldPrecision: 19,
                oldScale: 6);

            migrationBuilder.AlterColumn<decimal>(
                name: "High",
                table: "StocksHistoricalData",
                type: "decimal(18,2)",
                nullable: false,
                oldClrType: typeof(decimal),
                oldType: "decimal(19,6)",
                oldPrecision: 19,
                oldScale: 6);

            migrationBuilder.AlterColumn<decimal>(
                name: "Close",
                table: "StocksHistoricalData",
                type: "decimal(18,2)",
                nullable: false,
                oldClrType: typeof(decimal),
                oldType: "decimal(19,6)",
                oldPrecision: 19,
                oldScale: 6);

            migrationBuilder.AddColumn<string>(
                name: "InstrumentationKey",
                table: "StocksHistoricalData",
                type: "nvarchar(max)",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "StockName",
                table: "StocksHistoricalData",
                type: "nvarchar(max)",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "isDayInterval",
                table: "StocksHistoricalData",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AlterColumn<string>(
                name: "TradingSymbol",
                table: "KiteInstruments",
                type: "nvarchar(max)",
                nullable: true,
                oldClrType: typeof(string),
                oldType: "nvarchar(128)",
                oldMaxLength: 128);

            migrationBuilder.AlterColumn<decimal>(
                name: "TickSize",
                table: "KiteInstruments",
                type: "decimal(18,2)",
                nullable: false,
                oldClrType: typeof(decimal),
                oldType: "decimal(19,6)",
                oldPrecision: 19,
                oldScale: 6);

            migrationBuilder.AlterColumn<decimal>(
                name: "Strike",
                table: "KiteInstruments",
                type: "decimal(18,2)",
                nullable: false,
                oldClrType: typeof(decimal),
                oldType: "decimal(19,6)",
                oldPrecision: 19,
                oldScale: 6);

            migrationBuilder.AlterColumn<string>(
                name: "Segment",
                table: "KiteInstruments",
                type: "nvarchar(max)",
                nullable: true,
                oldClrType: typeof(string),
                oldType: "nvarchar(32)",
                oldMaxLength: 32);

            migrationBuilder.AlterColumn<string>(
                name: "Name",
                table: "KiteInstruments",
                type: "nvarchar(max)",
                nullable: true,
                oldClrType: typeof(string),
                oldType: "nvarchar(256)",
                oldMaxLength: 256);

            migrationBuilder.AlterColumn<decimal>(
                name: "LastPrice",
                table: "KiteInstruments",
                type: "decimal(18,2)",
                nullable: false,
                oldClrType: typeof(decimal),
                oldType: "decimal(19,6)",
                oldPrecision: 19,
                oldScale: 6);

            migrationBuilder.AlterColumn<string>(
                name: "InstrumentType",
                table: "KiteInstruments",
                type: "nvarchar(max)",
                nullable: true,
                oldClrType: typeof(string),
                oldType: "nvarchar(32)",
                oldMaxLength: 32);

            migrationBuilder.AlterColumn<DateTime>(
                name: "Expiry",
                table: "KiteInstruments",
                type: "datetime2",
                nullable: false,
                defaultValue: new DateTime(1, 1, 1, 0, 0, 0, 0, DateTimeKind.Unspecified),
                oldClrType: typeof(DateTime),
                oldType: "date",
                oldNullable: true);

            migrationBuilder.AlterColumn<string>(
                name: "Exchange",
                table: "KiteInstruments",
                type: "nvarchar(max)",
                nullable: true,
                oldClrType: typeof(string),
                oldType: "nvarchar(16)",
                oldMaxLength: 16);
        }
    }
}
