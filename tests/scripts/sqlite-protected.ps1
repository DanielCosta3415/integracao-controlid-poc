param([Parameter(Mandatory)][string]$Generation)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"
$tools = Join-Path $PSScriptRoot "..\..\tools"
. (Join-Path $tools "sqlite-recovery-scratch.ps1")
. (Join-Path $tools "sqlite-restore-file.ps1")

$scratch = Join-Path ([IO.Path]::GetTempPath()) "restore"
New-Item -ItemType Directory -Path $scratch | Out-Null
Protect-SqliteRecoveryDirectory $scratch
$target = Join-Path $scratch "copy.db"
Copy-RestoredBackupFile -SourcePath (Join-Path $Generation "fixture.db.protected") `
    -DestinationPath $target -Scope CurrentUser
Assert-SqliteRecoveryEncryption $target
