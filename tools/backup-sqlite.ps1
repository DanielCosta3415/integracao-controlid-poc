[CmdletBinding()]
param(
    [string]$DatabasePath = ".\integracao_controlid.db",
    [string]$OutputDirectory = ".\artifacts\backups",
    [ValidateSet("CurrentUser", "LocalMachine")]
    [string]$ProtectionScope = "CurrentUser",
    [switch]$Unprotected,
    [string]$KeyRingPath = ""
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"
. (Join-Path $PSScriptRoot "sqlite-recovery-scratch.ps1")

$resolvedDatabase = Resolve-Path -LiteralPath $DatabasePath -ErrorAction SilentlyContinue
if (-not $resolvedDatabase) {
    throw "SQLite database not found at '$DatabasePath'. Run this command from the repository root or pass -DatabasePath."
}

$databaseItem = Get-Item -LiteralPath $resolvedDatabase.Path
$timestamp = (Get-Date -Format "yyyyMMdd-HHmmss") + "-" + [Guid]::NewGuid().ToString("N").Substring(0, 8)
$backupDirectory = Join-Path -Path $OutputDirectory -ChildPath ("sqlite-" + $timestamp)

New-Item -ItemType Directory -Path $backupDirectory | Out-Null

function Initialize-DpapiNative {
    if (-not ("DpapiNative" -as [type])) {
        Add-Type -TypeDefinition @"
using System;
using System.Runtime.InteropServices;

public static class DpapiNative
{
    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public int cbData;
        public IntPtr pbData;
    }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptProtectData(
        ref DataBlob pDataIn,
        string szDataDescr,
        IntPtr pOptionalEntropy,
        IntPtr pvReserved,
        IntPtr pPromptStruct,
        int dwFlags,
        ref DataBlob pDataOut);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr LocalFree(IntPtr hMem);

    public static byte[] Protect(byte[] data, bool localMachine)
    {
        DataBlob input = new DataBlob();
        DataBlob output = new DataBlob();
        input.cbData = data.Length;
        input.pbData = Marshal.AllocHGlobal(data.Length);

        try
        {
            Marshal.Copy(data, 0, input.pbData, data.Length);
            int flags = localMachine ? 0x4 : 0;
            if (!CryptProtectData(ref input, "integracao-controlid-poc-sqlite-backup", IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, flags, ref output))
            {
                throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
            }

            byte[] protectedData = new byte[output.cbData];
            Marshal.Copy(output.pbData, protectedData, 0, output.cbData);
            return protectedData;
        }
        finally
        {
            if (input.pbData != IntPtr.Zero) Marshal.FreeHGlobal(input.pbData);
            if (output.pbData != IntPtr.Zero) LocalFree(output.pbData);
        }
    }
}
"@
    }
}

function Protect-BackupFile {
    param(
        [string]$SourcePath,
        [string]$DestinationPath,
        [string]$Scope
    )

    Initialize-DpapiNative
    $bytes = [IO.File]::ReadAllBytes($SourcePath)
    $protectedBytes = [DpapiNative]::Protect($bytes, $Scope -eq "LocalMachine")
    [IO.File]::WriteAllBytes($DestinationPath, $protectedBytes)
}

$copiedFiles = New-Object System.Collections.Generic.List[string]
$scratch = $null
$snapshot = if ($Unprotected) { Join-Path $backupDirectory $databaseItem.Name } else { $null }
$project = Join-Path (Split-Path -Parent $PSScriptRoot) "Integracao.ControlID.PoC.csproj"
try {
    if (-not $Unprotected) {
        $scratch = Join-Path ([IO.Path]::GetTempPath()) ("controlid-backup-" + [Guid]::NewGuid().ToString("N"))
        New-Item -ItemType Directory -Path $scratch | Out-Null
        Protect-SqliteRecoveryDirectory $scratch
        $snapshot = Join-Path $scratch $databaseItem.Name
    }
    dotnet run --project $project --no-build --no-launch-profile -- sqlite-snapshot $databaseItem.FullName $snapshot | Out-Host
    if ($LASTEXITCODE -ne 0) { throw "SQLite snapshot failed." }
    if ($Unprotected) {
        $copiedFiles.Add($snapshot)
    }
    else {
        Assert-SqliteRecoveryEncryption $snapshot
        $protectedSnapshot = Join-Path $backupDirectory ($databaseItem.Name + ".protected")
        Protect-BackupFile -SourcePath $snapshot -DestinationPath $protectedSnapshot -Scope $ProtectionScope
        $copiedFiles.Add($protectedSnapshot)
    }
}
finally {
    if ($scratch -and (Test-Path -LiteralPath $scratch)) {
        $resolvedScratch = Get-Item -LiteralPath $scratch -Force
        if ($resolvedScratch.Parent.FullName -ne [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd('\', '/') -or
            ($resolvedScratch.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            throw "Refusing to remove unexpected SQLite backup scratch directory."
        }
        Remove-Item -LiteralPath $resolvedScratch.FullName -Recurse -Force
    }
}

if ($KeyRingPath) {
    $keys = @(Get-ChildItem -LiteralPath $KeyRingPath -File -Force -Filter '*.xml')
    if ($keys.Count -eq 0) { throw "Recovery key ring contains no XML files." }
    $keyDirectory = Join-Path $backupDirectory "key-ring"
    New-Item -ItemType Directory -Path $keyDirectory | Out-Null
    foreach ($key in $keys) {
        $destination = Join-Path $keyDirectory ($key.Name + ".protected")
        Protect-BackupFile -SourcePath $key.FullName -DestinationPath $destination -Scope $ProtectionScope
        $copiedFiles.Add($destination)
    }
}

$manifestPath = Join-Path -Path $backupDirectory -ChildPath "backup-manifest.txt"
$manifest = @(
    "CreatedAtUtc=$((Get-Date).ToUniversalTime().ToString('O'))",
    "Generation=sqlite-$timestamp",
    "SourceDatabase=$($databaseItem.FullName)",
    "Protected=$(-not $Unprotected)",
    "Protection=DPAPI",
    "ProtectionScope=$ProtectionScope",
    "Snapshot=SQLite online backup API",
    "KeyRingIncluded=$([bool]$KeyRingPath)",
    "CopiedFiles="
)

foreach ($copiedFile in $copiedFiles) {
    $manifest += "- $copiedFile"
}

Set-Content -LiteralPath $manifestPath -Value $manifest -Encoding UTF8

Write-Host "SQLite backup created at $backupDirectory"
Get-Item -LiteralPath $backupDirectory
