Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
$check = Join-Path $repo 'tools/observability-check.ps1'
$directory = Join-Path $repo "artifacts/test-readiness/synthetic-$([guid]::NewGuid())"
$marker = 'controlid_observability_snapshot_unix_time_seconds 1700000000'
$disk = 'controlid_runtime_disk_free_percent 80'
$samples = [ordered]@{
    private = "$marker`n$disk"
    valid = "$marker`n$disk"
    html = '<html>synthetic-private</html>'
    foreign = 'another_service 123'
    invalidMarker = 'controlid_observability_snapshot_unix_time_seconds{invalid} 123'
    duplicateLabel = $marker + [Environment]::NewLine + 'controlid_runtime_disk_free_percent{scope="a",scope="b"} 80'
    trailing = $marker + [Environment]::NewLine + 'controlid_runtime_disk_free_percent{scope="logs",} 80'
    malformedLabel = $marker + [Environment]::NewLine + 'controlid_runtime_disk_free_percent{scope="bad\q"} 80'
    escaped = $marker + [Environment]::NewLine + 'controlid_runtime_disk_free_percent{scope="a,b\"c\\d\n}",other="ok"} 80'
    duplicate = "$marker`n$marker"
    malformed = "$marker`n$disk-invalid"
    overflow = "$marker`ncontrolid_runtime_disk_free_percent 1e999"
    budget = "$marker`n$disk`n" + 'controlid_runtime_storage_local_bytes{scope="logs"} 3e8'
}
function Invoke-RestMethod {
    param($Uri, $Method, $TimeoutSec)
    if ($scenario -eq 'private') {
        if ($Uri -like '*/live') { throw 'synthetic-private-exception' }
        return @{ status = 'synthetic-private-status' }
    }
    return @{ status = 'Healthy' }
}
function Invoke-WebRequest {
    param($Uri, $Method, $Headers, [switch]$UseBasicParsing, $TimeoutSec)
    if ($scenario -eq 'private') { throw 'synthetic-private-metrics' }
    return @{ Content = $samples[$scenario] }
}
foreach ($scenario in $samples.Keys) {
    $path = Join-Path $directory "$scenario.md"
    & $check -BaseUrl 'https://synthetic-private.invalid' -MetricsCookie '' -MetricsBearerToken '' -ReportPath $path -RequireMetrics
    $code = $LASTEXITCODE
    $text = [IO.File]::ReadAllText($path)
    if ($text -match 'synthetic-private|ScriptStackTrace|observability-check\.ps1') { throw 'Unsafe report.' }
    if ($scenario -in @('valid', 'escaped')) {
        if ($code -ne 0 -or !$text.Contains('[PASS] metrics-endpoint')) { throw 'Valid snapshot failed.' }
    } else {
        $expected = if ($scenario -eq 'budget') { 'FIN-002' } else { 'metrics-endpoint' }
        if ($code -ne 1 -or !$text.Contains("[FAIL] ${expected}:")) { throw "Unexpected decision: $scenario" }
        if ($scenario -eq 'private' -and (!$text.Contains('[FAIL] OBS-001') -or !$text.Contains('[FAIL] OBS-002'))) {
            throw 'Health failures not reported.'
        }
    }
}
# Match the decoded label exactly; accepting the line alone would miss a broken filter.
$scenario = 'escaped'
$rules = Get-Content -Raw -LiteralPath (Join-Path $repo 'docs/observability/alert-rules.json') | ConvertFrom-Json
$alert = $rules.alerts | Where-Object { $_.id -eq 'FIN-002' }
$alert.metric = 'controlid_runtime_disk_free_percent'
$alert.threshold = 79
$alert.labelFilters.scope = 'a,b"c\d' + [char]10 + '}'
$rulesFile = Join-Path $directory 'rules.json'
$rules | ConvertTo-Json -Depth 12 | Set-Content -LiteralPath $rulesFile -Encoding UTF8
$path = Join-Path $directory 'decoded.md'
& $check -BaseUrl 'https://synthetic-private.invalid' -MetricsCookie '' -MetricsBearerToken '' -ReportPath $path -RulesPath $rulesFile -RequireMetrics
if ($LASTEXITCODE -ne 1 -or ![IO.File]::ReadAllText($path).Contains('[FAIL] FIN-002:')) {
    throw 'Escaped label did not match its decoded filter.'
}
exit 0
