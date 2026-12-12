-- Read-only verification, run after bootstrap and EF migrations.
USE [MarketData];
GO
SELECT name, physical_name, size*8.0/1024 AS SizeMB FROM sys.database_files;
SELECT t.name AS TableName, c.name AS ColumnName, ty.name AS SqlType,
       c.max_length,c.precision,c.scale,c.is_nullable,dc.definition AS DefaultDefinition
FROM sys.tables t JOIN sys.columns c ON c.object_id=t.object_id
JOIN sys.types ty ON ty.user_type_id=c.user_type_id
LEFT JOIN sys.default_constraints dc ON dc.object_id=c.default_object_id
WHERE t.name IN ('KiteInstruments','StocksHistoricalData','StocksIntradayData')
ORDER BY t.name,c.column_id;
SELECT t.name AS TableName,i.name,i.is_unique,i.is_disabled,i.type_desc,i.filter_definition,
       c.name AS ColumnName,ic.key_ordinal,ic.is_included_column
FROM sys.tables t JOIN sys.indexes i ON i.object_id=t.object_id
JOIN sys.index_columns ic ON ic.object_id=i.object_id AND ic.index_id=i.index_id
JOIN sys.columns c ON c.object_id=ic.object_id AND c.column_id=ic.column_id
WHERE t.name IN ('KiteInstruments','StocksHistoricalData','StocksIntradayData')
ORDER BY t.name,i.name,ic.is_included_column,ic.key_ordinal;
SELECT name,delete_referential_action_desc,is_disabled,is_not_trusted FROM sys.foreign_keys
WHERE parent_object_id IN (OBJECT_ID('StocksHistoricalData'),OBJECT_ID('StocksIntradayData'));
SELECT MigrationId,ProductVersion FROM __EFMigrationsHistory ORDER BY MigrationId;
SELECT 'KiteInstruments' AS TableName,COUNT_BIG(*) AS [RowCount] FROM KiteInstruments
UNION ALL SELECT 'StocksHistoricalData',COUNT_BIG(*) FROM StocksHistoricalData
UNION ALL SELECT 'StocksIntradayData',COUNT_BIG(*) FROM StocksIntradayData;
DBCC CHECKCONSTRAINTS WITH ALL_CONSTRAINTS;
