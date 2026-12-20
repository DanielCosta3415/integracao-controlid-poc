[CmdletBinding()]
param(
    [string]$BaseUrl = $env:OBSERVABILITY_BASE_URL,
    [string]$RulesPath = ".\docs\observability\alert-rules.json",
    [string]$DashboardPath = ".\docs\observability\dashboard.json",
    [string]$ReportPath = ".\artifacts\observability\observability-check-latest.md",
    [string]$MetricsCookie = $env:OBSERVABILITY_METRICS_COOKIE,
    [string]$MetricsBearerToken = $env:OBSERVABILITY_METRICS_BEARER_TOKEN,
    [switch]$RequireMetrics,
    [switch]$RequireHardwareContract,
    [switch]$OfflineValidateOnly
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

if ($OfflineValidateOnly -and ($RequireHardwareContract -or $RequireMetrics)) {
    throw "OfflineValidateOnly cannot verify required hardware or online metrics."
}

$root = Split-Path -Parent $PSScriptRoot
if ([string]::IsNullOrWhiteSpace($BaseUrl)) {
    $BaseUrl = "http://localhost:5000"
}

function Resolve-RepoPath {
    param([Parameter(Mandatory = $true)][string]$Path)

    if ([System.IO.Path]::IsPathRooted($Path)) {
        return $Path
    }

    return Join-Path $root ($Path -replace '^[.][\\/]', '')
}

function Read-JsonFile {
    param([Parameter(Mandatory = $true)][string]$Path)

    $fullPath = Resolve-RepoPath $Path
    if (-not (Test-Path -LiteralPath $fullPath)) {
        throw "Arquivo nao encontrado: $fullPath"
    }

    return Get-Content -Raw -LiteralPath $fullPath | ConvertFrom-Json
}

function Add-Result {
    param(
        [System.Collections.Generic.List[object]]$Results,
        [Parameter(Mandatory = $true)][string]$Name,
        [Parameter(Mandatory = $true)][string]$Status,
        [Parameter(Mandatory = $true)][string]$Detail
    )

    $Results.Add([pscustomobject]@{
        Name = $Name
        Status = $Status
        Detail = $Detail
    })
}

function Assert-AlertRules {
    param([Parameter(Mandatory = $true)]$Rules)

    if ($Rules.version -lt 1 -or -not $Rules.alerts -or $Rules.alerts.Count -eq 0) {
        throw "Alert rules precisam de version e pelo menos um alerta."
    }

    foreach ($alert in $Rules.alerts) {
        foreach ($property in @("id", "name", "source", "severity", "action")) {
            if (-not $alert.PSObject.Properties[$property] -or [string]::IsNullOrWhiteSpace([string]$alert.$property)) {
                throw "Alerta invalido: propriedade obrigatoria ausente '$property'."
            }
        }

        if ($alert.source -eq "metrics") {
            foreach ($property in @("metric", "operator", "threshold")) {
                if (-not $alert.PSObject.Properties[$property]) {
                    throw "Alerta metricas '$($alert.id)' sem '$property'."
                }
            }
        }
    }
}

function Assert-Dashboard {
    param([Parameter(Mandatory = $true)]$Dashboard)

    if ($Dashboard.version -lt 1 -or -not $Dashboard.dashboards -or $Dashboard.dashboards.Count -eq 0) {
        throw "Dashboard precisa de version e pelo menos um dashboard."
    }

    foreach ($dashboardItem in $Dashboard.dashboards) {
        foreach ($property in @("id", "title", "panels")) {
            if (-not $dashboardItem.PSObject.Properties[$property]) {
                throw "Dashboard invalido: propriedade obrigatoria ausente '$property'."
            }
        }
    }
}

function Join-Url {
    param(
        [Parameter(Mandatory = $true)][string]$Base,
        [Parameter(Mandatory = $true)][string]$Path
    )

    return $Base.TrimEnd("/") + "/" + $Path.TrimStart("/")
}

function Invoke-HealthProbe {
    param(
        [Parameter(Mandatory = $true)][string]$Path,
        [Parameter(Mandatory = $true)][string]$ExpectedStatus
    )

    $uri = Join-Url -Base $BaseUrl -Path $Path
    $response = Invoke-RestMethod -Uri $uri -Method Get -TimeoutSec 10
    $status = [string]$response.status
    return [pscustomobject]@{
        Uri = $uri
        Passed = [string]::Equals($status, $ExpectedStatus, [StringComparison]::OrdinalIgnoreCase)
        Status = if ($status -in @('Healthy', 'Degraded', 'Unhealthy')) { $status } else { 'Unknown' }
    }
}

function Get-MetricsHeaders {
    $headers = @{}
    if (-not [string]::IsNullOrWhiteSpace($MetricsBearerToken)) {
        $headers["Authorization"] = "Bearer $MetricsBearerToken"
    }

    if (-not [string]::IsNullOrWhiteSpace($MetricsCookie)) {
        $headers["Cookie"] = $MetricsCookie
    }

    return $headers
}

function Read-Metrics {
    $uri = Join-Url -Base $BaseUrl -Path "/metrics"
    $headers = Get-MetricsHeaders
    if ($headers.Count -gt 0) {
        return Invoke-WebRequest -Uri $uri -Method Get -Headers $headers -UseBasicParsing -TimeoutSec 10
    }

    return Invoke-WebRequest -Uri $uri -Method Get -UseBasicParsing -TimeoutSec 10
}

function Parse-Metrics {
    param([Parameter(Mandatory = $true)][string]$Text)

    $metrics = [System.Collections.Generic.List[object]]::new()
    foreach ($line in ($Text -split "`r?`n")) {
        $trimmed = $line.Trim()
        if ([string]::IsNullOrWhiteSpace($trimmed) -or $trimmed.StartsWith("#", [StringComparison]::Ordinal)) {
            continue
        }

        $metricMatch = [regex]::Match(
            $trimmed,
            '^(?<name>[a-zA-Z_:][a-zA-Z0-9_:]*)(?<labels>\{.*\})?\s+(?<value>[-+]?[0-9]*\.?[0-9]+(?:[eE][+-]?[0-9]+)?)$')
        if (-not $metricMatch.Success) {
            throw 'Invalid metric sample.'
        }

        $labels = @{}
        $labelText = $metricMatch.Groups['labels'].Value
        if ($labelText) {
            # Consume the writer's entire label list, including escaped quotes and commas.
            $position = 0
            foreach ($labelMatch in [regex]::Matches($labelText, '\G(?:\A\{|,)([A-Za-z_][A-Za-z0-9_]*)="((?:\\["\\n]|[^"\\])*)"')) {
                $name = $labelMatch.Groups[1].Value
                if ($labels.ContainsKey($name)) { throw 'Duplicate metric label.' }
                $labels[$name] = [regex]::Unescape($labelMatch.Groups[2].Value)
                $position += $labelMatch.Length
            }
            if ($position -ne $labelText.Length - 1) { throw 'Invalid metric label.' }
        }

        $value = [double]::Parse($metricMatch.Groups['value'].Value, [System.Globalization.CultureInfo]::InvariantCulture)
        if ([double]::IsInfinity($value)) { throw 'Invalid metric value.' }
        $metrics.Add([pscustomobject]@{
            Name = $metricMatch.Groups['name'].Value
            Labels = $labels
            Value = $value
        })
    }

    $snapshot = @($metrics | Where-Object { $_.Name -ceq 'controlid_observability_snapshot_unix_time_seconds' })
    if ($snapshot.Count -ne 1 -or $snapshot[0].Labels.Count -or $snapshot[0].Value -le 0) {
        throw 'Invalid snapshot marker.'
    }
    return $metrics
}

function Test-LabelFilters {
    param(
        [Parameter(Mandatory = $true)]$Metric,
        [AllowNull()]$Filters
    )

    if ($null -eq $Filters) {
        return $true
    }

    foreach ($filter in $Filters.PSObject.Properties) {
        if (-not $Metric.Labels.ContainsKey($filter.Name)) {
            return $false
        }

        if (-not [string]::Equals([string]$Metric.Labels[$filter.Name], [string]$filter.Value, [StringComparison]::OrdinalIgnoreCase)) {
            return $false
        }
    }

    return $true
}

function Test-Threshold {
    param(
        [double]$Actual,
        [string]$Operator,
        [double]$Threshold
    )

    switch ($Operator) {
        ">" { return $Actual -gt $Threshold }
        ">=" { return $Actual -ge $Threshold }
        "<" { return $Actual -lt $Threshold }
        "<=" { return $Actual -le $Threshold }
        "==" { return [double]::Equals($Actual, $Threshold) }
        default { throw "Operador de threshold nao suportado: $Operator" }
    }
}

function ConvertTo-ThresholdValue {
    param([Parameter(Mandatory = $true)]$Value)

    if ($Value -is [ValueType]) {
        return [Convert]::ToDouble($Value, [System.Globalization.CultureInfo]::InvariantCulture)
    }

    $text = ([string]$Value).Trim()
    $match = [regex]::Match($text, '^(?<number>[0-9]+(?:\.[0-9]+)?)\s*(?<unit>B|KB|MB|GB)?$', [Text.RegularExpressions.RegexOptions]::IgnoreCase)
    if (-not $match.Success) {
        throw "Threshold invalido: $text"
    }

    $number = [double]::Parse($match.Groups['number'].Value, [System.Globalization.CultureInfo]::InvariantCulture)
    $multiplier = switch ($match.Groups['unit'].Value.ToUpperInvariant()) {
        'KB' { 1KB }
        'MB' { 1MB }
        'GB' { 1GB }
        default { 1 }
    }

    return $number * $multiplier
}

function Write-Report {
    param(
        [System.Collections.Generic.List[object]]$Results
    )

    $fullPath = Resolve-RepoPath $ReportPath
    $directory = Split-Path -Parent $fullPath
    if (-not (Test-Path -LiteralPath $directory)) {
        New-Item -ItemType Directory -Force -Path $directory | Out-Null
    }

    $lines = [System.Collections.Generic.List[string]]::new()
    $lines.Add("# Observability check")
    $lines.Add("")
    $lines.Add("Data: $(Get-Date -Format "yyyy-MM-dd HH:mm:ss zzz")")
    $lines.Add("")
    foreach ($result in $Results) {
        $lines.Add("- [$($result.Status)] $($result.Name): $($result.Detail)")
    }

    [System.IO.File]::WriteAllLines($fullPath, $lines, [System.Text.UTF8Encoding]::new($true))
    Write-Host "Relatorio: $fullPath"
}

$rules = Read-JsonFile $RulesPath
$dashboard = Read-JsonFile $DashboardPath
Assert-AlertRules $rules
Assert-Dashboard $dashboard

$results = [System.Collections.Generic.List[object]]::new()
Add-Result -Results $results -Name "alert-rules" -Status "PASS" -Detail "Regras versionadas validas: $($rules.alerts.Count)."
Add-Result -Results $results -Name "dashboard-spec" -Status "PASS" -Detail "Dashboards versionados validos: $($dashboard.dashboards.Count)."

if ($OfflineValidateOnly) {
    Write-Report -Results $results
    Write-Host "Observability offline validation completed."
    exit 0
}

$hasFailure = $false
foreach ($alert in ($rules.alerts | Where-Object { $_.source -eq "health" })) {
    try {
        $probe = Invoke-HealthProbe -Path $alert.target -ExpectedStatus $alert.expectedStatus
        if ($probe.Passed) {
            Add-Result -Results $results -Name $alert.id -Status "PASS" -Detail "$($alert.target) retornou $($probe.Status)."
        }
        else {
            $hasFailure = $true
            Add-Result -Results $results -Name $alert.id -Status "FAIL" -Detail "$($alert.target) retornou $($probe.Status), esperado $($alert.expectedStatus). Acao: $($alert.action)"
        }
    }
    catch {
        $hasFailure = $true
        Add-Result -Results $results -Name $alert.id -Status "FAIL" -Detail "Falha na sonda de saude. Verifique conectividade e resposta do servico."
    }
}

$metricsText = ""
$parsedMetrics = @()
try {
    $metricsResponse = Read-Metrics
    $metricsText = [string]$metricsResponse.Content
    $parsedMetrics = @(Parse-Metrics -Text $metricsText)
    Add-Result -Results $results -Name "metrics-endpoint" -Status "PASS" -Detail "Endpoint /metrics respondeu com $($parsedMetrics.Count) series."
}
catch {
    $parsedMetrics = @()

    if ($RequireMetrics) {
        $hasFailure = $true
        Add-Result -Results $results -Name "metrics-endpoint" -Status "FAIL" -Detail "Verifique acesso a /metrics, autorizacao e formato do snapshot."
    }
    else {
        Add-Result -Results $results -Name "metrics-endpoint" -Status "SKIP" -Detail "Endpoint /metrics nao acessivel sem credencial; use OBSERVABILITY_METRICS_COOKIE ou OBSERVABILITY_METRICS_BEARER_TOKEN."
    }
}

if ($parsedMetrics.Count -gt 0) {
    foreach ($alert in ($rules.alerts | Where-Object { $_.source -eq "metrics" })) {
        $labelFilters = if ($alert.PSObject.Properties['labelFilters']) {
            $alert.labelFilters
        }
        else {
            $null
        }
        $series = $parsedMetrics | Where-Object {
            $_.Name -eq $alert.metric -and (Test-LabelFilters -Metric $_ -Filters $labelFilters)
        }
        $actual = 0.0
        foreach ($metricSeries in @($series)) {
            $actual += [double]$metricSeries.Value
        }
        $threshold = ConvertTo-ThresholdValue -Value $alert.threshold
        $triggered = Test-Threshold -Actual $actual -Operator $alert.operator -Threshold $threshold

        if ($triggered) {
            $hasFailure = $true
            Add-Result -Results $results -Name $alert.id -Status "FAIL" -Detail "$($alert.name): valor $actual $($alert.operator) $($alert.threshold). Acao: $($alert.action)"
        }
        else {
            Add-Result -Results $results -Name $alert.id -Status "PASS" -Detail "$($alert.name): valor $actual dentro do threshold."
        }
    }
}

if ($RequireHardwareContract) {
    try {
        . (Join-Path $root "tools/controlid-hardware-policy.ps1")
        $hardwareRun = Invoke-HardwareGate
        Add-Result -Results $results -Name "hardware-contract" -Status "PASS" -Detail "RunId: $hardwareRun. Produto e versao conferem. Homologacao fisica independente ainda necessaria."
    }
    catch [TimeoutException] {
        $hasFailure = $true
        Add-Result -Results $results -Name "hardware-contract" -Status "FAIL" -Detail (Format-HardwareTimeout $_.Exception)
    }
    catch {
        $hasFailure = $true
        Add-Result -Results $results -Name "hardware-contract" -Status "FAIL" -Detail "Falha de configuracao, contrato ou evidencia. Consulte o identificador da execucao."
    }
}
else {
    Add-Result -Results $results -Name "hardware-contract" -Status "SKIP" -Detail "Use -RequireHardwareContract para bloquear release sem equipamento real."
}

Write-Report -Results $results

if ($hasFailure) {
    exit 1
}

Write-Host "Observability check completed."
exit 0
