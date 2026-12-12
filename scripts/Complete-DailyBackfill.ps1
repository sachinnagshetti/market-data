param(
    [Parameter(Mandatory=$true)][string]$ApplicationDll,
    [Parameter(Mandatory=$true)][string]$SupplementUniversePath,
    [Parameter(Mandatory=$true)][string]$CurrentCompanyUniversePath,
    [string]$MainLaunchPath,
    [string]$MainBatchDirectory,
    [string]$SupplementBatchDirectory,
    [string]$WorkflowDirectory,
    [switch]$ValidateOnly
)
# One invocation finishes this explicitly authorized main/supplement batch only.
# No scheduler, login automation, acquisition restart, lock removal or membership expansion.
$ErrorActionPreference = 'Stop'
$taskScriptDirectory = if ($PSScriptRoot) { $PSScriptRoot } else { [IO.Path]::GetDirectoryName($MyInvocation.MyCommand.Path) }
if (-not $MainLaunchPath) { $MainLaunchPath=Join-Path $taskScriptDirectory '../.work/daily-backfill-20261205/launch.json' }
if (-not $MainBatchDirectory) { $MainBatchDirectory=Join-Path $taskScriptDirectory '../Data/Backfills/daily-2025-12-05_2026-12-05' }
if (-not $SupplementBatchDirectory) { $SupplementBatchDirectory=Join-Path $taskScriptDirectory '../Data/Backfills/daily-identity-supplement-2025-12-05_2026-12-05' }
if (-not $WorkflowDirectory) { $WorkflowDirectory=Join-Path $taskScriptDirectory '../Data/Backfills/completion-20261205' }
function Read-SharedJson([string]$Path) {
    $taskStream=[IO.File]::Open($Path,[IO.FileMode]::Open,[IO.FileAccess]::Read,([IO.FileShare]::ReadWrite -bor [IO.FileShare]::Delete))
    $taskReader=[IO.StreamReader]::new($taskStream)
    try { $taskText=$taskReader.ReadToEnd() } finally { $taskReader.Dispose() }
    return ($taskText | ConvertFrom-Json)
}
function Write-AtomicJson([string]$Path,$Value) {
    $taskTemporary=$Path+'.'+[Guid]::NewGuid().ToString('N')+'.tmp'
    try {
        [IO.File]::WriteAllText($taskTemporary,($Value | ConvertTo-Json -Depth 10),[Text.UTF8Encoding]::new($false))
        for($taskRetry=0;;$taskRetry++) {
            try {
                if([IO.File]::Exists($Path)){[IO.File]::Replace($taskTemporary,$Path,[System.Management.Automation.Language.NullString]::Value)}else{[IO.File]::Move($taskTemporary,$Path)}
                break
            } catch [IO.IOException] { if($taskRetry -ge 20){throw}; Start-Sleep -Milliseconds 50 }
              catch [UnauthorizedAccessException] { if($taskRetry -ge 20){throw}; Start-Sleep -Milliseconds 50 }
        }
    } finally { if([IO.File]::Exists($taskTemporary)){[IO.File]::Delete($taskTemporary)} }
}
function Stop-Requested {
    return ((Test-Path -LiteralPath (Join-Path $MainBatchDirectory 'STOP_REQUESTED.json')) -or
        (Test-Path -LiteralPath (Join-Path $SupplementBatchDirectory 'STOP_REQUESTED.json')) -or
        (Test-Path -LiteralPath (Join-Path $WorkflowDirectory 'STOP_REQUESTED.json')))
}
function Request-BatchStop([string]$Batch) {
    $null=New-Item -ItemType Directory -Path $Batch -Force
    $taskStopPath=Join-Path $Batch 'STOP_REQUESTED.json'
    if(-not (Test-Path -LiteralPath $taskStopPath)) {
        $taskStop=[IO.File]::Open($taskStopPath,[IO.FileMode]::CreateNew,[IO.FileAccess]::Write,[IO.FileShare]::Read)
        try {$taskBytes=[Text.Encoding]::UTF8.GetBytes('{"reason":"user_requested_workflow_stop"}');$taskStop.Write($taskBytes,0,$taskBytes.Length);$taskStop.Flush($true)}finally{$taskStop.Dispose()}
    }
}
function Save-Workflow([string]$Status,[string]$Stage) {
    $script:taskWorkflow.status=$Status; $script:taskWorkflow.stage=$Stage
    $script:taskWorkflow.updated_at_utc=[DateTimeOffset]::UtcNow.ToString('o')
    Write-AtomicJson (Join-Path $WorkflowDirectory 'status.json') $script:taskWorkflow
}
function Quote-Argument([string]$Value) {
    if($Value.Contains('"')){throw 'An argument contains an unsupported quote.'}
    return ('"'+$Value+'"')
}
function Invoke-Stage([string]$Name,[string]$File,[string[]]$Arguments) {
    if(Stop-Requested){throw [OperationCanceledException]::new('A retained stop marker prevents subsequent stages.')}
    if((Get-FileHash -LiteralPath $ApplicationDll -Algorithm SHA256).Hash.ToLowerInvariant() -ne $script:taskApplicationHash -or
        (Get-FileHash -LiteralPath $SupplementUniversePath -Algorithm SHA256).Hash.ToLowerInvariant() -ne $script:taskSupplementHash -or
        (Get-FileHash -LiteralPath $CurrentCompanyUniversePath -Algorithm SHA256).Hash.ToLowerInvariant() -ne $script:taskCurrentHash){throw 'A frozen completion input or executable changed; no later stages will start.'}
    Save-Workflow 'running' $Name
    $taskStdout=Join-Path $WorkflowDirectory ($Name+'.stdout.log')
    $taskStderr=Join-Path $WorkflowDirectory ($Name+'.stderr.log')
    if((Test-Path -LiteralPath $taskStdout) -or (Test-Path -LiteralPath $taskStderr)){throw 'Existing stage logs are retained; this workflow will not replay stages automatically.'}
    $taskChild=Start-Process -FilePath $File -ArgumentList $Arguments -WorkingDirectory $script:taskRoot -WindowStyle Hidden -RedirectStandardOutput $taskStdout -RedirectStandardError $taskStderr -PassThru
    # Cache the native handle before a short-lived child exits. Windows PowerShell's
    # Start-Process object can otherwise lose ExitCode after polling/WaitForExit.
    $null=$taskChild.Handle
    $script:taskWorkflow.child_process_id=$taskChild.Id
    Save-Workflow 'running' $Name
    while(-not $taskChild.HasExited) {
        # A batch observes its own marker at a stock boundary. A workflow-only stop
        # prevents all later stages and requests the same orderly child stop.
        if((Stop-Requested) -and $Name -eq 'supplement'){Request-BatchStop $SupplementBatchDirectory}
        Start-Sleep -Seconds 5
        $taskChild.Refresh()
    }
    $taskChild.WaitForExit()
    $taskCode=$taskChild.ExitCode
    if($null -eq $taskCode){throw "Stage $Name exited without a readable native exit code; no later stages will start."}
    $script:taskWorkflow.stages+=@([pscustomobject]@{name=$Name;exit_code=$taskCode;stdout=$taskStdout;stderr=$taskStderr;finished_at_utc=[DateTimeOffset]::UtcNow.ToString('o')})
    $script:taskWorkflow.child_process_id=$null
    Save-Workflow 'running' $Name
    if(Stop-Requested){throw [OperationCanceledException]::new('A retained stop marker prevents subsequent stages.')}
    if($taskCode -ne 0){throw "Stage $Name exited with code $taskCode; inspect its retained logs/checkpoint."}
}
$taskRoot=[IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$WorkflowDirectory=[IO.Path]::GetFullPath($WorkflowDirectory)
foreach($taskInput in @($ApplicationDll,$SupplementUniversePath,$CurrentCompanyUniversePath,$MainLaunchPath)) {
    if(-not (Test-Path -LiteralPath $taskInput -PathType Leaf)){throw 'A required frozen completion input is missing.'}
}
$taskApplicationHash=(Get-FileHash -LiteralPath $ApplicationDll -Algorithm SHA256).Hash.ToLowerInvariant()
$taskSupplementHash=(Get-FileHash -LiteralPath $SupplementUniversePath -Algorithm SHA256).Hash.ToLowerInvariant()
$taskCurrentHash=(Get-FileHash -LiteralPath $CurrentCompanyUniversePath -Algorithm SHA256).Hash.ToLowerInvariant()
$taskSupplementCompanies=@(Read-SharedJson $SupplementUniversePath)
$taskCurrentCompanies=@(Read-SharedJson $CurrentCompanyUniversePath)
$taskSupplementReceipt=Read-SharedJson ($SupplementUniversePath+'.manifest.json')
if($taskSupplementCompanies.Count -ne 34 -or $taskCurrentCompanies.Count -ne 5681 -or
    $taskSupplementReceipt.producer -ne 'DreamAlpha.MarketData.CompanyIdentitySupplementExporter/v1' -or
    $taskSupplementReceipt.output_sha256 -ne $taskSupplementHash -or
    @($taskSupplementCompanies|Where-Object {-not $_.backfill_eligible}).Count){throw 'The reviewed supplement scope/receipt differs from the authorized 34-stock continuation.'}
if($ValidateOnly){Write-Output 'Completion inputs validated: 34 reviewed supplemental stocks, 5,681 company entries; no process or acquisition started.';exit 0}
$null=New-Item -ItemType Directory -Path $WorkflowDirectory -Force
$taskWorkflowLease=[IO.File]::Open((Join-Path $WorkflowDirectory '.completion-workflow.lock'),[IO.FileMode]::OpenOrCreate,[IO.FileAccess]::ReadWrite,[IO.FileShare]::None)
$taskWorkflow=[ordered]@{producer='DreamAlpha.MarketData.DailyBackfillCompletion/v1';process_id=$PID;status='starting';stage='main';started_at_utc=[DateTimeOffset]::UtcNow.ToString('o');updated_at_utc=$null;main_batch_directory=[IO.Path]::GetFullPath($MainBatchDirectory);supplement_batch_directory=[IO.Path]::GetFullPath($SupplementBatchDirectory);current_company_universe=[IO.Path]::GetFullPath($CurrentCompanyUniversePath);current_universe_sha256=$taskCurrentHash;supplement_universe_sha256=$taskSupplementHash;application_dll=[IO.Path]::GetFullPath($ApplicationDll);application_sha256=$taskApplicationHash;child_process_id=$null;stages=@();error=$null;main_completed=$null;supplement_completed=$null;remaining_identity_holds=$null}
try {
    $taskLaunch=Read-SharedJson $MainLaunchPath
    Save-Workflow 'waiting_for_main' 'main'
    while($true) {
        if(Stop-Requested){Request-BatchStop $MainBatchDirectory;throw [OperationCanceledException]::new('A retained stop marker prevents subsequent stages.')}
        $taskMain=Read-SharedJson (Join-Path $MainBatchDirectory 'status.json')
        if($taskMain.Status -eq 'awaiting_login'){Save-Workflow 'awaiting_login' 'main';exit 2}
        $taskProcess=Get-CimInstance Win32_Process -Filter ('ProcessId = '+[int]$taskLaunch.process_id) -ErrorAction SilentlyContinue
        $taskSameProcess=$taskProcess -and $taskProcess.CommandLine -and $taskProcess.CommandLine.Contains($taskLaunch.binary_path) -and $taskProcess.CommandLine.Contains('--backfill-daily')
        if(-not $taskSameProcess){break}
        Save-Workflow 'waiting_for_main' 'main'
        Start-Sleep -Seconds 15
    }
    if($taskMain.Status -notin @('completed','completed_with_review','completed_with_errors')){throw 'The verified main collector stopped without a terminal checkpoint; no acquisition will be restarted automatically.'}
    $taskManifest=Read-SharedJson (Join-Path $MainBatchDirectory 'manifest.json')
    if($taskManifest.From -ne '2025-12-05' -or $taskManifest.To -ne '2026-12-05' -or $taskManifest.Interval -ne 'day'){throw 'The authorized frozen main dates or interval changed.'}
    $taskWorkflow.main_completed=@($taskMain.Items|Where-Object Status -like 'completed*').Count
    $taskPowerShell=Join-Path $PSHOME 'powershell.exe'
    $taskVerifier=Join-Path $PSScriptRoot 'Verify-DailyBackfill.ps1'
    $taskMainReport=Join-Path $taskRoot 'docs/verification/daily-main-20261205.json'
    Invoke-Stage 'verify-main' $taskPowerShell @('-NoProfile','-NonInteractive','-File',(Quote-Argument $taskVerifier),'-BatchDirectory',(Quote-Argument $MainBatchDirectory),'-OutputPath',(Quote-Argument $taskMainReport))
    if((Read-SharedJson $taskMainReport).Status -ne 'passed'){throw 'Main SQL verification did not pass.'}
    $taskDotnet=Join-Path $env:LOCALAPPDATA 'DreamAlpha/dotnet/dotnet.exe'
    Invoke-Stage 'supplement' $taskDotnet @((Quote-Argument $ApplicationDll),'--backfill-daily',(Quote-Argument $SupplementUniversePath),'2025-12-05','2026-12-05',(Quote-Argument $SupplementBatchDirectory))
    $taskSupplement=Read-SharedJson (Join-Path $SupplementBatchDirectory 'status.json')
    if($taskSupplement.Status -notin @('completed','completed_with_review')){throw 'The supplement did not complete without failed windows.'}
    $taskWorkflow.supplement_completed=@($taskSupplement.Items|Where-Object Status -like 'completed*').Count
    $taskSupplementReport=Join-Path $taskRoot 'docs/verification/daily-supplement-20261205.json'
    Invoke-Stage 'verify-supplement' $taskPowerShell @('-NoProfile','-NonInteractive','-File',(Quote-Argument $taskVerifier),'-BatchDirectory',(Quote-Argument $SupplementBatchDirectory),'-OutputPath',(Quote-Argument $taskSupplementReport))
    if((Read-SharedJson $taskSupplementReport).Status -ne 'passed'){throw 'Supplement SQL verification did not pass.'}
    $taskIntegrityLease=[IO.File]::Open((Join-Path $env:LOCALAPPDATA 'DreamAlpha/MarketData/.daily-backfill-acquisition.lock'),[IO.FileMode]::OpenOrCreate,[IO.FileAccess]::ReadWrite,[IO.FileShare]::None)
    try {
        Invoke-Stage 'database-integrity' $taskPowerShell @('-NoProfile','-NonInteractive','-File',(Quote-Argument (Join-Path $PSScriptRoot 'Invoke-MarketDataSql.ps1')),'-SqlPath',(Quote-Argument (Join-Path $PSScriptRoot 'Check-MarketDataIntegrity.sql')),'-ReportPrefix',(Quote-Argument (Join-Path $WorkflowDirectory 'database-integrity')))
    } finally {$taskIntegrityLease.Dispose()}
    $taskCurrent=@(Read-SharedJson $CurrentCompanyUniversePath)
    $taskWorkflow.remaining_identity_holds=@($taskCurrent|Where-Object {-not $_.backfill_eligible}|ForEach-Object {$_.exchange+':'+$_.symbol})
    Save-Workflow 'completed_with_review' 'finished'
} catch [OperationCanceledException] {
    $taskWorkflow.error=$_.Exception.Message
    Save-Workflow 'paused_by_user' $taskWorkflow.stage
    exit 130
} catch {
    $taskWorkflow.error=$_.Exception.Message
    if($taskWorkflow.stage -eq 'supplement' -and (Test-Path -LiteralPath (Join-Path $SupplementBatchDirectory 'status.json')) -and
        (Read-SharedJson (Join-Path $SupplementBatchDirectory 'status.json')).Status -eq 'awaiting_login') {
        Save-Workflow 'awaiting_login' 'supplement'
        exit 2
    }
    Save-Workflow 'stopped_for_review' $taskWorkflow.stage
    Write-Error $_.Exception.Message
    exit 1
} finally {$taskWorkflowLease.Dispose()}
