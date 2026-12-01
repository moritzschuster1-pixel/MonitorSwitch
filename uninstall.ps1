# Removes MonitorSwitch for the current user by running its built-in uninstaller.
$exe = Join-Path $env:LOCALAPPDATA 'MonitorSwitch\MonitorSwitch.exe'
if (Test-Path $exe) {
    Start-Process $exe -ArgumentList '--uninstall-quiet' -Wait
    Write-Host 'MonitorSwitch removed.'
} else {
    Write-Host 'MonitorSwitch is not installed.'
}
