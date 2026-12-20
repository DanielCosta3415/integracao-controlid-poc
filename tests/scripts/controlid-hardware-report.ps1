# Exercise the real probe and report reader with in-memory HTTP responses only.
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
. (Join-Path $repo 'tools/controlid-hardware-policy.ps1')
$probe = Join-Path $repo 'tools/contract-controlid-device.ps1'
$relative = "artifacts/test-readiness/synthetic-$([guid]::NewGuid())"
$calls = [Collections.Generic.List[string]]::new()

function Invoke-WebRequest {
    param([Uri]$Uri, $Method, $TimeoutSec, $MaximumRedirection, $UseBasicParsing, $Body, $ContentType)

    $calls.Add($Uri.AbsolutePath)
    if ($Uri.Host -ne '192.0.2.1' -or $Method -ne 'Post' -or $MaximumRedirection -ne 0) {
        throw "Unexpected request."
    }
    $json = switch ($Uri.AbsolutePath) {
        '/login.fcgi' { '{"session":"synthetic-token"}' }
        '/session_is_valid.fcgi' { '{"session_is_valid":true}' }
        '/system_information.fcgi' { '{"product_name":"Lab Model","version":"1.23.4"}' }
        '/logout.fcgi' {
            if ($case -eq 'logout') { throw 'synthetic-transport-error' }
            '{}'
        }
        default { throw 'Unexpected endpoint.' }
    }
    $bytes = [Text.Encoding]::UTF8.GetBytes($json)
    return [pscustomobject]@{
        StatusCode = 200
        Headers = @{ 'Content-Type' = 'application/json' }
        RawContentLength = $bytes.Length
        RawContentStream = [IO.MemoryStream]::new($bytes)
    }
}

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
try {
    foreach ($case in @('match', 'product', 'version', 'logout', 'invalid-url')) {
        $calls.Clear()
        $env:CONTROLID_EXPECTED_PRODUCT = if ($case -eq 'product') { 'Different' } else { 'Lab Model' }
        $env:CONTROLID_EXPECTED_VERSION = if ($case -eq 'version') { '1.23.5' } else { '1.23.4' }
        $target = if ($case -eq 'invalid-url') { 'http://synthetic-private:invalid' } else { 'https://192.0.2.1' }
        $id = [guid]::NewGuid()
        $file = Join-Path $repo "$relative/$case.md"
        & $probe -RequireHardwareContract -RunId $id -ReportPath "$relative/$case.md" -DeviceUrl $target -Username 'synthetic-user' -Password 'synthetic-password'
        $code = $LASTEXITCODE
        if ($case -eq 'invalid-url') {
            if ($code -ne 2 -or $calls.Count -or (Test-Path -LiteralPath $file)) { throw 'Invalid URL was not blocked.' }
            Assert-InvalidReport $file $id
            continue
        }
        if (($calls -join ',') -cne '/login.fcgi,/session_is_valid.fcgi,/system_information.fcgi,/logout.fcgi') {
            throw "Unexpected probe sequence: $case"
        }
        $report = [IO.File]::ReadAllText($file)
        if ($report -match 'synthetic-|192\.0\.2\.1|Lab Model|1\.23\.4') { throw 'Report disclosed fixture data.' }
        if ($case -ne 'match') {
            $failed = if ($case -eq 'logout') { 'logout.fcgi' } else { 'system_information.fcgi' }
            if ($code -ne 1 -or !$report.Contains("[FAIL] ${failed}:")) { throw "Incorrect failure: $case" }
            Assert-InvalidReport $file $id
            continue
        }
        if ($code -ne 0) { throw 'Valid inventory rejected.' }
        Assert-HardwareReport $file $id
        Assert-InvalidReport $file ([guid]::NewGuid())
        $modified = Join-Path $repo "$relative/changed.md"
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
}

# Exercise the production subprocess boundary with a target blocked before HTTP.
$fixture = @{
    CONTROLID_DEVICE_URL = 'http://127.0.0.1'
    CONTROLID_USERNAME = 'synthetic-user'
    CONTROLID_PASSWORD = [guid]::NewGuid().ToString('N')
    CONTROLID_EXPECTED_PRODUCT = 'Lab Model'
    CONTROLID_EXPECTED_VERSION = '1.23.4'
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
} finally {
    foreach ($key in $saved.Keys) { [Environment]::SetEnvironmentVariable($key, $saved[$key]) }
}
