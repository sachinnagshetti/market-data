param(
    [string]$BatchDirectory,
    [string]$LaunchPath
)
$ErrorActionPreference = 'Stop'
$taskScriptDirectory = if ($PSScriptRoot) { $PSScriptRoot } else { [IO.Path]::GetDirectoryName($MyInvocation.MyCommand.Path) }
if (-not $BatchDirectory) { $BatchDirectory=Join-Path $taskScriptDirectory '../Data/Backfills/daily-2025-12-05_2026-12-05' }
if (-not $LaunchPath) { $LaunchPath=Join-Path $taskScriptDirectory '../.work/daily-backfill-20261205/launch.json' }
function Read-SharedJson([string]$Path) {
    # Atomic checkpoint replacement needs delete sharing on Windows. Close before parsing.
    $taskStream = [IO.FileStream]::new($Path, [IO.FileMode]::Open, [IO.FileAccess]::Read,
        ([IO.FileShare]::ReadWrite -bor [IO.FileShare]::Delete))
    $taskReader = [IO.StreamReader]::new($taskStream)
    try { $taskText = $taskReader.ReadToEnd() } finally { $taskReader.Dispose() }
    return ($taskText | ConvertFrom-Json)
}
$taskState = Read-SharedJson (Join-Path $BatchDirectory 'status.json')
$taskManifest = Read-SharedJson (Join-Path $BatchDirectory 'manifest.json')
$taskLaunch = if (Test-Path -LiteralPath $LaunchPath) { Read-SharedJson $LaunchPath } else { $null }
$taskProcess = if ($taskLaunch) { Get-CimInstance Win32_Process -Filter ('ProcessId = ' + [int]$taskLaunch.process_id) -ErrorAction SilentlyContinue } else { $null }
$taskVerifiedProcess = $taskProcess -and $taskProcess.CommandLine.Contains($taskLaunch.binary_path) -and $taskProcess.CommandLine.Contains('--backfill-daily')
$taskCurrent = @($taskState.Items | Where-Object Status -eq 'in_progress')
$taskCompleted = @($taskState.Items | Where-Object Status -like 'completed*')
$taskCurrentIds = @($taskCurrent | ForEach-Object InstrumentId)
$taskCurrentSymbols = @($taskManifest.Members | Where-Object { $_.Instrument.instrument_id -in $taskCurrentIds } | ForEach-Object { $_.Instrument.exchange + ':' + $_.Instrument.symbol })
[pscustomobject]@{
    status = if ($taskState.Status -eq 'running' -and -not $taskVerifiedProcess) { 'stopped_unexpectedly' } else { $taskState.Status }
    checkpoint_status = $taskState.Status
    verified_process_running = [bool]$taskVerifiedProcess
    process_id = if ($taskVerifiedProcess) { $taskProcess.ProcessId } else { $null }
    from = $taskManifest.From
    to = $taskManifest.To
    interval = $taskManifest.Interval
    total = $taskState.Items.Count
    completed = $taskCompleted.Count
    empty = @($taskState.Items | Where-Object Status -eq 'completed_empty').Count
    short_history = @($taskState.Items | Where-Object Status -eq 'completed_short_history').Count
    held = @($taskState.Items | Where-Object Status -eq 'identity_review').Count
    failed = @($taskState.Items | Where-Object Status -match 'failed$').Count
    pending = @($taskState.Items | Where-Object { $_.Status -in 'pending','in_progress','awaiting_login','cancelled' }).Count
    verified_candles = ($taskCompleted | Measure-Object Candles -Sum).Sum
    current = $taskCurrentSymbols
    updated_at_utc = $taskState.UpdatedAtUtc
    failures = @($taskState.Items | Where-Object Status -match 'failed$' | Select-Object -First 5 InstrumentId,Status,Error)
} | ConvertTo-Json -Depth 5
