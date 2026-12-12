param([Parameter(Mandatory=$true)][string]$PlanPath,[switch]$ValidateOnly,[ValidateRange(180,1800)][int]$IntegrityTimeoutSeconds=180)
# One frozen range, one existing collector, verification and DBCC only.
# This worker never invokes a backfill command, login, restart or scheduler.
$ErrorActionPreference='Stop'
$taskRoot=[IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
function Read-SharedJson([string]$Path){
    $taskInput=[IO.File]::Open($Path,[IO.FileMode]::Open,[IO.FileAccess]::Read,([IO.FileShare]::ReadWrite -bor [IO.FileShare]::Delete))
    $taskReader=[IO.StreamReader]::new($taskInput)
    try{$taskText=$taskReader.ReadToEnd()}finally{$taskReader.Dispose()}
    return ($taskText|ConvertFrom-Json)
}
function Get-RangeHash([string]$Path){(Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash.ToLowerInvariant()}
function Same-RangePath([string]$First,[string]$Second){[string]::Equals([IO.Path]::GetFullPath($First),[IO.Path]::GetFullPath($Second),[StringComparison]::OrdinalIgnoreCase)}
function Write-RangeJson([string]$Path,$Value){
    $taskTemporary=$Path+'.'+[Guid]::NewGuid().ToString('N')+'.tmp'
    try{
        [IO.File]::WriteAllText($taskTemporary,($Value|ConvertTo-Json -Depth 12),[Text.UTF8Encoding]::new($false))
        for($taskAttempt=0;;$taskAttempt++){
            try{if([IO.File]::Exists($Path)){[IO.File]::Replace($taskTemporary,$Path,[Management.Automation.Language.NullString]::Value)}else{[IO.File]::Move($taskTemporary,$Path)};break}
            catch [IO.IOException]{if($taskAttempt -ge 20){throw};Start-Sleep -Milliseconds 50}
            catch [UnauthorizedAccessException]{if($taskAttempt -ge 20){throw};Start-Sleep -Milliseconds 50}
        }
    }finally{if([IO.File]::Exists($taskTemporary)){[IO.File]::Delete($taskTemporary)}}
}
function Test-RangePlan([string]$Path){
    $taskValue=Read-SharedJson $Path
    if($taskValue.producer -ne 'DreamAlpha.MarketData.DailyRangePlan/v1' -or $taskValue.database -ne 'MarketData' -or $taskValue.server -ne 'RINAI\SQLEXPRESS' -or $taskValue.interval -ne 'day'){throw 'Unexpected range-plan producer, database, server or interval.'}
    $taskFrom=[DateTime]::ParseExact($taskValue.from,'yyyy-MM-dd',[Globalization.CultureInfo]::InvariantCulture)
    $taskTo=[DateTime]::ParseExact($taskValue.to,'yyyy-MM-dd',[Globalization.CultureInfo]::InvariantCulture)
    if($taskFrom -gt $taskTo -or ($taskTo-$taskFrom).TotalDays -ge 2000){throw 'Frozen range-plan dates are invalid.'}
    foreach($taskField in @('application_dll','universe_path','batch_directory','launch_path','workflow_directory','verification_report','backup_receipt','test_results_directory','integrity_report_prefix')){
        $taskNamedPath=[string]$taskValue.$taskField
        if(-not $taskNamedPath -or -not [IO.Path]::IsPathRooted($taskNamedPath) -or -not [IO.Path]::GetFullPath($taskNamedPath).StartsWith($script:taskRoot.TrimEnd('\')+'\',[StringComparison]::OrdinalIgnoreCase)){throw "Frozen plan path is missing or outside the project: $taskField."}
    }
    foreach($taskField in @('application_dll','universe_path','launch_path','backup_receipt')){if(-not [IO.File]::Exists($taskValue.$taskField)){throw "Frozen plan input is missing: $taskField."}}
    if((Get-RangeHash $taskValue.application_dll) -ne $taskValue.application_sha256 -or (Get-RangeHash $taskValue.universe_path) -ne $taskValue.universe_sha256){throw 'Frozen application or universe hash differs from the plan.'}
    $taskRows=@(Read-SharedJson $taskValue.universe_path)
    if($taskRows.Count -ne [int]$taskValue.universe_count -or @($taskRows|Where-Object {$_.backfill_eligible -eq $true}).Count -ne [int]$taskValue.eligible_count -or @($taskRows.instrument_id|Select-Object -Unique).Count -ne $taskRows.Count -or @($taskRows|Where-Object {$_.backfill_eligible -isnot [bool]}).Count){throw 'Frozen universe counts, identities or eligibility changed.'}
    $taskReceipt=Read-SharedJson ($taskValue.universe_path+'.manifest.json')
    if($taskReceipt.producer -notin @('DreamAlpha.MarketData.CompanyUniverseExporter/v1','DreamAlpha.MarketData.CompanyIdentitySupplementExporter/v1') -or $taskReceipt.output_sha256 -ne $taskValue.universe_sha256 -or $taskReceipt.review_sha256 -ne (Get-RangeHash ($taskValue.universe_path+'.review.json'))){throw 'The universe producer/hash/review receipt is invalid.'}
    $taskLaunch=Read-SharedJson $taskValue.launch_path
    if([int]$taskLaunch.process_id -le 0 -or -not (Same-RangePath $taskLaunch.binary_path $taskValue.application_dll) -or $taskLaunch.binary_sha256 -ne $taskValue.application_sha256 -or -not (Same-RangePath $taskLaunch.universe_path $taskValue.universe_path) -or -not (Same-RangePath $taskLaunch.batch_directory $taskValue.batch_directory) -or $taskLaunch.from -ne $taskValue.from -or $taskLaunch.to -ne $taskValue.to -or $taskLaunch.interval -ne 'day'){throw 'Collector launch metadata does not match the frozen plan.'}
    $taskConnectionText=$env:MARKETDATA_CONNECTION_STRING
    if(-not $taskConnectionText){$taskConnectionText='Server=.\SQLEXPRESS;Database=MarketData;Integrated Security=True;TrustServerCertificate=True'}
    $taskConnectionBuilder=New-Object Data.SqlClient.SqlConnectionStringBuilder $taskConnectionText
    if($taskConnectionBuilder.InitialCatalog -ne 'MarketData' -or $taskConnectionBuilder.DataSource -notin @('.\SQLEXPRESS','RINAI\SQLEXPRESS')){throw 'The configured SQL connection is not the selected local MarketData target.'}
    return $taskValue
}
function Stop-RangeRequested{
    return ((Test-Path -LiteralPath (Join-Path $script:taskPlan.batch_directory 'STOP_REQUESTED.json')) -or (Test-Path -LiteralPath (Join-Path $script:taskPlan.workflow_directory 'STOP_REQUESTED.json')))
}
function Request-RangeStop{
    $null=New-Item -ItemType Directory -Path $script:taskPlan.batch_directory -Force
    $taskPath=Join-Path $script:taskPlan.batch_directory 'STOP_REQUESTED.json'
    if(-not [IO.File]::Exists($taskPath)){
        $taskMarker=[IO.File]::Open($taskPath,[IO.FileMode]::CreateNew,[IO.FileAccess]::Write,[IO.FileShare]::Read)
        try{$taskBytes=[Text.Encoding]::UTF8.GetBytes('{"reason":"user_requested_range_workflow_stop"}');$taskMarker.Write($taskBytes,0,$taskBytes.Length);$taskMarker.Flush($true)}finally{$taskMarker.Dispose()}
    }
}
function Save-RangeWorkflow([string]$Status,[string]$Stage){
    $script:taskWorkflow.status=$Status;$script:taskWorkflow.stage=$Stage;$script:taskWorkflow.updated_at_utc=[DateTimeOffset]::UtcNow.ToString('o')
    Write-RangeJson (Join-Path $script:taskPlan.workflow_directory 'status.json') $script:taskWorkflow
}
function Assert-RangeInputs{
    if((Get-RangeHash $PlanPath) -ne $script:taskPlanHash -or (Get-RangeHash $script:taskPlan.application_dll) -ne $script:taskPlan.application_sha256 -or (Get-RangeHash $script:taskPlan.universe_path) -ne $script:taskPlan.universe_sha256 -or (Get-RangeHash $script:taskPlan.launch_path) -ne $script:taskLaunchHash -or (Get-RangeHash $script:taskPlan.backup_receipt) -ne $script:taskBackupHash -or (Get-RangeHash ($script:taskPlan.universe_path+'.manifest.json')) -ne $script:taskUniverseReceiptHash){throw 'A frozen range-completion input changed; no later stage will start.'}
}
function Quote-RangeArgument([string]$Value){if($Value.Contains('"')){throw 'An argument contains an unsupported quote.'};return ('"'+$Value+'"')}
function Invoke-RangeStage([string]$Name,[string]$File,[string[]]$Arguments){
    if(Stop-RangeRequested){throw [OperationCanceledException]::new('A retained stop marker prevents later stages.')}
    Assert-RangeInputs
    $taskOut=Join-Path $script:taskPlan.workflow_directory ($Name+'.stdout.log');$taskErr=Join-Path $script:taskPlan.workflow_directory ($Name+'.stderr.log')
    if([IO.File]::Exists($taskOut) -or [IO.File]::Exists($taskErr)){throw 'Existing stage logs are retained; stages are never replayed automatically.'}
    Save-RangeWorkflow 'running' $Name
    $taskChild=Start-Process -FilePath $File -ArgumentList $Arguments -WorkingDirectory $script:taskRoot -WindowStyle Hidden -RedirectStandardOutput $taskOut -RedirectStandardError $taskErr -PassThru
    $null=$taskChild.Handle;$script:taskWorkflow.child_process_id=$taskChild.Id;Save-RangeWorkflow 'running' $Name
    while(-not $taskChild.HasExited){Start-Sleep -Seconds 2;$taskChild.Refresh()}
    $taskChild.WaitForExit();$taskCode=$taskChild.ExitCode
    if($null -eq $taskCode){throw 'Native stage exit code could not be read; no later stage will start.'}
    $script:taskWorkflow.stages+=@([pscustomobject]@{name=$Name;exit_code=$taskCode;stdout=$taskOut;stderr=$taskErr;finished_at_utc=[DateTimeOffset]::UtcNow.ToString('o')})
    $script:taskWorkflow.child_process_id=$null;Save-RangeWorkflow 'running' $Name
    if(Stop-RangeRequested){throw [OperationCanceledException]::new('A retained stop marker prevents later stages.')}
    if($taskCode -ne 0){throw "Stage $Name exited with code $taskCode; inspect its retained log/checkpoint."}
}
$PlanPath=[IO.Path]::GetFullPath($PlanPath)
$taskPlan=Test-RangePlan $PlanPath
$taskPlanHash=Get-RangeHash $PlanPath;$taskLaunchHash=Get-RangeHash $taskPlan.launch_path;$taskBackupHash=Get-RangeHash $taskPlan.backup_receipt;$taskUniverseReceiptHash=Get-RangeHash ($taskPlan.universe_path+'.manifest.json')
if($ValidateOnly){Write-Output "Frozen range plan validated: $($taskPlan.from)..$($taskPlan.to), $($taskPlan.eligible_count) eligible stocks; no process or SQL started.";exit 0}
$null=New-Item -ItemType Directory -Path $taskPlan.workflow_directory -Force
$taskWorkflowLease=[IO.File]::Open((Join-Path $taskPlan.workflow_directory '.completion-workflow.lock'),[IO.FileMode]::OpenOrCreate,[IO.FileAccess]::ReadWrite,[IO.FileShare]::None)
$taskWorkflow=[ordered]@{producer='DreamAlpha.MarketData.DailyRangeCompletion/v1';process_id=$PID;status='starting';stage='main';plan_sha256=$taskPlanHash;launch_sha256=$taskLaunchHash;backup_receipt_sha256=$taskBackupHash;from=$taskPlan.from;to=$taskPlan.to;eligible_count=$taskPlan.eligible_count;main_batch_directory=$taskPlan.batch_directory;started_at_utc=[DateTimeOffset]::UtcNow.ToString('o');updated_at_utc=$null;child_process_id=$null;stages=@();error=$null;completed=$null}
try{
    $taskLaunch=Read-SharedJson $taskPlan.launch_path
    Save-RangeWorkflow 'waiting_for_main' 'main'
    while($true){
        Assert-RangeInputs
        if(Stop-RangeRequested){Request-RangeStop;throw [OperationCanceledException]::new('A retained stop marker prevents later stages.')}
        $taskMain=Read-SharedJson (Join-Path $taskPlan.batch_directory 'status.json')
        if($taskMain.Status -eq 'awaiting_login'){Save-RangeWorkflow 'awaiting_login' 'main';exit 2}
        $taskProcess=Get-CimInstance Win32_Process -Filter ('ProcessId = '+[int]$taskLaunch.process_id) -ErrorAction SilentlyContinue
        $taskSame=$taskProcess -and $taskProcess.CommandLine
        foreach($taskPart in @($taskPlan.application_dll,'--backfill-daily',$taskPlan.universe_path,$taskPlan.from,$taskPlan.to,$taskPlan.batch_directory)){if($taskSame -and $taskProcess.CommandLine.IndexOf($taskPart,[StringComparison]::OrdinalIgnoreCase) -lt 0){$taskSame=$false}}
        if(-not $taskSame){break}
        Save-RangeWorkflow 'waiting_for_main' 'main';Start-Sleep -Seconds 15
    }
    if($taskMain.Status -notin @('completed','completed_with_review','completed_with_errors')){throw 'The verified collector stopped without a terminal checkpoint; acquisition will not be restarted.'}
    $taskManifest=Read-SharedJson (Join-Path $taskPlan.batch_directory 'manifest.json')
    if($taskManifest.From -ne $taskPlan.from -or $taskManifest.To -ne $taskPlan.to -or $taskManifest.Interval -ne 'day' -or $taskManifest.UniverseSha256 -ne $taskPlan.universe_sha256){throw 'The terminal checkpoint differs from the frozen plan.'}
    $taskWorkflow.completed=@($taskMain.Items|Where-Object Status -like 'completed*').Count
    $taskPowerShell=Join-Path $PSHOME 'powershell.exe'
    Invoke-RangeStage 'verify-main' $taskPowerShell @('-NoProfile','-NonInteractive','-File',(Quote-RangeArgument (Join-Path $PSScriptRoot 'Verify-DailyBackfill.ps1')),'-BatchDirectory',(Quote-RangeArgument $taskPlan.batch_directory),'-OutputPath',(Quote-RangeArgument $taskPlan.verification_report),'-BackupReceiptPath',(Quote-RangeArgument $taskPlan.backup_receipt),'-TestResultsDirectory',(Quote-RangeArgument $taskPlan.test_results_directory))
    if((Read-SharedJson $taskPlan.verification_report).Status -ne 'passed'){throw 'Range SQL verification did not pass.'}
    $taskGlobalPath=Join-Path $env:LOCALAPPDATA 'DreamAlpha/MarketData/.daily-backfill-acquisition.lock'
    $null=New-Item -ItemType Directory -Path (Split-Path $taskGlobalPath -Parent) -Force
    $taskGlobalLease=[IO.File]::Open($taskGlobalPath,[IO.FileMode]::OpenOrCreate,[IO.FileAccess]::ReadWrite,[IO.FileShare]::None)
    try{Invoke-RangeStage 'database-integrity' $taskPowerShell @('-NoProfile','-NonInteractive','-File',(Quote-RangeArgument (Join-Path $PSScriptRoot 'Invoke-MarketDataSql.ps1')),'-SqlPath',(Quote-RangeArgument (Join-Path $PSScriptRoot 'Check-MarketDataIntegrity.sql')),'-ReportPrefix',(Quote-RangeArgument $taskPlan.integrity_report_prefix),'-CommandTimeoutSeconds',([string]$IntegrityTimeoutSeconds))}finally{$taskGlobalLease.Dispose()}
    Save-RangeWorkflow 'completed_with_review' 'finished'
}catch [OperationCanceledException]{$taskWorkflow.error=$_.Exception.Message;Save-RangeWorkflow 'paused_by_user' $taskWorkflow.stage;exit 130}
catch{$taskWorkflow.error=$_.Exception.Message;Save-RangeWorkflow 'stopped_for_review' $taskWorkflow.stage;Write-Error $_.Exception.Message;exit 1}
finally{$taskWorkflowLease.Dispose()}
