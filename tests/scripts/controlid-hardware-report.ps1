# Exercise the real probe and report reader with in-memory HTTP responses only.
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
. (Join-Path $repo 'tools/controlid-hardware-policy.ps1')
$probe = Join-Path $repo 'tools/contract-controlid-device.ps1'
$relative = "artifacts/test-readiness/synthetic-$([guid]::NewGuid())"
. (Join-Path $PSScriptRoot 'controlid-http-fixture.ps1')
$expectedPassword = [guid]::NewGuid().ToString('N')

function Assert-InvalidReport([string]$File, [guid]$Id) {
    try { Assert-HardwareReport $File $Id }
    catch {
        if ($_.Exception.Message -notin @('Missing hardware report.', 'Invalid hardware report.')) { throw }
        return
    }
    throw 'Unexpected hardware approval.'
}

$oldProduct = $env:CONTROLID_EXPECTED_PRODUCT
$oldVersion = $env:CONTROLID_EXPECTED_VERSION
$oldSerial = $env:CONTROLID_EXPECTED_SERIAL
$invalidOrigins = @{
    'invalid-url' = 'http://synthetic-private:invalid'
    'path' = 'https://192.0.2.1/device'
    'normalized' = 'https://192.0.2.1/device/..'
    'backslash' = 'https://192.0.2.1\device'
    'query' = 'https://192.0.2.1/?key=synthetic-private'
    'fragment' = 'https://192.0.2.1/#synthetic-private'
    'userinfo' = 'https://synthetic-user@192.0.2.1'
    'port-zero' = 'https://192.0.2.1:0'
}
$valid = @('match', 'serial', 'sn', 'device_serial', 'consistent')
try {
    foreach ($case in @($invalidOrigins.Keys) + $valid + @('product', 'version', 'logout',
            'missing-serial', 'wrong-unit', 'conflict', 'numeric', 'null', 'blank', 'duplicate', 'placeholder')) {
        $calls.Clear()
        $env:CONTROLID_EXPECTED_PRODUCT = if ($case -eq 'product') { 'Different' } else { 'Lab Model' }
        $env:CONTROLID_EXPECTED_VERSION = if ($case -eq 'version') { '1.23.5' } else { '1.23.4' }
        $env:CONTROLID_EXPECTED_SERIAL = if ($case -eq 'placeholder') { '<unit>' } elseif (
            $case -notin @('match', 'product', 'version', 'logout')) { 'Unit-007' }
        $target = if ($invalidOrigins.ContainsKey($case)) { $invalidOrigins[$case] } else { 'https://192.0.2.1/' }
        $id = [guid]::NewGuid()
        $file = Join-Path $repo "$relative/$case.md"
        & $probe -RequireHardwareContract -RunId $id -ReportPath "$relative/$case.md" -DeviceUrl $target -Username 'synthetic-user' -Password $expectedPassword
        $code = $LASTEXITCODE
        if ($invalidOrigins.ContainsKey($case) -or $case -eq 'placeholder') {
            if ($code -ne 2 -or $calls.Count -or (Test-Path -LiteralPath $file)) { throw "Invalid configuration accepted: $case" }
            Assert-InvalidReport $file $id
            continue
        }
        if (($calls -join ',') -cne '/login.fcgi,/session_is_valid.fcgi,/system_information.fcgi,/logout.fcgi') {
            throw "Unexpected probe sequence: $case"
        }
        $report = [IO.File]::ReadAllText($file)
        if ($report.Contains($expectedPassword) -or $report -match 'synthetic-|192\.0\.2\.1|Lab Model|1\.23\.4|Unit-00') {
            throw 'Report disclosed fixture data.'
        }
        if ($case -notin $valid) {
            $failed = if ($case -eq 'logout') { 'logout.fcgi' } else { 'system_information.fcgi' }
            if ($code -ne 1 -or !$report.Contains("[FAIL] ${failed}:")) { throw "Incorrect failure: $case" }
            Assert-InvalidReport $file $id
            continue
        }
        if ($code -ne 0) { throw 'Valid inventory rejected.' }
        Assert-HardwareReport $file $id
        Assert-InvalidReport $file ([guid]::NewGuid())
        $modified = Join-Path $repo "$relative/changed.md"
        if ($case -eq 'match') {
            $lines = [IO.File]::ReadAllLines($file)
            $lines[4] = 'Data: 2026-01-01 21:00:00 -03:00'
            [IO.File]::WriteAllLines($modified, $lines, [Text.UTF8Encoding]::new($true))
            $instant = [DateTimeOffset]::new(2026, 1, 2, 0, 0, 0, [TimeSpan]::Zero)
            Assert-HardwareReport $modified $id $instant.AddMilliseconds(100) $instant.AddMilliseconds(900)
            Assert-HardwareReport $modified $id $instant.AddSeconds(-1) $instant
            Assert-HardwareReport $modified $id $instant $instant.AddSeconds(1)
            foreach ($window in @(
                @{ StartedAt = $instant.AddSeconds(1); FinishedAt = $instant.AddSeconds(2) }
                @{ StartedAt = $instant.AddSeconds(-1); FinishedAt = $instant.AddTicks(-1) }
                @{ StartedAt = $instant.AddTicks(1); FinishedAt = $instant }
                @{ StartedAt = $instant }
                @{ FinishedAt = $instant }
            )) {
                try {
                    Assert-HardwareReport $modified $id @window
                    throw 'Invalid time window accepted.'
                } catch {
                    if ($_.Exception.Message -ne 'Hardware report outside probe window.') { throw }
                }
            }
        }
        foreach ($change in @(
            $report.Replace('Modo:', 'Origem:'),
            $report.Replace('logout.fcgi', 'login.fcgi'),
            $report.Replace('Revogacao remota nao verificada.', ''),
            $report.Replace('Data: ', 'Data: invalid '),
            $report.Replace('host omitido', 'host alterado'),
            $report.Substring(0, $report.LastIndexOf('- [PASS]')),
            ($report + "RunId: $id"),
            ($report + '- [FAIL] extra: invalid')
        )) {
            [IO.File]::WriteAllText($modified, $change)
            Assert-InvalidReport $modified $id
        }
    }
} finally {
    $env:CONTROLID_EXPECTED_PRODUCT = $oldProduct
    $env:CONTROLID_EXPECTED_VERSION = $oldVersion
    $env:CONTROLID_EXPECTED_SERIAL = $oldSerial
}

# Exercise the production subprocess boundary with a target blocked before HTTP.
$fixture = @{
    CONTROLID_DEVICE_URL = 'http://127.0.0.1'
    CONTROLID_USERNAME = 'synthetic-user'
    CONTROLID_PASSWORD = [guid]::NewGuid().ToString('N')
    CONTROLID_EXPECTED_PRODUCT = 'Lab Model'
    CONTROLID_EXPECTED_VERSION = '1.23.4'
    CONTROLID_EXPECTED_SERIAL = ''
    CONTROLID_TEST_REPORT_CASE = 'match'
}
$saved = @{}
try {
    foreach ($key in $fixture.Keys) {
        $saved[$key] = [Environment]::GetEnvironmentVariable($key)
        [Environment]::SetEnvironmentVariable($key, $fixture[$key])
    }
    try {
        Invoke-HardwareGate
        throw 'Gate approved a loopback target.'
    } catch {
        if ($_.Exception.Message -ne 'Hardware probe failed.' -or $LASTEXITCODE -ne 2) { throw }
    }

    # Keep simulated approvals out of the real gate's report directory.
    $sandbox = Join-Path $repo $relative
    $tools = Join-Path $sandbox 'tools'
    New-Item -ItemType Directory -Path $tools | Out-Null
    Copy-Item -LiteralPath $probe -Destination (Join-Path $tools 'probe.ps1')
    Copy-Item -LiteralPath (Join-Path $repo 'tools/controlid-hardware-policy.ps1') -Destination $tools
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'controlid-http-fixture.ps1') -Destination $tools
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'controlid-probe-fixture.ps1') -Destination (Join-Path $tools 'contract-controlid-device.ps1')
    . (Join-Path $tools 'controlid-hardware-policy.ps1')
    $env:CONTROLID_DEVICE_URL = 'https://192.0.2.1'
    $approved = Invoke-HardwareGate
    if ($approved -isnot [guid]) { throw 'Gate returned an invalid identifier.' }
    $reports = Join-Path $sandbox 'artifacts/reports/hardware'
    Assert-HardwareReport (Join-Path $reports "$approved.md") $approved
    $env:CONTROLID_EXPECTED_SERIAL = 'Unit-007'
    Assert-InvalidReport (Join-Path $reports "$approved.md") $approved
    $env:CONTROLID_TEST_REPORT_CASE = 'serial'
    $verified = Invoke-HardwareGate
    $verifiedPath = Join-Path $reports "$verified.md"
    Assert-HardwareReport $verifiedPath $verified
    if ([IO.File]::ReadAllText($verifiedPath) -match 'Unit-00') { throw 'Reported unit identifier.' }
    $env:CONTROLID_EXPECTED_SERIAL = $null
    Assert-InvalidReport $verifiedPath $verified
    $failures = [ordered]@{
        'before-run' = 'Hardware report outside probe window.'
        'after-run' = 'Hardware report outside probe window.'
        'wrong-unit' = 'Hardware probe failed.'
        'missing-serial' = 'Hardware probe failed.'
        'missing' = 'Missing hardware report.'
        'stale' = 'Invalid hardware report.'
        'failed-exit' = 'Hardware probe failed.'
        'logout' = 'Hardware probe failed.'
    }
    foreach ($scenario in $failures.Keys) {
        $env:CONTROLID_EXPECTED_SERIAL = if ($scenario -in @('wrong-unit', 'missing-serial')) { 'Unit-007' }
        $env:CONTROLID_TEST_REPORT_CASE = $scenario
        $before = @(Get-ChildItem -LiteralPath $reports -File -Name)
        try {
            Invoke-HardwareGate
            throw "Unexpected approval: $scenario"
        } catch {
            if ($_.Exception.Message -ne $failures[$scenario]) { throw }
        }
        $expectedExit = if ($scenario -in @('missing', 'stale', 'before-run', 'after-run')) { 0 } else { 1 }
        if ($LASTEXITCODE -ne $expectedExit) { throw "Unexpected child exit: $scenario" }
        $added = @(Get-ChildItem -LiteralPath $reports -File | Where-Object { $_.Name -notin $before })
        if ($scenario -eq 'missing') {
            if ($added.Count) { throw 'Unexpected evidence for missing report.' }
            continue
        }
        if ($added.Count -ne 1) { throw "Expected one new report: $scenario" }
        $newFile = $added[0].FullName
        $newId = [guid]$added[0].BaseName
        $content = [IO.File]::ReadAllText($newFile)
        if ($content.Contains($fixture.CONTROLID_PASSWORD) -or $content -match 'synthetic-|192\.0\.2\.1|Unit-00') {
            throw 'Subprocess report disclosed fixture data.'
        }
        switch ($scenario) {
            { $_ -in @('before-run', 'after-run') } {
                # All non-temporal checks must pass with the original run identifier.
                Assert-HardwareReport $newFile $newId
            }
            { $_ -in @('wrong-unit', 'missing-serial') } {
                if (!$content.Contains("RunId: $newId") -or !$content.Contains('[FAIL] system_information.fcgi:') -or
                    !$content.Contains('[PASS] logout.fcgi:')) { throw 'Wrong unit failure or missing logout.' }
            }
            'failed-exit' { Assert-HardwareReport $newFile $newId }
            'logout' {
                if (!$content.Contains("RunId: $newId") -or !$content.Contains('[FAIL] logout.fcgi:') -or
                    [regex]::Matches($content, '\[PASS\]').Count -ne 3) { throw 'Wrong failed step.' }
            }
            'stale' {
                $embedded = [guid]([regex]::Match($content, 'RunId: ([0-9a-f-]+)').Groups[1].Value)
                if ($embedded -eq $newId) { throw 'Expected mismatched identifier.' }
                Assert-HardwareReport $newFile $embedded
            }
        }
    }
    # A complete report cannot replace a successful process exit.
    $env:CONTROLID_TEST_REPORT_CASE = 'hang-after-report'
    $elapsed = [Diagnostics.Stopwatch]::StartNew()
    try {
        Invoke-HardwareGate -ProcessTimeoutSec 10
        throw 'Gate approved a stalled subprocess.'
    } catch [TimeoutException] {
        $elapsed.Stop()
        if ($elapsed.Elapsed.TotalSeconds -lt 9 -or $elapsed.Elapsed.TotalSeconds -ge 30) {
            throw 'Probe did not stop within the expected timeout and cleanup interval.'
        }
        $marker = [IO.File]::ReadAllText((Join-Path $tools 'waiting.txt')).Split('|')
        $stalledId = [guid]$marker[1]
        if ($LASTEXITCODE -ne 124 -or $_.Exception.Message -ne "Hardware probe timed out. RunId: $stalledId") { throw }
        $message = Format-HardwareTimeout $_.Exception
        if (!$message.Contains("$stalledId") -or $message.Contains('Falha na limpeza')) { throw }
        if (Get-Process -Id ([int]$marker[0]) -ErrorAction SilentlyContinue) {
            throw 'Synthetic subprocess still running.'
        }
        Assert-HardwareReport (Join-Path $reports "$stalledId.md") $stalledId
    }
    # Fail only the drain completion check, in a child scope, after real process termination.
    & {
        function Wait-HardwareOutput {
            param([Threading.Tasks.Task[]]$Tasks, [guid]$RunId)
            if (![Threading.Tasks.Task]::WaitAll($Tasks, 2000)) { throw 'Unexpected drain delay.' }
            throw [IO.IOException]::new('synthetic-private-drain')
        }
        try {
            Invoke-HardwareGate -ProcessTimeoutSec 10
            throw 'Combined failure was accepted.'
        } catch [TimeoutException] {
            $failure = $_.Exception
            $marker = [IO.File]::ReadAllText((Join-Path $tools 'waiting.txt')).Split('|')
            $combinedId = [guid]$marker[1]
            $message = Format-HardwareTimeout $failure
            if ($combinedId -eq $stalledId -or $LASTEXITCODE -ne 124 -or
                $failure.InnerException.Message -ne 'synthetic-private-drain' -or
                !$message.Contains("$combinedId") -or !$message.Contains('Falha na limpeza') -or
                $message.Contains('synthetic-private')) { throw }
            if (Get-Process -Id ([int]$marker[0]) -ErrorAction SilentlyContinue) { throw 'Stalled child survived.' }
            Assert-HardwareReport (Join-Path $reports "$combinedId.md") $combinedId
        }
    }
    $env:CONTROLID_TEST_REPORT_CASE = 'match'
    $recovered = Invoke-HardwareGate
    if ($recovered -eq $stalledId) { throw 'Reused timed-out run identifier.' }
    Assert-HardwareReport (Join-Path $reports "$recovered.md") $recovered
    # Do not leave the expected negative subprocess exit code as the suite result.
    exit 0
} finally {
    foreach ($key in $saved.Keys) { [Environment]::SetEnvironmentVariable($key, $saved[$key]) }
}
