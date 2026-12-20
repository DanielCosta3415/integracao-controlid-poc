[CmdletBinding()]
param(
    [string]$DeviceUrl = $env:CONTROLID_DEVICE_URL,
    [string]$Username = $env:CONTROLID_USERNAME,
    [string]$Password = $env:CONTROLID_PASSWORD,
    [ValidateRange(1, 2147483647)]
    [int]$TimeoutSec = 10,
    [switch]$RequireHardwareContract,
    [string]$ReportPath = ".\artifacts\reports\controlid-device-contract-latest.md",
    [guid]$RunId = [guid]::NewGuid()
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

$scriptRoot = if (-not [string]::IsNullOrWhiteSpace($PSScriptRoot)) {
    $PSScriptRoot
}
else {
    Split-Path -Parent $MyInvocation.MyCommand.Path
}
$root = Split-Path -Parent $scriptRoot
$results = [System.Collections.Generic.List[object]]::new()
$deviceBaseUri = $null

function Add-Result {
    param(
        [string]$Name,
        [string]$Status,
        [string]$Detail
    )

    $results.Add([pscustomobject]@{
        Name = $Name
        Status = $Status
        Detail = $Detail
    })
}

function Assert-Configured {
    if ([string]::IsNullOrWhiteSpace($DeviceUrl) -or
        [string]::IsNullOrWhiteSpace($Username) -or
        [string]::IsNullOrWhiteSpace($Password)) {
        Write-Host "Configure CONTROLID_DEVICE_URL, CONTROLID_USERNAME e CONTROLID_PASSWORD para validar contrato contra equipamento real."
        exit 2
    }
}

function Get-ControlIdBaseUri {
    param([string]$RawUrl)

    # Uri normalizes dot segments before exposing AbsolutePath.
    $origin = $RawUrl.Trim()
    if ($origin -notmatch '^https?://[^/\\?#@\s]+/?$') { throw "Expected an HTTP or HTTPS origin." }
    $uri = [Uri]$origin
    if (-not $uri.IsAbsoluteUri -or ($uri.Scheme -ne "http" -and $uri.Scheme -ne "https")) {
        throw "CONTROLID_DEVICE_URL deve ser uma URL absoluta http/https."
    }

    if ($uri.Port -eq 0 -or $uri.AbsolutePath -ne "/" -or
        -not [string]::IsNullOrWhiteSpace($uri.UserInfo) -or
        -not [string]::IsNullOrWhiteSpace($uri.Query) -or
        -not [string]::IsNullOrWhiteSpace($uri.Fragment)) {
        throw "Expected an HTTP or HTTPS origin with a valid port."
    }

    return [Uri]($uri.GetLeftPart([UriPartial]::Authority).TrimEnd("/") + "/")
}

function Resolve-DeviceUri {
    param([string]$Path)

    return ([Uri]::new($deviceBaseUri, $Path.TrimStart("/"))).AbsoluteUri
}

function Invoke-ControlIdPost {
    param(
        [string]$Path,
        [object]$Body = $null,
        [string]$Session = ""
    )

    $uri = Resolve-DeviceUri $Path
    if (-not [string]::IsNullOrWhiteSpace($Session)) {
        $builder = [UriBuilder]$uri
        $builder.Query = "session=$([Uri]::EscapeDataString($Session))"
        $uri = $builder.Uri.AbsoluteUri
    }

    $request = @{
        Uri = $uri
        Method = "Post"
        TimeoutSec = $TimeoutSec
        MaximumRedirection = 0
        # Avoid transparent resends on a dropped, reused connection in Windows PowerShell.
        DisableKeepAlive = $true
        UseBasicParsing = $true
    }
    if ($null -ne $Body) {
        $request.Body = [Text.Encoding]::UTF8.GetBytes(($Body | ConvertTo-Json -Depth 10))
        $request.ContentType = "application/json"
    }
    $response = Invoke-WebRequest @request
    if ($response.StatusCode -notin @(200, 204)) { throw "Unexpected HTTP status." }
    if ($Path -eq "/logout.fcgi" -and $response.RawContentLength -eq 0) { return }
    # Match the application's JSON reader: parameters such as name=response.json do not change the media type.
    if ($response.Headers["Content-Type"] -and
        ($response.Headers["Content-Type"] -join ",").Split(';')[0] -notmatch "json|text|xml") {
        throw "Unexpected binary response."
    }

    # Preserve duplicate JSON fields on Windows PowerShell, before object conversion.
    $stream = $response.RawContentStream
    $stream.Position = 0
    $reader = [System.Runtime.Serialization.Json.JsonReaderWriterFactory]::CreateJsonReader(
        $stream, [System.Xml.XmlDictionaryReaderQuotas]::new())
    try {
        $document = [xml]::new()
        $document.Load($reader)
    }
    finally {
        $reader.Dispose()
    }
    $rootElement = $document.DocumentElement
    if ($rootElement.GetAttribute("type") -ne "object") { throw "Expected JSON object." }
    if ($Path -eq "/logout.fcgi") {
        if ($rootElement.HasChildNodes) { throw "Unexpected logout response." }
        return
    }
    if ($rootElement.SelectSingleNode("./error")) { throw "Device returned an error." }
    return $rootElement
}

function Read-RequiredField([System.Xml.XmlElement]$Element, [string]$Name) {
    $fields = $Element.SelectNodes("./$Name")
    if ($fields.Count -ne 1) { throw "Missing or duplicate field." }
    $field = $fields.Item(0)
    if ($Name -eq "session_is_valid") {
        if ($field.GetAttribute("type") -notin @("boolean", "string", "number")) { throw "Invalid validity type." }
    } elseif ($field.GetAttribute("type") -ne "string") {
        throw "Expected text field."
    }
    if ([string]::IsNullOrWhiteSpace($field.InnerText)) { throw "Empty field." }
    return $field.InnerText
}

function Write-Report {
    $reportFullPath = Join-Path $root ($ReportPath -replace '^[.][\\/]', '')
    $reportDir = Split-Path -Parent $reportFullPath
    if (-not (Test-Path $reportDir)) {
        New-Item -ItemType Directory -Force -Path $reportDir | Out-Null
    }

    $lines = [System.Collections.Generic.List[string]]::new()
    $lines.Add("# Control iD device contract check")
    if ($RequireHardwareContract) {
        $lines.Add("Modo: contrato de bancada. Identidade fisica exige verificacao independente.")
        $lines.Add("RunId: $RunId")
    } elseif ($deviceBaseUri.IsLoopback) {
        $lines.Add("Origem: loopback. Nao comprova homologacao fisica.")
    } else {
        $lines.Add("Origem: rede. Identidade e compatibilidade fisica exigem verificacao independente.")
    }
    $lines.Add("")
    $lines.Add("Data: " + [DateTimeOffset]::Now.ToString("yyyy-MM-dd HH:mm:ss zzz", [Globalization.CultureInfo]::InvariantCulture))
    $lines.Add("DeviceUrl: configurado; host omitido por seguranca.")
    $lines.Add("")
    foreach ($result in $results) {
        $lines.Add("- [$($result.Status)] $($result.Name): $($result.Detail)")
    }

    [IO.File]::WriteAllLines($reportFullPath, $lines, [Text.UTF8Encoding]::new($true))
    Write-Host "Relatorio: $reportFullPath"
}

Assert-Configured
Add-Type -AssemblyName System.Runtime.Serialization
try {
    $deviceBaseUri = Get-ControlIdBaseUri -RawUrl $DeviceUrl
} catch {
    Write-Host "Invalid CONTROLID_DEVICE_URL. Check the configured HTTP or HTTPS origin."
    exit 2
}
if ($RequireHardwareContract) {
    . (Join-Path $scriptRoot "controlid-hardware-policy.ps1")
    try {
        Assert-HardwareTarget $deviceBaseUri $env:CONTROLID_EXPECTED_PRODUCT $env:CONTROLID_EXPECTED_VERSION
        $expectedSerial = $env:CONTROLID_EXPECTED_SERIAL
        if ($expectedSerial -and ($expectedSerial -match '[<>]' -or [string]::IsNullOrWhiteSpace($expectedSerial))) {
            throw "Invalid inventory serial."
        }
        if ($deviceBaseUri.HostNameType -eq [UriHostNameType]::Dns) {
            Assert-HardwareAddresses ([Net.Dns]::GetHostAddresses($deviceBaseUri.DnsSafeHost))
        }
    } catch {
        Write-Host "Hardware target rejected. Check non-loopback address and inventory."
        exit 2
    }
}

$session = ""
$failed = $false
$step = "login.fcgi"
try {
    $login = Invoke-ControlIdPost -Path "/login.fcgi" -Body @{ login = $Username; password = $Password }
    $session = Read-RequiredField $login "session"

    Add-Result "login.fcgi" "PASS" "Sessao retornada sem expor credencial."

    $step = "session_is_valid.fcgi"
    $validity = Invoke-ControlIdPost -Path "/session_is_valid.fcgi" -Session $session
    if ((Read-RequiredField $validity "session_is_valid") -notin @("true", "1")) {
        throw "Invalid session."
    }
    Add-Result $step "PASS" "Validade da sessao confirmada."

    $step = "system_information.fcgi"
    $systemInformation = Invoke-ControlIdPost -Path "/system_information.fcgi"
    $product = Read-RequiredField $systemInformation "product_name"
    $firmware = Read-RequiredField $systemInformation "version"
    if ($RequireHardwareContract) {
        Assert-HardwareIdentity $product $firmware $env:CONTROLID_EXPECTED_PRODUCT $env:CONTROLID_EXPECTED_VERSION
    }
    # Match the connection panel without making optional aliases mandatory.
    foreach ($field in @("serial", "device_serial", "sn", "device_name", "name", "firmware_version")) {
        if ($systemInformation.SelectNodes("./$field").Count -gt 1) {
            throw "Duplicate device identification field."
        }
    }
    if ($RequireHardwareContract -and $expectedSerial) {
        $found = $false
        foreach ($field in @("serial", "device_serial", "sn")) {
            if ($systemInformation.SelectSingleNode("./$field")) {
                $actualSerial = Read-RequiredField $systemInformation $field
                if (-not [string]::Equals($actualSerial.Trim(), $expectedSerial.Trim(), [StringComparison]::Ordinal)) {
                    throw "Inventory serial mismatch."
                }
                $found = $true
            }
        }
        if (-not $found) { throw "Missing serial." }
        Add-Result $step "PASS" "Produto, versao e serie conferem com o inventario. Compatibilidade fisica nao comprovada."
    } elseif ($RequireHardwareContract) {
        Add-Result $step "PASS" "Produto e versao conferem com o inventario. Compatibilidade fisica nao comprovada."
    } else {
        Add-Result $step "PASS" "Produto e versao informados. Compatibilidade fisica nao comprovada."
    }
}
catch {
    $failed = $true
    Add-Result $step "FAIL" "Falha de transporte ou resposta fora do contrato esperado."
}
finally {
    if (-not [string]::IsNullOrWhiteSpace($session)) {
        try {
            Invoke-ControlIdPost -Path "/logout.fcgi" -Session $session | Out-Null
            Add-Result "logout.fcgi" "PASS" "Resposta de logout aceita. Revogacao remota nao verificada."
        }
        catch {
            $failed = $true
            Add-Result "logout.fcgi" "FAIL" "Nao foi possivel confirmar o logout."
        }
    }
}
Write-Report
if ($failed) { exit 1 }
exit 0
