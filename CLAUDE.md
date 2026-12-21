# MonitorSwitch: notes for Claude

This repo is only MonitorSwitch, the Windows screen switcher. It is **public**: no personal details, no names of
other projects, no machine-specific paths in files, commits or screenshots.

## What it has to do (the owner's requirements)
1. Usable from whichever screen you can see: a button at the bottom left of **every** active screen, all the time.
2. Starts by itself at sign-in and stays running.
3. Tick first, then **Apply** is the default; instant mode is a setting. No "keep changes?" box unless switched on.
4. Per screen, opened in place: main display, rotation, resolution, refresh rate, HDR.
5. Named groups with drag and drop. At least one real monitor always stays on (a VR headset doesn't count).
6. The panel stays where it is after a change; text is never cut off; one consistent design.
7. One-click install, update and uninstall. Only the newest version on GitHub and on the PC.

## Working on it
- One source file, `src/MonitorSwitch.cs`, compiled with the C# compiler in Windows (C# 5: no `$""`, `?.` or `nameof`).
- `test.ps1` builds with warnings as errors and runs `tests/Tests.cs`. Add a test for every logic bug you fix.
- Panel layout is in 96-dpi units; draw text only through `Txt`, which scales. Check pages with
  `MonitorSwitch.exe --snapshot FILE.png [settings|open|group] [light] [scale=1.5]`; it changes nothing.
- Every display change goes through `Ccd.Guard`, `SetModeSafely`, `SetHdrSafely` or `Apply`: Windows can answer "success" and leave
  a screen dark, so the result is always checked. Never call `SetMode` / `SetHdr` / `SetPrimary` bare.
- Never switch real screens to test without asking first, and never with only one screen on.
- Release: raise `Installer.Version` **and** both assembly versions, push to `main`. GitHub Actions tests, builds,
  attests and publishes, then deletes the older releases. Without a version change nothing is released.
- Installing from inside the Claude desktop app: its own shell writes to a private copy of AppData and HKCU, so a real
  install has to run in the Terminal panel, and the program has to be started through Explorer (a shortcut), or it
  ends when Claude closes.
- Say what was tested on real screens and what was not.
