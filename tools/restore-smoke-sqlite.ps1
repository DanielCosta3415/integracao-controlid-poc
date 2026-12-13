[CmdletBinding()]
param(
    [string]$BackupDirectory = "",
    [string]$OutputDirectory = ".\artifacts\restore-smoke",
    [ValidateSet("CurrentUser", "LocalMachine")]
    [string]$ProtectionScope = "CurrentUser",
    [string]$KeyRingPath = "",
    [string]$CertificatePath = "",
    [string]$CertificatePasswordFile = "",
    [string]$ApplicationName = "Integracao.ControlID.PoC"
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"
. (Join-Path $PSScriptRoot "sqlite-recovery-scratch.ps1")

function Resolve-BackupDirectory {
    param([string]$RequestedDirectory)

    if (-not [string]::IsNullOrWhiteSpace($RequestedDirectory)) {
        $resolved = Resolve-Path -LiteralPath $RequestedDirectory -ErrorAction SilentlyContinue
        if (-not $resolved) {
            throw "Backup directory '$RequestedDirectory' was not found."
        }

        return (Get-Item -LiteralPath $resolved.Path)
    }

    $backupRoot = ".\artifacts\backups"
    if (-not (Test-Path -LiteralPath $backupRoot)) {
        throw "No backup directory was provided and '$backupRoot' does not exist."
    }

    $latest = Get-ChildItem -LiteralPath $backupRoot -Directory |
        Sort-Object LastWriteTimeUtc -Descending |
        Select-Object -First 1

    if (-not $latest) {
        throw "No SQLite backup folders were found under '$backupRoot'."
    }

    return $latest
}

. (Join-Path $PSScriptRoot "sqlite-restore-file.ps1")

$backup = Resolve-BackupDirectory -RequestedDirectory $BackupDirectory
$sourceDatabase = @(Get-ChildItem -LiteralPath $backup.FullName -File -Force | Where-Object Name -Match '\.db(?:\.protected)?$')

if ($sourceDatabase.Count -ne 1) {
    throw "Expected exactly one SQLite backup database."
}
$sourceDatabase = $sourceDatabase[0]

$timestamp = (Get-Date -Format "yyyyMMdd-HHmmss") + "-" + [Guid]::NewGuid().ToString("N").Substring(0, 8)
$smokeDirectory = Join-Path -Path $OutputDirectory -ChildPath ("sqlite-" + $timestamp)
New-Item -ItemType Directory -Path $smokeDirectory -Force | Out-Null
$tempRoot = [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd('\', '/')
$scratch = Join-Path $tempRoot ("controlid-restore-" + [Guid]::NewGuid().ToString("N"))
$bundledKeys = Join-Path $backup.FullName "key-ring"
$protectedInput = $sourceDatabase.Name.EndsWith('.protected', [StringComparison]::OrdinalIgnoreCase)
$previous = @{}
New-Item -ItemType Directory -Path $scratch | Out-Null
try {
    if ($protectedInput -or (Test-Path -LiteralPath $bundledKeys)) {
        Protect-SqliteRecoveryDirectory $scratch
    }

$restoredDatabaseName = if ($sourceDatabase.Name.EndsWith(".protected", [StringComparison]::OrdinalIgnoreCase)) {
    $sourceDatabase.Name.Substring(0, $sourceDatabase.Name.Length - ".protected".Length)
}
else {
    $sourceDatabase.Name
}

$restoreDatabase = Join-Path -Path $scratch -ChildPath $restoredDatabaseName
Copy-RestoredBackupFile -SourcePath $sourceDatabase.FullName -DestinationPath $restoreDatabase -Scope $ProtectionScope

foreach ($suffix in @("-wal", "-shm")) {
    $sourceSidecar = if ($sourceDatabase.FullName.EndsWith(".protected", [StringComparison]::OrdinalIgnoreCase)) {
        $sourceDatabase.FullName.Substring(0, $sourceDatabase.FullName.Length - ".protected".Length) + $suffix + ".protected"
    }
    else {
        $sourceDatabase.FullName + $suffix
    }

    if (Test-Path -LiteralPath $sourceSidecar) {
        Copy-RestoredBackupFile -SourcePath $sourceSidecar -DestinationPath ($restoreDatabase + $suffix) -Scope $ProtectionScope
    }
}

$project = Join-Path (Split-Path -Parent $PSScriptRoot) "Integracao.ControlID.PoC.csproj"
dotnet run --project $project --no-build --no-launch-profile -- sqlite-verify-source $restoreDatabase
if ($LASTEXITCODE -ne 0) { throw "Invalid SQLite snapshot before migration." }
$connectionString = "Data Source=$restoreDatabase"
dotnet ef database update --no-build --connection $connectionString

if ($LASTEXITCODE -ne 0) {
    throw "EF migration smoke failed for restored SQLite copy '$restoreDatabase'."
}

    if (-not $KeyRingPath -and (Test-Path -LiteralPath $bundledKeys)) {
        $KeyRingPath = Join-Path $scratch "key-ring"
        New-Item -ItemType Directory -Path $KeyRingPath | Out-Null
        Assert-SqliteRecoveryEncryption $KeyRingPath
        $bundledFiles = @(Get-ChildItem -LiteralPath $bundledKeys -File -Force -Filter '*.xml.protected')
        if ($bundledFiles.Count -eq 0) { throw "The bundled key ring is empty." }
        foreach ($file in $bundledFiles) {
            $target = Join-Path $KeyRingPath ([IO.Path]::GetFileNameWithoutExtension($file.Name))
            Copy-RestoredBackupFile -SourcePath $file.FullName -DestinationPath $target -Scope $ProtectionScope
        }
    }
    $settings = @{
        POC_RESTORE_KEY_PATH = $KeyRingPath
        POC_RESTORE_CERTIFICATE_PATH = $CertificatePath
        POC_RESTORE_CERTIFICATE_PASSWORD_FILE = $CertificatePasswordFile
        POC_RESTORE_APPLICATION_NAME = $ApplicationName
    }
    foreach ($setting in $settings.GetEnumerator()) {
        $previous[$setting.Key] = [Environment]::GetEnvironmentVariable($setting.Key, "Process")
        [Environment]::SetEnvironmentVariable($setting.Key, $setting.Value, "Process")
    }
    dotnet run --project $project --no-build --no-launch-profile -- sqlite-verify-restore $restoreDatabase
    if ($LASTEXITCODE -ne 0) { throw "SQLite recovery verification failed." }
}
finally {
    foreach ($setting in $previous.GetEnumerator()) {
        [Environment]::SetEnvironmentVariable($setting.Key, $setting.Value, "Process")
    }
    $resolvedScratch = Get-Item -LiteralPath $scratch -Force
    if ($resolvedScratch.Parent.FullName -ne $tempRoot -or
        ($resolvedScratch.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw "Refusing to remove unexpected SQLite recovery scratch directory."
    }
    Remove-Item -LiteralPath $resolvedScratch.FullName -Recurse -Force
}

$manifestPath = Join-Path -Path $smokeDirectory -ChildPath "restore-smoke-manifest.txt"
Set-Content -LiteralPath $manifestPath -Encoding UTF8 -Value @(
    "CreatedAtUtc=$((Get-Date).ToUniversalTime().ToString('O'))",
    "BackupDirectory=$($backup.FullName)",
    "TemporaryCopyRemoved=True",
    "ProtectedInput=$protectedInput",
    "Result=EF update, integrity, schema shape and protected-value verification passed"
)

Write-Host "SQLite restore smoke succeeded at $smokeDirectory"
