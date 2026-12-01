# MonitorSwitch

Turn individual monitors on and off, and choose the main display, from **whichever screen you can actually see** — without opening Windows Settings.

![The Monitors panel](docs/panel.png)

## Why

If you share monitors between a Windows PC and another computer (say, a MacBook), the screen Windows treats as "main" is often showing the other machine. Windows then puts the system tray, Settings and new windows on a screen you can't see, and switching displays means changing monitor inputs back and forth.

MonitorSwitch puts a small button on the taskbar of **every** active screen. Click it on any screen and the panel opens right there.

## What it does

- **On/off switch per monitor** — run all of them, any two, or just one. Hit **Apply**.
- **Double-click a monitor** to switch to only that one.
- **Set main** — makes that monitor the Windows main display, instantly.
- **Only this screen** — keep just the screen you're looking at.
- **All on** — turn everything back on.
- **Open Windows display settings on this screen** — opens Settings › Display and moves it to the screen you're on (Windows normally opens it wherever it was last).
- **Safety net** — after any change, a "Keep these display settings?" box appears on every active screen. If nobody confirms within 15 seconds, it switches back (just like Windows does). So you can't lock yourself onto a screen you can't see.

## Ways to open it

| Where | How |
| --- | --- |
| Any screen | The small two-screens button at the left end of each taskbar (drag it to move it; right-click to reset) |
| Anywhere | **Ctrl + Alt + M** — opens on the screen your mouse is on |
| Main screen | Tray icon next to the clock |
| Start menu | Search for **Monitors** |

The buttons hide while a fullscreen video or game is playing on that screen, and they follow along when monitors are switched on or off.

## Install

Requirements: Windows 10 or 11. Nothing else — it's compiled with the C# compiler that's already part of Windows. No admin rights needed.

```powershell
git clone https://github.com/moritzschuster1-pixel/MonitorSwitch.git
cd MonitorSwitch
powershell -ExecutionPolicy Bypass -File .\install.ps1
```

This builds `MonitorSwitch.exe` into `%LOCALAPPDATA%\MonitorSwitch`, adds it to your Startup folder (so it runs at sign-in) and to the Start menu, and starts it.

To remove it: `powershell -ExecutionPolicy Bypass -File .\uninstall.ps1`

## Command line

```text
MonitorSwitch.exe --list                    list monitors, which are on, which is main
MonitorSwitch.exe --only "27GL850"          turn on only this monitor
MonitorSwitch.exe --set "27GL850,DELL S2721DGF"   turn on exactly these
MonitorSwitch.exe --all                     turn every connected monitor on
MonitorSwitch.exe --primary "27GL850"       make this the main display
MonitorSwitch.exe --settings                open display settings on the screen under the mouse
```

Monitor names are the ones `--list` prints. Command-line changes apply immediately, without the 15-second safety box.

## How it works

It's a single C# file (`src/MonitorSwitch.cs`) using the Windows **CCD display API** (`QueryDisplayConfig` / `SetDisplayConfig`) — the same mechanism the Settings app uses.

- **Turning monitors on/off:** it hands Windows the set of monitors that should be active. Windows reuses the arrangement it remembers for that combination, so your usual layout comes back.
- **Main display:** Windows' main display is the one at position 0,0, so it shifts the whole desktop layout so the chosen monitor sits there.
- **Per-screen buttons:** small always-on-top windows placed on each screen's taskbar, rebuilt whenever the display layout changes.

## Security & privacy

- No network access of any kind. No telemetry.
- Runs as your normal user; never asks for admin rights.
- Only changes display configuration — nothing else on the system.
- Stores one file: `%LOCALAPPDATA%\MonitorSwitch\positions.txt` (where you dragged the buttons).
- Single source file, no third-party dependencies — easy to read before you build it.

## License

MIT — see [LICENSE](LICENSE).
