param(
    [Parameter(Mandatory=$true)][string]$ApplicationDll,
    [Parameter(Mandatory=$true)][string]$ExpectedMigrationId,
    [Parameter(Mandatory=$true)][string]$WorkDirectory
)
# One additive, explicitly requested deployment. No acquisition or database creation.
$ErrorActionPreference = 'Stop'
$taskRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$ApplicationDll = [IO.Path]::GetFullPath($ApplicationDll)
$WorkDirectory = [IO.Path]::GetFullPath($WorkDirectory)
foreach ($taskPath in @($ApplicationDll,$WorkDirectory)) {
    if (-not $taskPath.StartsWith($taskRoot.TrimEnd('\')+'\',[StringComparison]::OrdinalIgnoreCase)) { throw 'Deployment paths must remain inside the Market Data project.' }
}
if (-not [IO.File]::Exists($ApplicationDll)) { throw 'The reviewed application DLL is missing.' }
if (Test-Path -LiteralPath $WorkDirectory) { throw 'Deployment evidence already exists; inspect it rather than overwriting it.' }
if ($ExpectedMigrationId -notmatch '^\d{14}_AnnouncementSchema$') { throw 'Unexpected announcement migration identity.' }
$null = New-Item -ItemType Directory -Path $WorkDirectory
$taskApplicationHash = (Get-FileHash -LiteralPath $ApplicationDll -Algorithm SHA256).Hash.ToLowerInvariant()
$taskRunner = Join-Path $PSScriptRoot 'Invoke-MarketDataSql.ps1'
$taskInspection = Join-Path $PSScriptRoot 'Inspect-AnnouncementSchema.sql'
function Read-DeploymentJson([string]$Path) {
    $taskStream = [IO.File]::Open($Path,[IO.FileMode]::Open,[IO.FileAccess]::Read,([IO.FileShare]::ReadWrite -bor [IO.FileShare]::Delete))
    $taskReader = [IO.StreamReader]::new($taskStream)
    try { $taskText = $taskReader.ReadToEnd() } finally { $taskReader.Dispose() }
    return ($taskText | ConvertFrom-Json)
}
function Save-DeploymentJson([string]$Path,$Value) {
    [IO.File]::WriteAllText($Path,($Value | ConvertTo-Json -Depth 16),[Text.UTF8Encoding]::new($false))
}
function Get-TextHash([string]$Value) {
    $taskHasher = [Security.Cryptography.SHA256]::Create()
    try { ([BitConverter]::ToString($taskHasher.ComputeHash([Text.Encoding]::UTF8.GetBytes($Value)))).Replace('-','').ToLowerInvariant() } finally { $taskHasher.Dispose() }
}
function Get-LegacyFingerprint($Snapshot) {
    # Ordered results include row counts and SQL checksums plus all old column,
    # FK, check-constraint and index definitions. The SQL row checksum is not a
    # cryptographic row-by-row equality proof; the native backup is retained too.
    $taskLegacy = @($Snapshot.Results | Select-Object -Skip 1 -First 5)
    return Get-TextHash (ConvertTo-Json -InputObject $taskLegacy -Depth 14 -Compress)
}
function Get-DeploymentSnapshot([string]$Name) {
    $taskPrefix = Join-Path $WorkDirectory $Name
    $null = & $taskRunner -SqlPath $taskInspection -ReportPrefix $taskPrefix
    $taskSnapshot = Read-DeploymentJson ($taskPrefix+'.json')
    if (@($taskSnapshot.Results).Count -ne 13) { throw 'The schema inspector did not return all thirteen expected result sets.' }
    return $taskSnapshot
}
function Invoke-ReviewedMigration([string]$Name) {
    if ((Get-FileHash -LiteralPath $ApplicationDll -Algorithm SHA256).Hash.ToLowerInvariant() -ne $script:taskApplicationHash) { throw 'The reviewed migration binary changed.' }
    $taskDotnet = Join-Path $env:LOCALAPPDATA 'DreamAlpha/dotnet/dotnet.exe'
    $taskChild = Start-Process -FilePath $taskDotnet -ArgumentList @(('"'+$ApplicationDll+'"'),'--migrate') -WorkingDirectory $script:taskRoot -WindowStyle Hidden -RedirectStandardOutput (Join-Path $WorkDirectory ($Name+'.stdout.log')) -RedirectStandardError (Join-Path $WorkDirectory ($Name+'.stderr.log')) -PassThru
    $null = $taskChild.Handle
    $taskChild.WaitForExit()
    if ($null -eq $taskChild.ExitCode -or $taskChild.ExitCode -ne 0) { throw "The $Name migration step failed; inspect its retained logs." }
}
function Assert-NewSchema($Snapshot) {
    $taskColumns = @($Snapshot.Results[6].Rows)
    $taskForeignKeys = @($Snapshot.Results[7].Rows)
    $taskChecks = @($Snapshot.Results[8].Rows)
    $taskIndexes = @($Snapshot.Results[9].Rows)
    $taskTriggers = @($Snapshot.Results[10].Rows)
    $taskProviders = @($Snapshot.Results[11].Rows | ForEach-Object ProviderCode | Sort-Object)
    if (($taskProviders -join '|') -cne 'DIRECT|DRISHTI/MANASIJA|TRUEDATA') { throw 'The provider seeds differ from the three requested codes.' }
    if (@($taskColumns | Group-Object TableName).Count -ne 4) { throw 'Not all four announcement tables were created.' }
    if (@($taskColumns | Where-Object IsIdentity).Count -ne 3 -or @($taskColumns | Where-Object { $_.IsIdentity -and $_.SqlType -ne 'bigint' }).Count) { throw 'Announcement identities must be bigint identity columns.' }
    foreach ($taskJsonColumn in @('raw_payload','analysis_json')) {
        $taskColumn = @($taskColumns | Where-Object ColumnName -eq $taskJsonColumn)
        if ($taskColumn.Count -ne 1 -or $taskColumn[0].SqlType -ne 'nvarchar' -or $taskColumn[0].MaxLength -ne -1 -or -not $taskColumn[0].IsNullable) { throw "Unexpected JSON storage: $taskJsonColumn." }
    }
    foreach ($taskTimeColumn in @($taskColumns | Where-Object { $_.ColumnName -in @('published_at','created_at','updated_at','completed_at') })) {
        if ($taskTimeColumn.SqlType -ne 'datetimeoffset' -or $taskTimeColumn.Scale -ne 7) { throw 'Announcement timestamps must be datetimeoffset(7).' }
    }
    if ($taskForeignKeys.Count -ne 3 -or @($taskForeignKeys | Where-Object { $_.IsDisabled -or $_.IsNotTrusted -or $_.DeleteAction -ne 'NO_ACTION' }).Count) { throw 'Announcement foreign keys must be enabled, trusted and restrictive.' }
    if ($taskChecks.Count -ne 5 -or @($taskChecks | Where-Object { $_.IsDisabled -or $_.IsNotTrusted }).Count) { throw 'Announcement JSON/status/impact checks are missing or untrusted.' }
    foreach ($taskExpected in @(
        @('announcements_published_at_idx','published_at'),
        @('announcements_symbol_date_idx','stock_symbol_id,published_at'),
        @('announcement_ai_summaries_announcement_idx','announcement_id,created_at'))) {
        $taskIndex = @($taskIndexes | Where-Object { $_.IndexName -eq $taskExpected[0] -and -not $_.IsIncluded } | Sort-Object KeyOrdinal)
        if (($taskIndex.ColumnName -join ',') -ne $taskExpected[1] -or @($taskIndex | Where-Object { $_.IsDisabled -or $_.IsUnique }).Count) { throw "Requested index missing or changed: $($taskExpected[0])." }
    }
    if ($taskTriggers.Count -ne 1 -or $taskTriggers[0].TriggerName -ne 'TR_announcements_updated_at' -or $taskTriggers[0].IsDisabled -or $taskTriggers[0].IsInsteadOf -or $taskTriggers[0].Definition -notmatch 'TRIGGER_NESTLEVEL' -or $taskTriggers[0].Definition -notmatch 'INNER JOIN inserted') { throw 'The enabled, set-based announcement timestamp trigger is missing.' }
    foreach ($taskCount in @($Snapshot.Results[12].Rows)) {
        $taskExpectedRows = if ($taskCount.TableName -eq 'announcement_providers') { 3 } else { 0 }
        if ([long]$taskCount.RowCount -ne $taskExpectedRows) { throw 'Deployment must create only the provider seed rows, without importing announcement data.' }
    }
}
$taskLeasePath = Join-Path $env:LOCALAPPDATA 'DreamAlpha/MarketData/.daily-backfill-acquisition.lock'
$null = New-Item -ItemType Directory -Path (Split-Path $taskLeasePath -Parent) -Force
$taskLease = [IO.File]::Open($taskLeasePath,[IO.FileMode]::OpenOrCreate,[IO.FileAccess]::ReadWrite,[IO.FileShare]::None)
$taskResult = [ordered]@{ producer='DreamAlpha.MarketData.AnnouncementSchemaDeployment/v1'; status='started'; started_at_utc=[DateTimeOffset]::UtcNow.ToString('o'); expected_migration=$ExpectedMigrationId; binary=$ApplicationDll; binary_sha256=$taskApplicationHash; backup=$null; legacy_before_hash=$null; legacy_after_hash=$null; error=$null }
try {
    $taskBefore = Get-DeploymentSnapshot 'before'
    $taskIdentity = @($taskBefore.Results[0].Rows)[0]
    if ($taskIdentity.ServerName -ne 'RINAI\SQLEXPRESS' -or $taskIdentity.DatabaseName -ne 'MarketData' -or $taskIdentity.LatestMigrationId -ne '20261129075754_MarketDataIntervals') { throw 'Unexpected database or starting migration; no changes applied.' }
    if (@($taskBefore.Results[6].Rows).Count) { throw 'Announcement tables already exist; inspect their ownership before applying a migration.' }
    $taskResult.legacy_before_hash = Get-LegacyFingerprint $taskBefore
    $taskBackupPath = Join-Path $taskRoot ('Data/SqlServer/Backups/MarketData-pre-announcements-'+[DateTime]::UtcNow.ToString('yyyyMMddTHHmmssZ')+'.bak')
    if (([IO.DriveInfo]::new('D')).AvailableFreeSpace -lt 2GB) { throw 'Insufficient D: headroom for a protection backup.' }
    $taskBackupSql = Join-Path $WorkDirectory 'backup.sql'
    [IO.File]::WriteAllText($taskBackupSql,('USE [MarketData]; BACKUP DATABASE [MarketData] TO DISK=N'''+$taskBackupPath.Replace("'","''")+''' WITH COPY_ONLY,CHECKSUM;'),[Text.UTF8Encoding]::new($false))
    $null = & $taskRunner -SqlPath $taskBackupSql -ReportPrefix (Join-Path $WorkDirectory 'backup')
    $taskBackupInfo = Get-Item -LiteralPath $taskBackupPath
    $taskResult.backup = [ordered]@{ path=$taskBackupPath; bytes=$taskBackupInfo.Length; checksum_backup='completed'; restore_verify='not_repeated_current_login_lacks_required_server_permission' }
    Save-DeploymentJson (Join-Path $WorkDirectory 'deployment.json') $taskResult
    Invoke-ReviewedMigration 'apply'
    $taskAfter = Get-DeploymentSnapshot 'after'
    $taskAfterIdentity = @($taskAfter.Results[0].Rows)[0]
    if ($taskAfterIdentity.LatestMigrationId -ne $ExpectedMigrationId -or [int]$taskAfterIdentity.AppliedMigrationCount -ne [int]$taskIdentity.AppliedMigrationCount+1) { throw 'The expected additive migration was not recorded exactly once.' }
    $taskResult.legacy_after_hash = Get-LegacyFingerprint $taskAfter
    if ($taskResult.legacy_before_hash -ne $taskResult.legacy_after_hash) { throw 'Legacy row checksums or market-table schema/index definitions changed.' }
    Assert-NewSchema $taskAfter
    Invoke-ReviewedMigration 'reapply'
    $taskRepeated = Get-DeploymentSnapshot 'after-reapply'
    if ((Get-LegacyFingerprint $taskRepeated) -ne $taskResult.legacy_before_hash -or [int]$taskRepeated.Results[0].Rows[0].AppliedMigrationCount -ne [int]$taskAfterIdentity.AppliedMigrationCount) { throw 'Migration reapplication changed existing state.' }
    Assert-NewSchema $taskRepeated
    $taskResult.status = 'passed'
    $taskResult.finished_at_utc = [DateTimeOffset]::UtcNow.ToString('o')
    Save-DeploymentJson (Join-Path $WorkDirectory 'deployment.json') $taskResult
    Write-Output ('Announcement schema deployed and reapplied successfully. Evidence: '+(Join-Path $WorkDirectory 'deployment.json'))
} catch {
    $taskResult.status='failed'; $taskResult.error=$_.Exception.Message
    Save-DeploymentJson (Join-Path $WorkDirectory 'deployment.json') $taskResult
    throw
} finally { $taskLease.Dispose() }
