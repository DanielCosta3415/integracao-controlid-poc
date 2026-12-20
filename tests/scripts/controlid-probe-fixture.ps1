# Installed only inside a synthetic test directory, next to the unchanged probe.
[CmdletBinding()]
param([switch]$RequireHardwareContract, [string]$ReportPath, [guid]$RunId)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$case = $env:CONTROLID_TEST_REPORT_CASE
if (!$RequireHardwareContract -or $RunId -eq [guid]::Empty -or
    $ReportPath -cne "artifacts/reports/hardware/$RunId.md" -or
    $env:CONTROLID_DEVICE_URL -ne 'https://192.0.2.1') { throw 'Invalid synthetic invocation.' }

. (Join-Path $PSScriptRoot 'controlid-http-fixture.ps1')
$expectedPassword = $env:CONTROLID_PASSWORD
if ($case -eq 'missing') { exit 0 }
if ($case -eq 'stale') { $RunId = [guid]::NewGuid() }
& (Join-Path $PSScriptRoot 'probe.ps1') -RequireHardwareContract -ReportPath $ReportPath -RunId $RunId
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
if (($calls -join ',') -cne '/login.fcgi,/session_is_valid.fcgi,/system_information.fcgi,/logout.fcgi') {
    throw 'Unexpected synthetic request sequence.'
}
if ($case -eq 'failed-exit') { exit 1 }
if ($case -eq 'hang-after-report') {
    # Exceed normal pipe buffers before stalling to exercise concurrent draining.
    [Console]::Out.WriteLine(('x' * 131072))
    [Console]::Error.WriteLine(('y' * 131072))
    [IO.File]::WriteAllText((Join-Path $PSScriptRoot 'waiting.txt'), "$PID|$RunId")
    Start-Sleep -Seconds 30
    exit 0
}
if ($case -in @('before-run', 'after-run')) {
    $file = Join-Path (Split-Path -Parent $PSScriptRoot) $ReportPath
    $lines = [IO.File]::ReadAllLines($file)
    $days = if ($case -eq 'before-run') { -1 } else { 1 }
    $lines[4] = [DateTimeOffset]::UtcNow.AddDays($days).ToString(
        "'Data: 'yyyy-MM-dd HH:mm:ss zzz", [Globalization.CultureInfo]::InvariantCulture)
    [IO.File]::WriteAllLines($file, $lines, [Text.UTF8Encoding]::new($true))
}
exit 0
