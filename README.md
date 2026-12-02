# MonitorSwitch

Turn individual monitors on and off, choose the main display, and rotate screens — from **whichever screen you can actually see**, without opening Windows Settings.

<p>
  <img src="docs/panel.png" alt="Monitors tab" width="380">
  <img src="docs/layout.png" alt="Layout & orientation tab" width="380">
</p>

## Install (one click)

1. Download **[MonitorSwitch.exe](https://github.com/moritzschuster1-pixel/MonitorSwitch/releases/latest/download/MonitorSwitch.exe)** from the latest release.
2. Double-click it and press **OK**.

That's it — it installs for your user only (no admin rights), starts right away, and starts with Windows from then on.

> Windows may show **"Windows protected your PC"** the first time, because the exe isn't code-signed. Click **More info → Run anyway**. If you'd rather not trust a downloaded exe, build it yourself from source — see below.

## Uninstall (one click)

Any of these:

- **Settings → Apps → Installed apps → Monitors (MonitorSwitch) → Uninstall**
- Start menu → **Uninstall Monitors**

It removes everything it added: the program folder, its shortcuts and its Apps entry. Your monitors stay set up exactly as they are.

## Why

If you share monitors between a Windows PC and another computer (say, a MacBook), the screen Windows treats as "main" is often showing the other machine. Windows then puts the system tray, Settings and new windows on a screen you can't see, and switching displays means changing monitor inputs back and forth.

MonitorSwitch puts a small button on the taskbar of **every** active screen. Click it on any screen and the panel opens right there.

## What it does

**Monitors tab**

- **On/off switch per monitor** — run all of them, any two, or just one. Hit **Apply**.
- **Double-click a monitor** to switch to only that one.
- **Set main** — makes that monitor the Windows main display, instantly.
- **Only this screen** — keep just the screen you're looking at.
- **All on** — turn everything back on.
- **Open Windows display settings on this screen** — opens Settings › Display and moves it to the screen you're on (Windows normally opens it wherever it was last).

**Layout & orientation tab**

- A live map of how Windows has your screens arranged — positions, resolutions, which one is main, sideways screens drawn tall.
- **Orientation per monitor** — Landscape, Portrait, Landscape (flipped), Portrait (flipped). Read straight from Windows, changeable in one click.

**Remembers your setup** — when you click **Keep changes**, that setup is saved in Windows' own display memory and in MonitorSwitch. Windows often reshuffles monitors when the PC wakes from sleep or a monitor reconnects; MonitorSwitch puts your setup back after wake, unlock and sign-in. Because Windows itself remembers it too, the sign-in screen appears on the main display you chose. (Turn this off with the tray icon's **Restore my setup after sleep**.)

**Safety net** — after any change from the panel or tray, a "Keep these display settings?" box appears on every active screen. If nobody confirms within 15 seconds, it switches back (just like Windows does). So you can't lock yourself onto a screen you can't see, or a screen turned the wrong way.

## Ways to open it

| Where | How |
| --- | --- |
| Any screen | The small two-screens button at the left end of each taskbar (drag it to move it; right-click to reset) |
| Anywhere | **Win + Ctrl + M** — opens on the screen your mouse is on |
| Main screen | Tray icon next to the clock |
| Start menu | Search for **Monitors** |

The buttons hide while a fullscreen video or game is playing on that screen, follow along when monitors are switched on or off, and pop back if Windows minimizes them (Win+D, sleep, sign-in).

## Build from source instead

Requirements: Windows 10 or 11. Nothing else — it's compiled with the C# compiler that's already part of Windows.

```powershell
git clone https://github.com/moritzschuster1-pixel/MonitorSwitch.git
cd MonitorSwitch
powershell -ExecutionPolicy Bypass -File .\install.ps1
```

This compiles `src/MonitorSwitch.cs` and runs the same per-user install as the download. `uninstall.ps1` removes it again.

## Command line

```text
MonitorSwitch.exe --list                          monitors, on/off, main, resolution, position, orientation
MonitorSwitch.exe --only "27GL850"                turn on only this monitor
MonitorSwitch.exe --set "27GL850,DELL S2721DGF"   turn on exactly these
MonitorSwitch.exe --all                           turn every connected monitor on
MonitorSwitch.exe --primary "27GL850"             make this the main display
MonitorSwitch.exe --orient "27GL850" portrait     landscape | portrait | landscape-flipped | portrait-flipped
MonitorSwitch.exe --settings                      open display settings on the screen under the mouse
MonitorSwitch.exe --install / --uninstall         per-user install (no prompt) / remove (asks first)
MonitorSwitch.exe --uninstall-quiet               remove without asking
MonitorSwitch.exe --snapshot FILE.png [layout]    save a picture of the panel (used for these docs)
```

Monitor names are the ones `--list` prints. Command-line changes apply immediately, without the 15-second safety box.

## How it works

It's a single C# file (`src/MonitorSwitch.cs`) using the Windows display APIs — the same ones the Settings app uses.

- **On/off:** hands Windows the set of monitors that should be active (`SetDisplayConfig`). Windows reuses the arrangement it remembers for that combination, so your usual layout comes back.
- **Main display:** Windows' main display is the one at position 0,0, so it shifts the whole desktop layout so the chosen monitor sits there.
- **Layout & orientation:** read live from `QueryDisplayConfig`; rotation is changed with `ChangeDisplaySettingsEx`.
- **Per-screen buttons:** small always-on-top windows placed on each screen's taskbar, rebuilt whenever the display layout changes.

## Security & privacy

Everything it does, so you can judge it:

- **No network access of any kind.** No telemetry, no update checks.
- **No admin rights.** Runs as your normal user and never asks for elevation.
- **What the installer writes** (all per-user, all removed by the uninstaller):
  - `%LOCALAPPDATA%\MonitorSwitch\MonitorSwitch.exe` (a copy of the downloaded exe), `positions.txt` (where you dragged the buttons), `prefs.txt` (the monitor setup you last kept, by monitor name) and `error.log` (only if something goes wrong; capped at 200 KB)
  - Shortcuts: Startup folder (`MonitorSwitch.lnk`, so it runs at sign-in) and Start menu (`Monitors`, `Uninstall Monitors`)
  - `HKCU\Software\Microsoft\Windows\CurrentVersion\Uninstall\MonitorSwitch`, so it appears in Settings > Apps
  - It removes the "downloaded from the internet" marker (`Zone.Identifier`) from the **installed copy only**, after you click OK. Without that, Windows would show a security prompt every time it starts with Windows. Your downloaded file is left untouched.
- **What it changes:** your display configuration (which monitors are on, the main display, orientation). Windows saves these like any change made in Settings.
- **Uninstall** deletes only the files listed above and the folder if it's then empty — never anything else.
- **Safety net:** every change made from the panel or the tray shows the 15-second "Keep these display settings?" box; if that revert fails, it turns every connected screen on. Command-line switches apply immediately with no box. If you ever do end up on a screen you can't see, press **Win + P** and choose **Extend**.
- **Never dies silently:** errors are logged to `error.log`; if it crashes it restarts itself.
- **Hardening:** loads system DLLs only from System32; single-instance lock and hotkey are per-user; stops only its own installed copy when updating or uninstalling.
- **Verifiable download:** release exes are built by GitHub Actions from the source in this repo, with a SHA-256 checksum and a signed build-provenance attestation (`gh attestation verify MonitorSwitch.exe --repo moritzschuster1-pixel/MonitorSwitch`). The exe is **not code-signed**, so SmartScreen may warn on first run; on PCs with Smart App Control turned on it may be blocked — build from source instead.
- Single source file, no third-party dependencies — easy to read before you run it.

## License

MIT — see [LICENSE](LICENSE).
