-- Guarded downgrade: 20261205183023 -> 20261205171441; refuses unrepresentable raw labels
-- Offline EF10.0.15 export. Keep every per-batch target guard. Execute with abort-on-error.
USE [MarketData];
GO
IF DB_NAME() <> N'MarketData' OR CONVERT(nvarchar(128), SERVERPROPERTY('ServerName')) <> N'RINAI\SQLEXPRESS'
    THROW 51020, 'Select MarketData on RINAI\SQLEXPRESS before applying migrations.', 1;
SET XACT_ABORT ON;
BEGIN TRANSACTION;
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

DECLARE @var21 nvarchar(max);
SELECT @var21 = QUOTENAME([d].[name])
FROM [sys].[default_constraints] [d]
INNER JOIN [sys].[columns] [c] ON [d].[parent_column_id] = [c].[column_id] AND [d].[parent_object_id] = [c].[object_id]
WHERE ([d].[parent_object_id] = OBJECT_ID(N'[announcement_ai_summaries]') AND [c].[name] = N'impact_direction');
IF @var21 IS NOT NULL EXEC(N'ALTER TABLE [announcement_ai_summaries] DROP CONSTRAINT ' + @var21 + ';');
ALTER TABLE [announcement_ai_summaries] ALTER COLUMN [impact_direction] nvarchar(16) COLLATE Latin1_General_100_BIN2 NULL;

ALTER TABLE [announcement_ai_summaries] ADD CONSTRAINT [CK_announcement_ai_summaries_impact_direction] CHECK ([impact_direction] IS NULL OR ([impact_direction] IN ('positive', 'negative', 'mixed', 'neutral', 'unknown') AND DATALENGTH([impact_direction]) = DATALENGTH(RTRIM([impact_direction]))));

DELETE FROM [__EFMigrationsHistory]
WHERE [MigrationId] = N'20261205183023_PreserveAnnouncementImpactDirection';

COMMIT;
GO
