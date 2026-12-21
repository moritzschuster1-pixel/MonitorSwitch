# Builds MonitorSwitch from source, then runs its built-in per-user installer (same as double-clicking the release exe).
# No admin rights needed. Uses the C# compiler that ships with Windows (.NET Framework 4.x).
$ErrorActionPreference = 'Stop'
$root  = $PSScriptRoot
$csc   = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (-not (Test-Path $csc)) { throw "C# compiler not found at $csc (.NET Framework 4.x is required)." }

$build = Join-Path $root 'build'
New-Item -ItemType Directory -Force $build | Out-Null
& $csc /nologo /codepage:65001 /target:winexe /optimize /highentropyva+ `
    /win32icon:"$root\assets\MonitorSwitch.ico" /out:"$build\MonitorSwitch.exe" `
    /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.Core.dll `
    "$root\src\MonitorSwitch.cs"
if ($LASTEXITCODE -ne 0) { throw 'Build failed.' }

$p = Start-Process "$build\MonitorSwitch.exe" -ArgumentList '--install' -Wait -PassThru
if ($p.ExitCode -ne 0) { throw 'Install failed.' }
$exe = Join-Path $env:LOCALAPPDATA 'MonitorSwitch\MonitorSwitch.exe'
Start-Process $exe -ArgumentList '--background'
Write-Host "Installed and started. Look for the button on each taskbar, or press Ctrl+Shift+Alt+M."
Write-Host "Uninstall: Settings > Apps > Monitors (MonitorSwitch), or run uninstall.ps1."
