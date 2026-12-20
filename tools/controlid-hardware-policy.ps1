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

function Assert-HardwareReport {
    param(
        [string]$Path,
        [guid]$RunId,
        [DateTimeOffset]$StartedAt,
        [DateTimeOffset]$FinishedAt
    )

    if ($RunId -eq [guid]::Empty -or -not (Test-Path -LiteralPath $Path -PathType Leaf)) {
        throw "Missing hardware report."
    }
    $lines = [IO.File]::ReadAllLines($Path)
    $timestamp = [DateTimeOffset]::MinValue
    if ($lines.Count -ne 11 -or -not [DateTimeOffset]::TryParseExact(
        $lines[4], "'Data: 'yyyy-MM-dd HH:mm:ss zzz", [Globalization.CultureInfo]::InvariantCulture,
        [Globalization.DateTimeStyles]::None, [ref]$timestamp)) {
        throw "Invalid hardware report."
    }
    $identity = if ($env:CONTROLID_EXPECTED_SERIAL) { "Produto, versao e serie" } else { "Produto e versao" }
    $expected = @(
        "# Control iD device contract check"
        "Modo: contrato de bancada. Identidade fisica exige verificacao independente."
        "RunId: $RunId"
        ""
        $lines[4]
        "DeviceUrl: configurado; host omitido por seguranca."
        ""
        "- [PASS] login.fcgi: Sessao retornada sem expor credencial."
        "- [PASS] session_is_valid.fcgi: Validade da sessao confirmada."
        "- [PASS] system_information.fcgi: $identity conferem com o inventario. Compatibilidade fisica nao comprovada."
        "- [PASS] logout.fcgi: Resposta de logout aceita. Revogacao remota nao verificada."
    )
    for ($i = 0; $i -lt $expected.Count; $i++) {
        if (-not [string]::Equals($lines[$i], $expected[$i], [StringComparison]::Ordinal)) {
            throw "Invalid hardware report."
        }
    }
    # Offline inspection has no process clock. Live gates must pass both boundaries.
    if ($PSBoundParameters.ContainsKey('StartedAt') -or $PSBoundParameters.ContainsKey('FinishedAt')) {
        if (!$PSBoundParameters.ContainsKey('StartedAt') -or !$PSBoundParameters.ContainsKey('FinishedAt') -or
            $FinishedAt -lt $StartedAt -or
            $timestamp.ToUnixTimeSeconds() -lt $StartedAt.ToUnixTimeSeconds() -or
            $timestamp.ToUnixTimeSeconds() -gt $FinishedAt.ToUnixTimeSeconds()) {
            throw "Hardware report outside probe window."
        }
    }
}

function Invoke-HardwareGate {
    $id = [guid]::NewGuid()
    $relative = "artifacts/reports/hardware/$id.md"
    $path = Join-Path (Split-Path -Parent $PSScriptRoot) $relative
    if (Test-Path -LiteralPath $path) { throw "Hardware report already exists." }
    $probe = Join-Path $PSScriptRoot "contract-controlid-device.ps1"
    Write-Host "Hardware run: $id"
    # Validate the exit code explicitly, including under strict PowerShell 7 profiles.
    $PSNativeCommandUseErrorActionPreference = $false
    $shell = if ($PSVersionTable.PSEdition -eq 'Core') { 'pwsh' } else { 'powershell' }
    $started = [DateTimeOffset]::UtcNow
    & $shell -NoProfile -ExecutionPolicy Bypass -File $probe -RequireHardwareContract -ReportPath $relative -RunId $id | Out-Host
    $finished = [DateTimeOffset]::UtcNow
    if ($LASTEXITCODE -ne 0) { throw "Hardware probe failed." }
    Assert-HardwareReport $path $id -StartedAt $started -FinishedAt $finished
    return $id
}
