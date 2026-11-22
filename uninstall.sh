#!/bin/bash
# Stops Claude Pace and removes everything install.sh added.
set -uo pipefail

LABEL="local.claudepace"
launchctl bootout "gui/$(id -u)/$LABEL" 2>/dev/null
rm -f "$HOME/Library/LaunchAgents/$LABEL.plist"
rm -rf "$HOME/Applications/ClaudePace.app"
rm -rf "$HOME/Library/Application Support/ClaudePace"
rm -f "$HOME/Library/Logs/ClaudePace.log"
echo "Claude Pace removed."
