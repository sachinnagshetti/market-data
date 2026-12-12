$ErrorActionPreference = 'Stop'
$taskDataDirectory = 'D:\Dream Alpha\Market Data\Data\SqlServer'
$taskExpectedDirectory = [IO.Path]::GetFullPath($taskDataDirectory)
if ($taskExpectedDirectory -ne 'D:\Dream Alpha\Market Data\Data\SqlServer') {
    throw 'Unexpected storage directory.'
}
$null = New-Item -ItemType Directory -Path $taskExpectedDirectory -Force
$taskService = Get-CimInstance Win32_Service | Where-Object Name -eq 'MSSQL$SQLEXPRESS'
if ($taskService.StartName -ne 'NT Service\MSSQL$SQLEXPRESS') {
    throw 'SQL Server service identity changed. Review the required directory grant before continuing.'
}
& icacls.exe $taskExpectedDirectory /grant 'NT SERVICE\MSSQL$SQLEXPRESS:(OI)(CI)M'
if ($LASTEXITCODE -ne 0) { throw 'Could not grant SQL Server access. Run this storage script as Windows administrator.' }
Write-Output "SQL Server storage prepared: $taskExpectedDirectory"
