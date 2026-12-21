# MonitorSwitch

Turn individual monitors on and off, choose the main display, and rotate screens — from **whichever screen you can actually see**, without opening Windows Settings.

<p>
  <img src="docs/panel.png" alt="The panel with one screen's card open" width="380">
  <img src="docs/settings.png" alt="Settings" width="380">
</p>

## Install (one click)

1. Download **[MonitorSwitch.exe](https://github.com/moritzschuster1-pixel/MonitorSwitch/releases/latest/download/MonitorSwitch.exe)**.
2. Double-click it and press **Install**.

It installs for your user only (no admin rights), starts right away, and starts with Windows from then on (turn that off in Settings).

> Windows may show **"Windows protected your PC"** the first time, because the exe isn't code-signed. Click **More info → Run anyway**. If you'd rather not trust a downloaded exe, build it yourself from source — see below.

**Updating:** download the new MonitorSwitch.exe, double-click it and press **Update**. Your settings and groups are kept.

## Uninstall (one click)

Any of these:

- Double-click the downloaded **MonitorSwitch.exe** again and press **Uninstall**
- Start menu → **Uninstall Monitors**
- **Settings → Apps → Installed apps → Monitors (MonitorSwitch) → Uninstall**

It removes everything it added: the program, its settings and groups, its shortcuts, its startup entry and its Apps entry. Your monitors stay set up exactly as they are.

## Why

If you share monitors between a Windows PC and another computer (say, a MacBook), the screen Windows treats as "main" is often showing the other machine. Windows then puts the system tray, Settings and new windows on a screen you can't see, and switching displays means changing monitor inputs back and forth.

MonitorSwitch puts a small button on the taskbar of **every** active screen. Click it on any screen and the panel opens right there.

## What it does

One panel, opened on whichever screen you're looking at:

- **Map** of how your screens are arranged (main marked ★). Click a screen in the map to open its card.
- **A card per screen** with an on/off switch. Click the card (or its arrow) to open that screen's settings right inside it: main display, rotation (0° / 90° / 180° / 270°), resolution, refresh rate and HDR.
- **Apply button or instant — your choice** (Settings › *Use an Apply button*, on by default). With it on, you tick what you want (screens on/off, main, rotation, resolution, refresh rate, HDR, a group) and press **Apply**; changed values are marked with a dot and **Reset** throws them away. With it off, every click takes effect at once.
- **Groups** — **+ New group** opens the group editor: type a name, drag screens into the group (or click them), click ★ on the one that should be main, Save. Click a group to use it; right-click it to edit or delete it. Also in the tray menu and on the command line (`--group NAME`).
- **All on**, **Only this screen**, and **Windows settings** (opens Settings › Display on the screen you're on).
- **Settings** (gear icon): Apply button or instant, an optional 15-second undo box after every change (off by default), light mode, start with Windows, restore after sleep.

The button on each taskbar has two parts: the screens icon opens the panel, the small arrow opens it with that screen's card already open.

**Remembers your setup** — every change you make here (panel, tray menu or command line) is saved in Windows' own display memory and in MonitorSwitch. Windows often reshuffles monitors when the PC wakes from sleep or a monitor reconnects; MonitorSwitch puts your setup back after wake, unlock and sign-in, and looks again for up to half a minute if one of your screens is slow to come back. Because Windows itself remembers it too, the sign-in screen appears on the main display you chose. (Turn this off with **Restore my setup after sleep** in Settings. While it is on, a change made in Windows Settings instead of here is put back at the next wake or unlock.)

**Never loses your picture** — before every change the whole setup is recorded, and afterwards it checks that every screen really came on. If one went dark (Windows sometimes says "done" anyway, for example when HDR and the new refresh rate don't go together), everything is put back by itself and the panel says why.

**Works without a mouse** — **Tab** moves through the panel, **Enter** or **Space** clicks, **Shift + F10** opens a group's menu, **Esc** goes back.

**Optional safety net** — switch on **Ask before keeping changes** in Settings and every change shows a "Keep these display settings?" box on every active screen; if nobody confirms within 15 seconds, it switches back (just like Windows does). It is off by default. If you ever end up on a screen you can't see, press **Win + P** and choose **Extend**.

## Ways to open it

| Where | How |
| --- | --- |
| Any screen | The small two-screens button at the left end of each taskbar (drag it to move it; right-click to reset) |
| Anywhere | **Ctrl + Shift + Alt + M** — opens on the screen your mouse is on (**Win + Ctrl + M** if another program already uses that) |
| Main screen | Tray icon next to the clock |
| Start menu | Search for **Monitors** |

The buttons hide while a fullscreen video or game is on that screen (each screen is judged by itself, so the button stays on your other screens), follow along when monitors are switched on, off or rotated, and pop back if Windows minimizes them (Win+D, sleep, sign-in).

The panel follows Windows' display scaling (125%, 150%, ...) and gets a little smaller when it wouldn't fit the screen.

## Build from source instead

Requirements: Windows 10 or 11. Nothing else — it's compiled with the C# compiler that's already part of Windows.

```powershell
git clone https://github.com/moritzschuster1-pixel/MonitorSwitch.git
cd MonitorSwitch
powershell -ExecutionPolicy Bypass -File .\install.ps1
```

This compiles `src/MonitorSwitch.cs` and runs the same per-user install as the download. `uninstall.ps1` removes it again. `test.ps1` runs the tests; they never change your screens or settings.

## Command line

```text
MonitorSwitch.exe --list                          monitors, on/off, main, resolution, position, orientation
MonitorSwitch.exe --group "Gaming"                switch to a saved group
MonitorSwitch.exe --only "27GL850"                turn on only this monitor
MonitorSwitch.exe --set "27GL850,DELL S2721DGF"   turn on exactly these
MonitorSwitch.exe --all                           turn every connected monitor on
MonitorSwitch.exe --primary "27GL850"             make this the main display
MonitorSwitch.exe --orient "27GL850" portrait     landscape | portrait | landscape-flipped | portrait-flipped
MonitorSwitch.exe --settings                      open display settings on the screen under the mouse
MonitorSwitch.exe --install / --uninstall         per-user install (no prompt) / remove (asks first)
MonitorSwitch.exe --uninstall-quiet               remove without asking
MonitorSwitch.exe --snapshot FILE.png [settings|open|group] [light] [scale=1.5]   save a picture of the panel (used for these docs)
```

Monitor names are the ones `--list` prints. Command-line changes apply immediately, without the 15-second safety box, and are remembered as your setup.

## How it works

It's a single C# file (`src/MonitorSwitch.cs`) using the Windows display APIs — the same ones the Settings app uses.

- **On/off:** hands Windows the set of monitors that should be active (`SetDisplayConfig`). Windows reuses the arrangement it remembers for that combination, so your usual layout comes back.
- **Main display:** Windows' main display is the one at position 0,0, so it shifts the whole desktop layout so the chosen monitor sits there.
- **Arrangement, rotation, resolution, refresh rate:** read live from `QueryDisplayConfig` / `EnumDisplaySettings`; changed with `ChangeDisplaySettingsEx`.
- **Checking and undo:** the setup before a change is kept as Windows reports it (`QueryDisplayConfig`) and handed back unchanged if a screen is lost; if even that fails, the same screens come on in a mode Windows picks, and as a last resort every connected screen.
- **HDR:** `DisplayConfigGetDeviceInfo` / `DisplayConfigSetDeviceInfo` (the Windows 11 24H2 HDR requests, falling back to the older advanced-colour ones).
- **Per-screen buttons:** small always-on-top windows placed on each screen's taskbar, rebuilt whenever the display layout changes.

## Security & privacy

Everything it does, so you can judge it:

- **No network access of any kind.** No telemetry, no update checks.
- **No admin rights.** Runs as your normal user and never asks for elevation.
- **What the installer writes** (all per-user, all removed by the uninstaller):
  - `%LOCALAPPDATA%\MonitorSwitch\MonitorSwitch.exe` (a copy of the downloaded exe), `positions.txt` (where you dragged the buttons), `prefs.txt` (your settings and your last monitor setup, by monitor name), `groups.txt` (your groups), `layouts.txt` (how your screens were arranged) and `error.log` (only if something goes wrong; capped at 200 KB)
  - A `MonitorSwitch` value under `HKCU\Software\Microsoft\Windows\CurrentVersion\Run`, so it starts when you sign in (the standard per-user startup entry; removed by Settings › Start with Windows and by the uninstaller, and only if it points at this program)
  - Version 1.3.0 used a Task Scheduler task instead; 1.3.1 and later delete that task on install, but only if it starts this program
  - Start menu shortcuts (`Monitors`, `Uninstall Monitors`)
  - `HKCU\Software\Microsoft\Windows\CurrentVersion\Uninstall\MonitorSwitch`, so it appears in Settings > Apps
  - It removes the "downloaded from the internet" marker (`Zone.Identifier`) from the **installed copy only**, after you click Install or Update. Without that, Windows would show a security prompt every time it starts with Windows. Your downloaded file is left untouched.
- **What it changes:** your display configuration (which monitors are on, the main display, orientation, resolution, refresh rate, HDR). Windows saves these like any change made in Settings.
- **Uninstall** deletes only the files listed above and the folder if it's then empty — never anything else.
- **Safety net (optional):** with **Ask before keeping changes** on, every change from the panel or tray shows the 15-second "Keep these display settings?" box; if that revert fails, it turns every connected screen on. Command-line switches apply immediately with no box. If you ever do end up on a screen you can't see, press **Win + P** and choose **Extend**.
- **Never dies silently:** errors are logged to `error.log`; if it crashes it restarts itself (once; it won't keep crashing in circles).
- **Hardening:** loads system DLLs only from System32 (checked with fake DLLs next to the exe); built with ASLR, DEP and high-entropy addresses; single-instance lock and hotkey are per-user; stops only its own installed copy when updating or uninstalling.
- **Verifiable download:** release exes are built by GitHub Actions from the source in this repo, with a SHA-256 checksum and a signed build-provenance attestation (`gh attestation verify MonitorSwitch.exe --repo moritzschuster1-pixel/MonitorSwitch`). The exe is **not code-signed**, so SmartScreen may warn on first run; on PCs with Smart App Control turned on it may be blocked — build from source instead.
- Single source file, no third-party dependencies — easy to read before you run it.

## License

MIT — see [LICENSE](LICENSE).
