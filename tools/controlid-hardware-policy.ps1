function Assert-HardwareAddresses {
    param([Net.IPAddress[]]$Addresses)
    if (-not $Addresses) { throw "No hardware address resolved." }
    foreach ($address in $Addresses) {
        if ($address.IsIPv4MappedToIPv6) { $address = $address.MapToIPv4() }
        if ([Net.IPAddress]::IsLoopback($address) -or
            $address.Equals([Net.IPAddress]::Any) -or $address.Equals([Net.IPAddress]::IPv6Any)) {
            throw "Hardware contract requires a non-loopback device address."
        }
    }
}

function Assert-HardwareTarget {
    param([Uri]$Target, [string]$Product, [string]$Firmware)

    $hostName = $Target.DnsSafeHost.TrimEnd('.')
    $address = $null
    if ([Net.IPAddress]::TryParse($hostName, [ref]$address)) {
        Assert-HardwareAddresses @($address)
    }
    if ($Target.IsLoopback -or $hostName -match '(^|\.)localhost$') {
        throw "Hardware contract requires a non-loopback device address."
    }
    foreach ($value in @($Product, $Firmware)) {
        if ([string]::IsNullOrWhiteSpace($value) -or $value -match '[<>]' -or
            $value.Trim() -match '(^|[\s-])(stub|fixture)$') {
            throw "Configure CONTROLID_EXPECTED_PRODUCT and CONTROLID_EXPECTED_VERSION from the lab inventory."
        }
    }
}

function Assert-HardwareIdentity {
    param([string]$Product, [string]$Firmware, [string]$ExpectedProduct, [string]$ExpectedFirmware)

    if (-not [string]::Equals($Product.Trim(), $ExpectedProduct.Trim(), [StringComparison]::Ordinal) -or
        -not [string]::Equals($Firmware.Trim(), $ExpectedFirmware.Trim(), [StringComparison]::Ordinal)) {
        throw "Device response differs from the lab inventory."
    }
}
