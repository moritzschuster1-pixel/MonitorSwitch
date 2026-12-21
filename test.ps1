# Builds and runs the tests (tests\Tests.cs). Doesn't change your screens or settings.
$ErrorActionPreference = 'Stop'
$build = Join-Path $PSScriptRoot 'build'
New-Item -ItemType Directory -Force $build | Out-Null
& "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe" /nologo /warn:4 /warnaserror /codepage:65001 /target:exe /main:Tests /out:"$build\Tests.exe" `
    /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.Core.dll "$PSScriptRoot\src\MonitorSwitch.cs" "$PSScriptRoot\tests\Tests.cs"
if ($LASTEXITCODE -ne 0) { throw 'Test build failed.' }
& "$build\Tests.exe"
if ($LASTEXITCODE -ne 0) { throw 'Tests failed.' }
