/* Run in SSMS/sqlcmd after creating MarketData. All data/index changes are local
   #temp fixtures; dbo tables are never read or changed. Requires tempdb access,
   not VIEW SERVER STATE. Keep the Messages tab: STATISTICS IO gives logical reads,
   TIME gives CPU/elapsed ms. Compare the second (warm) query pass in each phase.
   Optional XML plans show scans/seeks/lookups. Synthetic warm-cache results are
   evidence for these query shapes, not a forecast of production download speed. */
USE [MarketData];
GO
SET NOCOUNT ON;
SET XACT_ABORT ON;
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
SET ANSI_PADDING ON;
SET ANSI_WARNINGS ON;
SET CONCAT_NULL_YIELDS_NULL ON;
SET ARITHABORT ON;
SET NUMERIC_ROUNDABORT OFF;

DECLARE @DailyRows int = 200000, @IntradayRows int = 100000;
DECLARE @IncludeXmlPlans bit = 0;
IF @DailyRows NOT BETWEEN 1 AND 200000 OR @IntradayRows NOT BETWEEN 1 AND 100000
    THROW 51000, 'Fixture limits: daily 1..200000; intraday 1..100000.', 1;
DECLARE @NumberRows int = (SELECT MAX(Value) FROM (VALUES (@DailyRows), (@IntradayRows), (2000)) Counts(Value));
-- Severity zero NOWAIT messages are PRINT-style progress flushed immediately.
RAISERROR ('MARKETDATA_PROGRESS creating bounded number fixtures', 0, 1) WITH NOWAIT;

DROP TABLE IF EXISTS #Numbers, #InstrumentFixture, #DailyFixture, #IntradayFixture;
DROP TABLE IF EXISTS #Instruments, #Daily, #Intraday, #InsertTimings, #IndexBuildTimings;

;WITH Digit(n) AS (SELECT n FROM (VALUES(0),(1),(2),(3),(4),(5),(6),(7),(8),(9)) d(n))
SELECT TOP (@NumberRows) CONVERT(int, ROW_NUMBER() OVER (ORDER BY (SELECT NULL))) AS n
INTO #Numbers FROM Digit a CROSS JOIN Digit b CROSS JOIN Digit c
    CROSS JOIN Digit d CROSS JOIN Digit e CROSS JOIN Digit f;
RAISERROR ('MARKETDATA_PROGRESS number fixtures created: %d rows', 0, 1, @NumberRows) WITH NOWAIT;

SELECT n, CONVERT(bigint, 100000 + n) AS InstrumentToken,
    CONVERT(nvarchar(16), CASE WHEN n % 2 = 0 THEN 'NSE' ELSE 'BSE' END) AS Exchange,
    CONVERT(nvarchar(128), 'TEST' + RIGHT('000000' + CONVERT(varchar(6), (n + 1) / 2), 6)) AS TradingSymbol,
    CONVERT(nvarchar(256), 'Synthetic instrument ' + CONVERT(varchar(6), n)) AS Name
INTO #InstrumentFixture FROM #Numbers WHERE n <= 2000;
RAISERROR ('MARKETDATA_PROGRESS instrument fixtures created', 0, 1) WITH NOWAIT;

SELECT n, (n - 1) % 200 + 1 AS InstrumentId,
    CONVERT(date, DATEADD(day, (n - 1) / 200, CONVERT(date, '20230101'))) AS TimeStamp,
    CONVERT(decimal(19,6), 100.123456 + (n % 100) / 100.0) AS [Open],
    CONVERT(decimal(19,6), 102.123456 + (n % 100) / 100.0) AS High,
    CONVERT(decimal(19,6), 99.123456 + (n % 100) / 100.0) AS Low,
    CONVERT(decimal(19,6), 101.123456 + (n % 100) / 100.0) AS [Close],
    CONVERT(decimal(20,0), n * 100) AS Volume,
    CONVERT(decimal(20,0), NULL) AS OI
INTO #DailyFixture FROM #Numbers WHERE n <= @DailyRows;
RAISERROR ('MARKETDATA_PROGRESS daily fixtures created: %d rows', 0, 1, @DailyRows) WITH NOWAIT;

SELECT n, (n - 1) % 100 + 1 AS InstrumentId,
    CONVERT(varchar(16), CASE WHEN ((n - 1) / 100) % 2 = 0 THEN '5minute' ELSE '15minute' END) AS Interval,
    DATEADD(minute, 5 * ((n - 1) / 100), CONVERT(datetimeoffset(0), '2026-01-01T09:15:00+05:30')) AS TimeStamp,
    CONVERT(decimal(19,6), 100.123456 + (n % 100) / 100.0) AS [Open],
    CONVERT(decimal(19,6), 102.123456 + (n % 100) / 100.0) AS High,
    CONVERT(decimal(19,6), 99.123456 + (n % 100) / 100.0) AS Low,
    CONVERT(decimal(19,6), 101.123456 + (n % 100) / 100.0) AS [Close],
    CONVERT(decimal(20,0), n * 10) AS Volume,
    CONVERT(decimal(20,0), CASE WHEN n % 3 = 0 THEN n ELSE NULL END) AS OI
INTO #IntradayFixture FROM #Numbers WHERE n <= @IntradayRows;
RAISERROR ('MARKETDATA_PROGRESS intraday fixtures created: %d rows', 0, 1, @IntradayRows) WITH NOWAIT;

CREATE TABLE #Instruments (
    Id int IDENTITY NOT NULL PRIMARY KEY CLUSTERED, InstrumentToken bigint NOT NULL,
    ExchangeToken int NOT NULL, TradingSymbol nvarchar(128) NOT NULL, Name nvarchar(256) NOT NULL,
    LastPrice decimal(19,6) NOT NULL, Expiry date NULL, Strike decimal(19,6) NOT NULL,
    TickSize decimal(19,6) NOT NULL, LotSize int NOT NULL, InstrumentType nvarchar(32) NOT NULL,
    Segment nvarchar(32) NOT NULL, Exchange nvarchar(16) NOT NULL, IsActive bit NOT NULL
);
CREATE TABLE #Daily (
    Id int IDENTITY NOT NULL PRIMARY KEY CLUSTERED, InstrumentId int NOT NULL,
    Interval varchar(16) NOT NULL, TimeStamp date NOT NULL,
    [Open] decimal(19,6) NOT NULL, High decimal(19,6) NOT NULL, Low decimal(19,6) NOT NULL,
    [Close] decimal(19,6) NOT NULL, Volume decimal(20,0) NOT NULL, OI decimal(20,0) NULL,
    createdDateTime datetime2 NOT NULL
);
CREATE TABLE #Intraday (
    Id bigint IDENTITY NOT NULL PRIMARY KEY CLUSTERED, InstrumentId int NOT NULL,
    Interval varchar(16) NOT NULL, TimeStamp datetimeoffset(0) NOT NULL,
    [Open] decimal(19,6) NOT NULL, High decimal(19,6) NOT NULL, Low decimal(19,6) NOT NULL,
    [Close] decimal(19,6) NOT NULL, Volume decimal(20,0) NOT NULL, OI decimal(20,0) NULL,
    createdDateTime datetime2 NOT NULL
);
CREATE TABLE #InsertTimings (Phase varchar(32), TableName varchar(32), RowsInserted int, ElapsedMs bigint);
CREATE TABLE #IndexBuildTimings (IndexName varchar(100), ElapsedMs bigint);
RAISERROR ('MARKETDATA_PROGRESS target schemas created', 0, 1) WITH NOWAIT;

DECLARE @InsertSql nvarchar(max) = N'
-- Identical 5,000-row chunks in both phases bound insert-sort memory grants.
DECLARE @Started datetime2, @Rows int, @BatchStart int, @MaxFixtureRow int;
SET @Started = SYSUTCDATETIME();
INSERT #Instruments (InstrumentToken, ExchangeToken, TradingSymbol, Name, LastPrice, Expiry,
    Strike, TickSize, LotSize, InstrumentType, Segment, Exchange, IsActive)
SELECT InstrumentToken, n, TradingSymbol, Name, 100.123456, NULL, 0, 0.05, 1, ''EQ'', ''EQ'', Exchange, 1
FROM #InstrumentFixture;
SET @Rows = @@ROWCOUNT;
INSERT #InsertTimings VALUES (@Phase, ''Instruments'', @Rows, DATEDIFF_BIG(millisecond, @Started, SYSUTCDATETIME()));
RAISERROR (''MARKETDATA_PROGRESS %s instrument rows inserted'', 0, 1, @Phase) WITH NOWAIT;
SET @Started = SYSUTCDATETIME();
SET @Rows = 0;
SET @BatchStart = 1;
SELECT @MaxFixtureRow = MAX(n) FROM #DailyFixture;
WHILE @BatchStart <= @MaxFixtureRow
BEGIN
    INSERT #Daily (InstrumentId, Interval, TimeStamp, [Open], High, Low, [Close], Volume, OI, createdDateTime)
    SELECT InstrumentId, ''day'', TimeStamp, [Open], High, Low, [Close], Volume, OI, ''2026-01-01''
    FROM #DailyFixture WHERE n >= @BatchStart AND n < @BatchStart + 5000
    OPTION (RECOMPILE, MAXDOP 1);
    SET @Rows += @@ROWCOUNT;
    SET @BatchStart += 5000;
    IF @Rows % 50000 = 0
        RAISERROR (''MARKETDATA_PROGRESS %s daily inserted: %d rows'', 0, 1, @Phase, @Rows) WITH NOWAIT;
END;
INSERT #InsertTimings VALUES (@Phase, ''Daily'', @Rows, DATEDIFF_BIG(millisecond, @Started, SYSUTCDATETIME()));
RAISERROR (''MARKETDATA_PROGRESS %s daily rows inserted'', 0, 1, @Phase) WITH NOWAIT;
SET @Started = SYSUTCDATETIME();
SET @Rows = 0;
SET @BatchStart = 1;
SELECT @MaxFixtureRow = MAX(n) FROM #IntradayFixture;
WHILE @BatchStart <= @MaxFixtureRow
BEGIN
    INSERT #Intraday (InstrumentId, Interval, TimeStamp, [Open], High, Low, [Close], Volume, OI, createdDateTime)
    SELECT InstrumentId, Interval, TimeStamp, [Open], High, Low, [Close], Volume, OI, ''2026-01-01''
    FROM #IntradayFixture WHERE n >= @BatchStart AND n < @BatchStart + 5000
    OPTION (RECOMPILE, MAXDOP 1);
    SET @Rows += @@ROWCOUNT;
    SET @BatchStart += 5000;
    IF @Rows % 50000 = 0
        RAISERROR (''MARKETDATA_PROGRESS %s intraday inserted: %d rows'', 0, 1, @Phase, @Rows) WITH NOWAIT;
END;
INSERT #InsertTimings VALUES (@Phase, ''Intraday'', @Rows, DATEDIFF_BIG(millisecond, @Started, SYSUTCDATETIME()));
RAISERROR (''MARKETDATA_PROGRESS %s intraday rows inserted'', 0, 1, @Phase) WITH NOWAIT;';

-- Aggregate projections exercise covering columns without transferring thousands
-- of candles. The latest-date query separately exercises ordered token/date access.
DECLARE @ReadSql nvarchar(max) = N'
RAISERROR (''MARKETDATA_PROGRESS query: daily instrument/date range'', 0, 1) WITH NOWAIT;
SELECT COUNT_BIG(*) AS Candles, SUM([Open]) AS Opens, SUM(High) AS Highs, SUM(Low) AS Lows,
    SUM([Close]) AS Closes, SUM(Volume) AS Volume, SUM(OI) AS OI
FROM #Daily WHERE InstrumentId = 42 AND TimeStamp >= ''20230110'' AND TimeStamp < ''20230201'' OPTION (RECOMPILE);
RAISERROR (''MARKETDATA_PROGRESS query: daily market-wide date slice'', 0, 1) WITH NOWAIT;
SELECT COUNT_BIG(*) AS Candles, SUM([Open]) AS Opens, SUM(High) AS Highs, SUM(Low) AS Lows, SUM([Close]) AS Closes
FROM #Daily WHERE TimeStamp >= ''20230115'' AND TimeStamp < ''20230116'' OPTION (RECOMPILE);
RAISERROR (''MARKETDATA_PROGRESS query: daily latest instrument date'', 0, 1) WITH NOWAIT;
SELECT MAX(TimeStamp) AS LastDate FROM #Daily WHERE InstrumentId = 42 OPTION (RECOMPILE);
RAISERROR (''MARKETDATA_PROGRESS query: intraday instrument/interval/timestamp range'', 0, 1) WITH NOWAIT;
SELECT COUNT_BIG(*) AS Candles, SUM([Open]) AS Opens, SUM(High) AS Highs, SUM(Low) AS Lows,
    SUM([Close]) AS Closes, SUM(Volume) AS Volume, SUM(OI) AS OI
FROM #Intraday WHERE InstrumentId = 42 AND Interval = ''5minute''
    AND TimeStamp >= ''2026-01-01T09:15:00+05:30'' AND TimeStamp < ''2026-01-03T15:30:00+05:30'' OPTION (RECOMPILE);
RAISERROR (''MARKETDATA_PROGRESS query: instrument exchange/symbol lookup'', 0, 1) WITH NOWAIT;
SELECT Id FROM #Instruments WHERE Exchange = N''NSE'' AND TradingSymbol = N''TEST000021'' OPTION (RECOMPILE);
RAISERROR (''MARKETDATA_PROGRESS query: active provider token lookup'', 0, 1) WITH NOWAIT;
SELECT Id FROM #Instruments WHERE IsActive = 1 AND InstrumentToken = 100042 OPTION (RECOMPILE);';

DECLARE @Phase varchar(32) = 'Id PK only', @Pass int, @Started datetime2, @Progress nvarchar(200);
SET STATISTICS IO ON;
SET STATISTICS TIME ON;
EXEC sys.sp_executesql @InsertSql, N'@Phase varchar(32)', @Phase;
RAISERROR ('MARKETDATA_PROGRESS baseline insertion complete', 0, 1) WITH NOWAIT;
SET @Pass = 1;
WHILE @Pass <= 2
BEGIN
    SET @Progress = CONCAT('MARKETDATA_PROGRESS ', @Phase, ': query pass ', @Pass, CASE WHEN @Pass = 1 THEN ' (warmup)' ELSE ' (compare)' END);
    RAISERROR (@Progress, 0, 1) WITH NOWAIT;
    IF @IncludeXmlPlans = 1 AND @Pass = 2 SET STATISTICS XML ON;
    EXEC sys.sp_executesql @ReadSql;
    SET STATISTICS XML OFF;
    SET @Pass += 1;
END;

-- Build on populated fixtures; report one-time build cost separately from inserts.
RAISERROR ('MARKETDATA_PROGRESS building composite indexes', 0, 1) WITH NOWAIT;
SET @Started = SYSUTCDATETIME();
CREATE UNIQUE INDEX IX_Benchmark_Instruments_Exchange_Symbol ON #Instruments (Exchange, TradingSymbol);
INSERT #IndexBuildTimings VALUES ('Instruments(Exchange,TradingSymbol)', DATEDIFF_BIG(millisecond, @Started, SYSUTCDATETIME()));
SET @Started = SYSUTCDATETIME();
CREATE UNIQUE INDEX IX_Benchmark_Instruments_ActiveToken ON #Instruments (InstrumentToken) WHERE IsActive = 1;
INSERT #IndexBuildTimings VALUES ('Instruments(InstrumentToken) WHERE IsActive=1', DATEDIFF_BIG(millisecond, @Started, SYSUTCDATETIME()));
SET @Started = SYSUTCDATETIME();
CREATE UNIQUE INDEX IX_Benchmark_Daily_Instrument_Date ON #Daily (InstrumentId, TimeStamp)
    INCLUDE ([Open], High, Low, [Close], Volume, OI);
INSERT #IndexBuildTimings VALUES ('Daily(InstrumentId,TimeStamp) covering', DATEDIFF_BIG(millisecond, @Started, SYSUTCDATETIME()));
SET @Started = SYSUTCDATETIME();
CREATE INDEX IX_Benchmark_Daily_Date_Instrument ON #Daily (TimeStamp, InstrumentId)
    INCLUDE ([Open], High, Low, [Close]);
INSERT #IndexBuildTimings VALUES ('Daily(TimeStamp,InstrumentId) covering', DATEDIFF_BIG(millisecond, @Started, SYSUTCDATETIME()));
SET @Started = SYSUTCDATETIME();
CREATE UNIQUE INDEX IX_Benchmark_Intraday_Instrument_Interval_Time ON #Intraday (InstrumentId, Interval, TimeStamp)
    INCLUDE ([Open], High, Low, [Close], Volume, OI);
INSERT #IndexBuildTimings VALUES ('Intraday(InstrumentId,Interval,TimeStamp) covering', DATEDIFF_BIG(millisecond, @Started, SYSUTCDATETIME()));
RAISERROR ('MARKETDATA_PROGRESS composite indexes built', 0, 1) WITH NOWAIT;

-- Reinsert exactly the same fixtures into empty indexed tables to expose the
-- write cost of maintaining the extra indexes. No production caches are flushed.
TRUNCATE TABLE #Instruments;
TRUNCATE TABLE #Daily;
TRUNCATE TABLE #Intraday;
SET @Phase = 'Composite indexes';
EXEC sys.sp_executesql @InsertSql, N'@Phase varchar(32)', @Phase;
RAISERROR ('MARKETDATA_PROGRESS indexed reinsertion complete', 0, 1) WITH NOWAIT;
SET @Pass = 1;
WHILE @Pass <= 2
BEGIN
    SET @Progress = CONCAT('MARKETDATA_PROGRESS ', @Phase, ': query pass ', @Pass, CASE WHEN @Pass = 1 THEN ' (warmup)' ELSE ' (compare)' END);
    RAISERROR (@Progress, 0, 1) WITH NOWAIT;
    IF @IncludeXmlPlans = 1 AND @Pass = 2 SET STATISTICS XML ON;
    EXEC sys.sp_executesql @ReadSql;
    SET STATISTICS XML OFF;
    SET @Pass += 1;
END;
SET STATISTICS IO OFF;
SET STATISTICS TIME OFF;

SELECT Phase, TableName, RowsInserted, ElapsedMs FROM #InsertTimings ORDER BY TableName, Phase;
SELECT IndexName, ElapsedMs AS OneTimeBuildMs FROM #IndexBuildTimings;
-- Allocation-unit catalog views require no server performance DMV permission.
SELECT CASE p.object_id WHEN OBJECT_ID('tempdb..#Daily') THEN 'Daily'
        WHEN OBJECT_ID('tempdb..#Intraday') THEN 'Intraday' ELSE 'Instruments' END AS TableName,
    i.name AS IndexName, i.type_desc AS IndexType, MAX(p.rows) AS RowsInIndex,
    SUM(a.used_pages) * 8 AS UsedKB, SUM(a.total_pages) * 8 AS ReservedKB
FROM tempdb.sys.partitions p
JOIN tempdb.sys.indexes i ON i.object_id = p.object_id AND i.index_id = p.index_id
JOIN tempdb.sys.allocation_units a ON a.container_id = p.hobt_id AND a.type IN (1, 3)
WHERE p.object_id IN (OBJECT_ID('tempdb..#Daily'), OBJECT_ID('tempdb..#Intraday'), OBJECT_ID('tempdb..#Instruments'))
GROUP BY p.object_id, i.name, i.type_desc ORDER BY TableName, IndexName;

PRINT 'Compare warm-pass logical reads and plans first; elapsed time varies with load/cache. Extra index KB and indexed insertion ms are the tradeoff.';
PRINT 'Fixtures use synthetic calendar/timestamp sequences, not a certified trading calendar or realistic price distribution. No production tables were changed.';
DROP TABLE #Numbers, #InstrumentFixture, #DailyFixture, #IntradayFixture;
DROP TABLE #Instruments, #Daily, #Intraday, #InsertTimings, #IndexBuildTimings;
