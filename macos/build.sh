#!/bin/bash
# Builds build/ClaudePace.app from Sources/. Needs only the Xcode command line tools.
set -euo pipefail
cd "$(dirname "$0")"

APP="build/ClaudePace.app"
rm -rf "$APP"
mkdir -p "$APP/Contents/MacOS"
cp Info.plist "$APP/Contents/Info.plist"

swiftc -O -parse-as-library \
  -module-name ClaudePaceApp \
  -target "$(uname -m)-apple-macos14.0" \
  Sources/ClaudePace.swift \
  -o "$APP/Contents/MacOS/ClaudePace"

codesign --force --sign - "$APP" >/dev/null
echo "Built $APP"
