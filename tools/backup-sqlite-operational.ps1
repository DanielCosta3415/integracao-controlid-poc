[CmdletBinding()]
param(
    [string]$DatabasePath = ".\integracao_controlid.db",
    [string]$OutputDirectory = ".\artifacts\backups",
    [string]$MirrorDirectory = $env:CONTROLID_BACKUP_MIRROR_DIRECTORY,
    [ValidateSet("CurrentUser", "LocalMachine")]
    [string]$ProtectionScope = "CurrentUser",
    [switch]$Unprotected,
    [switch]$RunRestoreSmoke,
    [int]$RetentionDays = 0,
    [switch]$ApplyRetention,
    [string]$RetentionConfirmation = "",
    [string]$KeyRingPath = "",
    [string]$CertificatePath = "",
    [string]$CertificatePasswordFile = "",
    [string]$ApplicationName = "Integracao.ControlID.PoC"
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

$root = Split-Path -Parent $PSScriptRoot

function Resolve-RepoPath {
    param([Parameter(Mandatory = $true)][string]$Path)

    if ([IO.Path]::IsPathRooted($Path)) {
        return [IO.Path]::GetFullPath($Path)
    }

    return [IO.Path]::GetFullPath((Join-Path -Path $root -ChildPath ($Path -replace '^[.][\\/]', '')))
}

. (Join-Path $PSScriptRoot "sqlite-retention.ps1")

$databaseFullPath = Resolve-RepoPath -Path $DatabasePath
$outputFullPath = Resolve-RepoPath -Path $OutputDirectory

$backupScript = Join-Path $PSScriptRoot "backup-sqlite.ps1"
$resolvedKeyRing = if ($KeyRingPath) { Resolve-RepoPath -Path $KeyRingPath } else { "" }
$createdBackup = & $backupScript -DatabasePath $databaseFullPath -OutputDirectory $outputFullPath `
    -ProtectionScope $ProtectionScope -Unprotected:$Unprotected -KeyRingPath $resolvedKeyRing
if ($createdBackup -isnot [IO.DirectoryInfo] -or $createdBackup.Parent.FullName -ne $outputFullPath.TrimEnd('\', '/')) {
    throw "The backup script did not return its own generation under the configured output directory."
}

Write-Host "Operational backup: $($createdBackup.FullName)"

if (-not [string]::IsNullOrWhiteSpace($MirrorDirectory)) {
    $mirrorRoot = Resolve-RepoPath -Path $MirrorDirectory
    if (-not (Test-Path -LiteralPath $mirrorRoot)) {
        New-Item -ItemType Directory -Force -Path $mirrorRoot | Out-Null
    }

    $mirrorDestination = Join-Path -Path $mirrorRoot -ChildPath $createdBackup.Name
    if (Test-Path -LiteralPath $mirrorDestination) {
        throw "Mirror destination already exists: $mirrorDestination"
    }

}
else {
    Write-Host "SKIP mirror: set CONTROLID_BACKUP_MIRROR_DIRECTORY or pass -MirrorDirectory for off-host copy."
}

if ($RunRestoreSmoke) {
    $beforeRestore = Get-BackupFingerprint $createdBackup.FullName
    $restoreScript = Join-Path $PSScriptRoot "restore-smoke-sqlite.ps1"
    $restoreArguments = @("-ExecutionPolicy", "Bypass", "-File", $restoreScript,
        "-BackupDirectory", $createdBackup.FullName, "-ProtectionScope", $ProtectionScope,
        "-ApplicationName", $ApplicationName)
    if ($CertificatePath) { $restoreArguments += @("-CertificatePath", (Resolve-RepoPath -Path $CertificatePath)) }
    if ($CertificatePasswordFile) { $restoreArguments += @("-CertificatePasswordFile", (Resolve-RepoPath -Path $CertificatePasswordFile)) }
    powershell @restoreArguments
    if ($LASTEXITCODE -ne 0) {
        throw "restore-smoke-sqlite.ps1 failed with exit code $LASTEXITCODE."
    }
    if ($beforeRestore -cne (Get-BackupFingerprint $createdBackup.FullName)) {
        throw "O conteúdo do backup mudou durante o ensaio de restauração."
    }
    Set-Content -LiteralPath (Join-Path $createdBackup.FullName "restore-verified.marker") -Value $beforeRestore -Encoding UTF8
}
else {
    Write-Host "SKIP restore smoke: pass -RunRestoreSmoke to validate the created backup copy."
}

if (-not [string]::IsNullOrWhiteSpace($MirrorDirectory)) {
    Copy-Item -LiteralPath $createdBackup.FullName -Destination $mirrorDestination -Recurse
    Write-Host "Operational backup mirrored to: $mirrorDestination"
}

if ($RetentionDays -gt 0) {
    $cutoff = (Get-Date).AddDays(-$RetentionDays)
    $generations = @(Get-BackupDirectories -Path $outputFullPath | Where-Object { Test-BackupGeneration $_ $databaseFullPath })
    $expired = @($generations | Where-Object { $_.LastWriteTime -lt $cutoff })

    if ($expired.Count -eq 0) {
        Write-Host "Retention: no backup directories older than $RetentionDays day(s)."
    }
    elseif ($ApplyRetention -and $RetentionConfirmation -eq "EXCLUIR BACKUPS ANTIGOS") {
        $candidates = @(Get-SqliteRetentionCandidate -Generations $generations -Expired $expired `
            -OutputDirectory $outputFullPath -RestoreSucceeded:$RunRestoreSmoke)
        foreach ($fullName in $candidates) {
            if ((Get-Item -LiteralPath $fullName -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) {
                throw "Refusing to remove a linked backup."
            }
            Get-BackupFingerprint $fullName | Out-Null
            Remove-Item -LiteralPath $fullName -Recurse -Force
            Write-Host "Retention removed: $fullName"
        }
    }
    else {
        Write-Host "Retention dry-run: $($expired.Count) backup directory/directories older than $RetentionDays day(s)."
        Write-Host "Pass -ApplyRetention -RetentionConfirmation 'EXCLUIR BACKUPS ANTIGOS' to remove them intentionally."
    }
}
