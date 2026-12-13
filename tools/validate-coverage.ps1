[CmdletBinding()]
param(
    [string]$CoveragePath = ".\artifacts\test-readiness\coverage",
    [double]$MinimumLineRate = 0.28,
    [double]$MinimumBranchRate = 0.16,
    [string]$ReportPath = ".\artifacts\test-readiness\coverage-summary.md"
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

$root = Split-Path -Parent $PSScriptRoot

function Resolve-RepoPath {
    param([Parameter(Mandatory = $true)][string]$Path)

    if ([IO.Path]::IsPathRooted($Path)) {
        return $Path
    }

    return Join-Path $root ($Path -replace '^[.][\\/]', '')
}

$coverageRoot = Resolve-RepoPath $CoveragePath
$coverageFile = Get-ChildItem -Path $coverageRoot -Recurse -File -Filter "coverage.cobertura.xml" -ErrorAction SilentlyContinue |
    Sort-Object LastWriteTimeUtc -Descending |
    Select-Object -First 1

if (-not $coverageFile) {
    throw "Nenhum coverage.cobertura.xml foi encontrado em $coverageRoot."
}

[xml]$document = [IO.File]::ReadAllText($coverageFile.FullName, [Text.Encoding]::UTF8)
$coverage = $document.coverage
$lineRate = [double]::Parse($coverage.'line-rate', [Globalization.CultureInfo]::InvariantCulture)
$branchRate = [double]::Parse($coverage.'branch-rate', [Globalization.CultureInfo]::InvariantCulture)
$linesCovered = [int]$coverage.'lines-covered'
$linesValid = [int]$coverage.'lines-valid'
$branchesCovered = [int]$coverage.'branches-covered'
$branchesValid = [int]$coverage.'branches-valid'

$reportFullPath = Resolve-RepoPath $ReportPath
$reportDirectory = Split-Path -Parent $reportFullPath
if (-not (Test-Path -LiteralPath $reportDirectory)) {
    New-Item -ItemType Directory -Force -Path $reportDirectory | Out-Null
}

$MinimumLineRate = [Math]::Max(0.28, $MinimumLineRate)
$MinimumBranchRate = [Math]::Max(0.16, $MinimumBranchRate)
$status = if ($lineRate -ge $MinimumLineRate -and $branchRate -ge $MinimumBranchRate) { "PASS" } else { "FAIL" }
$domains = @(
    @{ Name = "Seguranca"; Lines = 42; Branches = 39; Pattern = 'Services/Security/|Controllers/(Auth|Session)Controller\.cs$' }
    @{ Name = "Callbacks"; Lines = 64; Branches = 51; Pattern = 'Services/Callbacks/|Controllers/(OfficialCallbacks|MonitorWebhook)Controller\.cs$' }
    @{ Name = "Push"; Lines = 73; Branches = 73; Pattern = 'Services/Push/|Controllers/Push(Center)?Controller\.cs$' }
    @{ Name = "Privacidade"; Lines = 88; Branches = 72; Pattern = 'Services/Privacy/|Controllers/PrivacyController\.cs$' }
    @{ Name = "Persistencia"; Lines = 52; Branches = 46; Pattern = 'Services/Database/|Data/IntegracaoControlIDContext\.cs$' }
    @{ Name = "ControlIDApi"; Lines = 80; Branches = 62; Pattern = 'Services/ControlIDApi/' }
)
$classes = $document.SelectNodes('/coverage/packages/package/classes/class')
$domainRows = foreach ($domain in $domains) {
    $pattern = '(?:^|/)(?:' + $domain.Pattern + ')'
    $covered = $total = $taken = $branches = 0
    foreach ($class in $classes) {
        if (($class.GetAttribute('filename') -replace '\\', '/') -notmatch $pattern) {
            continue
        }

        # Class lines already include method lines. Count each sequence point once.
        foreach ($line in $class.SelectNodes('lines/line')) {
            $total++
            if ([int]$line.GetAttribute('hits') -gt 0) {
                $covered++
            }
            if ($line.GetAttribute('branch') -eq 'true') {
                if ($line.GetAttribute('condition-coverage') -notmatch '\((\d+)/(\d+)\)$') {
                    throw "Contagem de ramificacoes invalida: $($domain.Name)."
                }
                $taken += [int]$Matches[1]
                $branches += [int]$Matches[2]
            }
        }
    }

    $result = "PASS"
    if ($total -eq 0 -or $branches -eq 0 -or
        $covered * 100 -lt $domain.Lines * $total -or
        $taken * 100 -lt $domain.Branches * $branches) {
        $result = $status = "FAIL"
    }
    $linePercent = if ($total) { '{0:F2}%' -f (100 * $covered / $total) } else { 'N/A' }
    $branchPercent = if ($branches) { '{0:F2}%' -f (100 * $taken / $branches) } else { 'N/A' }
    "| $($domain.Name) | $covered/$total ($linePercent) | $($domain.Lines)% | $taken/$branches ($branchPercent) | $($domain.Branches)% | $result |"
}
$branchesLabel = "Ramifica$([char]0x00E7)$([char]0x00F5)es"
$minimumLabel = "M$([char]0x00ED)nimo"
$lines = @(
    "# Cobertura automatizada",
    "",
    "- Status: $status",
    "- Linhas: $linesCovered/$linesValid ($([Math]::Round($lineRate * 100, 2))%)",
    "- ${branchesLabel}: $branchesCovered/$branchesValid ($([Math]::Round($branchRate * 100, 2))%)",
    "- $minimumLabel de linhas: $([Math]::Round($MinimumLineRate * 100, 2))%",
    "- $minimumLabel de $($branchesLabel.ToLowerInvariant()): $([Math]::Round($MinimumBranchRate * 100, 2))%",
    "- Artefato: $($coverageFile.FullName)",
    "",
    "| Dominio | Linhas | Piso | $branchesLabel | Piso | Status |",
    "| --- | --- | --- | --- | --- | --- |"
)
$lines += $domainRows
[IO.File]::WriteAllLines($reportFullPath, $lines, [Text.UTF8Encoding]::new($true))
$lines | ForEach-Object { Write-Host $_ }

if ($status -eq "FAIL") {
    throw "Cobertura abaixo do piso versionado."
}
