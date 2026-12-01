# Builds dist\ClaudePace-win-x64.exe on Windows (needs the .NET 11 SDK: winget install Microsoft.DotNet.SDK.11).
# The .exe is self-contained: it runs on PCs without .NET installed.
#
#   .\build.ps1                  64-bit Intel/AMD (most PCs)
#   .\build.ps1 -Runtime win-arm64   ARM PCs (they also run the x64 build)
param([string]$Runtime = "win-x64")
$ErrorActionPreference = "Stop"
Set-Location $PSScriptRoot
$env:DOTNET_CLI_TELEMETRY_OPTOUT = "1"
$env:DOTNET_NOLOGO = "1"

dotnet test tests\ClaudePace.Core.Tests --nologo -v quiet
if ($LASTEXITCODE -ne 0) { throw "Tests failed" }

dotnet publish src\ClaudePace -c Release -r $Runtime --self-contained `
  -p:PublishSingleFile=true `
  -p:IncludeNativeLibrariesForSelfExtract=true `
  -p:EnableCompressionInSingleFile=true `
  -p:DebugType=none `
  -o "dist\$Runtime" --nologo -v quiet
if ($LASTEXITCODE -ne 0) { throw "Build failed" }

Copy-Item "dist\$Runtime\ClaudePace.exe" "dist\ClaudePace-$Runtime.exe" -Force
Write-Host "Built dist\ClaudePace-$Runtime.exe"
