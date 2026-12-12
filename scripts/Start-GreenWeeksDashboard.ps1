param([ValidateRange(1024,65535)][int]$Port=8791,[switch]$NoBrowser,[switch]$Restart)
$ErrorActionPreference='Stop'
$taskProject=Split-Path -Parent $PSScriptRoot
$taskQueries=Join-Path $taskProject 'Data\Queries'
$taskWork=Join-Path $taskProject '.work\green-weeks-dashboard'
$taskUrl="http://127.0.0.1:$Port/"
New-Item -ItemType Directory -Force -Path $taskWork | Out-Null
$taskHostPrepared=$false
function Initialize-TaskAiHost {
    $taskDotnet=Join-Path $env:LOCALAPPDATA 'DreamAlpha\dotnet\dotnet.exe'
    if(-not(Test-Path -LiteralPath $taskDotnet)){$taskDotnet=(Get-Command dotnet.exe -ErrorAction Stop).Source}
    $taskHash=[BitConverter]::ToString([Security.Cryptography.SHA256]::Create().ComputeHash([Text.Encoding]::UTF8.GetBytes($taskProject.ToLowerInvariant()))).Replace('-','').Substring(0,16)
    $taskCache=Join-Path $env:LOCALAPPDATA ('DreamAlpha\ai-review\'+$taskHash)
    $taskArtifacts=Join-Path $taskCache 'build'
    # Build to a new output directory so a running host's loaded DLLs remain untouched.
    $taskHost=Join-Path $taskCache ('host\'+[DateTime]::UtcNow.ToString('yyyyMMddTHHmmssfff'))
    $taskBuildLog=Join-Path $taskWork 'ai-host-build.log'
    & $taskDotnet build (Join-Path $taskProject 'AiReviewHost\AiReviewHost.csproj') --artifacts-path $taskArtifacts --output $taskHost --nologo --verbosity quiet *> $taskBuildLog
    if($LASTEXITCODE -ne 0){throw ('AI host build failed. Inspect '+$taskBuildLog)}
    $env:DREAMALPHA_DOTNET_EXE=$taskDotnet
    $env:DREAMALPHA_AI_HOST_DLL=Join-Path $taskHost 'AiReviewHost.dll'
}
$taskExisting=$null
try {$taskExisting=Invoke-RestMethod -Uri ($taskUrl+'health.json') -TimeoutSec 2} catch {}
if($taskExisting){
    if($taskExisting.service -ne 'DreamAlpha.GreenWeeks.Local' -or [IO.Path]::GetFullPath($taskExisting.root) -ne [IO.Path]::GetFullPath($taskQueries)){throw 'This port belongs to a different local service. Select another -Port.'}
    if($Restart){
        if($taskExisting.aiReviews -eq 1){
            $taskAiState=Invoke-RestMethod -Uri ($taskUrl+'api/ai/status') -TimeoutSec 5
            if($taskAiState.reviewInProgress){throw 'An AI review is in progress. Wait for it to finish, or cancel it in the stock page before restarting.'}
        }
        $taskListener=Get-NetTCPConnection -State Listen -LocalPort $Port -ErrorAction Stop | Select-Object -First 1
        $taskOwner=Get-CimInstance Win32_Process -Filter ("ProcessId="+$taskListener.OwningProcess)
        $taskExpected=Join-Path $PSScriptRoot 'green-weeks-server.mjs'
        if(-not $taskOwner -or $taskOwner.Name -ne 'node.exe' -or -not $taskOwner.CommandLine.Contains($taskExpected)){throw 'Restart refused: listener is not this dashboard script.'}
        Initialize-TaskAiHost
        $taskHostPrepared=$true
        Stop-Process -Id $taskOwner.ProcessId -ErrorAction Stop
        for($taskWait=0;$taskWait -lt 40;$taskWait++){if(-not(Get-NetTCPConnection -State Listen -LocalPort $Port -ErrorAction SilentlyContinue)){break};Start-Sleep -Milliseconds 100}
        if($taskExisting.aiReviews -eq 1){for($taskWait=0;$taskWait -lt 150;$taskWait++){if(-not(Get-NetTCPConnection -State Listen -LocalPort 8792 -ErrorAction SilentlyContinue)){break};Start-Sleep -Milliseconds 100}}
        $taskExisting=$null
    }
}
if(-not $taskExisting){
    if(Get-NetTCPConnection -State Listen -LocalPort $Port -ErrorAction SilentlyContinue){throw 'Port is occupied. No existing process was stopped; select another -Port.'}
    if(-not $taskHostPrepared){Initialize-TaskAiHost}
    $taskNode=(Get-Command node.exe -ErrorAction Stop).Source
    $taskScript=Join-Path $PSScriptRoot 'green-weeks-server.mjs'
    $taskProcess=Start-Process -FilePath $taskNode -ArgumentList @(('"'+$taskScript+'"'),'--root',('"'+$taskQueries+'"'),'--port',"$Port") -WorkingDirectory $taskProject -WindowStyle Hidden -RedirectStandardOutput (Join-Path $taskWork 'stdout.log') -RedirectStandardError (Join-Path $taskWork 'stderr.log') -PassThru
    $taskProcess.Id | Set-Content -LiteralPath (Join-Path $taskWork 'server.pid')
    $taskReady=$false
    for($taskAttempt=0;$taskAttempt -lt 30;$taskAttempt++){
        try {$taskHealth=Invoke-RestMethod -Uri ($taskUrl+'health.json') -TimeoutSec 1;if($taskHealth.service -eq 'DreamAlpha.GreenWeeks.Local'){$taskReady=$true;break}} catch {}
        Start-Sleep -Milliseconds 200
    }
    if(-not $taskReady){throw ('Local dashboard did not become ready. Inspect '+$taskWork)}
}
if($taskExisting -and $taskExisting.aiReviews -ne 1){Write-Warning 'This is the older dashboard. Rerun with -Restart to activate AI reviews.'}
Write-Output $taskUrl
if(-not $NoBrowser){Start-Process $taskUrl}
