Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot '../../tools/controlid-hardware-policy.ps1')

function Assert-Rejected([scriptblock]$Action, [string]$Reason) {
    try { & $Action }
    catch {
        if ($_.Exception.Message.StartsWith($Reason, [StringComparison]::Ordinal)) { return }
        throw
    }
    throw "Policy accepted invalid input: $Reason"
}

# No sockets: the two documentation prefixes are parsed only.
foreach ($target in @('https://192.0.2.1', 'https://[2001:db8::1]', 'https://device.example.invalid')) {
    Assert-HardwareTarget $target 'Model A' '1.0'
}
foreach ($target in @('http://localhost', 'http://localhost.', 'http://lab.localhost',
        'http://127.1', 'http://127.0.0.1', 'http://[::1]', 'http://[::ffff:127.0.0.1]',
        'http://0.0.0.0', 'http://[::]')) {
    Assert-Rejected { Assert-HardwareTarget $target 'Model A' '1.0' } 'Hardware contract requires'
}
foreach ($invalid in @($null, '', ' ', '<placeholder>', 'fixture', 'Model Stub', '1.0-stub')) {
    Assert-Rejected { Assert-HardwareTarget 'https://192.0.2.1' $invalid '1.0' } 'Configure CONTROLID_EXPECTED'
    Assert-Rejected { Assert-HardwareTarget 'https://192.0.2.1' 'Model A' $invalid } 'Configure CONTROLID_EXPECTED'
}
Assert-HardwareIdentity ' Model A ' '1.0' 'Model A' ' 1.0 '
Assert-HardwareAddresses @('192.0.2.1', '2001:db8::1')
Assert-Rejected { Assert-HardwareAddresses @() } 'No hardware address'
Assert-Rejected { Assert-HardwareAddresses @('192.0.2.1', '::1') } 'Hardware contract requires'
Assert-Rejected { Assert-HardwareAddresses @('::ffff:127.0.0.1') } 'Hardware contract requires'
Assert-Rejected { Assert-HardwareIdentity 'Model B' '1.0' 'Model A' '1.0' } 'Device response differs'
Assert-Rejected { Assert-HardwareIdentity 'Model A' '1.00' 'Model A' '1.0' } 'Device response differs'
Assert-Rejected { Assert-HardwareIdentity 'model A' '1.0' 'Model A' '1.0' } 'Device response differs'

$observability = Join-Path $PSScriptRoot '../../tools/observability-check.ps1'
foreach ($options in @(@{ RequireMetrics = $true }, @{ RequireHardwareContract = $true },
        @{ RequireMetrics = $true; RequireHardwareContract = $true })) {
    Assert-Rejected { & $observability -OfflineValidateOnly @options } 'OfflineValidateOnly cannot verify'
}
