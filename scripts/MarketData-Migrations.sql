-- Full idempotent EF migration history
-- Offline EF10.0.15 export. Keep every per-batch target guard. Execute with abort-on-error.
USE [MarketData];
GO
IF DB_NAME() <> N'MarketData' OR CONVERT(nvarchar(128), SERVERPROPERTY('ServerName')) <> N'RINAI\SQLEXPRESS'
    THROW 51020, 'Select MarketData on RINAI\SQLEXPRESS before applying migrations.', 1;
IF OBJECT_ID(N'[__EFMigrationsHistory]') IS NULL
BEGIN
    CREATE TABLE [__EFMigrationsHistory] (
        [MigrationId] nvarchar(150) NOT NULL,
        [ProductVersion] nvarchar(32) NOT NULL,
        CONSTRAINT [PK___EFMigrationsHistory] PRIMARY KEY ([MigrationId])
    );
END;
GO

IF DB_NAME() <> N'MarketData' OR CONVERT(nvarchar(128), SERVERPROPERTY('ServerName')) <> N'RINAI\SQLEXPRESS'
    THROW 51020, 'Select MarketData on RINAI\SQLEXPRESS before applying migrations.', 1;
BEGIN TRANSACTION;
IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20250518104307_InitialCreate'
)
BEGIN
    CREATE TABLE [StocksHistoricalData] (
        [Id] int NOT NULL IDENTITY,
        [StockName] nvarchar(max) NULL,
        [InstrumentationKey] nvarchar(max) NULL,
        [TimeStamp] datetime2 NOT NULL,
        [Open] decimal(18,2) NOT NULL,
        [High] decimal(18,2) NOT NULL,
        [Low] decimal(18,2) NOT NULL,
        [Close] decimal(18,2) NOT NULL,
        [Volume] decimal(20,0) NOT NULL,
        [OI] decimal(20,0) NOT NULL,
        CONSTRAINT [PK_StocksHistoricalData] PRIMARY KEY ([Id])
    );
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20250518104307_InitialCreate'
)
BEGIN
    INSERT INTO [__EFMigrationsHistory] ([MigrationId], [ProductVersion])
    VALUES (N'20250518104307_InitialCreate', N'10.0.15');
END;

COMMIT;
GO

IF DB_NAME() <> N'MarketData' OR CONVERT(nvarchar(128), SERVERPROPERTY('ServerName')) <> N'RINAI\SQLEXPRESS'
    THROW 51020, 'Select MarketData on RINAI\SQLEXPRESS before applying migrations.', 1;
BEGIN TRANSACTION;
IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20250518104614_InitialCreate1'
)
BEGIN
    INSERT INTO [__EFMigrationsHistory] ([MigrationId], [ProductVersion])
    VALUES (N'20250518104614_InitialCreate1', N'10.0.15');
END;

COMMIT;
GO

IF DB_NAME() <> N'MarketData' OR CONVERT(nvarchar(128), SERVERPROPERTY('ServerName')) <> N'RINAI\SQLEXPRESS'
    THROW 51020, 'Select MarketData on RINAI\SQLEXPRESS before applying migrations.', 1;
BEGIN TRANSACTION;
IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20250518112427_kiteinstruments'
)
BEGIN
    CREATE TABLE [KiteInstruments] (
        [Id] int NOT NULL IDENTITY,
        [InstrumentToken] bigint NOT NULL,
        [ExchangeToken] int NOT NULL,
        [TradingSymbol] nvarchar(max) NULL,
        [Name] nvarchar(max) NULL,
        [LastPrice] decimal(18,2) NOT NULL,
        [Expiry] datetime2 NOT NULL,
        [Strike] decimal(18,2) NOT NULL,
        [TickSize] decimal(18,2) NOT NULL,
        [LotSize] int NOT NULL,
        [InstrumentType] nvarchar(max) NULL,
        [Segment] nvarchar(max) NULL,
        [Exchange] nvarchar(max) NULL,
        CONSTRAINT [PK_KiteInstruments] PRIMARY KEY ([Id])
    );
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20250518112427_kiteinstruments'
)
BEGIN
    INSERT INTO [__EFMigrationsHistory] ([MigrationId], [ProductVersion])
    VALUES (N'20250518112427_kiteinstruments', N'10.0.15');
END;

COMMIT;
GO

IF DB_NAME() <> N'MarketData' OR CONVERT(nvarchar(128), SERVERPROPERTY('ServerName')) <> N'RINAI\SQLEXPRESS'
    THROW 51020, 'Select MarketData on RINAI\SQLEXPRESS before applying migrations.', 1;
BEGIN TRANSACTION;
IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20250523170900_addperdaycolumn'
)
BEGIN
    ALTER TABLE [StocksHistoricalData] ADD [isDayInterval] bit NOT NULL DEFAULT CAST(0 AS bit);
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20250523170900_addperdaycolumn'
)
BEGIN
    INSERT INTO [__EFMigrationsHistory] ([MigrationId], [ProductVersion])
    VALUES (N'20250523170900_addperdaycolumn', N'10.0.15');
END;

COMMIT;
GO

IF DB_NAME() <> N'MarketData' OR CONVERT(nvarchar(128), SERVERPROPERTY('ServerName')) <> N'RINAI\SQLEXPRESS'
    THROW 51020, 'Select MarketData on RINAI\SQLEXPRESS before applying migrations.', 1;
BEGIN TRANSACTION;
IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20250524125124_addcreateddatetimecolumn'
)
BEGIN
    ALTER TABLE [StocksHistoricalData] ADD [createdDateTime] datetime2 NOT NULL DEFAULT '0001-01-01T00:00:00.0000000';
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20250524125124_addcreateddatetimecolumn'
)
BEGIN
    INSERT INTO [__EFMigrationsHistory] ([MigrationId], [ProductVersion])
    VALUES (N'20250524125124_addcreateddatetimecolumn', N'10.0.15');
END;

COMMIT;
GO

IF DB_NAME() <> N'MarketData' OR CONVERT(nvarchar(128), SERVERPROPERTY('ServerName')) <> N'RINAI\SQLEXPRESS'
    THROW 51020, 'Select MarketData on RINAI\SQLEXPRESS before applying migrations.', 1;
BEGIN TRANSACTION;
IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261129075754_MarketDataIntervals'
)
BEGIN

    IF DB_NAME() <> N'MarketData'
        THROW 51010, 'This migration only targets the fresh MarketData database.', 1;
    IF EXISTS (SELECT 1 FROM [StocksHistoricalData]) OR EXISTS (SELECT 1 FROM [KiteInstruments])
        THROW 51011, 'Legacy rows exist. Import requires an explicit audited migration; no rows were changed.', 1;

END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261129075754_MarketDataIntervals'
)
BEGIN
    DECLARE @var nvarchar(max);
    SELECT @var = QUOTENAME([d].[name])
    FROM [sys].[default_constraints] [d]
    INNER JOIN [sys].[columns] [c] ON [d].[parent_column_id] = [c].[column_id] AND [d].[parent_object_id] = [c].[object_id]
    WHERE ([d].[parent_object_id] = OBJECT_ID(N'[StocksHistoricalData]') AND [c].[name] = N'InstrumentationKey');
    IF @var IS NOT NULL EXEC(N'ALTER TABLE [StocksHistoricalData] DROP CONSTRAINT ' + @var + ';');
    ALTER TABLE [StocksHistoricalData] DROP COLUMN [InstrumentationKey];
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261129075754_MarketDataIntervals'
)
BEGIN
    DECLARE @var1 nvarchar(max);
    SELECT @var1 = QUOTENAME([d].[name])
    FROM [sys].[default_constraints] [d]
    INNER JOIN [sys].[columns] [c] ON [d].[parent_column_id] = [c].[column_id] AND [d].[parent_object_id] = [c].[object_id]
    WHERE ([d].[parent_object_id] = OBJECT_ID(N'[StocksHistoricalData]') AND [c].[name] = N'StockName');
    IF @var1 IS NOT NULL EXEC(N'ALTER TABLE [StocksHistoricalData] DROP CONSTRAINT ' + @var1 + ';');
    ALTER TABLE [StocksHistoricalData] DROP COLUMN [StockName];
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261129075754_MarketDataIntervals'
)
BEGIN
    DECLARE @var2 nvarchar(max);
    SELECT @var2 = QUOTENAME([d].[name])
    FROM [sys].[default_constraints] [d]
    INNER JOIN [sys].[columns] [c] ON [d].[parent_column_id] = [c].[column_id] AND [d].[parent_object_id] = [c].[object_id]
    WHERE ([d].[parent_object_id] = OBJECT_ID(N'[StocksHistoricalData]') AND [c].[name] = N'isDayInterval');
    IF @var2 IS NOT NULL EXEC(N'ALTER TABLE [StocksHistoricalData] DROP CONSTRAINT ' + @var2 + ';');
    ALTER TABLE [StocksHistoricalData] DROP COLUMN [isDayInterval];
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261129075754_MarketDataIntervals'
)
BEGIN
    DECLARE @var3 nvarchar(max);
    SELECT @var3 = QUOTENAME([d].[name])
    FROM [sys].[default_constraints] [d]
    INNER JOIN [sys].[columns] [c] ON [d].[parent_column_id] = [c].[column_id] AND [d].[parent_object_id] = [c].[object_id]
    WHERE ([d].[parent_object_id] = OBJECT_ID(N'[StocksHistoricalData]') AND [c].[name] = N'createdDateTime');
    IF @var3 IS NOT NULL EXEC(N'ALTER TABLE [StocksHistoricalData] DROP CONSTRAINT ' + @var3 + ';');
    ALTER TABLE [StocksHistoricalData] ADD DEFAULT (SYSUTCDATETIME()) FOR [createdDateTime];
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261129075754_MarketDataIntervals'
)
BEGIN
    DECLARE @var4 nvarchar(max);
    SELECT @var4 = QUOTENAME([d].[name])
    FROM [sys].[default_constraints] [d]
    INNER JOIN [sys].[columns] [c] ON [d].[parent_column_id] = [c].[column_id] AND [d].[parent_object_id] = [c].[object_id]
    WHERE ([d].[parent_object_id] = OBJECT_ID(N'[StocksHistoricalData]') AND [c].[name] = N'TimeStamp');
    IF @var4 IS NOT NULL EXEC(N'ALTER TABLE [StocksHistoricalData] DROP CONSTRAINT ' + @var4 + ';');
    ALTER TABLE [StocksHistoricalData] ALTER COLUMN [TimeStamp] date NOT NULL;
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261129075754_MarketDataIntervals'
)
BEGIN
    DECLARE @var5 nvarchar(max);
    SELECT @var5 = QUOTENAME([d].[name])
    FROM [sys].[default_constraints] [d]
    INNER JOIN [sys].[columns] [c] ON [d].[parent_column_id] = [c].[column_id] AND [d].[parent_object_id] = [c].[object_id]
    WHERE ([d].[parent_object_id] = OBJECT_ID(N'[StocksHistoricalData]') AND [c].[name] = N'Open');
    IF @var5 IS NOT NULL EXEC(N'ALTER TABLE [StocksHistoricalData] DROP CONSTRAINT ' + @var5 + ';');
    ALTER TABLE [StocksHistoricalData] ALTER COLUMN [Open] decimal(19,6) NOT NULL;
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261129075754_MarketDataIntervals'
)
BEGIN
    DECLARE @var6 nvarchar(max);
    SELECT @var6 = QUOTENAME([d].[name])
    FROM [sys].[default_constraints] [d]
    INNER JOIN [sys].[columns] [c] ON [d].[parent_column_id] = [c].[column_id] AND [d].[parent_object_id] = [c].[object_id]
    WHERE ([d].[parent_object_id] = OBJECT_ID(N'[StocksHistoricalData]') AND [c].[name] = N'OI');
    IF @var6 IS NOT NULL EXEC(N'ALTER TABLE [StocksHistoricalData] DROP CONSTRAINT ' + @var6 + ';');
    ALTER TABLE [StocksHistoricalData] ALTER COLUMN [OI] decimal(20,0) NULL;
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261129075754_MarketDataIntervals'
)
BEGIN
    DECLARE @var7 nvarchar(max);
    SELECT @var7 = QUOTENAME([d].[name])
    FROM [sys].[default_constraints] [d]
    INNER JOIN [sys].[columns] [c] ON [d].[parent_column_id] = [c].[column_id] AND [d].[parent_object_id] = [c].[object_id]
    WHERE ([d].[parent_object_id] = OBJECT_ID(N'[StocksHistoricalData]') AND [c].[name] = N'Low');
    IF @var7 IS NOT NULL EXEC(N'ALTER TABLE [StocksHistoricalData] DROP CONSTRAINT ' + @var7 + ';');
    ALTER TABLE [StocksHistoricalData] ALTER COLUMN [Low] decimal(19,6) NOT NULL;
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261129075754_MarketDataIntervals'
)
BEGIN
    DECLARE @var8 nvarchar(max);
    SELECT @var8 = QUOTENAME([d].[name])
    FROM [sys].[default_constraints] [d]
    INNER JOIN [sys].[columns] [c] ON [d].[parent_column_id] = [c].[column_id] AND [d].[parent_object_id] = [c].[object_id]
    WHERE ([d].[parent_object_id] = OBJECT_ID(N'[StocksHistoricalData]') AND [c].[name] = N'High');
    IF @var8 IS NOT NULL EXEC(N'ALTER TABLE [StocksHistoricalData] DROP CONSTRAINT ' + @var8 + ';');
    ALTER TABLE [StocksHistoricalData] ALTER COLUMN [High] decimal(19,6) NOT NULL;
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261129075754_MarketDataIntervals'
)
BEGIN
    DECLARE @var9 nvarchar(max);
    SELECT @var9 = QUOTENAME([d].[name])
    FROM [sys].[default_constraints] [d]
    INNER JOIN [sys].[columns] [c] ON [d].[parent_column_id] = [c].[column_id] AND [d].[parent_object_id] = [c].[object_id]
    WHERE ([d].[parent_object_id] = OBJECT_ID(N'[StocksHistoricalData]') AND [c].[name] = N'Close');
    IF @var9 IS NOT NULL EXEC(N'ALTER TABLE [StocksHistoricalData] DROP CONSTRAINT ' + @var9 + ';');
    ALTER TABLE [StocksHistoricalData] ALTER COLUMN [Close] decimal(19,6) NOT NULL;
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261129075754_MarketDataIntervals'
)
BEGIN
    ALTER TABLE [StocksHistoricalData] ADD [InstrumentId] int NOT NULL DEFAULT 0;
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261129075754_MarketDataIntervals'
)
BEGIN
    ALTER TABLE [StocksHistoricalData] ADD [Interval] varchar(16) NOT NULL DEFAULT 'day';
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261129075754_MarketDataIntervals'
)
BEGIN
    DECLARE @var10 nvarchar(max);
    SELECT @var10 = QUOTENAME([d].[name])
    FROM [sys].[default_constraints] [d]
    INNER JOIN [sys].[columns] [c] ON [d].[parent_column_id] = [c].[column_id] AND [d].[parent_object_id] = [c].[object_id]
    WHERE ([d].[parent_object_id] = OBJECT_ID(N'[KiteInstruments]') AND [c].[name] = N'TradingSymbol');
    IF @var10 IS NOT NULL EXEC(N'ALTER TABLE [KiteInstruments] DROP CONSTRAINT ' + @var10 + ';');
    EXEC(N'UPDATE [KiteInstruments] SET [TradingSymbol] = N'''' WHERE [TradingSymbol] IS NULL');
    ALTER TABLE [KiteInstruments] ALTER COLUMN [TradingSymbol] nvarchar(128) NOT NULL;
    ALTER TABLE [KiteInstruments] ADD DEFAULT N'' FOR [TradingSymbol];
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261129075754_MarketDataIntervals'
)
BEGIN
    DECLARE @var11 nvarchar(max);
    SELECT @var11 = QUOTENAME([d].[name])
    FROM [sys].[default_constraints] [d]
    INNER JOIN [sys].[columns] [c] ON [d].[parent_column_id] = [c].[column_id] AND [d].[parent_object_id] = [c].[object_id]
    WHERE ([d].[parent_object_id] = OBJECT_ID(N'[KiteInstruments]') AND [c].[name] = N'TickSize');
    IF @var11 IS NOT NULL EXEC(N'ALTER TABLE [KiteInstruments] DROP CONSTRAINT ' + @var11 + ';');
    ALTER TABLE [KiteInstruments] ALTER COLUMN [TickSize] decimal(19,6) NOT NULL;
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261129075754_MarketDataIntervals'
)
BEGIN
    DECLARE @var12 nvarchar(max);
    SELECT @var12 = QUOTENAME([d].[name])
    FROM [sys].[default_constraints] [d]
    INNER JOIN [sys].[columns] [c] ON [d].[parent_column_id] = [c].[column_id] AND [d].[parent_object_id] = [c].[object_id]
    WHERE ([d].[parent_object_id] = OBJECT_ID(N'[KiteInstruments]') AND [c].[name] = N'Strike');
    IF @var12 IS NOT NULL EXEC(N'ALTER TABLE [KiteInstruments] DROP CONSTRAINT ' + @var12 + ';');
    ALTER TABLE [KiteInstruments] ALTER COLUMN [Strike] decimal(19,6) NOT NULL;
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261129075754_MarketDataIntervals'
)
BEGIN
    DECLARE @var13 nvarchar(max);
    SELECT @var13 = QUOTENAME([d].[name])
    FROM [sys].[default_constraints] [d]
    INNER JOIN [sys].[columns] [c] ON [d].[parent_column_id] = [c].[column_id] AND [d].[parent_object_id] = [c].[object_id]
    WHERE ([d].[parent_object_id] = OBJECT_ID(N'[KiteInstruments]') AND [c].[name] = N'Segment');
    IF @var13 IS NOT NULL EXEC(N'ALTER TABLE [KiteInstruments] DROP CONSTRAINT ' + @var13 + ';');
    EXEC(N'UPDATE [KiteInstruments] SET [Segment] = N'''' WHERE [Segment] IS NULL');
    ALTER TABLE [KiteInstruments] ALTER COLUMN [Segment] nvarchar(32) NOT NULL;
    ALTER TABLE [KiteInstruments] ADD DEFAULT N'' FOR [Segment];
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261129075754_MarketDataIntervals'
)
BEGIN
    DECLARE @var14 nvarchar(max);
    SELECT @var14 = QUOTENAME([d].[name])
    FROM [sys].[default_constraints] [d]
    INNER JOIN [sys].[columns] [c] ON [d].[parent_column_id] = [c].[column_id] AND [d].[parent_object_id] = [c].[object_id]
    WHERE ([d].[parent_object_id] = OBJECT_ID(N'[KiteInstruments]') AND [c].[name] = N'Name');
    IF @var14 IS NOT NULL EXEC(N'ALTER TABLE [KiteInstruments] DROP CONSTRAINT ' + @var14 + ';');
    EXEC(N'UPDATE [KiteInstruments] SET [Name] = N'''' WHERE [Name] IS NULL');
    ALTER TABLE [KiteInstruments] ALTER COLUMN [Name] nvarchar(256) NOT NULL;
    ALTER TABLE [KiteInstruments] ADD DEFAULT N'' FOR [Name];
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261129075754_MarketDataIntervals'
)
BEGIN
    DECLARE @var15 nvarchar(max);
    SELECT @var15 = QUOTENAME([d].[name])
    FROM [sys].[default_constraints] [d]
    INNER JOIN [sys].[columns] [c] ON [d].[parent_column_id] = [c].[column_id] AND [d].[parent_object_id] = [c].[object_id]
    WHERE ([d].[parent_object_id] = OBJECT_ID(N'[KiteInstruments]') AND [c].[name] = N'LastPrice');
    IF @var15 IS NOT NULL EXEC(N'ALTER TABLE [KiteInstruments] DROP CONSTRAINT ' + @var15 + ';');
    ALTER TABLE [KiteInstruments] ALTER COLUMN [LastPrice] decimal(19,6) NOT NULL;
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261129075754_MarketDataIntervals'
)
BEGIN
    DECLARE @var16 nvarchar(max);
    SELECT @var16 = QUOTENAME([d].[name])
    FROM [sys].[default_constraints] [d]
    INNER JOIN [sys].[columns] [c] ON [d].[parent_column_id] = [c].[column_id] AND [d].[parent_object_id] = [c].[object_id]
    WHERE ([d].[parent_object_id] = OBJECT_ID(N'[KiteInstruments]') AND [c].[name] = N'InstrumentType');
    IF @var16 IS NOT NULL EXEC(N'ALTER TABLE [KiteInstruments] DROP CONSTRAINT ' + @var16 + ';');
    EXEC(N'UPDATE [KiteInstruments] SET [InstrumentType] = N'''' WHERE [InstrumentType] IS NULL');
    ALTER TABLE [KiteInstruments] ALTER COLUMN [InstrumentType] nvarchar(32) NOT NULL;
    ALTER TABLE [KiteInstruments] ADD DEFAULT N'' FOR [InstrumentType];
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261129075754_MarketDataIntervals'
)
BEGIN
    DECLARE @var17 nvarchar(max);
    SELECT @var17 = QUOTENAME([d].[name])
    FROM [sys].[default_constraints] [d]
    INNER JOIN [sys].[columns] [c] ON [d].[parent_column_id] = [c].[column_id] AND [d].[parent_object_id] = [c].[object_id]
    WHERE ([d].[parent_object_id] = OBJECT_ID(N'[KiteInstruments]') AND [c].[name] = N'Expiry');
    IF @var17 IS NOT NULL EXEC(N'ALTER TABLE [KiteInstruments] DROP CONSTRAINT ' + @var17 + ';');
    ALTER TABLE [KiteInstruments] ALTER COLUMN [Expiry] date NULL;
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261129075754_MarketDataIntervals'
)
BEGIN
    DECLARE @var18 nvarchar(max);
    SELECT @var18 = QUOTENAME([d].[name])
    FROM [sys].[default_constraints] [d]
    INNER JOIN [sys].[columns] [c] ON [d].[parent_column_id] = [c].[column_id] AND [d].[parent_object_id] = [c].[object_id]
    WHERE ([d].[parent_object_id] = OBJECT_ID(N'[KiteInstruments]') AND [c].[name] = N'Exchange');
    IF @var18 IS NOT NULL EXEC(N'ALTER TABLE [KiteInstruments] DROP CONSTRAINT ' + @var18 + ';');
    EXEC(N'UPDATE [KiteInstruments] SET [Exchange] = N'''' WHERE [Exchange] IS NULL');
    ALTER TABLE [KiteInstruments] ALTER COLUMN [Exchange] nvarchar(16) NOT NULL;
    ALTER TABLE [KiteInstruments] ADD DEFAULT N'' FOR [Exchange];
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261129075754_MarketDataIntervals'
)
BEGIN
    ALTER TABLE [KiteInstruments] ADD [IsActive] bit NOT NULL DEFAULT CAST(1 AS bit);
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261129075754_MarketDataIntervals'
)
BEGIN
    CREATE TABLE [StocksIntradayData] (
        [Id] bigint NOT NULL IDENTITY,
        [InstrumentId] int NOT NULL,
        [Interval] varchar(16) NOT NULL,
        [TimeStamp] datetimeoffset(0) NOT NULL,
        [Open] decimal(19,6) NOT NULL,
        [High] decimal(19,6) NOT NULL,
        [Low] decimal(19,6) NOT NULL,
        [Close] decimal(19,6) NOT NULL,
        [Volume] decimal(20,0) NOT NULL,
        [OI] decimal(20,0) NULL,
        [createdDateTime] datetime2 NOT NULL DEFAULT (SYSUTCDATETIME()),
        CONSTRAINT [PK_StocksIntradayData] PRIMARY KEY ([Id]),
        CONSTRAINT [CK_StocksIntradayData_Interval] CHECK ([Interval] IN ('1second', 'minute', '3minute', '5minute', '10minute', '15minute', '30minute', '60minute')),
        CONSTRAINT [FK_StocksIntradayData_KiteInstruments_InstrumentId] FOREIGN KEY ([InstrumentId]) REFERENCES [KiteInstruments] ([Id])
    );
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261129075754_MarketDataIntervals'
)
BEGIN
    CREATE UNIQUE INDEX [IX_StocksHistoricalData_InstrumentId_TimeStamp] ON [StocksHistoricalData] ([InstrumentId], [TimeStamp]) INCLUDE ([Open], [High], [Low], [Close], [Volume], [OI]);
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261129075754_MarketDataIntervals'
)
BEGIN
    CREATE INDEX [IX_StocksHistoricalData_TimeStamp_InstrumentId] ON [StocksHistoricalData] ([TimeStamp], [InstrumentId]) INCLUDE ([Open], [High], [Low], [Close]);
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261129075754_MarketDataIntervals'
)
BEGIN
    EXEC(N'ALTER TABLE [StocksHistoricalData] ADD CONSTRAINT [CK_StocksHistoricalData_Interval] CHECK ([Interval] = ''day'')');
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261129075754_MarketDataIntervals'
)
BEGIN
    CREATE UNIQUE INDEX [IX_KiteInstruments_Exchange_TradingSymbol] ON [KiteInstruments] ([Exchange], [TradingSymbol]);
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261129075754_MarketDataIntervals'
)
BEGIN
    EXEC(N'CREATE UNIQUE INDEX [IX_KiteInstruments_InstrumentToken] ON [KiteInstruments] ([InstrumentToken]) WHERE [IsActive] = 1');
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261129075754_MarketDataIntervals'
)
BEGIN
    CREATE UNIQUE INDEX [IX_StocksIntradayData_InstrumentId_Interval_TimeStamp] ON [StocksIntradayData] ([InstrumentId], [Interval], [TimeStamp]) INCLUDE ([Open], [High], [Low], [Close], [Volume], [OI]);
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261129075754_MarketDataIntervals'
)
BEGIN
    ALTER TABLE [StocksHistoricalData] ADD CONSTRAINT [FK_StocksHistoricalData_KiteInstruments_InstrumentId] FOREIGN KEY ([InstrumentId]) REFERENCES [KiteInstruments] ([Id]);
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261129075754_MarketDataIntervals'
)
BEGIN
    INSERT INTO [__EFMigrationsHistory] ([MigrationId], [ProductVersion])
    VALUES (N'20261129075754_MarketDataIntervals', N'10.0.15');
END;

COMMIT;
GO

IF DB_NAME() <> N'MarketData' OR CONVERT(nvarchar(128), SERVERPROPERTY('ServerName')) <> N'RINAI\SQLEXPRESS'
    THROW 51020, 'Select MarketData on RINAI\SQLEXPRESS before applying migrations.', 1;
BEGIN TRANSACTION;
IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261205171441_AnnouncementSchema'
)
BEGIN

    IF DB_NAME() <> N'MarketData' OR CONVERT(nvarchar(128), SERVERPROPERTY('ServerName')) <> N'RINAI\SQLEXPRESS'
        THROW 51020, 'Announcement schema migrations only target MarketData on RINAI\SQLEXPRESS.', 1;

END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261205171441_AnnouncementSchema'
)
BEGIN
    CREATE TABLE [announcement_providers] (
        [provider_code] nvarchar(32) NOT NULL,
        CONSTRAINT [PK_announcement_providers] PRIMARY KEY ([provider_code])
    );
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261205171441_AnnouncementSchema'
)
BEGIN
    CREATE TABLE [company_symbols] (
        [id] bigint NOT NULL IDENTITY,
        [symbol] nvarchar(max) NOT NULL,
        CONSTRAINT [PK_company_symbols] PRIMARY KEY ([id])
    );
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261205171441_AnnouncementSchema'
)
BEGIN
    CREATE TABLE [announcements] (
        [announcement_id] bigint NOT NULL IDENTITY,
        [company_name] nvarchar(max) NOT NULL,
        [stock_symbol_id] bigint NULL,
        [publisher] nvarchar(max) NULL,
        [provider_code] nvarchar(32) NOT NULL,
        [error_message] nvarchar(max) NULL,
        [headline] nvarchar(max) NULL,
        [announcement_category] nvarchar(max) NULL,
        [announcement_body_text] nvarchar(max) NULL,
        [raw_payload] nvarchar(max) NULL,
        [published_at] datetimeoffset(7) NULL,
        [created_at] datetimeoffset(7) NOT NULL DEFAULT (TODATETIMEOFFSET(SYSUTCDATETIME(), '+00:00')),
        [updated_at] datetimeoffset(7) NOT NULL DEFAULT (TODATETIMEOFFSET(SYSUTCDATETIME(), '+00:00')),
        [announcement_link] nvarchar(max) NULL,
        CONSTRAINT [PK_announcements] PRIMARY KEY ([announcement_id]),
        CONSTRAINT [CK_announcements_raw_payload_json] CHECK ([raw_payload] IS NULL OR ISJSON([raw_payload], VALUE) = 1),
        CONSTRAINT [FK_announcements_announcement_providers_provider_code] FOREIGN KEY ([provider_code]) REFERENCES [announcement_providers] ([provider_code]),
        CONSTRAINT [FK_announcements_company_symbols_stock_symbol_id] FOREIGN KEY ([stock_symbol_id]) REFERENCES [company_symbols] ([id])
    );
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261205171441_AnnouncementSchema'
)
BEGIN
    CREATE TABLE [announcement_ai_summaries] (
        [analysis_id] bigint NOT NULL IDENTITY,
        [announcement_id] bigint NOT NULL,
        [ai_summary] nvarchar(max) NULL,
        [impact_direction] nvarchar(16) COLLATE Latin1_General_100_BIN2 NULL,
        [impact_level] nvarchar(16) COLLATE Latin1_General_100_BIN2 NULL,
        [analysis_json] nvarchar(max) NULL,
        [created_at] datetimeoffset(7) NOT NULL DEFAULT (TODATETIMEOFFSET(SYSUTCDATETIME(), '+00:00')),
        [completed_at] datetimeoffset(7) NULL,
        [error_message] nvarchar(max) NULL,
        [status] nvarchar(16) COLLATE Latin1_General_100_BIN2 NOT NULL DEFAULT N'pending',
        CONSTRAINT [PK_announcement_ai_summaries] PRIMARY KEY ([analysis_id]),
        CONSTRAINT [CK_announcement_ai_summaries_analysis_json] CHECK ([analysis_json] IS NULL OR ISJSON([analysis_json], VALUE) = 1),
        CONSTRAINT [CK_announcement_ai_summaries_impact_direction] CHECK ([impact_direction] IS NULL OR ([impact_direction] IN ('positive', 'negative', 'mixed', 'neutral', 'unknown') AND DATALENGTH([impact_direction]) = DATALENGTH(RTRIM([impact_direction])))),
        CONSTRAINT [CK_announcement_ai_summaries_impact_level] CHECK ([impact_level] IS NULL OR ([impact_level] IN ('limited', 'material', 'major', 'unknown') AND DATALENGTH([impact_level]) = DATALENGTH(RTRIM([impact_level])))),
        CONSTRAINT [CK_announcement_ai_summaries_status] CHECK ([status] IN ('pending', 'running', 'succeeded', 'unavailable', 'failed') AND DATALENGTH([status]) = DATALENGTH(RTRIM([status]))),
        CONSTRAINT [FK_announcement_ai_summaries_announcements_announcement_id] FOREIGN KEY ([announcement_id]) REFERENCES [announcements] ([announcement_id])
    );
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261205171441_AnnouncementSchema'
)
BEGIN
    IF EXISTS (SELECT * FROM [sys].[identity_columns] WHERE [name] IN (N'provider_code') AND [object_id] = OBJECT_ID(N'[announcement_providers]'))
        SET IDENTITY_INSERT [announcement_providers] ON;
    EXEC(N'INSERT INTO [announcement_providers] ([provider_code])
    VALUES (N''DIRECT''),
    (N''DRISHTI/MANASIJA''),
    (N''TRUEDATA'')');
    IF EXISTS (SELECT * FROM [sys].[identity_columns] WHERE [name] IN (N'provider_code') AND [object_id] = OBJECT_ID(N'[announcement_providers]'))
        SET IDENTITY_INSERT [announcement_providers] OFF;
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261205171441_AnnouncementSchema'
)
BEGIN
    CREATE INDEX [announcement_ai_summaries_announcement_idx] ON [announcement_ai_summaries] ([announcement_id], [created_at]);
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261205171441_AnnouncementSchema'
)
BEGIN
    CREATE INDEX [announcements_published_at_idx] ON [announcements] ([published_at]);
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261205171441_AnnouncementSchema'
)
BEGIN
    CREATE INDEX [announcements_symbol_date_idx] ON [announcements] ([stock_symbol_id], [published_at]);
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261205171441_AnnouncementSchema'
)
BEGIN
    CREATE INDEX [IX_announcements_provider_code] ON [announcements] ([provider_code]);
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261205171441_AnnouncementSchema'
)
BEGIN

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

END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261205171441_AnnouncementSchema'
)
BEGIN
    INSERT INTO [__EFMigrationsHistory] ([MigrationId], [ProductVersion])
    VALUES (N'20261205171441_AnnouncementSchema', N'10.0.15');
END;

COMMIT;
GO

IF DB_NAME() <> N'MarketData' OR CONVERT(nvarchar(128), SERVERPROPERTY('ServerName')) <> N'RINAI\SQLEXPRESS'
    THROW 51020, 'Select MarketData on RINAI\SQLEXPRESS before applying migrations.', 1;
BEGIN TRANSACTION;
IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261205183023_PreserveAnnouncementImpactDirection'
)
BEGIN
    ALTER TABLE [announcement_ai_summaries] DROP CONSTRAINT [CK_announcement_ai_summaries_impact_direction];
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261205183023_PreserveAnnouncementImpactDirection'
)
BEGIN
    DECLARE @var19 nvarchar(max);
    SELECT @var19 = QUOTENAME([d].[name])
    FROM [sys].[default_constraints] [d]
    INNER JOIN [sys].[columns] [c] ON [d].[parent_column_id] = [c].[column_id] AND [d].[parent_object_id] = [c].[object_id]
    WHERE ([d].[parent_object_id] = OBJECT_ID(N'[announcement_ai_summaries]') AND [c].[name] = N'impact_direction');
    IF @var19 IS NOT NULL EXEC(N'ALTER TABLE [announcement_ai_summaries] DROP CONSTRAINT ' + @var19 + ';');
    ALTER TABLE [announcement_ai_summaries] ALTER COLUMN [impact_direction] nvarchar(max) COLLATE Latin1_General_100_BIN2 NULL;
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261205183023_PreserveAnnouncementImpactDirection'
)
BEGIN
    INSERT INTO [__EFMigrationsHistory] ([MigrationId], [ProductVersion])
    VALUES (N'20261205183023_PreserveAnnouncementImpactDirection', N'10.0.15');
END;

COMMIT;
GO
