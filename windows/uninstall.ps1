# Removes everything install.ps1 and the app added.
#   powershell -ExecutionPolicy Bypass -File uninstall.ps1
$ErrorActionPreference = "SilentlyContinue"

Get-Process ClaudePace | Stop-Process -Force
Start-Sleep -Milliseconds 500

Remove-ItemProperty -Path "HKCU:\Software\Microsoft\Windows\CurrentVersion\Run" -Name "ClaudePace"
Remove-Item (Join-Path ([Environment]::GetFolderPath("Programs")) "Claude Pace.lnk") -Force
Remove-Item (Join-Path $env:LOCALAPPDATA "Programs\ClaudePace") -Recurse -Force
Remove-Item (Join-Path $env:LOCALAPPDATA "ClaudePace") -Recurse -Force   # settings, cache and log

Write-Host "Claude Pace removed."
