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
exit 0
