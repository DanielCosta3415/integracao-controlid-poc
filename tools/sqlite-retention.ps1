function Get-BackupDirectories {
    param([string]$Path)

    if (-not (Test-Path -LiteralPath $Path)) {
        return @()
    }

    return @(Get-ChildItem -LiteralPath $Path -Directory -Filter "sqlite-*" | Sort-Object LastWriteTimeUtc -Descending)
}

function Get-BackupFingerprint {
    param([string]$Directory)
    $base = $Directory.TrimEnd([IO.Path]::DirectorySeparatorChar)
    $receipt = Join-Path $base "restore-verified.marker"
    if ((Get-Item -LiteralPath $base -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) {
        throw "Backup fingerprint does not accept links or reparse points."
    }
    $inventory = @(Get-ChildItem -LiteralPath $base -Force -Recurse)
    if ($inventory | Where-Object { $_.Attributes -band [IO.FileAttributes]::ReparsePoint } | Select-Object -First 1) {
        throw "Backup fingerprint does not accept links or reparse points."
    }
    $entries = $inventory | Where-Object { -not $_.PSIsContainer -and $_.FullName -ne $receipt } | Sort-Object FullName |
        ForEach-Object { $_.FullName.Substring($base.Length) + ":" + (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash }
    return ($entries -join "`n")
}

function Test-BackupGeneration {
    param([IO.DirectoryInfo]$Directory, [string]$Source)
    if ($Directory.Attributes -band [IO.FileAttributes]::ReparsePoint) { return $false }
    $manifest = Join-Path $Directory.FullName "backup-manifest.txt"
    if (-not (Test-Path -LiteralPath $manifest -PathType Leaf)) { return $false }
    $lines = Get-Content -LiteralPath $manifest -Encoding UTF8
    return ($lines -contains "SourceDatabase=$Source" -and $lines -ccontains "Generation=$($Directory.Name)")
}

# Only compute candidates. The operational wrapper owns confirmation and removal.
function Get-SqliteRetentionCandidate {
    param(
        [IO.DirectoryInfo[]]$Generations,
        [IO.DirectoryInfo[]]$Expired,
        [string]$OutputDirectory,
        [switch]$RestoreSucceeded
    )

    if (-not $RestoreSucceeded) {
        throw "Retention requires a successful restore smoke of the new backup."
    }
    $verified = @($Generations | Where-Object {
        $receipt = Join-Path $_.FullName "restore-verified.marker"
        (Test-Path -LiteralPath $receipt -PathType Leaf) -and
        ((Get-Content -LiteralPath $receipt -Raw -Encoding UTF8).TrimEnd() -ceq (Get-BackupFingerprint $_.FullName))
    } | Select-Object -First 2 -ExpandProperty FullName)
    if ($verified.Count -lt 2) { throw "A retenção exige duas gerações restauradas e verificadas." }
    foreach ($directory in $Expired) {
        $fullName = [IO.Path]::GetFullPath($directory.FullName)
        if ($fullName -in $verified) { continue }
        if ((Split-Path -Parent $fullName) -ne $OutputDirectory -or
            ($directory.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            throw "Refusing to remove backup outside output directory: $fullName"
        }
        Get-BackupFingerprint $fullName | Out-Null
        $fullName
    }
}
