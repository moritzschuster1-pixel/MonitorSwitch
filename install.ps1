# Builds MonitorSwitch from source and installs it for the current user.
# No admin rights needed. Uses the C# compiler that ships with Windows (.NET Framework 4.x).
$ErrorActionPreference = 'Stop'
$root   = $PSScriptRoot
$dest   = Join-Path $env:LOCALAPPDATA 'MonitorSwitch'
$csc    = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (-not (Test-Path $csc)) { throw "C# compiler not found at $csc (.NET Framework 4.x is required)." }

New-Item -ItemType Directory -Force $dest | Out-Null
Get-Process MonitorSwitch -ErrorAction SilentlyContinue | Stop-Process -Force
Start-Sleep -Milliseconds 500

Copy-Item (Join-Path $root 'assets\MonitorSwitch.ico') $dest -Force
& $csc /nologo /codepage:65001 /target:winexe /optimize `
    /win32icon:"$dest\MonitorSwitch.ico" /out:"$dest\MonitorSwitch.exe" `
    /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.Core.dll `
    (Join-Path $root 'src\MonitorSwitch.cs')
if ($LASTEXITCODE -ne 0) { throw 'Build failed.' }

$shell = New-Object -ComObject WScript.Shell
$startup = $shell.CreateShortcut((Join-Path ([Environment]::GetFolderPath('Startup')) 'MonitorSwitch.lnk'))
$startup.TargetPath = "$dest\MonitorSwitch.exe"; $startup.Arguments = '--background'; $startup.IconLocation = "$dest\MonitorSwitch.ico"; $startup.Save()
$menu = $shell.CreateShortcut((Join-Path ([Environment]::GetFolderPath('Programs')) 'Monitors.lnk'))
$menu.TargetPath = "$dest\MonitorSwitch.exe"; $menu.IconLocation = "$dest\MonitorSwitch.ico"; $menu.Description = 'Switch monitors on/off'; $menu.Save()

Start-Process "$dest\MonitorSwitch.exe" -ArgumentList '--background'
Write-Host "Installed to $dest and started. Look for the button on each taskbar, or press Ctrl+Alt+M."
