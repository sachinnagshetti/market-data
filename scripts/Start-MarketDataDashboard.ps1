param([ValidateRange(1024,65535)][int]$Port=8791,[switch]$NoBrowser,[switch]$Restart)
# The existing loopback server now hosts the complete query dashboard.
$ErrorActionPreference='Stop'
& (Join-Path $PSScriptRoot 'Start-GreenWeeksDashboard.ps1') -Port $Port -NoBrowser:$NoBrowser -Restart:$Restart
