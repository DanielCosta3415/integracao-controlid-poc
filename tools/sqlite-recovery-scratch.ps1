function Protect-SqliteRecoveryDirectory {
    param([Parameter(Mandatory = $true)][string]$Path)

    $acl = Get-Acl -LiteralPath $Path
    $acl.SetAccessRuleProtection($true, $false)
    $identity = [Security.Principal.WindowsIdentity]::GetCurrent().User
    $rule = New-Object Security.AccessControl.FileSystemAccessRule(
        $identity, "FullControl", "ContainerInherit,ObjectInherit", "None", "Allow")
    $acl.SetAccessRule($rule)
    Set-Acl -LiteralPath $Path -AclObject $acl
    & cipher.exe /E $Path | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "SQLite recovery requires an EFS-enabled scratch directory." }
    Assert-SqliteRecoveryEncryption $Path
}

function Assert-SqliteRecoveryEncryption {
    param([Parameter(Mandatory = $true)][string]$Path)

    if (-not ((Get-Item -LiteralPath $Path -Force).Attributes -band [IO.FileAttributes]::Encrypted)) {
        throw "SQLite recovery scratch is not EFS encrypted."
    }
}
