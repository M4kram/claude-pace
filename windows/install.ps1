# Installs Claude Pace for the current user (no admin rights needed):
#   - copies ClaudePace.exe to %LOCALAPPDATA%\Programs\ClaudePace
#   - adds a Start menu shortcut
#   - starts it (it adds itself to "Start with Windows" on first run; the tray menu turns that off)
#
# Run from the folder with the .exe:   powershell -ExecutionPolicy Bypass -File install.ps1
param([string]$Exe)
$ErrorActionPreference = "Stop"

if (-not $Exe) {
    $Exe = @("$PSScriptRoot\ClaudePace.exe", "$PSScriptRoot\ClaudePace-win-x64.exe",
             "$PSScriptRoot\ClaudePace-win-arm64.exe", "$PSScriptRoot\dist\ClaudePace-win-x64.exe") |
           Where-Object { Test-Path $_ } | Select-Object -First 1
}
if (-not $Exe -or -not (Test-Path $Exe)) { throw "ClaudePace.exe not found next to install.ps1. Pass it with -Exe <path>." }

$dest = Join-Path $env:LOCALAPPDATA "Programs\ClaudePace"
$target = Join-Path $dest "ClaudePace.exe"

# Stop a running copy so the file can be replaced.
Get-Process ClaudePace -ErrorAction SilentlyContinue | Stop-Process -Force
Start-Sleep -Milliseconds 500

New-Item -ItemType Directory -Force -Path $dest | Out-Null
Copy-Item $Exe $target -Force
Unblock-File $target -ErrorAction SilentlyContinue   # drop the "downloaded from the internet" mark

$shortcut = Join-Path ([Environment]::GetFolderPath("Programs")) "Claude Pace.lnk"
$shell = New-Object -ComObject WScript.Shell
$link = $shell.CreateShortcut($shortcut)
$link.TargetPath = $target
$link.WorkingDirectory = $dest
$link.Description = "Claude usage pace"
$link.Save()

Start-Process $target -ArgumentList "--show"
Write-Host "Installed to $target. Look for the spark in the taskbar tray (it may be under the ^ arrow)."
