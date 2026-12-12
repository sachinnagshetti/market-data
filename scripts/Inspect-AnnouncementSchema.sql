SET NOCOUNT ON;

IF CONVERT(nvarchar(128), SERVERPROPERTY('ServerName')) <> N'RINAI\SQLEXPRESS'
    THROW 51130, 'Announcement inspection requires the verified local RINAI\SQLEXPRESS instance.', 1;
IF DB_NAME() <> N'MarketData'
    THROW 51131, 'Announcement inspection requires the MarketData database.', 1;

-- 0: ServerDatabase. All inspection is restricted to dbo on the verified database.
SELECT CONVERT(nvarchar(128), SERVERPROPERTY('ServerName')) AS ServerName,
       DB_NAME() AS DatabaseName,
       SUSER_SNAME() AS LoginName,
       (SELECT compatibility_level FROM sys.databases WHERE database_id = DB_ID()) AS CompatibilityLevel,
       (SELECT COUNT(*) FROM [dbo].[__EFMigrationsHistory]) AS AppliedMigrationCount,
       (SELECT MAX([MigrationId]) FROM [dbo].[__EFMigrationsHistory]) AS LatestMigrationId;

-- 1: LegacyRows. Checksums are comparison receipts, not cryptographic integrity proofs.
SELECT N'KiteInstruments' AS TableName, COUNT_BIG(*) AS [RowCount],
       CHECKSUM_AGG(BINARY_CHECKSUM(*)) AS RowChecksum
FROM [dbo].[KiteInstruments]
UNION ALL
SELECT N'StocksHistoricalData', COUNT_BIG(*), CHECKSUM_AGG(BINARY_CHECKSUM(*))
FROM [dbo].[StocksHistoricalData]
UNION ALL
SELECT N'StocksIntradayData', COUNT_BIG(*), CHECKSUM_AGG(BINARY_CHECKSUM(*))
FROM [dbo].[StocksIntradayData]
ORDER BY TableName;

-- 2: LegacyColumns. No volatile identity-last-value or statistics timestamps.
SELECT t.name AS TableName, c.column_id AS ColumnOrdinal, c.name AS ColumnName,
       ty.name AS SqlType, c.max_length AS MaxLength, c.precision AS [Precision],
       c.scale AS Scale, c.is_nullable AS IsNullable, c.is_identity AS IsIdentity,
       dc.definition AS DefaultDefinition, c.collation_name AS CollationName,
       c.is_computed AS IsComputed, cc.definition AS ComputedDefinition
FROM sys.tables AS t
JOIN sys.schemas AS s ON s.schema_id = t.schema_id
JOIN sys.columns AS c ON c.object_id = t.object_id
JOIN sys.types AS ty ON ty.user_type_id = c.user_type_id
LEFT JOIN sys.default_constraints AS dc ON dc.object_id = c.default_object_id
LEFT JOIN sys.computed_columns AS cc ON cc.object_id = c.object_id AND cc.column_id = c.column_id
WHERE s.name = N'dbo' AND t.name IN (N'KiteInstruments', N'StocksHistoricalData', N'StocksIntradayData')
ORDER BY t.name, c.column_id;

-- 3: LegacyForeignKeys.
SELECT t.name AS TableName, fk.name AS ForeignKeyName,
       fkc.constraint_column_id AS ColumnOrdinal, c.name AS ColumnName,
       rs.name AS ReferencedSchemaName, rt.name AS ReferencedTableName,
       rc.name AS ReferencedColumnName, fk.delete_referential_action_desc AS DeleteAction,
       fk.update_referential_action_desc AS UpdateAction, fk.is_disabled AS IsDisabled,
       fk.is_not_trusted AS IsNotTrusted, fk.is_not_for_replication AS IsNotForReplication
FROM sys.foreign_keys AS fk
JOIN sys.tables AS t ON t.object_id = fk.parent_object_id
JOIN sys.schemas AS s ON s.schema_id = t.schema_id
JOIN sys.foreign_key_columns AS fkc ON fkc.constraint_object_id = fk.object_id
JOIN sys.columns AS c ON c.object_id = t.object_id AND c.column_id = fkc.parent_column_id
JOIN sys.tables AS rt ON rt.object_id = fk.referenced_object_id
JOIN sys.schemas AS rs ON rs.schema_id = rt.schema_id
JOIN sys.columns AS rc ON rc.object_id = rt.object_id AND rc.column_id = fkc.referenced_column_id
WHERE s.name = N'dbo' AND t.name IN (N'KiteInstruments', N'StocksHistoricalData', N'StocksIntradayData')
ORDER BY t.name, fk.name, fkc.constraint_column_id;

-- 4: LegacyCheckConstraints.
SELECT t.name AS TableName, ck.name AS ConstraintName, ck.definition AS Definition,
       c.name AS ColumnName, ck.is_disabled AS IsDisabled, ck.is_not_trusted AS IsNotTrusted,
       ck.is_not_for_replication AS IsNotForReplication
FROM sys.check_constraints AS ck
JOIN sys.tables AS t ON t.object_id = ck.parent_object_id
JOIN sys.schemas AS s ON s.schema_id = t.schema_id
LEFT JOIN sys.columns AS c ON c.object_id = t.object_id AND c.column_id = ck.parent_column_id
WHERE s.name = N'dbo' AND t.name IN (N'KiteInstruments', N'StocksHistoricalData', N'StocksIntradayData')
ORDER BY t.name, ck.name;

-- 5: LegacyIndexes, one stable row per explicit index column.
SELECT t.name AS TableName, i.name AS IndexName, c.name AS ColumnName,
       ic.index_column_id AS IndexColumnOrdinal, ic.key_ordinal AS KeyOrdinal,
       ic.is_included_column AS IsIncluded, ic.is_descending_key AS IsDescending,
       i.is_unique AS IsUnique, i.is_primary_key AS IsPrimaryKey,
       i.is_unique_constraint AS IsUniqueConstraint, i.type_desc AS IndexType,
       i.is_disabled AS IsDisabled, i.filter_definition AS FilterDefinition
FROM sys.tables AS t
JOIN sys.schemas AS s ON s.schema_id = t.schema_id
JOIN sys.indexes AS i ON i.object_id = t.object_id
JOIN sys.index_columns AS ic ON ic.object_id = i.object_id AND ic.index_id = i.index_id
JOIN sys.columns AS c ON c.object_id = t.object_id AND c.column_id = ic.column_id
WHERE s.name = N'dbo' AND t.name IN (N'KiteInstruments', N'StocksHistoricalData', N'StocksIntradayData')
  AND i.index_id > 0
ORDER BY t.name, i.name, ic.index_column_id;

-- 6: NewColumns. Metadata queries return typed empty sets before migration.
SELECT t.name AS TableName, c.column_id AS ColumnOrdinal, c.name AS ColumnName,
       ty.name AS SqlType, c.max_length AS MaxLength, c.precision AS [Precision],
       c.scale AS Scale, c.is_nullable AS IsNullable, c.is_identity AS IsIdentity,
       dc.definition AS DefaultDefinition, c.collation_name AS CollationName,
       c.is_computed AS IsComputed, cc.definition AS ComputedDefinition
FROM sys.tables AS t
JOIN sys.schemas AS s ON s.schema_id = t.schema_id
JOIN sys.columns AS c ON c.object_id = t.object_id
JOIN sys.types AS ty ON ty.user_type_id = c.user_type_id
LEFT JOIN sys.default_constraints AS dc ON dc.object_id = c.default_object_id
LEFT JOIN sys.computed_columns AS cc ON cc.object_id = c.object_id AND cc.column_id = c.column_id
WHERE s.name = N'dbo' AND t.name IN
    (N'announcement_providers', N'company_symbols', N'announcements', N'announcement_ai_summaries')
ORDER BY t.name, c.column_id;

-- 7: NewForeignKeys.
SELECT t.name AS TableName, fk.name AS ForeignKeyName,
       fkc.constraint_column_id AS ColumnOrdinal, c.name AS ColumnName,
       rs.name AS ReferencedSchemaName, rt.name AS ReferencedTableName,
       rc.name AS ReferencedColumnName, fk.delete_referential_action_desc AS DeleteAction,
       fk.update_referential_action_desc AS UpdateAction, fk.is_disabled AS IsDisabled,
       fk.is_not_trusted AS IsNotTrusted, fk.is_not_for_replication AS IsNotForReplication
FROM sys.foreign_keys AS fk
JOIN sys.tables AS t ON t.object_id = fk.parent_object_id
JOIN sys.schemas AS s ON s.schema_id = t.schema_id
JOIN sys.foreign_key_columns AS fkc ON fkc.constraint_object_id = fk.object_id
JOIN sys.columns AS c ON c.object_id = t.object_id AND c.column_id = fkc.parent_column_id
JOIN sys.tables AS rt ON rt.object_id = fk.referenced_object_id
JOIN sys.schemas AS rs ON rs.schema_id = rt.schema_id
JOIN sys.columns AS rc ON rc.object_id = rt.object_id AND rc.column_id = fkc.referenced_column_id
WHERE s.name = N'dbo' AND t.name IN
    (N'announcement_providers', N'company_symbols', N'announcements', N'announcement_ai_summaries')
ORDER BY t.name, fk.name, fkc.constraint_column_id;

-- 8: NewCheckConstraints.
SELECT t.name AS TableName, ck.name AS ConstraintName, ck.definition AS Definition,
       c.name AS ColumnName, ck.is_disabled AS IsDisabled, ck.is_not_trusted AS IsNotTrusted,
       ck.is_not_for_replication AS IsNotForReplication
FROM sys.check_constraints AS ck
JOIN sys.tables AS t ON t.object_id = ck.parent_object_id
JOIN sys.schemas AS s ON s.schema_id = t.schema_id
LEFT JOIN sys.columns AS c ON c.object_id = t.object_id AND c.column_id = ck.parent_column_id
WHERE s.name = N'dbo' AND t.name IN
    (N'announcement_providers', N'company_symbols', N'announcements', N'announcement_ai_summaries')
ORDER BY t.name, ck.name;

-- 9: NewIndexes, including primary keys and conventional FK indexes.
SELECT t.name AS TableName, i.name AS IndexName, c.name AS ColumnName,
       ic.index_column_id AS IndexColumnOrdinal, ic.key_ordinal AS KeyOrdinal,
       ic.is_included_column AS IsIncluded, ic.is_descending_key AS IsDescending,
       i.is_unique AS IsUnique, i.is_primary_key AS IsPrimaryKey,
       i.is_unique_constraint AS IsUniqueConstraint, i.type_desc AS IndexType,
       i.is_disabled AS IsDisabled, i.filter_definition AS FilterDefinition
FROM sys.tables AS t
JOIN sys.schemas AS s ON s.schema_id = t.schema_id
JOIN sys.indexes AS i ON i.object_id = t.object_id
JOIN sys.index_columns AS ic ON ic.object_id = i.object_id AND ic.index_id = i.index_id
JOIN sys.columns AS c ON c.object_id = t.object_id AND c.column_id = ic.column_id
WHERE s.name = N'dbo' AND t.name IN
    (N'announcement_providers', N'company_symbols', N'announcements', N'announcement_ai_summaries')
  AND i.index_id > 0
ORDER BY t.name, i.name, ic.index_column_id;

-- 10: NewTriggers. Definition is schema content, not a volatile modify timestamp.
SELECT tr.name AS TriggerName, t.name AS TableName, tr.is_disabled AS IsDisabled,
       tr.is_instead_of_trigger AS IsInsteadOf, sm.definition AS Definition
FROM sys.triggers AS tr
JOIN sys.tables AS t ON t.object_id = tr.parent_id
JOIN sys.schemas AS s ON s.schema_id = t.schema_id
LEFT JOIN sys.sql_modules AS sm ON sm.object_id = tr.object_id
WHERE s.name = N'dbo' AND t.name = N'announcements'
  AND tr.name = N'TR_announcements_updated_at'
ORDER BY t.name, tr.name;

-- 11: ProviderRows. Dynamic SQL avoids binding a table that does not exist yet.
IF OBJECT_ID(N'dbo.announcement_providers', N'U') IS NOT NULL
    EXEC sys.sp_executesql N'SELECT [provider_code] AS ProviderCode FROM [dbo].[announcement_providers] ORDER BY [provider_code];';
ELSE
    SELECT CAST(NULL AS nvarchar(32)) AS ProviderCode WHERE 1 = 0;

-- 12: NewRowCounts. Keep four named bigint results even before the tables exist.
DECLARE @NewRowCountSql nvarchar(max) =
    N'SELECT N''announcement_ai_summaries'' AS TableName, ' +
    CASE WHEN OBJECT_ID(N'dbo.announcement_ai_summaries', N'U') IS NOT NULL
        THEN N'(SELECT COUNT_BIG(*) FROM [dbo].[announcement_ai_summaries])'
        ELSE N'CAST(0 AS bigint)' END + N' AS [RowCount] UNION ALL ' +
    N'SELECT N''announcement_providers'', ' +
    CASE WHEN OBJECT_ID(N'dbo.announcement_providers', N'U') IS NOT NULL
        THEN N'(SELECT COUNT_BIG(*) FROM [dbo].[announcement_providers])'
        ELSE N'CAST(0 AS bigint)' END + N' UNION ALL ' +
    N'SELECT N''announcements'', ' +
    CASE WHEN OBJECT_ID(N'dbo.announcements', N'U') IS NOT NULL
        THEN N'(SELECT COUNT_BIG(*) FROM [dbo].[announcements])'
        ELSE N'CAST(0 AS bigint)' END + N' UNION ALL ' +
    N'SELECT N''company_symbols'', ' +
    CASE WHEN OBJECT_ID(N'dbo.company_symbols', N'U') IS NOT NULL
        THEN N'(SELECT COUNT_BIG(*) FROM [dbo].[company_symbols])'
        ELSE N'CAST(0 AS bigint)' END + N' ORDER BY TableName;';
EXEC sys.sp_executesql @NewRowCountSql;
