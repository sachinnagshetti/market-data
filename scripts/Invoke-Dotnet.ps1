# Use the user-local SDK without changing the machine or user's PATH.
$ErrorActionPreference = 'Stop'
$taskSdkDirectory = Join-Path $env:LOCALAPPDATA 'DreamAlpha/dotnet'
$taskDotnet = Join-Path $taskSdkDirectory 'dotnet.exe'
if (-not (Test-Path -LiteralPath $taskDotnet)) {
    throw 'Install the .NET 10 SDK into %LOCALAPPDATA%\DreamAlpha\dotnet first.'
}
$env:DOTNET_ROOT = $taskSdkDirectory
$env:PATH = $taskSdkDirectory + [IO.Path]::PathSeparator + $env:PATH
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
& $taskDotnet @args
exit $LASTEXITCODE
