param([Parameter(Mandatory)][string]$OutputDirectory, [switch]$WithoutJunction)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"
. (Join-Path $PSScriptRoot "..\..\tools\sqlite-retention.ps1")

function Assert-Blocked([scriptblock]$Action, [string]$Expected) {
    try { & $Action }
    catch {
        if ($_.Exception.Message -notlike $Expected) { throw }
        return
    }
    throw "Expected retention to be blocked: $Expected"
}

$source = Join-Path $OutputDirectory "fixture.db"
foreach ($age in 1, 10, 20, 30) {
    $name = "sqlite-$age"
    $dir = New-Item -ItemType Directory -Path (Join-Path $OutputDirectory $name)
    $origin = if ($age -eq 30) { "other.db" } else { $source }
    Set-Content -LiteralPath (Join-Path $dir.FullName "backup-manifest.txt") -Encoding UTF8 `
        -Value @("SourceDatabase=$origin", "Generation=$name")
    Set-Content -LiteralPath (Join-Path $dir.FullName "fixture.db") -Value "synthetic"
    Set-Content -LiteralPath (Join-Path $dir.FullName "restore-verified.marker") `
        -Value (Get-BackupFingerprint $dir.FullName) -Encoding UTF8
    $dir.LastWriteTimeUtc = [DateTime]::UtcNow.AddDays(-$age)
}

$generations = @(Get-BackupDirectories $OutputDirectory | Where-Object { Test-BackupGeneration $_ $source })
if (($generations.Name -join ',') -ne 'sqlite-1,sqlite-10,sqlite-20') { throw "Unexpected inventory" }
$plan = @{
    Generations = $generations
    Expired = @($generations | Where-Object { $_.LastWriteTimeUtc -lt [DateTime]::UtcNow.AddDays(-7) })
    OutputDirectory = $OutputDirectory
}
Assert-Blocked { Get-SqliteRetentionCandidate @plan } "Retention requires*"
$candidates = @(Get-SqliteRetentionCandidate @plan -RestoreSucceeded)
if ($candidates.Count -ne 1 -or $candidates[0] -ne $generations[2].FullName) {
    throw "Retention must spare the two newest verified generations"
}
if (@(Get-BackupDirectories (Join-Path $OutputDirectory 'missing')).Count) { throw "Unexpected backup" }
$target = New-Item -ItemType Directory -Path (Join-Path $OutputDirectory "fixture-target")
if (Test-BackupGeneration $target $source) { throw "Missing manifest accepted" }
$outside = New-Item -ItemType Directory -Path (Join-Path $target.FullName "nested")
Assert-Blocked {
    Get-SqliteRetentionCandidate -Generations $generations -Expired @($outside) -OutputDirectory $OutputDirectory -RestoreSucceeded
} "*outside output directory*"
if ($WithoutJunction) {
    # Exercise the rejection decision without creating a filesystem link.
    # The child scope keeps the synthetic metadata out of every other check.
    & {
        function Get-ChildItem { throw "Unexpected enumeration before root validation" }
        function Get-Item {
            param([string]$LiteralPath, [switch]$Force)
            if ($LiteralPath -ne $target.FullName) { throw "Unexpected metadata lookup" }
            [pscustomobject]@{ Attributes = [IO.FileAttributes]::Directory -bor [IO.FileAttributes]::ReparsePoint }
        }
        Assert-Blocked { Get-BackupFingerprint $target.FullName } "*reparse points*"
    }
    & {
        function Get-ChildItem {
            param([string]$LiteralPath, [switch]$Force, [switch]$Recurse)
            if ($LiteralPath -ne $target.FullName) { throw "Unexpected inventory path" }
            [pscustomobject]@{ Attributes = [IO.FileAttributes]::ReparsePoint }
        }
        Assert-Blocked { Get-BackupFingerprint $target.FullName } "*reparse points*"
    }
} else {
    $link = Join-Path $generations[2].FullName "nested-link"
    New-Item -ItemType Junction -Path $link -Target $target.FullName | Out-Null
    Assert-Blocked { Get-SqliteRetentionCandidate @plan -RestoreSucceeded } "*reparse points*"
    [IO.Directory]::Delete($link, $false)
    if (-not (Test-Path -LiteralPath $target.FullName)) { throw "Junction target was lost" }
}
foreach ($index in 1, 2) {
    Set-Content -LiteralPath (Join-Path $generations[$index].FullName "fixture.db") -Value "changed"
}
Assert-Blocked { Get-SqliteRetentionCandidate @plan -RestoreSucceeded } "*duas gera*"
if (@(Get-BackupDirectories $OutputDirectory).Count -ne 4) { throw "Simulation changed inventory" }
