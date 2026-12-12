# Offline function-only regression. Never executes the completion worker's body,
# collector DLL, SQL stages, CIM process discovery or the real global lease.
$ErrorActionPreference='Stop'
$taskSource=Join-Path $PSScriptRoot 'Complete-DailyBackfillRange.ps1'
$taskEvidenceRoot=Join-Path ([IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../.work'))) ('range-workflow-smoke-'+[Guid]::NewGuid().ToString('N'))
$null=New-Item -ItemType Directory -Path $taskEvidenceRoot
$taskAst=[Management.Automation.Language.Parser]::ParseFile($taskSource,[ref]$null,[ref]$null)
foreach($taskDefinition in $taskAst.FindAll({param($n) $n -is [Management.Automation.Language.FunctionDefinitionAst]},$false)){Invoke-Expression $taskDefinition.Extent.Text}
$script:taskRoot=$taskEvidenceRoot
$env:LOCALAPPDATA=Join-Path $taskEvidenceRoot 'fake-localappdata'
$env:MARKETDATA_CONNECTION_STRING='Server=.\SQLEXPRESS;Database=MarketData;Integrated Security=True'
$taskBatch=Join-Path $taskEvidenceRoot 'fake-batch';$taskWorkflowDirectory=Join-Path $taskEvidenceRoot 'fake-workflow'
foreach($taskDirectory in @($taskBatch,$taskWorkflowDirectory,(Join-Path $taskEvidenceRoot 'tests'))){$null=New-Item -ItemType Directory -Path $taskDirectory -Force}
$taskApplication=Join-Path $taskEvidenceRoot 'fake-application-never-executed.bin';[IO.File]::WriteAllText($taskApplication,'OFFLINE HASH INPUT ONLY')
$taskUniverse=Join-Path $taskEvidenceRoot 'fake-companies.json'
$taskRows=@(1..4|ForEach-Object{[ordered]@{instrument_id=$_;instrument_token=(1000+$_);exchange='NSE';symbol=('OFFLINE'+$_);backfill_eligible=($_ -ne 4)}})
Write-RangeJson $taskUniverse $taskRows
Write-RangeJson ($taskUniverse+'.review.json') ([ordered]@{fixture_only=$true})
Write-RangeJson ($taskUniverse+'.manifest.json') ([ordered]@{producer='DreamAlpha.MarketData.CompanyUniverseExporter/v1';output_sha256=(Get-RangeHash $taskUniverse);review_sha256=(Get-RangeHash ($taskUniverse+'.review.json'))})
$taskBackup=Join-Path $taskEvidenceRoot 'fake-backup-receipt.json';Write-RangeJson $taskBackup ([ordered]@{fixture_only=$true})
$taskLaunchPath=Join-Path $taskEvidenceRoot 'fake-launch.json'
$taskLaunch=[ordered]@{process_id=999999;binary_path=$taskApplication;binary_sha256=(Get-RangeHash $taskApplication);universe_path=$taskUniverse;batch_directory=$taskBatch;from='2024-12-04';to='2025-12-04';interval='day'}
Write-RangeJson $taskLaunchPath $taskLaunch
$PlanPath=Join-Path $taskEvidenceRoot 'fake-plan.json'
$taskPlanValue=[ordered]@{producer='DreamAlpha.MarketData.DailyRangePlan/v1';database='MarketData';server='RINAI\SQLEXPRESS';application_dll=$taskApplication;application_sha256=(Get-RangeHash $taskApplication);universe_path=$taskUniverse;universe_sha256=(Get-RangeHash $taskUniverse);universe_count=4;eligible_count=3;from='2024-12-04';to='2025-12-04';interval='day';batch_directory=$taskBatch;launch_path=$taskLaunchPath;workflow_directory=$taskWorkflowDirectory;verification_report=(Join-Path $taskEvidenceRoot 'fake-report.json');backup_receipt=$taskBackup;test_results_directory=(Join-Path $taskEvidenceRoot 'tests');integrity_report_prefix=(Join-Path $taskEvidenceRoot 'fake-integrity')}
Write-RangeJson $PlanPath $taskPlanValue
$script:taskPlan=Test-RangePlan $PlanPath
$taskResults=@([pscustomobject]@{case='four-entry plan, three eligible and exact frozen range';status='passed'})
$taskBadPlanPath=Join-Path $taskEvidenceRoot 'fake-invalid-plan.json'
$taskPlanValue.database='master';Write-RangeJson $taskBadPlanPath $taskPlanValue
$taskRejected=$false;try{Test-RangePlan $taskBadPlanPath|Out-Null}catch{if($_.Exception.Message -like '*producer, database, server or interval*'){$taskRejected=$true}else{throw}}
if(-not $taskRejected){throw 'Wrong target database was accepted.'};$taskResults+=[pscustomobject]@{case='wrong database rejected';status='passed'}
$taskPlanValue.database='MarketData';$taskPlanValue.eligible_count=4;Write-RangeJson $taskBadPlanPath $taskPlanValue
$taskRejected=$false;try{Test-RangePlan $taskBadPlanPath|Out-Null}catch{if($_.Exception.Message -like '*counts, identities or eligibility changed*'){$taskRejected=$true}else{throw}}
if(-not $taskRejected){throw 'Changed eligible membership count was accepted.'};$taskResults+=[pscustomobject]@{case='changed eligible count rejected';status='passed'}
$taskLaunch.to='2025-12-05';Write-RangeJson $taskLaunchPath $taskLaunch
$taskRejected=$false;try{Test-RangePlan $PlanPath|Out-Null}catch{if($_.Exception.Message -like '*launch metadata*'){$taskRejected=$true}else{throw}}
if(-not $taskRejected){throw 'Changed collector range was accepted.'};$taskResults+=[pscustomobject]@{case='changed launch range rejected';status='passed'}
$taskLaunch.to='2025-12-04';Write-RangeJson $taskLaunchPath $taskLaunch
$script:taskPlanHash=Get-RangeHash $PlanPath;$script:taskLaunchHash=Get-RangeHash $taskLaunchPath;$script:taskBackupHash=Get-RangeHash $taskBackup;$script:taskUniverseReceiptHash=Get-RangeHash ($taskUniverse+'.manifest.json')
$script:taskWorkflow=[ordered]@{status='starting';stage='fake';updated_at_utc=$null;child_process_id=$null;stages=@();error=$null}
$taskPowerShell=Join-Path $PSHOME 'powershell.exe'
Invoke-RangeStage 'fake-exit0' $taskPowerShell @('-NoProfile','-NonInteractive','-Command','"[Console]::WriteLine(42);exit 0"')
if($script:taskWorkflow.stages[-1].exit_code -ne 0 -or [IO.File]::ReadAllText((Join-Path $taskWorkflowDirectory 'fake-exit0.stdout.log')).Trim() -ne '42'){throw 'Native success code/stdout were not retained.'}
$taskResults+=[pscustomobject]@{case='native exit0 and repeated atomic status writes';status='passed'}
$taskRejected=$false;try{Invoke-RangeStage 'fake-exit7' $taskPowerShell @('-NoProfile','-NonInteractive','-Command','"[Console]::Error.WriteLine(77);exit 7"')}catch{if($_.Exception.Message -like '*code 7*'){$taskRejected=$true}else{throw}}
if(-not $taskRejected -or $script:taskWorkflow.stages[-1].exit_code -ne 7 -or [IO.File]::ReadAllText((Join-Path $taskWorkflowDirectory 'fake-exit7.stderr.log')).Trim() -ne '77'){throw 'Native failure code/stderr were not retained.'}
$taskResults+=[pscustomobject]@{case='native exit7 prevents continuation';status='passed'}
[IO.File]::WriteAllText((Join-Path $taskWorkflowDirectory 'STOP_REQUESTED.json'),'{}')
Request-RangeStop
$taskRejected=$false;try{Invoke-RangeStage 'fake-stop-prevented' $taskPowerShell @('-NoProfile','-Command','"exit 0"')}catch [OperationCanceledException]{$taskRejected=$true}
if(-not $taskRejected -or -not [IO.File]::Exists((Join-Path $taskBatch 'STOP_REQUESTED.json')) -or [IO.File]::Exists((Join-Path $taskWorkflowDirectory 'fake-stop-prevented.stdout.log'))){throw 'Stop markers did not propagate/prevent a new stage.'}
$taskResults+=[pscustomobject]@{case='retained workflow/batch stop prevents stage';status='passed'}
Remove-Item -LiteralPath (Join-Path $taskWorkflowDirectory 'STOP_REQUESTED.json');Remove-Item -LiteralPath (Join-Path $taskBatch 'STOP_REQUESTED.json')
[IO.File]::AppendAllText($taskApplication,' changed')
$taskRejected=$false;try{Invoke-RangeStage 'fake-hash-prevented' $taskPowerShell @('-NoProfile','-Command','"exit 0"')}catch{if($_.Exception.Message -like '*frozen range-completion input changed*'){$taskRejected=$true}else{throw}}
if(-not $taskRejected -or [IO.File]::Exists((Join-Path $taskWorkflowDirectory 'fake-hash-prevented.stdout.log'))){throw 'Changed executable hash did not prevent a stage.'}
$taskResults+=[pscustomobject]@{case='changed executable hash prevents stage';status='passed'}
$taskEvidence=[ordered]@{producer='DreamAlpha.OfflineDailyRangeWorkflowSmoke/v1';status='passed';fixture_only=$true;sql_performed=$false;collector_executed=$false;real_global_lease_acquired=$false;results=$taskResults}
Write-RangeJson (Join-Path $taskEvidenceRoot 'smoke-results.json') $taskEvidence
$taskEvidence|ConvertTo-Json -Depth 6
Write-Output "Offline evidence: $taskEvidenceRoot"
