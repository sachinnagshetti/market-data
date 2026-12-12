param([string]$ProjectRoot=(Split-Path -Parent $PSScriptRoot),[string]$ConnectionString='Server=RINAI\SQLEXPRESS;Database=MarketData;Integrated Security=True;TrustServerCertificate=True;Connect Timeout=10',[string]$BackupDirectory)
$ErrorActionPreference='Stop'
$taskRoot=[IO.Path]::GetFullPath($ProjectRoot)
if(-not $taskRoot.TrimEnd('\').Equals('D:\Dream Alpha\Market Data',[StringComparison]::OrdinalIgnoreCase)){throw 'Deployment must target the existing D: Market Data project.'}
if(-not $BackupDirectory){$BackupDirectory='E:\Dream Alpha\MarketData-AiReview-Backups'}
$taskBuilder=New-Object System.Data.SqlClient.SqlConnectionStringBuilder $ConnectionString
if(-not $taskBuilder.IntegratedSecurity -or $taskBuilder.InitialCatalog -ne 'MarketData'){throw 'Use Windows authentication to MarketData.'}
$taskWork=Join-Path $taskRoot '.work\ai-effort-deployment-20261212'
New-Item -ItemType Directory -Force -Path $taskWork | Out-Null
$taskReceipt=Join-Path $taskWork 'schema.json'
$taskSqlFile=Join-Path (Split-Path -Parent $PSScriptRoot) 'docs\sql\add-ai-model-effort-levels.sql'
$taskSql=Get-Content -LiteralPath $taskSqlFile -Raw
if($taskSql -match '(?im)\b(ALTER|DROP|DELETE|UPDATE|MERGE|TRUNCATE)\b'){throw 'Migration contains an unexpected legacy mutation.'}
$taskConnection=New-Object System.Data.SqlClient.SqlConnection $taskBuilder.ConnectionString
function Invoke-TaskScalar([string]$Sql){$taskCmd=$taskConnection.CreateCommand();try{$taskCmd.CommandTimeout=30;$taskCmd.CommandText=$Sql;$taskCmd.ExecuteScalar()}finally{$taskCmd.Dispose()}}
function Invoke-TaskRows([string]$Sql){$taskCmd=$taskConnection.CreateCommand();try{$taskCmd.CommandTimeout=30;$taskCmd.CommandText=$Sql;$taskAdapter=New-Object System.Data.SqlClient.SqlDataAdapter $taskCmd;$taskTable=New-Object System.Data.DataTable;[void]$taskAdapter.Fill($taskTable);$taskItems=@();foreach($taskRow in $taskTable.Rows){$taskItem=[ordered]@{};foreach($taskColumn in $taskTable.Columns){$taskValue=$taskRow[$taskColumn.ColumnName];$taskItem[$taskColumn.ColumnName]=if($taskValue -is [DBNull]){$null}else{$taskValue}};$taskItems+=,[pscustomobject]$taskItem};ConvertTo-Json -InputObject $taskItems -Depth 12 -Compress}finally{$taskCmd.Dispose()}}
$taskSchemaSql=@'
SELECT o.object_id,o.type,SCHEMA_NAME(o.schema_id) AS schema_name,o.name,
(SELECT c.column_id,c.name,c.user_type_id,c.max_length,c.precision,c.scale,c.is_nullable,c.collation_name,c.is_identity,c.is_computed,c.default_object_id FROM sys.columns c WHERE c.object_id=o.object_id ORDER BY c.column_id FOR JSON PATH) AS columns_json,
(SELECT i.index_id,i.name,i.type,i.is_unique,i.filter_definition,(SELECT ic.column_id,ic.key_ordinal,ic.is_descending_key,ic.is_included_column FROM sys.index_columns ic WHERE ic.object_id=i.object_id AND ic.index_id=i.index_id ORDER BY ic.index_column_id FOR JSON PATH) AS columns_json FROM sys.indexes i WHERE i.object_id=o.object_id ORDER BY i.index_id FOR JSON PATH) AS indexes_json,
OBJECT_DEFINITION(o.object_id) AS definition
FROM sys.objects o WHERE o.is_ms_shipped=0 AND o.name<>'ai_model_effort_levels' AND o.parent_object_id<>COALESCE(OBJECT_ID('dbo.ai_model_effort_levels'),-1)
ORDER BY o.object_id
'@
$taskState=[ordered]@{startedAtUtc=[DateTimeOffset]::UtcNow.ToString('o');migration='20261212131230_AddAiModelEffortLevels';status='started';sqlSha256=(Get-FileHash -LiteralPath $taskSqlFile -Algorithm SHA256).Hash;backup=$null;legacySchemaUnchanged=$false;providerRequests=0}
try{
 $taskConnection.Open()
 if((Invoke-TaskScalar "SELECT DATABASEPROPERTYEX(DB_NAME(),'Status')") -ne 'ONLINE'){throw 'MarketData must remain ONLINE.'}
 if((Invoke-TaskScalar "SELECT IS_MEMBER('db_owner')") -ne 1){throw 'Database-owner permission is required.'}
 if((Invoke-TaskScalar "SELECT COUNT(*) FROM sys.database_files WHERE physical_name NOT LIKE 'D:%'") -ne 0){throw 'Expected all existing database files on D:.'}
 $taskLegacyBefore=Invoke-TaskRows $taskSchemaSql
 $taskLegacyBefore | Set-Content -LiteralPath (Join-Path $taskWork 'legacy-schema-before.json') -Encoding UTF8
 $taskAlready=Invoke-TaskScalar "SELECT COUNT(*) FROM dbo.__EFMigrationsHistory WHERE MigrationId=N'20261212131230_AddAiModelEffortLevels'"
 if($taskAlready -eq 0){
  if((Invoke-TaskScalar "SELECT COALESCE(OBJECT_ID('dbo.ai_model_effort_levels'),0)") -ne 0){throw 'Untracked ai_model_effort_levels already exists; inspect schema before proceeding.'}
  if((Invoke-TaskScalar 'SELECT COUNT(*) FROM dbo.__EFMigrationsHistory') -ne 9){throw 'Unexpected starting migration history; no changes applied.'}
  $taskBackupRoot=if($BackupDirectory){[IO.Path]::GetFullPath($BackupDirectory)}else{Join-Path $taskRoot 'Data\SqlServer\Backups'}
  if(-not(Test-Path -LiteralPath $taskBackupRoot -PathType Container)){throw 'The backup directory must already exist and be writable by SQL Server.'}
  $taskBackup=Join-Path $taskBackupRoot ('MarketData-pre-ai-model-efforts-'+[DateTime]::UtcNow.ToString('yyyyMMddTHHmmssZ')+'.bak')
  if(Test-Path -LiteralPath $taskBackup){throw 'Backup path already exists.'}
  $taskState.backup=$taskBackup;$taskState.status='backing_up';$taskState | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $taskReceipt -Encoding UTF8
  $taskCmd=$taskConnection.CreateCommand();try{$taskCmd.CommandTimeout=1200;$taskCmd.CommandText="BACKUP DATABASE [MarketData] TO DISK=N'"+$taskBackup.Replace("'","''")+"' WITH COPY_ONLY, CHECKSUM, INIT;";[void]$taskCmd.ExecuteNonQuery()}finally{$taskCmd.Dispose()}
  $taskState.backupCompletedAtUtc=[DateTimeOffset]::UtcNow.ToString('o');$taskState.status='applying_additive_migration';$taskState | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $taskReceipt -Encoding UTF8
  $taskCmd=$taskConnection.CreateCommand();try{$taskCmd.CommandTimeout=60;$taskCmd.CommandText="SET XACT_ABORT ON;`n"+[regex]::Replace($taskSql,'(?im)^GO\s*$','');[void]$taskCmd.ExecuteNonQuery()}finally{$taskCmd.Dispose()}
 }
 $taskLegacyAfter=Invoke-TaskRows $taskSchemaSql
 $taskLegacyAfter | Set-Content -LiteralPath (Join-Path $taskWork 'legacy-schema-after.json') -Encoding UTF8
 $taskState.legacySchemaUnchanged=($taskLegacyBefore -ceq $taskLegacyAfter)
 if(-not $taskState.legacySchemaUnchanged){throw 'Legacy schema changed during deployment; inspect receipts.'}
 if((Invoke-TaskScalar "SELECT COUNT(*) FROM dbo.__EFMigrationsHistory WHERE MigrationId=N'20261212131230_AddAiModelEffortLevels'") -ne 1){throw 'Migration history readback failed.'}
 $taskState.effortRows=Invoke-TaskScalar 'SELECT COUNT_BIG(*) FROM dbo.ai_model_effort_levels'
 $taskState.columns=ConvertFrom-Json (Invoke-TaskRows "SELECT name,TYPE_NAME(user_type_id) AS type_name,max_length,is_nullable,collation_name FROM sys.columns WHERE object_id=OBJECT_ID('dbo.ai_model_effort_levels') ORDER BY column_id")
 $taskState.status='passed';$taskState.completedAtUtc=[DateTimeOffset]::UtcNow.ToString('o')
 $taskState | ConvertTo-Json -Depth 12 | Set-Content -LiteralPath $taskReceipt -Encoding UTF8
 Write-Output ('AI model effort schema verified; receipt: '+$taskReceipt)
}catch{$taskState.status='failed';$taskState.error=$_.Exception.Message;$taskState | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $taskReceipt -Encoding UTF8;throw}finally{$taskConnection.Dispose()}
