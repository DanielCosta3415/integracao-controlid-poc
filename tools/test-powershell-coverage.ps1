# Run with pwsh -NoProfile -File .\tools\test-powershell-coverage.ps1 on Windows.
using namespace System.Management.Automation.Language

[CmdletBinding()]
param()

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

function Assert-PlainPath([string]$Path) {
    $item = [IO.Path]::GetFullPath($Path)
    while ($item) {
        if ([IO.File]::GetAttributes($item) -band [IO.FileAttributes]::ReparsePoint) {
            throw 'Coverage requires a local checkout without reparse points.'
        }
        $item = [IO.Path]::GetDirectoryName($item)
    }
}

function New-CoverageDirectory([string]$Parent, [string]$Name) {
    Assert-PlainPath $Parent
    $path = Join-Path $Parent $Name
    New-Item -ItemType Directory -Path $path | Out-Null
    Assert-PlainPath $path
    return $path
}

if ([Environment]::OSVersion.Platform -ne [PlatformID]::Win32NT) {
    throw 'The coverage harness requires Windows paths.'
}
$root = Split-Path -Parent $PSScriptRoot
if ($root -notmatch '^[A-Za-z]:\\' -or
    [System.Management.Automation.WildcardPattern]::ContainsWildcardCharacters($root)) {
    throw 'Use a local checkout without wildcard characters for script breakpoints.'
}
$target = Join-Path $PSScriptRoot 'sqlite-retention.ps1'
$fixture = Join-Path $root 'tests\scripts\sqlite-retention.ps1'
Assert-PlainPath $target
Assert-PlainPath $fixture
$targetHash = (Get-FileHash -LiteralPath $target -Algorithm SHA256).Hash
$fixtureHash = (Get-FileHash -LiteralPath $fixture -Algorithm SHA256).Hash

# One probe per distinct statement start in a block, not per AST node or branch.
$tokens = $errors = $null
$ast = [Parser]::ParseFile($target, [ref]$tokens, [ref]$errors)
if ($errors.Count) { throw 'Cannot parse the retention source.' }
$decision = $ast.Find({
    param($node)
    $node -is [FunctionDefinitionAst] -and $node.Name -eq 'Get-SqliteRetentionCandidate'
}, $false)
if (!$decision) { throw 'Retention decision function not found.' }
$decisionRange = $decision.Extent.StartLineNumber..$decision.Extent.EndLineNumber
$statements = $ast.FindAll({
    param($node)
    $node -is [StatementAst] -and $node -isnot [FunctionDefinitionAst] -and
        ($node.Parent -is [StatementBlockAst] -or $node.Parent -is [NamedBlockAst])
}, $true)
$lines = @($statements | ForEach-Object { $_.Extent.StartLineNumber } | Sort-Object -Unique)
if (!$lines.Count) { throw 'No retention probe locations found.' }

$base = $root
foreach ($name in 'artifacts', 'powershell-coverage') {
    $next = Join-Path $base $name
    if (Test-Path -LiteralPath $next -PathType Container) {
        Assert-PlainPath $next
        $base = $next
    } else {
        $base = New-CoverageDirectory $base $name
    }
}
$run = New-CoverageDirectory $base ([guid]::NewGuid().ToString('N'))
$sandbox = New-CoverageDirectory $run 'fixture'
$report = Join-Path $run 'summary.json'
$probes = @()
$passed = $false
try {
    foreach ($line in $lines) {
        # A non-breaking action lets the debugger maintain its own HitCount.
        $probes += Set-PSBreakpoint -Script $target -Line $line -Action { $null = 0 }
    }
    if ($probes.Count -ne $lines.Count) { throw 'Incomplete breakpoint installation.' }
    Assert-PlainPath $sandbox
    & $fixture -OutputDirectory $sandbox -WithoutJunction
    if ((Get-FileHash -LiteralPath $target).Hash -ne $targetHash -or
        (Get-FileHash -LiteralPath $fixture).Hash -ne $fixtureHash) {
        throw 'Source or fixture changed during measurement.'
    }
    if (!($probes | Where-Object { $_.Line -in $decisionRange -and $_.HitCount -gt 0 })) {
        throw 'No breakpoint was hit inside Get-SqliteRetentionCandidate.'
    }
    $passed = $true
} finally {
    foreach ($probe in $probes) { Remove-PSBreakpoint -Breakpoint $probe }
    $points = @($probes | ForEach-Object {
        [ordered]@{ line = $_.Line; hits = $_.HitCount }
    })
    $covered = @($points | Where-Object { $_.hits -gt 0 }).Count
    $decisionPoints = @($points | Where-Object { $_.line -in $decisionRange })
    $summary = [ordered]@{
        measuredUtc = [DateTime]::UtcNow.ToString('o')
        powershell = $PSVersionTable.PSVersion.ToString()
        source = 'tools/sqlite-retention.ps1'
        sourceSha256 = $targetHash
        fixture = 'tests/scripts/sqlite-retention.ps1'
        fixtureSha256 = $fixtureHash
        measurementSucceeded = $passed
        coverageThreshold = $null
        metric = 'PowerShell line breakpoint hits at distinct block statement starts'
        requested = $lines.Count
        installed = $points.Count
        covered = $covered
        percent = if ($passed) { [Math]::Round(100.0 * $covered / $lines.Count, 2) }
        decision = [ordered]@{
            functionName = $decision.Name
            installed = $decisionPoints.Count
            covered = @($decisionPoints | Where-Object { $_.hits -gt 0 }).Count
        }
        points = $points
        limitations = @(
            'Synthetic root and nested reparse flags. No NTFS junction created. The separate standard fixture tests a nested junction.'
            'Not branch or full repository coverage. Several statements can share a line.'
            'Debugger binding depends on sequence points. Unbound probes count as misses.'
            'Includes fixture setup calls to the helper. Synthetic files remain under fixture/.'
            'No operational wrapper, real backup, restore, confirmation or backup deletion tested.'
        )
    }
    $json = $summary | ConvertTo-Json -Depth 5
    Assert-PlainPath $run
    $stream = [IO.File]::Open($report, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write)
    try {
        $bytes = [Text.Encoding]::UTF8.GetBytes($json)
        $stream.Write($bytes, 0, $bytes.Length)
    } finally {
        $stream.Dispose()
    }
    Write-Host $report
}
