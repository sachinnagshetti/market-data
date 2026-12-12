# Offline AST/parameter-binding checks only: no script bodies, SQL or child processes.
$ErrorActionPreference='Stop'
$taskRunnerPath=Join-Path $PSScriptRoot 'Invoke-MarketDataSql.ps1'
$taskWorkflowPath=Join-Path $PSScriptRoot 'Complete-DailyBackfillRange.ps1'
$taskResults=@()
function Read-TestAst([string]$Path){
    $taskErrors=$null;$taskValue=[Management.Automation.Language.Parser]::ParseFile($Path,[ref]$null,[ref]$taskErrors)
    if($taskErrors.Count){throw 'The inspected script has a PowerShell syntax error.'};return $taskValue
}
function Test-TimeoutBinding($Ast,[string]$Name,[string]$Required,[int]$Expected,[int]$Explicit=-1){
    $taskBlock=[scriptblock]::Create($Ast.ParamBlock.Extent.Text+"`nreturn `$$Name")
    $taskParameters=@{};$taskParameters[$Required]='OFFLINE-NEVER-OPENED'
    if($Explicit -ge 0){$taskParameters[$Name]=$Explicit}
    $taskActual=& $taskBlock @taskParameters
    if($taskActual -ne $Expected){throw 'Actual timeout parameter binding differs from the requested value.'}
    [pscustomobject]@{Case=($Name+' '+$(if($Explicit -lt 0){'default'}else{$Explicit})+' => '+$Expected);Status='passed'}
}
function Test-InvalidTimeout($Ast,[string]$Name,[string]$Required,[int]$Value){
    $taskBlock=[scriptblock]::Create($Ast.ParamBlock.Extent.Text+"`nthrow 'BODY_MUST_NOT_RUN'")
    $taskParameters=@{};$taskParameters[$Required]='OFFLINE-NEVER-OPENED';$taskParameters[$Name]=$Value
    $taskRejected=$false
    try{& $taskBlock @taskParameters}catch [System.Management.Automation.ParameterBindingException]{$taskRejected=$true}
    if(-not $taskRejected){throw 'Out-of-range timeout was not rejected during parameter binding.'}
    [pscustomobject]@{Case=($Name+' rejects '+$Value);Status='passed'}
}
$taskRunner=Read-TestAst $taskRunnerPath;$taskWorkflow=Read-TestAst $taskWorkflowPath
$taskResults+=Test-TimeoutBinding $taskRunner 'CommandTimeoutSeconds' 'SqlPath' 180
$taskResults+=Test-TimeoutBinding $taskRunner 'CommandTimeoutSeconds' 'SqlPath' 600 600
$taskResults+=Test-TimeoutBinding $taskWorkflow 'IntegrityTimeoutSeconds' 'PlanPath' 180
$taskResults+=Test-TimeoutBinding $taskWorkflow 'IntegrityTimeoutSeconds' 'PlanPath' 600 600
foreach($taskBad in @(0,1801)){$taskResults+=Test-InvalidTimeout $taskRunner 'CommandTimeoutSeconds' 'SqlPath' $taskBad}
foreach($taskBad in @(179,1801)){$taskResults+=Test-InvalidTimeout $taskWorkflow 'IntegrityTimeoutSeconds' 'PlanPath' $taskBad}
$taskExecute=@($taskRunner.FindAll({param($n) $n -is [Management.Automation.Language.InvokeMemberExpressionAst] -and $n.Expression.Extent.Text -eq '[DreamAlpha.MarketData.SqlBatchRunner]' -and $n.Member.Extent.Text -eq 'Execute'},$true))
if($taskExecute.Count -ne 1 -or $taskExecute[0].Arguments.Count -ne 3 -or $taskExecute[0].Arguments[2].Extent.Text -ne '$CommandTimeoutSeconds' -or -not [IO.File]::ReadAllText($taskRunnerPath).Contains('command.CommandTimeout = timeoutSeconds;')){throw 'The validated timeout is not handed to the actual managed command timeout.'}
$taskResults+=[pscustomobject]@{Case='validated runner timeout reaches managed Execute and SqlCommand';Status='passed'}
$taskIntegrityCommand=@($taskWorkflow.FindAll({param($n) $n -is [Management.Automation.Language.CommandAst] -and $n.GetCommandName() -eq 'Invoke-RangeStage' -and $n.Extent.Text -like "Invoke-RangeStage 'database-integrity'*"},$true))
if($taskIntegrityCommand.Count -ne 1){throw 'Expected single final integrity stage was not found.'}
# Mock only the command called by this one AST; no worker body or native stage executes.
function Quote-RangeArgument([string]$Value){return $Value}
function Invoke-RangeStage([string]$Name,[string]$File,[string[]]$Arguments){[pscustomobject]@{Name=$Name;File=$File;Arguments=$Arguments}}
$taskPowerShell='OFFLINE-NEVER-LAUNCHED.exe';$taskPlan=[pscustomobject]@{integrity_report_prefix='OFFLINE-REPORT'}
$taskMockScriptDirectory=[IO.Path]::GetDirectoryName($taskWorkflowPath)
foreach($IntegrityTimeoutSeconds in @(180,600)){
    # An extracted expression has no script-file PSScriptRoot; supply only that
    # path context while retaining the actual stage arguments/timeout expression.
    $taskCall=Invoke-Expression ($taskIntegrityCommand[0].Extent.Text.Replace('$PSScriptRoot','$taskMockScriptDirectory'))
    $taskArgumentIndex=[Array]::IndexOf([string[]]$taskCall.Arguments,'-CommandTimeoutSeconds')
    if($taskCall.Name -ne 'database-integrity' -or $taskCall.File -ne $taskPowerShell -or $taskArgumentIndex -lt 0 -or $taskCall.Arguments[$taskArgumentIndex+1] -ne [string]$IntegrityTimeoutSeconds){throw 'Final integrity stage did not receive the selected timeout argument.'}
    $taskResults+=[pscustomobject]@{Case=('final DBCC stage passes '+$IntegrityTimeoutSeconds+' without launching');Status='passed'}
}
$taskReport=[pscustomobject]@{Producer='DreamAlpha.OfflineCommandTimeoutOptions/v1';Status='passed';SqlPerformed=$false;ChildProcessStarted=$false;Results=$taskResults}
$taskEvidence=Join-Path ([IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../.work'))) ('command-timeout-options-'+[Guid]::NewGuid().ToString('N')+'.json')
$taskReport|ConvertTo-Json -Depth 6|Set-Content -LiteralPath $taskEvidence -Encoding UTF8
$taskReport|ConvertTo-Json -Depth 6
Write-Output "Offline evidence: $taskEvidence"
