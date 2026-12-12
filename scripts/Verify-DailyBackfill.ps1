param(
    [string]$BatchDirectory,
    [string]$OutputPath,
    [string]$BackupReceiptPath,
    [string]$TestResultsDirectory,
    [switch]$SkipSql
)
# Read-only SQL and artifact verification. This writes only its JSON report.
# Run after acquisition stops; the shared OS lease also excludes another batch.
$ErrorActionPreference = 'Stop'
$taskScriptDirectory = if ($PSScriptRoot) { $PSScriptRoot } else { [IO.Path]::GetDirectoryName($MyInvocation.MyCommand.Path) }
if (-not $BatchDirectory) { $BatchDirectory=Join-Path $taskScriptDirectory '../Data/Backfills/daily-2025-12-05_2026-12-05' }
if (-not $OutputPath) { $OutputPath=Join-Path $taskScriptDirectory '../docs/verification/daily-20261205.json' }
if (-not $BackupReceiptPath) { $BackupReceiptPath=Join-Path $taskScriptDirectory '../Data/SqlServer/Backups/pre-daily-20261205.json' }
if (-not $TestResultsDirectory) { $TestResultsDirectory=Join-Path $taskScriptDirectory '../docs/verification/tests-20261205' }
function Read-SharedBytes([string]$Path) {
    $taskInput = [IO.File]::Open($Path, [IO.FileMode]::Open, [IO.FileAccess]::Read, ([IO.FileShare]::ReadWrite -bor [IO.FileShare]::Delete))
    try { $taskBuffer = New-Object IO.MemoryStream; try { $taskInput.CopyTo($taskBuffer); return ,$taskBuffer.ToArray() } finally { $taskBuffer.Dispose() } } finally { $taskInput.Dispose() }
}
function Read-Json([string]$Path) {
    # StreamReader detects UTF-8/UTF-16 BOMs without exposing U+FEFF to PS5's JSON
    # parser. Hashing deliberately remains over the original, unchanged bytes.
    $taskInput = [IO.File]::Open($Path, [IO.FileMode]::Open, [IO.FileAccess]::Read, ([IO.FileShare]::ReadWrite -bor [IO.FileShare]::Delete))
    $taskReader = [IO.StreamReader]::new($taskInput)
    try { $taskText = $taskReader.ReadToEnd() } finally { $taskReader.Dispose() }
    # Explicit expression return enumerates only the root JSON array once in PS5.
    return ($taskText | ConvertFrom-Json)
}
function Get-Hash([string]$Path) {
    $taskSha = [Security.Cryptography.SHA256]::Create()
    try { return ([BitConverter]::ToString($taskSha.ComputeHash((Read-SharedBytes $Path)))).Replace('-', '').ToLowerInvariant() } finally { $taskSha.Dispose() }
}
function Table-Rows($Table) {
    @($Table.Rows | ForEach-Object { $taskRow = [ordered]@{}; foreach ($taskColumn in $Table.Columns) { $taskValue = $_[$taskColumn.ColumnName]; $taskRow[$taskColumn.ColumnName] = if ($taskValue -is [DBNull]) { $null } else { $taskValue } }; [pscustomobject]$taskRow })
}
$taskBatch = [IO.Path]::GetFullPath($BatchDirectory).TrimEnd('\', '/')
$taskLeasePath = Join-Path $env:LOCALAPPDATA 'DreamAlpha/MarketData/.daily-backfill-acquisition.lock'
$null = New-Item -ItemType Directory -Path (Split-Path $taskLeasePath -Parent) -Force
$taskLease = [IO.File]::Open($taskLeasePath, [IO.FileMode]::OpenOrCreate, [IO.FileAccess]::ReadWrite, [IO.FileShare]::None)
try {
    $taskManifestPath = Join-Path $taskBatch 'manifest.json'; $taskStatusPath = Join-Path $taskBatch 'status.json'
    $taskManifest = Read-Json $taskManifestPath; $taskState = Read-Json $taskStatusPath
    if ($taskState.Status -notin @('completed', 'completed_with_review', 'completed_with_errors')) { throw 'The batch is not terminal. Wait for acquisition or resolve its paused/failed checkpoint first.' }
    if ($taskManifest.Producer -ne 'DreamAlpha.MarketData.DailyBackfill/v1' -or $taskManifest.Interval -ne 'day' -or $taskState.ManifestSha256 -ne (Get-Hash $taskManifestPath)) { throw 'The checkpoint manifest producer/hash/interval is invalid.' }
    $taskFrom = [DateTime]::ParseExact($taskManifest.From, 'yyyy-MM-dd', [Globalization.CultureInfo]::InvariantCulture)
    $taskTo = [DateTime]::ParseExact($taskManifest.To, 'yyyy-MM-dd', [Globalization.CultureInfo]::InvariantCulture)
    if ($taskFrom -gt $taskTo) { throw 'The frozen date bounds are invalid.' }
    $taskUniversePath = $taskManifest.UniversePath; $taskUniverse = @(Read-Json $taskUniversePath)
    $taskUniverseReceipt = Read-Json ($taskUniversePath + '.manifest.json')
    if ((Get-Hash $taskUniversePath) -ne $taskManifest.UniverseSha256 -or (Get-Hash ($taskUniversePath + '.manifest.json')) -ne $taskManifest.UniverseReceiptSha256 -or
        $taskUniverseReceipt.producer -notin @('DreamAlpha.MarketData.CompanyUniverseExporter/v1','DreamAlpha.MarketData.CompanyIdentitySupplementExporter/v1') -or $taskUniverseReceipt.output_sha256 -ne $taskManifest.UniverseSha256 -or
        (Get-Hash ($taskUniversePath + '.review.json')) -ne $taskUniverseReceipt.review_sha256) { throw 'The frozen company universe or its attributed receipt/review has changed.' }
    $taskMembers = @($taskManifest.Members); $taskItems = @($taskState.Items)
    if ($taskMembers.Count -ne $taskUniverse.Count -or $taskMembers.Count -ne $taskItems.Count -or
        @($taskMembers.Instrument.instrument_id | Select-Object -Unique).Count -ne $taskMembers.Count) { throw 'Manifest, company universe and checkpoint membership do not agree.' }
    $taskItemById = @{}; $taskCompleted = @('completed', 'completed_empty', 'completed_short_history')
    for ($taskI = 0; $taskI -lt $taskMembers.Count; $taskI++) {
        $taskMember = $taskMembers[$taskI]; $taskCompany = $taskUniverse[$taskI]; $taskItem = $taskItems[$taskI]
        if ($taskItem.InstrumentId -ne $taskMember.Instrument.instrument_id) { throw 'The checkpoint instrument order changed.' }
        foreach ($taskField in @('instrument_id','instrument_token','exchange_token','exchange','symbol','isin','lot_size','tick_size')) {
            if ($taskMember.Instrument.$taskField -cne $taskCompany.$taskField) { throw "Frozen universe field changed: $taskField." }
        }
        if ($taskCompany.backfill_eligible -isnot [bool] -or $taskMember.SourceEligible -ne $taskCompany.backfill_eligible -or $taskMember.SourceReviewReason -cne $taskCompany.backfill_review_reason) { throw 'Frozen source eligibility changed.' }
        if ($taskItem.Status -in $taskCompleted) {
            if (-not $taskMember.SourceEligible -or -not $taskItem.VerifiedAtUtc -or $taskItem.CandleSha256 -notmatch '^[0-9a-f]{64}$' -or $taskItem.ReceiptSha256 -notmatch '^[0-9a-f]{64}$' -or
                -not $taskItem.ReceiptPath -or -not [IO.Path]::GetFullPath($taskItem.ReceiptPath).StartsWith($taskBatch + '\', [StringComparison]::OrdinalIgnoreCase) -or -not [IO.File]::Exists($taskItem.ReceiptPath)) { throw 'A completed stock lacks its verified, batch-owned parsed-candle receipt.' }
        }
        $taskItemById[[int]$taskItem.InstrumentId] = $taskItem
    }
    $taskIssues = New-Object 'System.Collections.Generic.List[string]'
    $taskNonterminal = @($taskItems | Where-Object Status -notin ($taskCompleted + @('identity_review','fetch_failed','persistence_failed','verification_failed')))
    if ($taskNonterminal.Count) { $taskIssues.Add('A terminal batch contains pending/in-progress/unknown stock statuses.') }
    $taskFailureItems = @($taskItems | Where-Object Status -in @('fetch_failed','persistence_failed','verification_failed'))
    if ($taskFailureItems.Count) { $taskIssues.Add('The completed batch retains failed stock windows; see stock outcome counts.') }

    $taskSql = $null
    if (-not $SkipSql) {
        $taskConnectionString = $env:MARKETDATA_CONNECTION_STRING
        if (-not $taskConnectionString) { $taskConnectionString = 'Server=.\SQLEXPRESS;Database=MarketData;Integrated Security=True;TrustServerCertificate=True;Connect Timeout=5' }
        $taskBuilder = New-Object System.Data.SqlClient.SqlConnectionStringBuilder $taskConnectionString
        if ($taskBuilder.InitialCatalog -ne 'MarketData') { throw 'Verification only targets MarketData.' }
        $taskBuilder['Connect Timeout'] = [Math]::Max(30, [int]$taskBuilder['Connect Timeout'])
        $taskConnection = New-Object System.Data.SqlClient.SqlConnection $taskBuilder.ConnectionString
        try {
            $taskConnection.Open(); $taskCommand = $taskConnection.CreateCommand(); $taskCommand.CommandTimeout = 180
            $taskCommand.CommandText = "SELECT CONVERT(nvarchar(128), SERVERPROPERTY('ServerName'))"
            if ($taskCommand.ExecuteScalar() -ne 'RINAI\SQLEXPRESS') { throw 'Unexpected SQL Server instance.' }
            $taskCommand.CommandText = @'
SET NOCOUNT ON;
;WITH Members AS (SELECT CONVERT(int,[value]) AS InstrumentId FROM OPENJSON(@Ids))
SELECT m.InstrumentId, COUNT_BIG(d.Id) AS SelectedRowsAllDates,
 COUNT_BIG(CASE WHEN d.TimeStamp BETWEEN @From AND @To THEN d.Id END) AS ScopedRows,
 MIN(CASE WHEN d.TimeStamp BETWEEN @From AND @To THEN CONVERT(varchar(10),d.TimeStamp,23) END) AS FirstDate,
 MAX(CASE WHEN d.TimeStamp BETWEEN @From AND @To THEN CONVERT(varchar(10),d.TimeStamp,23) END) AS LastDate,
 SUM(CONVERT(bigint,CASE WHEN d.Id IS NOT NULL AND d.TimeStamp NOT BETWEEN @From AND @To THEN 1 ELSE 0 END)) AS RowsOutsideRange,
 SUM(CONVERT(bigint,CASE WHEN d.TimeStamp BETWEEN @From AND @To AND (d.Interval IS NULL OR d.Interval<>'day') THEN 1 ELSE 0 END)) AS InvalidIntervalRows,
 SUM(CONVERT(bigint,CASE WHEN d.TimeStamp BETWEEN @From AND @To AND (d.[Open] IS NULL OR d.High IS NULL OR d.Low IS NULL OR d.[Close] IS NULL OR d.Volume IS NULL OR d.Low<0 OR d.Low>d.High OR d.[Open]<d.Low OR d.[Open]>d.High OR d.[Close]<d.Low OR d.[Close]>d.High) THEN 1 ELSE 0 END)) AS InvalidOhlcRows,
 SUM(CONVERT(bigint,CASE WHEN d.TimeStamp BETWEEN @From AND @To AND (d.Volume<0 OR d.Volume>18446744073709551615 OR d.Volume<>FLOOR(d.Volume) OR d.OI<0 OR d.OI>18446744073709551615 OR d.OI<>FLOOR(d.OI)) THEN 1 ELSE 0 END)) AS InvalidVolumeOiRows,
 SUM(CONVERT(bigint,CASE WHEN d.TimeStamp BETWEEN @From AND @To AND (ABS(d.[Open])>9999999999999.999999 OR ABS(d.High)>9999999999999.999999 OR ABS(d.Low)>9999999999999.999999 OR ABS(d.[Close])>9999999999999.999999 OR d.[Open]<>ROUND(d.[Open],6) OR d.High<>ROUND(d.High,6) OR d.Low<>ROUND(d.Low,6) OR d.[Close]<>ROUND(d.[Close],6)) THEN 1 ELSE 0 END)) AS InvalidPricePrecisionRows,
 COUNT_BIG(CASE WHEN d.TimeStamp BETWEEN @From AND @To AND d.OI IS NULL THEN d.Id END) AS NullOiRows,
 COUNT_BIG(CASE WHEN d.TimeStamp BETWEEN @From AND @To AND d.OI IS NOT NULL THEN d.Id END) AS NonNullOiRows
FROM Members m LEFT JOIN dbo.StocksHistoricalData d ON d.InstrumentId=m.InstrumentId
GROUP BY m.InstrumentId ORDER BY m.InstrumentId OPTION(MAXDOP 1);
;WITH Members AS (SELECT CONVERT(int,[value]) AS InstrumentId FROM OPENJSON(@Ids)), Duplicates AS
(SELECT d.InstrumentId,d.TimeStamp FROM dbo.StocksHistoricalData d JOIN Members m ON m.InstrumentId=d.InstrumentId WHERE d.TimeStamp BETWEEN @From AND @To GROUP BY d.InstrumentId,d.TimeStamp HAVING COUNT_BIG(*)>1)
SELECT (SELECT COUNT_BIG(*) FROM Duplicates) AS DuplicateGroups,(SELECT COUNT_BIG(*) FROM dbo.StocksIntradayData) AS TotalIntradayRows;
SELECT DB_NAME() AS DatabaseName,name,physical_name,type_desc,size*8.0/1024 AS SizeMiB FROM sys.database_files;
SELECT t.name AS TableName,c.name AS ColumnName,ty.name AS SqlType,c.max_length AS MaxLength,c.precision AS [Precision],c.scale AS Scale,c.is_nullable AS IsNullable
FROM sys.tables t JOIN sys.schemas s ON s.schema_id=t.schema_id JOIN sys.columns c ON c.object_id=t.object_id JOIN sys.types ty ON ty.user_type_id=c.user_type_id
WHERE s.name='dbo' AND t.name IN('StocksHistoricalData','StocksIntradayData','KiteInstruments') ORDER BY t.name,c.column_id;
SELECT OBJECT_NAME(f.parent_object_id) AS TableName,f.name AS ForeignKeyName,OBJECT_SCHEMA_NAME(f.referenced_object_id) AS ReferencedSchema,OBJECT_NAME(f.referenced_object_id) AS ReferencedTable,
 c.name AS ColumnName,rc.name AS ReferencedColumn,f.is_disabled AS IsDisabled,f.is_not_trusted AS IsNotTrusted,f.delete_referential_action_desc AS DeleteAction
FROM sys.foreign_keys f JOIN sys.foreign_key_columns fc ON fc.constraint_object_id=f.object_id JOIN sys.columns c ON c.object_id=f.parent_object_id AND c.column_id=fc.parent_column_id JOIN sys.columns rc ON rc.object_id=f.referenced_object_id AND rc.column_id=fc.referenced_column_id
WHERE f.parent_object_id IN(OBJECT_ID('dbo.StocksHistoricalData'),OBJECT_ID('dbo.StocksIntradayData'));
SELECT t.name AS TableName,i.name AS IndexName,i.is_unique AS IsUnique,i.is_disabled AS IsDisabled,COALESCE(i.filter_definition,'') AS FilterDefinition,
 c.name AS ColumnName,CONVERT(int,ic.key_ordinal) AS KeyOrdinal,ic.is_included_column AS IsIncluded
FROM sys.tables t JOIN sys.schemas s ON s.schema_id=t.schema_id JOIN sys.indexes i ON i.object_id=t.object_id JOIN sys.index_columns ic ON ic.object_id=i.object_id AND ic.index_id=i.index_id JOIN sys.columns c ON c.object_id=ic.object_id AND c.column_id=ic.column_id
WHERE s.name='dbo' AND t.name IN('StocksHistoricalData','StocksIntradayData','KiteInstruments');
SELECT t.name AS TableName,i.name AS IndexName,SUM(a.used_pages)*8.0/1024 AS UsedMiB,SUM(a.total_pages)*8.0/1024 AS ReservedMiB
FROM sys.tables t JOIN sys.schemas s ON s.schema_id=t.schema_id JOIN sys.indexes i ON i.object_id=t.object_id JOIN sys.partitions p ON p.object_id=i.object_id AND p.index_id=i.index_id JOIN sys.allocation_units a ON a.container_id=p.hobt_id AND a.type IN(1,3)
WHERE s.name='dbo' AND t.name IN('StocksHistoricalData','StocksIntradayData','KiteInstruments') GROUP BY t.name,i.name;
SELECT name AS DatabaseName,is_auto_close_on AS AutoCloseOn,is_auto_shrink_on AS AutoShrinkOn FROM sys.databases WHERE name=DB_NAME();
SELECT OBJECT_NAME(parent_object_id) AS TableName,name AS ConstraintName,is_disabled AS IsDisabled,is_not_trusted AS IsNotTrusted,definition AS Definition
FROM sys.check_constraints WHERE parent_object_id IN(OBJECT_ID('dbo.StocksHistoricalData'),OBJECT_ID('dbo.StocksIntradayData'));
'@
            $null = $taskCommand.Parameters.Add('@Ids', [Data.SqlDbType]::NVarChar, -1)
            $taskCommand.Parameters['@Ids'].Value = ConvertTo-Json -InputObject @($taskMembers | ForEach-Object { [int]$_.Instrument.instrument_id }) -Compress
            $null = $taskCommand.Parameters.Add('@From', [Data.SqlDbType]::Date); $taskCommand.Parameters['@From'].Value = $taskFrom
            $null = $taskCommand.Parameters.Add('@To', [Data.SqlDbType]::Date); $taskCommand.Parameters['@To'].Value = $taskTo
            $taskData = New-Object Data.DataSet; $taskAdapter = New-Object Data.SqlClient.SqlDataAdapter $taskCommand
            try {
                $null = $taskAdapter.Fill($taskData)
                $taskAggregate = @(Table-Rows $taskData.Tables[0]); $taskCounts = @(Table-Rows $taskData.Tables[1])[0]
                $taskFiles = @(Table-Rows $taskData.Tables[2]); $taskColumns = @(Table-Rows $taskData.Tables[3]); $taskForeignKeys = @(Table-Rows $taskData.Tables[4])
                $taskIndexColumns = @(Table-Rows $taskData.Tables[5]); $taskSizes = @(Table-Rows $taskData.Tables[6])
                $taskDatabaseOptions = @(Table-Rows $taskData.Tables[7])[0]; $taskChecks = @(Table-Rows $taskData.Tables[8])
            } finally { $taskAdapter.Dispose(); $taskData.Dispose() }
        } finally { $taskConnection.Dispose() }
        $taskMismatches = @(); $taskVerifiedRows = [long]0
        foreach ($taskRow in $taskAggregate) {
            $taskItem = $taskItemById[[int]$taskRow.InstrumentId]
            if ($taskItem.Status -in $taskCompleted) {
                if ([long]$taskRow.ScopedRows -ne [long]$taskItem.Candles -or [string]$taskRow.FirstDate -cne [string]$taskItem.FirstDate -or [string]$taskRow.LastDate -cne [string]$taskItem.LastDate) { $taskMismatches += [pscustomobject]@{ InstrumentId=$taskRow.InstrumentId; Status=$taskItem.Status; ExpectedRows=$taskItem.Candles; ActualRows=$taskRow.ScopedRows; ExpectedFirst=$taskItem.FirstDate; ActualFirst=$taskRow.FirstDate; ExpectedLast=$taskItem.LastDate; ActualLast=$taskRow.LastDate } }
                $taskVerifiedRows += [long]$taskRow.ScopedRows
            }
        }
        if ($taskMismatches.Count) { $taskIssues.Add('Completed-stock SQL counts or first/last dates disagree with checkpoints.') }
        if ($taskDatabaseOptions.AutoCloseOn) { $taskIssues.Add('MarketData AUTO_CLOSE must remain OFF for frequent historical queries.') }
        foreach ($taskCheckName in @('CK_StocksHistoricalData_Interval','CK_StocksIntradayData_Interval')) {
            $taskCheck=@($taskChecks | Where-Object ConstraintName -eq $taskCheckName)
            if($taskCheck.Count -ne 1 -or $taskCheck[0].IsDisabled -or $taskCheck[0].IsNotTrusted){$taskIssues.Add("The required interval check is missing, disabled or untrusted: $taskCheckName.")}
        }
        foreach ($taskMetric in @('InvalidIntervalRows','InvalidOhlcRows','InvalidVolumeOiRows','InvalidPricePrecisionRows')) { if (($taskAggregate | Measure-Object $taskMetric -Sum).Sum -gt 0) { $taskIssues.Add("Scoped SQL validation failed: $taskMetric.") } }
        if ($taskCounts.DuplicateGroups -ne 0) { $taskIssues.Add('Duplicate instrument/trading-date groups exist in scope.') }
        if ($taskCounts.TotalIntradayRows -ne 0) { $taskIssues.Add('Intraday rows exist; this daily-only task expected the separate intraday table to remain empty.') }
        if (@($taskFiles | Where-Object { -not $_.physical_name.StartsWith('D:\Dream Alpha\Market Data\Data\SqlServer\', [StringComparison]::OrdinalIgnoreCase) }).Count) { $taskIssues.Add('Database files are outside the selected D: SQL Server directory.') }
        foreach ($taskTable in @('StocksHistoricalData','StocksIntradayData')) {
            $taskFk = @($taskForeignKeys | Where-Object { $_.TableName -eq $taskTable -and $_.ReferencedSchema -eq 'dbo' -and $_.ReferencedTable -eq 'KiteInstruments' -and $_.ColumnName -eq 'InstrumentId' -and $_.ReferencedColumn -eq 'Id' })
            if ($taskFk.Count -ne 1 -or $taskFk[0].IsDisabled -or $taskFk[0].IsNotTrusted -or $taskFk[0].DeleteAction -ne 'NO_ACTION') { $taskIssues.Add("Missing, untrusted, disabled or cascading instrument FK: $taskTable.") }
            foreach ($taskPrice in @('Open','High','Low','Close','Volume','OI')) {
                $taskColumn = @($taskColumns | Where-Object { $_.TableName -eq $taskTable -and $_.ColumnName -eq $taskPrice })
                $taskExpectedPrecision = if ($taskPrice -in @('Volume','OI')) { 20 } else { 19 }; $taskExpectedScale = if ($taskPrice -in @('Volume','OI')) { 0 } else { 6 }
                if ($taskColumn.Count -ne 1 -or $taskColumn[0].SqlType -ne 'decimal' -or $taskColumn[0].Precision -ne $taskExpectedPrecision -or $taskColumn[0].Scale -ne $taskExpectedScale -or $taskColumn[0].IsNullable -ne ($taskPrice -eq 'OI')) { $taskIssues.Add("Unexpected numeric SQL type/nullability: $taskTable.$taskPrice.") }
            }
            $taskTimestamp = @($taskColumns | Where-Object { $_.TableName -eq $taskTable -and $_.ColumnName -eq 'TimeStamp' })
            $taskTimestampType = if ($taskTable -eq 'StocksHistoricalData') { 'date' } else { 'datetimeoffset' }
            if ($taskTimestamp.Count -ne 1 -or $taskTimestamp[0].SqlType -ne $taskTimestampType -or $taskTimestamp[0].IsNullable -or ($taskTimestampType -eq 'datetimeoffset' -and $taskTimestamp[0].Scale -ne 0)) { $taskIssues.Add("Unexpected timestamp type/nullability: $taskTable.") }
        }
        $taskIndexes = @($taskIndexColumns | Group-Object TableName,IndexName | ForEach-Object {
            $taskGroup=$_.Group; $taskFirst=$taskGroup[0]; $taskSize=@($taskSizes | Where-Object { $_.TableName -eq $taskFirst.TableName -and $_.IndexName -eq $taskFirst.IndexName })[0]
            [pscustomobject]@{ Table=$taskFirst.TableName; Name=$taskFirst.IndexName; Unique=$taskFirst.IsUnique; Disabled=$taskFirst.IsDisabled; Filter=$taskFirst.FilterDefinition; Keys=@($taskGroup | Where-Object { -not $_.IsIncluded -and $_.KeyOrdinal -gt 0 } | Sort-Object KeyOrdinal | ForEach-Object ColumnName); Includes=@($taskGroup | Where-Object IsIncluded | ForEach-Object ColumnName); UsedMiB=$taskSize.UsedMiB; ReservedMiB=$taskSize.ReservedMiB }
        })
        foreach ($taskExpected in @(
            @('StocksHistoricalData','InstrumentId,TimeStamp','Open,High,Low,Close,Volume,OI',$true), @('StocksHistoricalData','TimeStamp,InstrumentId','Open,High,Low,Close',$false),
            @('StocksIntradayData','InstrumentId,Interval,TimeStamp','Open,High,Low,Close,Volume,OI',$true), @('KiteInstruments','Exchange,TradingSymbol','',$true), @('KiteInstruments','InstrumentToken','',$true))) {
            $taskMatch = @($taskIndexes | Where-Object { $_.Table -eq $taskExpected[0] -and ($_.Keys -join ',') -eq $taskExpected[1] })
            if ($taskMatch.Count -ne 1 -or $taskMatch[0].Disabled -or $taskMatch[0].Unique -ne $taskExpected[3] -or (($taskMatch[0].Includes | Sort-Object) -join ',') -ne (($taskExpected[2].Split(',',[StringSplitOptions]::RemoveEmptyEntries) | Sort-Object) -join ',')) { $taskIssues.Add("Expected covering index missing or changed: $($taskExpected[0])($($taskExpected[1])).") }
            elseif ($taskExpected[1] -eq 'InstrumentToken' -and ($taskMatch[0].Filter -replace '[\[\]\s()]','') -ne 'IsActive=1') { $taskIssues.Add('The active-token unique index filter changed.') }
        }
        $taskSql = [pscustomobject]@{ Server='RINAI\SQLEXPRESS'; Database='MarketData'; From=$taskManifest.From; To=$taskManifest.To; CompletedRows=$taskVerifiedRows; ScopedStocks=$taskAggregate.Count; Duplicates=$taskCounts.DuplicateGroups; IntradayRows=$taskCounts.TotalIntradayRows; Mismatches=$taskMismatches; Aggregates=$taskAggregate; Files=$taskFiles; Columns=$taskColumns; ForeignKeys=$taskForeignKeys; Indexes=$taskIndexes; DatabaseOptions=$taskDatabaseOptions; CheckConstraints=$taskChecks; RowHashVerification='Batch per-stock source/SQL hashes are retained. This verifier independently checks SQL aggregates, not every candle value/hash.' }
    }
    $taskBackup = Read-Json $BackupReceiptPath
    $taskBackupInfo = Get-Item -LiteralPath $taskBackup.path
    if ($taskBackupInfo.Length -ne [long]$taskBackup.bytes) { $taskIssues.Add('Native backup file size differs from its receipt.') }
    $taskBackupEvidence = [pscustomobject]@{ Receipt=$BackupReceiptPath; ReceiptSha256=(Get-Hash $BackupReceiptPath); Status=$taskBackup.status; Path=$taskBackup.path; Bytes=$taskBackupInfo.Length; RestoreVerifyStatus=$taskBackup.restore_verify_status; RecordedAtUtc=$taskBackup.recorded_at_utc }
    $taskTestFiles=@(); $taskLatestTests=@{}
    foreach ($taskTrxPath in @(Get-ChildItem -LiteralPath $TestResultsDirectory -Filter '*.trx' -File)) {
        $taskTrx = New-Object Xml.XmlDocument
        # Let the XML reader decode its BOM/declaration. LoadXml(UTF8.GetString(...))
        # treats a decoded leading U+FEFF as invalid text on Windows PowerShell.
        $taskTrxStream = [IO.MemoryStream]::new([byte[]](Read-SharedBytes $taskTrxPath.FullName))
        try { $taskTrx.Load($taskTrxStream) } finally { $taskTrxStream.Dispose() }
        $taskCounters=$taskTrx.SelectSingleNode('//*[local-name()="Counters"]'); $taskDefinitions=@{}
        foreach ($taskDefinition in $taskTrx.SelectNodes('//*[local-name()="UnitTest"]')) { $taskMethod=$taskDefinition.SelectSingleNode('*[local-name()="TestMethod"]'); $taskDefinitions[$taskDefinition.id]=$taskMethod.className+'.'+$taskMethod.name }
        foreach ($taskResult in $taskTrx.SelectNodes('//*[local-name()="UnitTestResult"]')) {
            $taskKey=$taskDefinitions[$taskResult.testId]+'|'+$taskResult.testName; $taskEnd=[DateTimeOffset]::Parse($taskResult.endTime)
            if (-not $taskLatestTests.ContainsKey($taskKey) -or $taskEnd -gt $taskLatestTests[$taskKey].End) { $taskLatestTests[$taskKey]=[pscustomobject]@{ End=$taskEnd; Outcome=$taskResult.outcome; Method=$taskDefinitions[$taskResult.testId] } }
        }
        $taskTestFiles += [pscustomobject]@{ File=$taskTrxPath.FullName; Sha256=(Get-Hash $taskTrxPath.FullName); Total=[int]$taskCounters.total; Passed=[int]$taskCounters.passed; Failed=[int]$taskCounters.failed; NotExecuted=[int]$taskCounters.notExecuted }
    }
    $taskOutcomes=@($taskLatestTests.Values | Group-Object Outcome | ForEach-Object { [pscustomobject]@{ Outcome=$_.Name; Count=$_.Count } })
    if (@($taskLatestTests.Values | Where-Object Outcome -eq 'Failed').Count -gt 0) { $taskIssues.Add('Latest distinct TRX test outcomes include failures.') }
    if (-not $taskTestFiles.Count) { $taskIssues.Add('No test-result TRX evidence was found.') }
    $taskDrive=New-Object IO.DriveInfo 'D'
    $taskReport=[pscustomobject]@{
        Producer='DreamAlpha.MarketData.DailyBackfillVerification/v1'; VerifiedAtUtc=[DateTimeOffset]::UtcNow.ToString('o'); Status=$(if($taskIssues.Count){'failed'}elseif($SkipSql){'artifacts_only'}else{'passed'});
        BatchDirectory=$taskBatch; BatchStatus=$taskState.Status; ManifestSha256=(Get-Hash $taskManifestPath); UniverseSha256=$taskManifest.UniverseSha256;
        Membership=$taskMembers.Count; Outcomes=@($taskItems | Group-Object Status | ForEach-Object { [pscustomobject]@{ Status=$_.Name; Count=$_.Count } });
        CoverageNote='Source-returned dates only; holidays, listing age and missing source sessions are not inferred. No values were fabricated.';
        SqlVerificationPerformed=(-not $SkipSql); Sql=$taskSql; DiskD=[pscustomobject]@{ Format=$taskDrive.DriveFormat; TotalBytes=$taskDrive.TotalSize; AvailableBytes=$taskDrive.AvailableFreeSpace };
        NativeBackup=$taskBackupEvidence; Tests=[pscustomobject]@{ DistinctLatestTests=$taskLatestTests.Count; Outcomes=$taskOutcomes; Files=$taskTestFiles }; Issues=@($taskIssues)
    }
    $taskReportPath=[IO.Path]::GetFullPath($OutputPath); $null=New-Item -ItemType Directory -Path (Split-Path $taskReportPath -Parent) -Force
    $taskTemporary=$taskReportPath+'.'+[Guid]::NewGuid().ToString('N')+'.tmp'
    try {
        [IO.File]::WriteAllText($taskTemporary,($taskReport | ConvertTo-Json -Depth 12),(New-Object Text.UTF8Encoding $false))
        if ([IO.File]::Exists($taskReportPath)) { [IO.File]::Replace($taskTemporary,$taskReportPath,[System.Management.Automation.Language.NullString]::Value) } else { [IO.File]::Move($taskTemporary,$taskReportPath) }
    } finally { if ([IO.File]::Exists($taskTemporary)) { [IO.File]::Delete($taskTemporary) } }
    Write-Output "Daily backfill verification $($taskReport.Status): $taskReportPath"
    if ($taskIssues.Count) { exit 1 }
} finally { $taskLease.Dispose() }
