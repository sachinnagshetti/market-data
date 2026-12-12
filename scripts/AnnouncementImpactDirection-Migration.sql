-- Idempotent upgrade: 20261205171441 -> 20261205183023
-- Offline EF10.0.15 export. Keep every per-batch target guard. Execute with abort-on-error.
USE [MarketData];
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
    DECLARE @var20 nvarchar(max);
    SELECT @var20 = QUOTENAME([d].[name])
    FROM [sys].[default_constraints] [d]
    INNER JOIN [sys].[columns] [c] ON [d].[parent_column_id] = [c].[column_id] AND [d].[parent_object_id] = [c].[object_id]
    WHERE ([d].[parent_object_id] = OBJECT_ID(N'[announcement_ai_summaries]') AND [c].[name] = N'impact_direction');
    IF @var20 IS NOT NULL EXEC(N'ALTER TABLE [announcement_ai_summaries] DROP CONSTRAINT ' + @var20 + ';');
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
