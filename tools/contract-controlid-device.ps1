[CmdletBinding()]
param(
    [string]$DeviceUrl = $env:CONTROLID_DEVICE_URL,
    [string]$Username = $env:CONTROLID_USERNAME,
    [string]$Password = $env:CONTROLID_PASSWORD,
    [ValidateRange(1, 2147483647)]
    [int]$TimeoutSec = 10,
    [string]$ReportPath = ".\artifacts\reports\controlid-device-contract-latest.md"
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
        Write-Error "Configure CONTROLID_DEVICE_URL, CONTROLID_USERNAME e CONTROLID_PASSWORD para validar contrato contra equipamento real."
        exit 2
    }
}

function Get-ControlIdBaseUri {
    param([string]$RawUrl)

    $uri = [Uri]($RawUrl.Trim())
    if (-not $uri.IsAbsoluteUri -or ($uri.Scheme -ne "http" -and $uri.Scheme -ne "https")) {
        throw "CONTROLID_DEVICE_URL deve ser uma URL absoluta http/https."
    }

    if (-not [string]::IsNullOrWhiteSpace($uri.UserInfo) -or
        -not [string]::IsNullOrWhiteSpace($uri.Query) -or
        -not [string]::IsNullOrWhiteSpace($uri.Fragment)) {
        throw "CONTROLID_DEVICE_URL nao deve conter credenciais, query string ou fragmento."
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

    if ($null -eq $Body) {
        return Invoke-RestMethod -Uri $uri -Method Post -TimeoutSec $TimeoutSec -MaximumRedirection 0
    }

    return Invoke-RestMethod -Uri $uri -Method Post -Body ($Body | ConvertTo-Json -Depth 10) -ContentType "application/json" -TimeoutSec $TimeoutSec -MaximumRedirection 0
}

function Write-Report {
    $reportFullPath = Join-Path $root ($ReportPath -replace '^[.][\\/]', '')
    $reportDir = Split-Path -Parent $reportFullPath
    if (-not (Test-Path $reportDir)) {
        New-Item -ItemType Directory -Force -Path $reportDir | Out-Null
    }

    $lines = [System.Collections.Generic.List[string]]::new()
    $lines.Add("# Control iD device contract check")
    if ($deviceBaseUri.IsLoopback) {
        $lines.Add("Origem: loopback. Nao comprova homologacao fisica.")
    } else {
        $lines.Add("Origem: rede. Identidade e compatibilidade fisica exigem verificacao independente.")
    }
    $lines.Add("")
    $lines.Add("Data: $(Get-Date -Format "yyyy-MM-dd HH:mm:ss zzz")")
    $lines.Add("DeviceUrl: configurado; host omitido por seguranca.")
    $lines.Add("")
    foreach ($result in $results) {
        $lines.Add("- [$($result.Status)] $($result.Name): $($result.Detail)")
    }

    [IO.File]::WriteAllLines($reportFullPath, $lines, [Text.UTF8Encoding]::new($true))
    Write-Host "Relatorio: $reportFullPath"
}

Assert-Configured
$deviceBaseUri = Get-ControlIdBaseUri -RawUrl $DeviceUrl

$session = ""
$failed = $false
$step = "login.fcgi"
try {
    $login = Invoke-ControlIdPost -Path "/login.fcgi" -Body @{ login = $Username; password = $Password }
    if ($login.session -isnot [string]) { throw "Invalid session type." }
    $session = $login.session
    if ([string]::IsNullOrWhiteSpace($session)) {
        throw "Empty session."
    }

    Add-Result "login.fcgi" "PASS" "Sessao retornada sem expor credencial."

    $step = "session_is_valid.fcgi"
    $validity = Invoke-ControlIdPost -Path "/session_is_valid.fcgi" -Session $session
    if ($validity.session_is_valid -is [array] -or [string]$validity.session_is_valid -notin @("true", "1")) {
        throw "Invalid session."
    }
    Add-Result $step "PASS" "Validade da sessao confirmada."

    $step = "system_information.fcgi"
    $systemInformation = Invoke-ControlIdPost -Path "/system_information.fcgi"
    foreach ($field in @("product_name", "version")) {
        if ($systemInformation.$field -isnot [string] -or [string]::IsNullOrWhiteSpace($systemInformation.$field)) {
            throw "Missing device metadata."
        }
    }
    Add-Result $step "PASS" "Produto e versao informados. Compatibilidade fisica nao comprovada."
}
catch {
    $failed = $true
    Add-Result $step "FAIL" "Falha de transporte ou resposta fora do contrato esperado."
}
finally {
    if (-not [string]::IsNullOrWhiteSpace($session)) {
        try {
            Invoke-ControlIdPost -Path "/logout.fcgi" -Session $session | Out-Null
            Add-Result "logout.fcgi" "PASS" "Requisicao de logout concluida."
        }
        catch {
            $failed = $true
            Add-Result "logout.fcgi" "FAIL" "Nao foi possivel confirmar o logout."
        }
    }
}
Write-Report
if ($failed) { exit 1 }
