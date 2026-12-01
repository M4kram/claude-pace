#!/bin/bash
# Builds windows/dist/ClaudePace.exe from a Mac or Linux machine (needs the .NET 11 SDK).
# The .exe is self-contained: the Windows PC doesn't need .NET installed.
#
#   ./build.sh            64-bit Intel/AMD (most PCs)
#   ./build.sh win-arm64  ARM PCs (Snapdragon); they also run the x64 build
set -euo pipefail
cd "$(dirname "$0")"

RID="${1:-win-x64}"
export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1
[ -z "${DOTNET_ROOT:-}" ] && [ -d /opt/homebrew/opt/dotnet/libexec ] && export DOTNET_ROOT=/opt/homebrew/opt/dotnet/libexec

dotnet test tests/ClaudePace.Core.Tests --nologo -v quiet
dotnet publish src/ClaudePace -c Release -r "$RID" --self-contained \
  -p:PublishSingleFile=true \
  -p:IncludeNativeLibrariesForSelfExtract=true \
  -p:EnableCompressionInSingleFile=true \
  -p:DebugType=none \
  -o "dist/$RID" --nologo -v quiet
cp "dist/$RID/ClaudePace.exe" "dist/ClaudePace-$RID.exe"
echo "Built windows/dist/ClaudePace-$RID.exe ($(du -h "dist/ClaudePace-$RID.exe" | cut -f1))"
