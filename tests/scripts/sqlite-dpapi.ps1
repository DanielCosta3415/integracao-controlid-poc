param([Parameter(Mandatory)][string]$ProtectedFile)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"
. (Join-Path $PSScriptRoot "..\..\tools\sqlite-restore-file.ps1")
Initialize-RestoreDpapiNative
$bytes = [RestoreDpapiNative]::Unprotect([IO.File]::ReadAllBytes($ProtectedFile), $false)
try {
    if ([Text.Encoding]::UTF8.GetString($bytes) -cne "<synthetic/>") {
        throw "DPAPI did not restore the expected synthetic value."
    }
}
finally {
    [Array]::Clear($bytes, 0, $bytes.Length)
}
