# Claude Pace

A small card that pops up in the top-right corner whenever you open the Claude app, plus a menu bar icon you can check at any time. It shows:

- **Weekly used**: your real weekly usage, the same number as Settings → Usage
- **Target by now**: how much you could have used so far if you spread the week evenly
- **Verdict**: under pace, on pace, over pace, or almost out
- **5-hour limit**: how much of the current 5-hour window you've used, with a bar, a time marker and a "resets in 1h 59m" countdown
- When the weekly limit resets and about how much per day you have left

The card follows light and dark mode and uses Liquid Glass on macOS 26 and later. It closes by itself after about 10 seconds; hovering keeps it open. Its Claude-style spark spins while your usage is being checked.

## Controls

| Do this | What happens |
|---|---|
| **Drag** the card | Moves it, onto any screen. The spot is remembered. |
| **Drag the corner grip** (bottom-right, on hover) | Resizes it from 80% to 180%. The size is remembered. |
| **Click 🔓** (top-right) | Locks it: the card stays on screen and clicks pass through to what's underneath. |
| **Hold ⌥ Option** while locked | Makes the card clickable again (orange outline) so you can move, resize, unlock or close it. |
| **Click ✕** (top-left, on hover) | Closes it. Closing a locked card also unlocks it. |

Once you move, resize or lock the card, it stops closing by itself. A card left on screen refreshes your usage every 5 minutes and its target every minute. A locked card comes back after a restart. If Claude is opened while a card is already showing, that card refreshes instead of a second one opening.

To reset position and size, use **Reset Card Position & Size** in the menu bar.

## Menu bar

The spark icon in the menu bar shows your weekly % next to it. It turns **orange** when you're over pace and **red** when you're far over or almost out (or the 5-hour window is at 90%+). It spins while usage is being checked: every 10 minutes, whenever you open the menu (if the data is over a minute old), and with **Refresh Now**.

Clicking it opens:

- a mini card with the weekly and 5-hour bars
- **Show Card**, **Lock Card on Screen / Unlock Card**, **Reset Card Position & Size**, **Refresh Now**
- **Show in Menu Bar** ▸ Weekly %, 5-Hour %, Both, or Icon Only
- **Quit Claude Pace**: stays quit until your next login. To start it again sooner:

```bash
launchctl kickstart gui/$(id -u)/local.claudepace
```

## How the numbers work

The usage comes from the official Claude Code command `claude -p /usage`. The `claude` command answers this itself: it doesn't use any of your limit, and this app never reads your login.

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

## Install / uninstall

```bash
./install.sh     # builds, copies to ~/Applications, starts at every login
./uninstall.sh   # removes everything
```

`install.sh` puts the app in `~/Applications/ClaudePace.app` and adds a login item at `~/Library/LaunchAgents/local.claudepace.plist`. Run it again after changing the code.

## Commands

```bash
~/Applications/ClaudePace.app/Contents/MacOS/ClaudePace --print        # numbers in Terminal
~/Applications/ClaudePace.app/Contents/MacOS/ClaudePace --show         # show the card now
~/Applications/ClaudePace.app/Contents/MacOS/ClaudePace --demo 70      # preview with a fake 70%
```

Add `--keep` to `--show` or `--demo` to keep the card open until you close it.

## Troubleshooting

- **"Not logged in" on the card**: the Claude Code login expired. Run `claude auth login` in Terminal once.
- **Logs**: `~/Library/Logs/ClaudePace.log`
- **Last numbers seen** (shown when the check fails): `~/Library/Application Support/ClaudePace/last-usage.json`
- **Card position, size and lock**: `~/Library/Application Support/ClaudePace/card.json`

## Files

- `Sources/ClaudePace.swift`: the whole app (usage reading, pace math, card UI)
- `Info.plist`: app bundle info (`LSUIElement`, so it has no Dock icon)
- `build.sh`, `install.sh`, `uninstall.sh`
