# Claude Pace

Know at a glance whether your Claude usage is on pace for the week. Works on **macOS** and **Windows**.

When you open the Claude app, a small card appears next to it. A menu bar icon (Mac) or tray icon (Windows) keeps the numbers one click away. They show:

- **Weekly used**: your real weekly usage, the same number as Settings → Usage
- **Target by now**: how much you could have used so far if you spread the week evenly
- **Verdict**: under pace, on pace, over pace, or almost out
- **5-hour limit**: how much of the current 5-hour window you've used, with a bar, a time marker and a "resets in 1h 59m" countdown
- When the weekly limit resets and about how much per day you have left

The card follows light and dark mode. It closes by itself after about 10 seconds; hovering keeps it open. Its Claude-style spark spins while your usage is being checked.

## How the numbers work

The usage comes from the official Claude Code command `claude -p /usage`, so **Claude Code must be installed and signed in** on the computer. The `claude` command answers this itself: it doesn't use any of your limit, and this app never reads your login.

The target is based on time, counted to the minute since the last reset:

```
target = time since last reset ÷ 7 days × 100
```

For example, if the reset is Wednesday at 7:59 AM, then Sunday at 2 AM is 3.75 days in, so the target is about 53%.

The 5-hour limit works the same way over its 5-hour window. Once a window has ended, it shows 0% until your next message starts a new one.

Verdict bands, comparing used with target:

| Difference | Verdict |
|---|---|
| more than 5% under | green: "under pace" |
| within ±5% | blue: "on pace" |
| 5–15% over | orange: "ease off a little" |
| more than 15% over, or 95%+ used | red |

## Card controls (both platforms)

| Do this | What happens |
|---|---|
| **Drag** the card | Moves it, onto any screen. The spot is remembered. |
| **Drag the corner grip** (bottom-right, on hover) | Resizes it from 80% to 180%. The size is remembered. |
| **Click the lock** (top-right) | Locks it: the card stays on screen and clicks pass through to what's underneath. |
| **Hold ⌥ Option** (Mac) / **Alt** (Windows) while locked | Makes the card clickable again (orange outline) so you can move, resize, unlock or close it. |
| **Click ✕** (on hover) | Closes it. Closing a locked card also unlocks it. |

Once you move, resize or lock the card, it stops closing by itself. A card left on screen refreshes your usage every 5 minutes and its target every minute. A locked card comes back after a restart. If Claude is opened while a card is already showing, that card refreshes instead of a second one opening.

---

## macOS

A Swift app in [`macos/`](macos). It uses Liquid Glass on macOS 26 and later.

### Install / uninstall

```bash
macos/install.sh     # builds, copies to ~/Applications, starts at every login
macos/uninstall.sh   # removes everything
```

`install.sh` puts the app in `~/Applications/ClaudePace.app` and adds a login item at `~/Library/LaunchAgents/local.claudepace.plist`. It only needs the Xcode command line tools. Run it again after changing the code.

### Menu bar

The spark icon in the menu bar shows your weekly % next to it. It turns **orange** when you're over pace and **red** when you're far over or almost out (or the 5-hour window is at 90%+). It spins while usage is being checked: every 10 minutes, whenever you open the menu (if the data is over a minute old), and with **Refresh Now**.

Clicking it opens:

- a mini card with the weekly and 5-hour bars
- **Show Card**, **Lock Card on Screen / Unlock Card**, **Reset Card Position & Size**, **Refresh Now**
- **Show in Menu Bar** ▸ Weekly %, 5-Hour %, Both, or Icon Only
- **Quit Claude Pace**: stays quit until your next login. To start it again sooner, search **Claude Pace** in Spotlight, or:

```bash
launchctl kickstart gui/$(id -u)/local.claudepace
```

### Commands

```bash
~/Applications/ClaudePace.app/Contents/MacOS/ClaudePace --print        # numbers in Terminal
~/Applications/ClaudePace.app/Contents/MacOS/ClaudePace --show         # show the card now
~/Applications/ClaudePace.app/Contents/MacOS/ClaudePace --demo 70      # preview with a fake 70%
```

Add `--keep` to `--show` or `--demo` to keep the card open until you close it.

### Files and troubleshooting

- **"Not logged in" on the card**: the Claude Code login expired. Run `claude auth login` in Terminal once.
- **Logs**: `~/Library/Logs/ClaudePace.log`
- **Last numbers seen** (shown when the check fails): `~/Library/Application Support/ClaudePace/last-usage.json`
- **Card position, size and lock**: `~/Library/Application Support/ClaudePace/card.json`

---

## Windows

A C# / WPF app in [`windows/`](windows), for Windows 10 and 11. It's a single self-contained `.exe`, so the PC doesn't need .NET installed.

### Build the .exe

On a Mac or Linux machine with the .NET 11 SDK (`brew install dotnet` on a Mac):

```bash
windows/build.sh
```

On Windows with the .NET 11 SDK (`winget install Microsoft.DotNet.SDK.11`):

```powershell
windows\build.ps1
```

Both run the tests first, then write `windows/dist/ClaudePace-win-x64.exe` (about 75 MB). For ARM PCs, pass `win-arm64`; ARM PCs also run the x64 build.

### Install / uninstall

Copy `ClaudePace-win-x64.exe` and `windows/install.ps1` into the same folder on the PC, then in that folder:

```powershell
powershell -ExecutionPolicy Bypass -File install.ps1
```

This copies the app to `%LOCALAPPDATA%\Programs\ClaudePace`, adds a **Claude Pace** Start menu shortcut, and starts it. No admin rights are needed. On first run it turns on **Start with Windows**; you can switch that off in the tray menu.

You can also just double-click the `.exe`. If Windows SmartScreen says it doesn't recognize the app (it isn't code-signed), click **More info → Run anyway**.

To remove it:

```powershell
powershell -ExecutionPolicy Bypass -File uninstall.ps1
```

### Tray icon

The spark sits in the taskbar's notification area (it may be under the **^** arrow; drag it out to keep it visible). It turns **orange** or **red** like the Mac icon, and spins while usage is being checked.

- **Left-click** shows the card.
- **Right-click** opens the menu: weekly and 5-hour lines, **Show Card**, **Lock Card on Screen / Unlock Card**, **Reset Card Position and Size**, **Refresh Now**, **Show in Tray** ▸ Spark Icon, Weekly %, or 5-Hour % (the number is drawn inside the icon), **Start with Windows**, and **Quit Claude Pace**.

Opening the app again while it's running shows the card.

### Commands

```powershell
ClaudePace.exe --print        # numbers in the terminal
ClaudePace.exe --show         # start (or ask the running copy) and show the card now
ClaudePace.exe --demo 70      # preview with a fake 70%, no tray
```

Add `--keep` to `--demo` to keep the card open until you close it.

### Files and troubleshooting

- **"Couldn't find the claude command"**: install Claude Code. The app looks in `%USERPROFILE%\.local\bin\claude.exe` and on your `PATH`.
- **"Not logged in"**: run `claude auth login` in a terminal once.
- **No card when Claude opens**: the app watches for the Claude desktop app's `claude.exe`. If yours runs under a different name, set the `CLAUDE_PACE_WATCH` environment variable to that process name (without `.exe`).
- **Logs, last numbers, card settings**: `%LOCALAPPDATA%\ClaudePace\` (`ClaudePace.log`, `last-usage.json`, `card.json`)

---

## Repository layout

| Path | What's there |
|---|---|
| `macos/Sources/ClaudePace.swift` | The whole Mac app (usage reading, pace math, card, menu bar) |
| `macos/Info.plist` | App bundle info (`LSUIElement`, so it has no Dock icon) |
| `macos/build.sh`, `install.sh`, `uninstall.sh` | Build, install and remove on a Mac |
| `windows/src/ClaudePace.Core` | Usage parsing, pace math and verdicts (plain .NET, testable anywhere) |
| `windows/src/ClaudePace` | The Windows app: card window, tray icon, Claude watcher |
| `windows/tests/ClaudePace.Core.Tests` | Tests for the Core logic |
| `windows/build.sh`, `build.ps1` | Build the `.exe` from a Mac/Linux or Windows machine |
| `windows/install.ps1`, `uninstall.ps1` | Install and remove on Windows |
