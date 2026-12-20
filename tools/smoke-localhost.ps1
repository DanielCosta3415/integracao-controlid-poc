[CmdletBinding()]
param(
    [string]$AppUrl = "http://localhost:5000",
    [string]$StubUrl = "http://127.0.0.1:6600",
    [string]$ReportPath = ".\artifacts\smoke\localhost-smoke-latest.md"
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"
. (Join-Path $PSScriptRoot 'smoke-session-feedback.ps1')
[System.Net.ServicePointManager]::SecurityProtocol = [System.Net.SecurityProtocolType]::Tls12
foreach ($address in @($AppUrl, $StubUrl)) {
    $uri = [Uri]$address
    if (-not $uri.IsAbsoluteUri -or $uri.Scheme -ne "http" -or -not $uri.IsLoopback -or
        $uri.AbsolutePath -ne "/" -or $uri.Query -or $uri.Fragment -or $uri.UserInfo) {
        throw "As URLs do smoke devem ser origens HTTP de loopback."
    }
}
if (([Uri]$AppUrl).Port -eq ([Uri]$StubUrl).Port) { throw "Use portas distintas." }
# Evita que localhost alterne entre IPv6 e IPv4 durante a correlação do Push.
if (([Uri]$AppUrl).Host -eq "localhost") {
    $AppUrl = "http://127.0.0.1:$(([Uri]$AppUrl).Port)"
}

$root = Split-Path -Parent $PSScriptRoot
$appProject = Join-Path $root "Integracao.ControlID.PoC.csproj"
$stubProject = Join-Path $root "tools\ControlIdDeviceStub\ControlIdDeviceStub.csproj"
$artifactsDir = Join-Path $root "artifacts\smoke"
$reportFullPath = Join-Path $root ($ReportPath -replace '^[.][\\/]', '')

if (-not (Test-Path $artifactsDir)) {
    New-Item -ItemType Directory -Force -Path $artifactsDir | Out-Null
}

$samplePngPath = Join-Path $artifactsDir "sample.png"
$sampleWavPath = Join-Path $artifactsDir "sample.wav"
$sampleMp4Path = Join-Path $artifactsDir "sample.mp4"
$samplePemPath = Join-Path $artifactsDir "sample.pem"
$sampleBinPath = Join-Path $artifactsDir "sample.bin"
$smokeDatabasePath = Join-Path $artifactsDir ("runtime-{0}.db" -f [Guid]::NewGuid().ToString("N"))

[IO.File]::WriteAllBytes($samplePngPath, [Convert]::FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+aR8kAAAAASUVORK5CYII="))
[IO.File]::WriteAllBytes($sampleWavPath, [Text.Encoding]::ASCII.GetBytes("RIFFSTUBWAVEfmt data"))
[IO.File]::WriteAllBytes($sampleMp4Path, [byte[]]@(0, 0, 0, 24, 102, 116, 121, 112, 105, 115, 111, 109, 0, 0, 2, 0, 105, 115, 111, 109, 105, 115, 111, 50))
[IO.File]::WriteAllText($samplePemPath, "-----BEGIN CERTIFICATE-----`nU1RVQi1DRVJULURBVEE=`n-----END CERTIFICATE-----`n")
[IO.File]::WriteAllBytes($sampleBinPath, [Text.Encoding]::UTF8.GetBytes("stub-biometry"))

$samplePngBase64 = [Convert]::ToBase64String([IO.File]::ReadAllBytes($samplePngPath))
$sampleWavBase64 = [Convert]::ToBase64String([IO.File]::ReadAllBytes($sampleWavPath))
$sampleMp4Base64 = [Convert]::ToBase64String([IO.File]::ReadAllBytes($sampleMp4Path))
$samplePemBase64 = [Convert]::ToBase64String([IO.File]::ReadAllBytes($samplePemPath))
$sampleBinBase64 = [Convert]::ToBase64String([IO.File]::ReadAllBytes($sampleBinPath))

$results = [System.Collections.Generic.List[object]]::new()
$processes = [System.Collections.Generic.List[System.Diagnostics.Process]]::new()
$webSession = New-Object Microsoft.PowerShell.Commands.WebRequestSession
$stubUri = [Uri]$StubUrl

function Add-Result {
    param(
        [string]$Phase,
        [string]$Target,
        [string]$Status,
        [string]$Detail
    )

    $results.Add([pscustomobject]@{
        Phase  = $Phase
        Target = $Target
        Status = $Status
        Detail = $Detail
    })
}

function Wait-HttpEndpoint {
    param(
        [string]$Url,
        [System.Diagnostics.Process]$Process,
        [int]$Attempts = 60
    )

    for ($attempt = 1; $attempt -le $Attempts; $attempt++) {
        if ($Process.HasExited) { throw "O processo do smoke terminou antes da sondagem: $Url" }
        try {
            $response = Invoke-RestMethod -Uri $Url -Method Get -TimeoutSec 2 -MaximumRedirection 0
        }
        catch {
            if ($attempt -eq 1) {
                Write-Host "Wait-HttpEndpoint first failure for ${Url}: $($_.Exception.Message)"
            }
            Start-Sleep -Milliseconds 500
            continue
        }
        if ($Url.EndsWith("/__stub/status") -and $response.process_id -ne $Process.Id) {
            throw "A resposta não pertence ao simulador iniciado."
        }
        $listeners = @(Get-NetTCPConnection -State Listen -LocalPort ([Uri]$Url).Port -ErrorAction Stop)
        if ($Process.HasExited -or $listeners.Count -eq 0 -or ($listeners | Where-Object OwningProcess -ne $Process.Id)) {
            throw "A porta não pertence exclusivamente ao processo iniciado pelo smoke."
        }
        return
    }

    throw "Endpoint nao respondeu a tempo: $Url"
}

function Assert-SmokePortFree {
    param([Uri]$Uri)
    if ([System.Net.NetworkInformation.IPGlobalProperties]::GetIPGlobalProperties().GetActiveTcpListeners().Port -contains $Uri.Port) {
        throw "A porta $($Uri.Port) já está ocupada. O smoke não usará a instância existente."
    }
}

function Parse-Attributes {
    param([string]$Markup)

    $attributes = @{}
    $regex = [regex]'(?<name>[\w:-]+)\s*=\s*(?:"(?<value>[^"]*)"|''(?<value>[^'']*)'')'
    foreach ($match in $regex.Matches($Markup)) {
        $attributes[$match.Groups["name"].Value] = [System.Net.WebUtility]::HtmlDecode($match.Groups["value"].Value)
    }

    return $attributes
}

function Get-HtmlForms {
    param([string]$Html)

    $forms = @()
    $formRegex = [regex]'<form\b(?<attrs>[^>]*)>(?<inner>[\s\S]*?)</form>'
    foreach ($formMatch in $formRegex.Matches($Html)) {
        $attrs = Parse-Attributes $formMatch.Groups["attrs"].Value
        $inner = $formMatch.Groups["inner"].Value
        $fields = @()

        foreach ($inputMatch in ([regex]'<input\b(?<attrs>[^>]*)/?>').Matches($inner)) {
            $inputAttrs = Parse-Attributes $inputMatch.Groups["attrs"].Value
            if (-not $inputAttrs.ContainsKey("name")) {
                continue
            }

            $fields += [pscustomobject]@{
                Name    = $inputAttrs["name"]
                Type    = if ($inputAttrs.ContainsKey("type")) { $inputAttrs["type"].ToLowerInvariant() } else { "text" }
                Value   = if ($inputAttrs.ContainsKey("value")) { $inputAttrs["value"] } else { "" }
                Options = @()
            }
        }

        foreach ($textAreaMatch in ([regex]'<textarea\b(?<attrs>[^>]*)>(?<value>[\s\S]*?)</textarea>').Matches($inner)) {
            $areaAttrs = Parse-Attributes $textAreaMatch.Groups["attrs"].Value
            if (-not $areaAttrs.ContainsKey("name")) {
                continue
            }

            $fields += [pscustomobject]@{
                Name    = $areaAttrs["name"]
                Type    = "textarea"
                Value   = [System.Net.WebUtility]::HtmlDecode($textAreaMatch.Groups["value"].Value)
                Options = @()
            }
        }

        foreach ($selectMatch in ([regex]'<select\b(?<attrs>[^>]*)>(?<inner>[\s\S]*?)</select>').Matches($inner)) {
            $selectAttrs = Parse-Attributes $selectMatch.Groups["attrs"].Value
            if (-not $selectAttrs.ContainsKey("name")) {
                continue
            }

            $options = @()
            foreach ($optionMatch in ([regex]'<option\b(?<attrs>[^>]*)>(?<text>[\s\S]*?)</option>').Matches($selectMatch.Groups["inner"].Value)) {
                $optionAttrs = Parse-Attributes $optionMatch.Groups["attrs"].Value
                $options += [pscustomobject]@{
                    Value    = if ($optionAttrs.ContainsKey("value")) { $optionAttrs["value"] } else { "" }
                    Selected = $optionMatch.Groups["attrs"].Value -match 'selected'
                }
            }

            $selected = $options | Where-Object { $_.Selected } | Select-Object -First 1
            if (-not $selected) {
                $selected = $options | Where-Object { -not [string]::IsNullOrWhiteSpace($_.Value) } | Select-Object -First 1
            }

            $fields += [pscustomobject]@{
                Name    = $selectAttrs["name"]
                Type    = "select"
                Value   = if ($selected) { $selected.Value } else { "" }
                Options = $options
            }
        }

        $forms += [pscustomobject]@{
            Action = if ($attrs.ContainsKey("action")) { $attrs["action"] } else { "" }
            Method = if ($attrs.ContainsKey("method")) { $attrs["method"].ToUpperInvariant() } else { "GET" }
            Fields = $fields
        }
    }

    return $forms
}

function Resolve-ActionUrl {
    param(
        [string]$PageUrl,
        [string]$Action
    )

    if ([string]::IsNullOrWhiteSpace($Action)) {
        return $PageUrl
    }

    return ([Uri]::new([Uri]$PageUrl, $Action)).AbsoluteUri
}

function New-SmokeContext {
    $port = if ($stubUri.IsDefaultPort) {
        if ($stubUri.Scheme -eq "https") { 443 } else { 80 }
    }
    else {
        $stubUri.Port
    }

    return @{
        DeviceAddress = $StubUrl.TrimEnd('/')
        DeviceScheme  = $stubUri.Scheme
        DeviceHost    = $stubUri.Host
        DevicePort    = [string]$port
    }
}

function Select-PreferredForm {
    param(
        [object[]]$Forms,
        [string]$FieldName = "",
        [string]$ActionPattern = ""
    )

    foreach ($form in $Forms) {
        $hasField = -not [string]::IsNullOrWhiteSpace($FieldName) -and ($form.Fields | Where-Object { $_.Name -eq $FieldName } | Select-Object -First 1)
        $matchesAction = -not [string]::IsNullOrWhiteSpace($ActionPattern) -and $form.Action -like "*$ActionPattern*"
        if ($hasField -or $matchesAction) {
            return $form
        }
    }

    return $Forms | Select-Object -First 1
}

function Get-SmokeFieldValue {
    param(
        [pscustomobject]$Field,
        [hashtable]$Context
    )

    $name = $Field.Name
    $type = $Field.Type
    $value = $Field.Value

    if ($type -eq "hidden" -and -not [string]::IsNullOrWhiteSpace($value)) {
        return $value
    }

    if ($name -eq "__RequestVerificationToken") {
        return $value
    }

    switch -Regex ($name) {
        'DeviceAddress' { return $Context.DeviceAddress }
        'Scheme|Protocol' { return $Context.DeviceScheme }
        'User(name)?|Login' { return 'admin' }
        'Password|ConfirmPassword' { return 'Local-Admin-2026!' }
        '^Name$' { return 'Smoke User' }
        'Registration' { return '9001' }
        'Email' { return 'smoke@example.com' }
        'Phone' { return '5511999999999' }
        'Status' { if ([string]::IsNullOrWhiteSpace($value)) { return 'active' } else { return $value } }
        '^Id$|UserId|GroupId|DeviceId|ReaderId|PortalId|Door' { if ([string]::IsNullOrWhiteSpace($value)) { return '1' } else { return $value } }
        'Event' { if ([string]::IsNullOrWhiteSpace($value)) { return '7' } else { return $value } }
        'ActionName' { if ([string]::IsNullOrWhiteSpace($value)) { return 'door' } else { return $value } }
        'ActionParameters' { if ([string]::IsNullOrWhiteSpace($value)) { return 'door=1' } else { return $value } }
        'Message' { return 'Smoke message' }
        'ConnectionHost|PingHost|NslookupHost|^Host$' { return $Context.DeviceHost }
        'ConnectionPort|^Port$' { return $Context.DevicePort }
        'ChunkSizeKb' { return '64' }
        'Type' { if ([string]::IsNullOrWhiteSpace($value)) { return 'face' } else { return $value } }
        'BeginTime|EndTime' { return '2026-04-13T10:30' }
        'GetPayload' { if ([string]::IsNullOrWhiteSpace($value)) { return '{"general":{},"video_player":{},"monitor":{},"sec_box":{}}' } else { return $value } }
        'SetPayload' { if ([string]::IsNullOrWhiteSpace($value)) { return '{"general":{"show_logo":"1"}}' } else { return $value } }
        'RequestBody' { if ([string]::IsNullOrWhiteSpace($value)) { return '{}' } else { return $value } }
        'AdditionalQuery' { if ([string]::IsNullOrWhiteSpace($value)) { return '' } else { return $value } }
    }

    switch ($type) {
        "checkbox" { return "true" }
        "select" { return $value }
        "number" { if ([string]::IsNullOrWhiteSpace($value)) { return "1" } else { return $value } }
        "datetime-local" { return "2026-04-13T10:30" }
        "date" { return "2026-04-13" }
        "textarea" { if ([string]::IsNullOrWhiteSpace($value)) { return "{}" } else { return $value } }
        default { return $value }
    }
}

function Test-RejectedUpload {
    param($Form, $Field)

    $message = switch ($Field.Name) {
        'CertificateFile' { 'Envie um certificado PEM' }
        'VpnFile' { 'Envie um arquivo OpenVPN' }
        'TestFile' { 'Envie apenas arquivos JPG ou PNG' }
        'BatchFiles' { 'Envie apenas arquivos JPG ou PNG' }
        'SipAudioFile' { 'Envie um arquivo WAV' }
        'AccessAudioFile' { 'Envie um arquivo WAV' }
        default { throw 'Campo de arquivo sem contrato de teste.' }
    }
    $tokens = @($Form.Fields | Where-Object Name -eq '__RequestVerificationToken')
    if ($tokens.Count -ne 1 -or -not $tokens[0].Value -or $Form.Action -notmatch '^/\w+/\w+$') {
        throw 'Formulário de arquivo inválido.'
    }
    # Multipart ASCII também funciona no Windows PowerShell sem o parâmetro -Form.
    $boundary = [Guid]::NewGuid().ToString('N')
    $body = @(
        "--$boundary"
        'Content-Disposition: form-data; name="__RequestVerificationToken"'
        ''
        $tokens[0].Value
        "--$boundary"
        ('Content-Disposition: form-data; name="{0}"; filename="fixture.txt"' -f $Field.Name)
        'Content-Type: text/plain'
        ''
        'synthetic-invalid'
        "--$boundary--"
        ''
    ) -join "`r`n"
    $response = Invoke-WebRequest -Uri "$AppUrl$($Form.Action)" -Method Post -WebSession $webSession -UseBasicParsing -Body ([Text.Encoding]::ASCII.GetBytes($body)) -ContentType "multipart/form-data; boundary=$boundary"
    $alerts = [regex]::Matches($response.Content, '<div class="alert alert-danger"[^>]*>([^<]*)</div>')
    $rejection = $alerts | Where-Object { [Net.WebUtility]::HtmlDecode($_.Groups[1].Value).Contains($message) }
    if ($response.StatusCode -ne 200 -or -not $rejection -or
        [Net.WebUtility]::HtmlDecode($response.Content).Contains('fixture.txt')) {
        throw 'Rejeição de arquivo divergente do contrato.'
    }
}

function Submit-FormsFromPage {
    param(
        [string]$Path,
        [string]$Phase,
        [string]$RequiredAction
    )

    $pageUrl = [Uri]::new([Uri]$AppUrl, $Path).AbsoluteUri
    try {
        $response = Invoke-WebRequest -Uri $pageUrl -WebSession $webSession -Method Get -UseBasicParsing
        Add-Result $Phase $Path "PASS" "GET $($response.StatusCode)"
    }
    catch {
        Add-Result $Phase $Path "FAIL" $_.Exception.Message
        return
    }

    $forms = Get-HtmlForms $response.Content
    $context = New-SmokeContext
    $requiredFound = $false
    if ($RequiredAction -eq '/Hardware/RelayAction') {
        $forms = @($forms | Where-Object { $_.Method -eq 'POST' -and $_.Action -eq $RequiredAction })
        if ($forms.Count -ne 1 -or $forms[0].Fields.Name -notcontains 'DoorNumber') {
            Add-Result $Phase $Path "FAIL" "Formulário de relé ausente, incompleto ou duplicado."
            return
        }
    }

    foreach ($form in $forms) {
        if ($form.Method -ne "POST") {
            continue
        }

        $hasFile = $form.Fields | Where-Object { $_.Type -eq "file" } | Select-Object -First 1
        if ($hasFile) {
            try {
                Test-RejectedUpload $form $hasFile
                Add-Result "Multipart" $form.Action "PASS" "Arquivo inválido rejeitado sem exibir o nome."
            } catch {
                Add-Result "Multipart" $form.Action "FAIL" $_.Exception.Message
            }
            continue
        }

        $payload = @{}
        foreach ($field in $form.Fields) {
            $payload[$field.Name] = Get-SmokeFieldValue -Field $field -Context $context
        }

        $targetUrl = Resolve-ActionUrl -PageUrl $pageUrl -Action $form.Action

        # O painel compartilhado aparece em todas as telas. Reconectar renova
        # DeviceFormContext e invalida os demais formulários da mesma resposta.
        $actionPath = ([Uri]$targetUrl).AbsolutePath
        if ($actionPath -eq '/Hardware/RelayAction') {
            if ($RequiredAction -ne $actionPath) {
                Add-Result $Phase $Path "FAIL" "Formulário de relé fora da página esperada."
                continue
            }
            $payload['DoorNumber'] = '1'
        }
        if ($actionPath -eq "/Home/ConnectToDevice" -and $RequiredAction -ne $actionPath) {
            continue
        }
        if ($actionPath -eq $RequiredAction) {
            $requiredFound = $true
        }

        if ($targetUrl -like "$AppUrl/Session/Clear*") {
            # Exercitado em Invoke-SessionEnd, depois das operações autenticadas.
            continue
        }

        if ($targetUrl -like "$AppUrl/Auth/LocalLogout*") {
            continue
        }

        try {
            $postResponse = Invoke-WebRequest -Uri $targetUrl -WebSession $webSession -Method Post -ContentType 'application/x-www-form-urlencoded' -Body $payload -UseBasicParsing
            if ($actionPath -eq "/Session/Validate" -and
                -not (Test-SmokeSessionFeedback $postResponse.Content)) {
                Add-Result $Phase $targetUrl "FAIL" "O simulador não confirmou a validade da sessão."
                continue
            }
            if ($actionPath -eq '/Hardware/RelayAction' -and
                [Net.WebUtility]::HtmlDecode($postResponse.Content) -notmatch '<div class="alert alert-success">A API respondeu ao comando\. Confira o acionamento físico da saída\.</div>') {
                throw "A tela não confirmou a resposta da API ao comando simulado."
            }
            Add-Result $Phase $targetUrl "PASS" "POST $($postResponse.StatusCode)"
        }
        catch {
            Add-Result $Phase $targetUrl "FAIL" $_.Exception.Message
        }
    }
    if ($RequiredAction -and -not $requiredFound) {
        Add-Result $Phase $RequiredAction "FAIL" "Formulário obrigatório ausente em $Path."
    }
}

function Start-HiddenDotnetProcess {
    param(
        [Parameter(Mandatory = $true)][string]$Arguments,
        [Parameter(Mandatory = $true)][string]$WorkingDirectory,
        [hashtable]$Environment = @{}
    )

    $startInfo = [System.Diagnostics.ProcessStartInfo]::new()
    $startInfo.FileName = (Get-Command dotnet).Source
    $startInfo.Arguments = $Arguments
    $startInfo.WorkingDirectory = $WorkingDirectory
    $startInfo.UseShellExecute = $false
    $startInfo.CreateNoWindow = $true
    $startInfo.WindowStyle = [System.Diagnostics.ProcessWindowStyle]::Hidden
    foreach ($entry in $Environment.GetEnumerator()) {
        $startInfo.Environment[$entry.Key] = [string]$entry.Value
    }

    return [System.Diagnostics.Process]::Start($startInfo)
}

function Invoke-CheckedDotnetBuild {
    param(
        [Parameter(Mandatory = $true)]
        [string]$Project
    )

    & dotnet build $Project -clp:ErrorsOnly
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet build falhou para '$Project' com exit code $LASTEXITCODE."
    }
}

function Submit-PreferredPostForm {
    param(
        [string]$Path,
        [string]$Phase,
        [string]$FieldName,
        [string]$ActionPattern,
        [string]$TargetLabel
    )

    $pageUrl = [Uri]::new([Uri]$AppUrl, $Path).AbsoluteUri
    $response = Invoke-WebRequest -Uri $pageUrl -WebSession $webSession -Method Get -UseBasicParsing
    $forms = Get-HtmlForms $response.Content
    $form = Select-PreferredForm -Forms $forms -FieldName $FieldName -ActionPattern $ActionPattern

    if ($null -eq $form -or $form.Method -ne "POST") {
        Add-Result $Phase $TargetLabel "FAIL" "Formulario POST nao encontrado em $Path."
        return $false
    }

    $context = New-SmokeContext
    $payload = @{}
    foreach ($field in $form.Fields) {
        $payload[$field.Name] = Get-SmokeFieldValue -Field $field -Context $context
    }

    $targetUrl = Resolve-ActionUrl -PageUrl $pageUrl -Action $form.Action
    $postResponse = Invoke-WebRequest -Uri $targetUrl -WebSession $webSession -Method Post -ContentType 'application/x-www-form-urlencoded' -Body $payload -UseBasicParsing
    Add-Result $Phase $TargetLabel "PASS" "POST $($postResponse.StatusCode)"
    return $true
}

function Ensure-LocalAuthentication {
    try {
        Submit-PreferredPostForm `
            -Path "/Auth/Register" `
            -Phase "Bootstrap" `
            -FieldName "Email" `
            -ActionPattern "/Auth/Register" `
            -TargetLabel "Auth/Register bootstrap" | Out-Null
    }
    catch {
        Add-Result "Bootstrap" "Auth/Register bootstrap" "SKIP" "Registro local nao executado; conta pode ja existir ou requerer administrador."
    }

    try {
        Submit-PreferredPostForm `
            -Path "/Auth/LocalLogin" `
            -Phase "Bootstrap" `
            -FieldName "Username" `
            -ActionPattern "/Auth/LocalLogin" `
            -TargetLabel "Auth/LocalLogin" | Out-Null

        $homePage = Invoke-WebRequest -Uri ([Uri]::new([Uri]$AppUrl, "/").AbsoluteUri) -WebSession $webSession -Method Get -UseBasicParsing
        if ($homePage.Content -match 'Entrar na PoC' -or $homePage.Content -match 'Login local') {
            Add-Result "Bootstrap" "Auth/LocalLogin verification" "FAIL" "Sessao local nao foi estabelecida."
            return $false
        }

        Add-Result "Bootstrap" "Auth/LocalLogin verification" "PASS" "Sessao local autenticada."
        return $true
    }
    catch {
        Add-Result "Bootstrap" "Auth/LocalLogin" "FAIL" $_.Exception.Message
        return $false
    }
}

function Invoke-OfficialCatalog {
    $catalogUrl = [Uri]::new([Uri]$AppUrl, "/OfficialApi").AbsoluteUri
    $catalog = Invoke-WebRequest -Uri $catalogUrl -WebSession $webSession -Method Get -UseBasicParsing
    Add-Result "OfficialApi" "/OfficialApi" "PASS" "GET $($catalog.StatusCode)"

    $endpointIds = [regex]::Matches($catalog.Content, 'data-endpoint-id="(?<id>[^"]+)"') |
        ForEach-Object { $_.Groups["id"].Value } |
        Sort-Object -Unique

    if (-not $endpointIds) {
        $endpointIds = [regex]::Matches($catalog.Content, 'OfficialApi/Invoke\?id=(?<id>[^"&]+)') |
            ForEach-Object { $_.Groups["id"].Value } |
            Sort-Object -Unique
    }

    if (-not $endpointIds) {
        Add-Result "OfficialApi" "/OfficialApi" "FAIL" "Catálogo sem IDs de endpoints."
        return
    }

    # Contrato independente da classificação exibida na tela de detalhes.
    $inbound = @(
        'cb-card-create','cb-device-alive','cb-face-create','cb-monitor-card',
        'cb-monitor-catra-event','cb-monitor-operation-mode','cb-monitor-password',
        'cb-monitor-pin','cb-monitor-template','cb-monitor-usb-drive','cb-new-biometric-image',
        'cb-new-biometric-template','cb-new-card','cb-new-qrcode','cb-new-uhf-tag',
        'cb-new-user-id-password','cb-new-user-identified','cb-password-create',
        'cb-pin-create','cb-template-create','cb-user-image','push-poll','push-result'
    )
    foreach ($id in $inbound) {
        if ($endpointIds -cnotcontains $id) {
            Add-Result "OfficialApi" $id "FAIL" "Rota de recepção ausente no catálogo."
        }
    }
    foreach ($endpointId in $endpointIds) {
        $invokeUrl = [Uri]::new([Uri]$catalogUrl, "/OfficialApi/Invoke?id=$endpointId").AbsoluteUri
        $invokePage = Invoke-WebRequest -Uri $invokeUrl -WebSession $webSession -Method Get -UseBasicParsing
        $forms = Get-HtmlForms $invokePage.Content
        $form = Select-PreferredForm -Forms $forms -FieldName "EndpointId" -ActionPattern "/OfficialApi/Invoke"

        $endpointFields = @($forms | ForEach-Object { $_.Fields } | Where-Object Name -eq "EndpointId")
        if ($inbound -ccontains $endpointId) {
            if ($invokePage.Content -notmatch '>Servidor recebe callback<' -or $endpointFields.Count -or $forms.Action -match '/OfficialApi/Invoke') {
                Add-Result "OfficialApi" $invokeUrl "FAIL" "Direção incorreta ou callback com formulário de invocação manual."
            } else {
                Add-Result "OfficialApi" $invokeUrl "PASS" "Callback somente para recepção, sem invocação manual."
            }
            continue
        }
        if ($invokePage.Content -match '>Servidor recebe callback<' -or $endpointFields.Count -ne 1 -or $endpointFields[0].Value -cne $endpointId -or
            $form.Method -ne "POST" -or $form.Action -notlike "/OfficialApi/Invoke*") {
            Add-Result "OfficialApi" $invokeUrl "FAIL" "Formulário de invocação ausente ou divergente do catálogo."
            continue
        }

        $context = New-SmokeContext
        $payload = @{}
        foreach ($field in $form.Fields) {
            $payload[$field.Name] = Get-SmokeFieldValue -Field $field -Context $context
        }

        $endpointId = if ([string]::IsNullOrWhiteSpace([string]$payload["EndpointId"])) { $endpointId } else { $payload["EndpointId"] }
        $payload["DeviceAddress"] = $context.DeviceAddress
        $targetUrl = Resolve-ActionUrl -PageUrl $invokeUrl -Action $form.Action

        switch ($endpointId) {
            "alarm-status" { $payload["RequestBody"] = '{"stop":false}' }
            "change-idcloud-code" { $payload["RequestBody"] = "" }
            "export-objects" { $payload["RequestBody"] = '{"object":"users"}' }
            "create-or-modify-objects" { $payload["RequestBody"] = '{"object":"areas","values":[{"id":1,"name":"Lobby Smoke"}]}' }
            "report-generate" { $payload["RequestBody"] = '{"object":"users","order":["ascending","name"],"where":{"users":{},"groups":{},"time_zones":{}},"delimiter":";","line_break":"\r\n","header":"Name (User);Id (User)","file_name":"","join":"LEFT","columns":[{"type":"object_field","object":"users","field":"name"},{"type":"object_field","object":"users","field":"id"}]}' }
            "export-afd" { $payload["AdditionalQuery"] = "mode=671"; $payload["RequestBody"] = '{"initial_nsr":1}' }
            "export-audit-logs" { $payload["RequestBody"] = '{"config":1,"api":1,"usb":1,"network":1,"time":1,"online":1,"menu":1}' }
            "upgrade-idface-pro" { $payload["RequestBody"] = '{"password":"ABCDE12345"}' }
            "upgrade-idflex-enterprise" { $payload["RequestBody"] = '{"password":"ABCDE12345"}' }
            "set-pjsip-audio-message" { $payload["AdditionalQuery"] = "current=1&total=1"; $payload["RequestBody"] = $sampleWavBase64 }
            "make-sip-call" { $payload["RequestBody"] = '{"target":"503"}' }
            "set-audio-access-message" { $payload["AdditionalQuery"] = "event=authorized&current=1&total=1"; $payload["RequestBody"] = $sampleWavBase64 }
            "get-audio-access-message" { $payload["RequestBody"] = '{"event":"authorized"}' }
            "set-network-interlock" { $payload["RequestBody"] = '{"interlock_enabled":1,"api_bypass_enabled":0,"rex_bypass_enabled":0}' }
            "user-get-image" { $payload["AdditionalQuery"] = "user_id=1" }
            "user-get-image-list" { $payload["RequestBody"] = '{"user_ids":[1]}' }
            "logo-get" { $payload["AdditionalQuery"] = "id=1" }
            "logo-change" { $payload["AdditionalQuery"] = "id=1"; $payload["RequestBody"] = $samplePngBase64 }
            "logo-destroy" { $payload["AdditionalQuery"] = "id=1" }
            "send-video" { $payload["AdditionalQuery"] = "current=1&total=1"; $payload["RequestBody"] = $sampleMp4Base64 }
            "save-screenshot" { $payload["RequestBody"] = '{"frame_type":"camera","camera":"rgb"}' }
            "set-vpn-file" { $payload["AdditionalQuery"] = "file_type=config"; $payload["RequestBody"] = $samplePemBase64 }
            "ssl-certificate-change" { $payload["RequestBody"] = $samplePemBase64 }
            "user-set-image-list" { $payload["RequestBody"] = ('{"match":false,"user_images":[{"user_id":1,"timestamp":1713000000,"image":"' + $samplePngBase64 + '"}]}') }
            "user-test-image" { $payload["RequestBody"] = $samplePngBase64 }
            "remote-led-control" { $payload["RequestBody"] = '{"sec_box":{"color":"4278255360","event":4}}' }
            "validate-biometry" { $payload["RequestBody"] = $sampleBinBase64 }
            "user-set-image" {
                $payload["RequestBody"] = (@{
                    fields = @{ user_id = "1" }
                    files  = @(@{
                            name          = "image"
                            fileName      = "sample.png"
                            contentType   = "image/png"
                            base64Content = $samplePngBase64
                        })
                } | ConvertTo-Json -Depth 5)
            }
        }

        if (-not $payload.ContainsKey("RequestBody") -or [string]::IsNullOrWhiteSpace([string]$payload["RequestBody"])) {
            $payload["RequestBody"] = "{}"
        }

        try {
            $postResponse = Invoke-WebRequest -Uri $targetUrl -WebSession $webSession -Method Post -ContentType 'application/x-www-form-urlencoded' -Body $payload -UseBasicParsing
            if ($postResponse.Content -notmatch 'data-invocation-success="true"') {
                Add-Result "OfficialApi" $endpointId "FAIL" "A página não confirmou sucesso da invocação."
            }
            else {
                Add-Result "OfficialApi" $endpointId "PASS" "A página confirmou sucesso da invocação."
            }
        }
        catch {
            Add-Result "OfficialApi" $endpointId "FAIL" $_.Exception.Message
        }
    }
}

function Get-CrudRows {
    param([string]$Module)

    $page = Invoke-WebRequest -Uri "$AppUrl/$Module" -WebSession $webSession -UseBasicParsing
    $rows = @{}
    foreach ($row in [regex]::Matches($page.Content, '(?s)<tr\b[^>]*>.*?</tr>')) {
        if ($row.Value -match "href=`"/$Module/Details/([0-9]+)`"") {
            $rows.Add($Matches[1], $row.Value)
        }
    }
    if (-not $rows.ContainsKey('1')) { throw "Registro de referência ausente na listagem." }
    return $rows
}

function Invoke-CrudLifecycle {
    param([string]$Module)

    $stage = 'Index'
    try {
        $before = Get-CrudRows $Module
        $id = $null
        foreach ($stage in @('Create', 'Edit', 'Delete')) {
            $path = "/$Module/$stage"
            if ($stage -ne 'Create') { $path += "/$id" }
            $page = Invoke-WebRequest -Uri "$AppUrl$path" -WebSession $webSession -UseBasicParsing
            $forms = @(Get-HtmlForms $page.Content | Where-Object { $_.Method -eq 'POST' -and $_.Action -eq $path })
            if ($forms.Count -ne 1) { throw "Formulário ausente ou duplicado." }
            $fields = $forms[0].Fields
            $tokens = @($fields | Where-Object Name -eq '__RequestVerificationToken')
            if ($tokens.Count -ne 1 -or -not $tokens[0].Value) { throw "Token de formulário inválido." }
            $body = @{ __RequestVerificationToken = $tokens[0].Value }
            if ($stage -eq 'Edit') {
                $ids = @($fields | Where-Object Name -eq 'Id')
                if ($ids.Count -ne 1 -or $ids[0].Value -ne $id) { throw "Identidade de edição divergente." }
                $body.Id = $id
            }
            Add-Result "CRUD" $path "PASS" "GET com formulário e token da operação."
            if ($stage -ne 'Delete') {
                $marker = "Synthetic$Module$stage"
                $expected = "<strong>$marker</strong>"
                switch ($Module) {
                    'BiometricTemplates' {
                        $body.UserId = '1'
                        $body.FingerPosition = if ($stage -eq 'Create') { '4' } else { '5' }
                        $body.Template = [Convert]::ToBase64String([Text.Encoding]::ASCII.GetBytes($marker))
                    }
                    'Cards' { $body.Value = $marker; $body.UserId = '1'; $body.Type = '1'; $body.Status = 'active' }
                    'QRCodes' { $body.Value = $marker; $body.UserId = '1' }
                    'Users' { $body.Name = $marker; $body.Registration = 'U-99'; $body.UserTypeId = '1' }
                    'Devices' { $body.Name = $marker; $body.Ip = '192.0.2.31' }
                    'AccessRules' { $body.Name = $marker; $body.Type = '1'; $body.Priority = '37' }
                    'Groups' { $body.Name = $marker }
                    'Config' {
                        $body.Group = 'synthetic'
                        $body.Key = 'smoke'
                        $body.Value = $marker
                        $expected = "<td>$marker</td>"
                    }
                }
                foreach ($name in $body.Keys) {
                    if ($fields.Name -notcontains $name) { throw "Campo esperado ausente: $name." }
                }
            }
            $response = Invoke-WebRequest -Uri "$AppUrl$path" -Method Post -WebSession $webSession -UseBasicParsing -ContentType 'application/x-www-form-urlencoded' -Body $body
            $verb = @{ Create = 'criad[oa]'; Edit = 'atualizad[oa]'; Delete = 'excluíd[oa]' }[$stage]
            $feedback = [regex]::Match($response.Content, '<div class="alert alert-success"(?: role="status")?>([^<]+)</div>')
            if ([Net.WebUtility]::HtmlDecode($feedback.Groups[1].Value) -notmatch " $verb com sucesso[!.]$") {
                throw "Confirmação visual divergente da operação."
            }
            $rows = Get-CrudRows $Module
            # Só editar/excluir a identidade nova, nunca o registro inicial do simulador.
            $added = @($rows.Keys | Where-Object { -not $before.ContainsKey($_) })
            foreach ($key in $before.Keys) {
                if ($rows[$key] -cne $before[$key]) { throw "Registro anterior alterado ou removido." }
            }
            if ($stage -eq 'Delete') {
                if ($added.Count -ne 0) { throw "O registro criado continua na lista." }
                # MaximumRedirection persiste na sessão do PowerShell. Compartilhar
                # apenas os cookies mantém os redirecionamentos dos demais POSTs.
                $probe = New-Object Microsoft.PowerShell.Commands.WebRequestSession
                $probe.Cookies = $webSession.Cookies
                try {
                    $details = Invoke-WebRequest -Uri "$AppUrl/$Module/Details/$id" -WebSession $probe -UseBasicParsing -MaximumRedirection 0
                    $code = [int]$details.StatusCode
                } catch {
                    if (-not $_.Exception.PSObject.Properties['Response'] -or
                        -not $_.Exception.Response) { throw }
                    $code = [int]$_.Exception.Response.StatusCode
                } finally {
                    if ($probe -is [IDisposable]) { $probe.Dispose() }
                }
                if ($code -ne 404) { throw "Detalhes após exclusão: esperado HTTP 404, recebido $code." }
            } else {
                if ($added.Count -ne 1) { throw "Quantidade inesperada de novos registros." }
                if ($stage -eq 'Create') { $id = $added[0] }
                if ($added[0] -ne $id) { throw "Identidade divergente após recarregar." }
                $details = Invoke-WebRequest -Uri "$AppUrl/$Module/Details/$id" -WebSession $webSession -UseBasicParsing
                if ($details.StatusCode -ne 200 -or $details.Content -notmatch "href=`"/$Module/Edit/$id`"") {
                    throw "Detalhes sem vínculo de edição para o registro criado."
                }
                if ($Module -eq 'BiometricTemplates') {
                    $cells = [regex]::Matches($rows[$id], '(?s)<td\b[^>]*>(.*?)</td>')
                    if ($cells.Count -ne 8 -or $cells[3].Groups[1].Value -ne $body.FingerPosition -or
                        -not $details.Content.Contains("<dt>Posição do dedo</dt><dd>$($body.FingerPosition)</dd>")) {
                        throw "Posição do dedo divergente na lista ou nos detalhes."
                    }
                    if ($rows[$id].Contains($body.Template) -or $response.Content.Contains($body.Template) -or
                        $details.Content.Contains($body.Template)) {
                        throw "A resposta exibiu conteúdo biométrico sintético."
                    }
                } elseif (-not $rows[$id].Contains($expected) -or -not $details.Content.Contains($marker)) {
                    throw "Conteúdo divergente após recarregar."
                }
            }
            Add-Result "CRUD" "/$Module/$stage" "PASS" "Efeito confirmado em nova consulta ao simulador."
        }
    } catch {
        Add-Result "CRUD" "/$Module/$stage" "FAIL" $_.Exception.Message
    }
}

function Submit-Configuration {
    param([ValidateSet('Get','Set')]$Operation, [string]$Json, [switch]$ExpectInvalid)

    $page = Invoke-WebRequest "$AppUrl/Config/Official" -WebSession $webSession -UseBasicParsing
    $path = "/Config/${Operation}Official"
    $forms = @(Get-HtmlForms $page.Content | Where-Object { $_.Method -eq 'POST' -and $_.Action -eq $path })
    $field = "${Operation}Payload"
    if ($forms.Count -ne 1 -or $forms[0].Fields.Name -notcontains $field) {
        throw "Formulário de configuração ausente ou divergente."
    }
    $tokens = @($forms[0].Fields | Where-Object Name -eq '__RequestVerificationToken')
    if ($tokens.Count -ne 1 -or -not $tokens[0].Value) { throw "Token de configuração inválido." }
    $body = @{ __RequestVerificationToken = $tokens[0].Value; $field = $Json }
    $response = Invoke-WebRequest "$AppUrl$path" -WebSession $webSession -Method Post -UseBasicParsing -Body $body -ContentType 'application/x-www-form-urlencoded'
    $panel = 'config-official-' + $Operation.ToLowerInvariant()
    $values = [regex]::Matches($response.Content, "<pre id=`"$panel`"[^>]*>([^<]*)</pre>")
    if ($ExpectInvalid) {
        $alert = [regex]::Match($response.Content, '<div class="alert alert-danger">([^<]*)</div>')
        if ($values.Count -or -not [Net.WebUtility]::HtmlDecode($alert.Groups[1].Value).Contains("JSON inválido em $field")) {
            throw "JSON inválido sem rejeição explícita."
        }
        return
    }
    if ($values.Count -ne 1 -or $response.Content -match 'alert-danger') { throw "Resposta de configuração ausente ou com erro." }
    try {
        $general = ([Net.WebUtility]::HtmlDecode($values[0].Groups[1].Value) | ConvertFrom-Json).general
        if ($general.show_logo -isnot [string] -or $general.beep_enabled -isnot [string]) {
            throw "Tipo inválido."
        }
        return $general
    } catch {
        throw "Resposta sem seção general válida."
    }
}

function Invoke-ConfigurationLifecycle {
    $query = '{"general":{}}'
    try {
        $initial = Submit-Configuration Get $query
        if ($initial.show_logo -cne '1' -or $initial.beep_enabled -cne '1') { throw "Estado inicial inesperado." }
        foreach ($operation in @('Get','Set')) {
            Submit-Configuration $operation '{"general":' -ExpectInvalid
            Add-Result 'Configuration' $operation 'PASS' 'JSON incompleto rejeitado.'
        }
        $unchanged = Submit-Configuration Get $query
        if ($unchanged.show_logo -cne $initial.show_logo -or $unchanged.beep_enabled -cne $initial.beep_enabled) {
            throw "Configuração alterada após rejeição."
        }
        # Somente o simulador descartável: verificar a alteração e a volta ao valor inicial.
        foreach ($value in @('0','1')) {
            $change = @{ general = @{ show_logo = $value } } | ConvertTo-Json -Compress
            $ack = Submit-Configuration Set $change
            $read = Submit-Configuration Get $query
            if ($ack.show_logo -cne $value -or $read.show_logo -cne $value -or
                $read.beep_enabled -cne $initial.beep_enabled) {
                throw "Confirmação ou releitura divergente."
            }
            Add-Result 'Configuration' "show_logo=$value" 'PASS' 'Alteração parcial confirmada por releitura.'
        }
    } catch {
        Add-Result 'Configuration' '/Config/Official' 'FAIL' $_.Exception.Message
    }
}

function Invoke-EdgeCases {
    # SECURITY/UX: exercita falhas criticas do fluxo real com o mesmo contrato publico,
    # para garantir que inputs vazios e falhas de rede nao gerem 500 nem corrompam a sessao global.
    $homeUrl = [Uri]::new([Uri]$AppUrl, "/").AbsoluteUri
    $homePage = Invoke-WebRequest -Uri $homeUrl -WebSession $webSession -Method Get -UseBasicParsing
    $homeForms = Get-HtmlForms $homePage.Content
    $connectionForm = Select-PreferredForm -Forms $homeForms -FieldName "Host" -ActionPattern "/Home/ConnectToDevice"

    if ($connectionForm -and $connectionForm.Action -eq '/Home/ConnectToDevice') {
        $context = New-SmokeContext
        $emptyPayload = @{}
        foreach ($field in $connectionForm.Fields) {
            $emptyPayload[$field.Name] = Get-SmokeFieldValue -Field $field -Context $context
        }

        $emptyPayload["Host"] = ""
        $emptyPayload["Port"] = ""

        try {
            $response = Invoke-WebRequest -Uri ([Uri]::new([Uri]$homeUrl, "/Home/ConnectToDevice").AbsoluteUri) -WebSession $webSession -Method Post -ContentType 'application/x-www-form-urlencoded' -Body $emptyPayload -UseBasicParsing
            $feedback = [regex]::Match($response.Content, '<div class="alert alert-danger" role="status">([^<]+)</div>')
            if ([Net.WebUtility]::HtmlDecode($feedback.Groups[1].Value) -cne 'Informe o IP, domínio ou URL do equipamento.') {
                throw "Alerta de conexão vazia ausente."
            }
            Add-Result "EdgeCases" "Home/ConnectToDevice vazio" "PASS" "Conexão vazia rejeitada."
        }
        catch {
            Add-Result "EdgeCases" "Home/ConnectToDevice vazio" "FAIL" $_.Exception.Message
        }

        $networkPayload = @{}
        foreach ($field in $connectionForm.Fields) {
            $networkPayload[$field.Name] = Get-SmokeFieldValue -Field $field -Context $context
        }

        $networkPayload["Host"] = "127.0.0.1"
        # Reservar sem escutar evita atingir outro serviço local ou depender da porta 1.
        $socket = [Net.Sockets.Socket]::new([Net.Sockets.AddressFamily]::InterNetwork,
            [Net.Sockets.SocketType]::Stream, [Net.Sockets.ProtocolType]::Tcp)
        try {
            $socket.ExclusiveAddressUse = $true
            $socket.Bind([Net.IPEndPoint]::new([Net.IPAddress]::Loopback, 0))
            $networkPayload["Port"] = [string]$socket.LocalEndPoint.Port
            $response = Invoke-WebRequest -Uri ([Uri]::new([Uri]$homeUrl, "/Home/TestDeviceConnectivity").AbsoluteUri) -WebSession $webSession -Method Post -ContentType 'application/x-www-form-urlencoded' -Body $networkPayload -UseBasicParsing
            $feedback = [regex]::Match($response.Content, '<div class="alert alert-warning" role="status">([^<]+)</div>')
            if (-not [Net.WebUtility]::HtmlDecode($feedback.Groups[1].Value).Contains('Falha ao invocar o endpoint oficial: falha de comunicação com o equipamento.')) {
                throw "A página não confirmou a falha de comunicação."
            }
            Add-Result "EdgeCases" "Home/TestDeviceConnectivity falha de rede" "PASS" "Falha de comunicação confirmada pelo alerta."
        }
        catch {
            Add-Result "EdgeCases" "Home/TestDeviceConnectivity falha de rede" "FAIL" $_.Exception.Message
        }
        finally {
            $socket.Dispose()
        }
    } else {
        Add-Result "EdgeCases" "Home/ConnectToDevice" "FAIL" "Formulário de conexão ausente."
    }

    $invokeUrl = [Uri]::new([Uri]$AppUrl, "/OfficialApi/Invoke?id=system-information").AbsoluteUri
    $invokePage = Invoke-WebRequest -Uri $invokeUrl -WebSession $webSession -Method Get -UseBasicParsing
    $invokeForms = Get-HtmlForms $invokePage.Content
    $invokeForm = Select-PreferredForm -Forms $invokeForms -FieldName "EndpointId" -ActionPattern "/OfficialApi/Invoke"

    if ($invokeForm -and $invokeForm.Action -like '/OfficialApi/Invoke*') {
        $context = New-SmokeContext
        $payload = @{}
        foreach ($field in $invokeForm.Fields) {
            $payload[$field.Name] = Get-SmokeFieldValue -Field $field -Context $context
        }

        $payload["DeviceAddress"] = ""
        $targetUrl = Resolve-ActionUrl -PageUrl $invokeUrl -Action $invokeForm.Action

        try {
            $response = Invoke-WebRequest -Uri $targetUrl -WebSession $webSession -Method Post -ContentType 'application/x-www-form-urlencoded' -Body $payload -UseBasicParsing
            if ($response.Content -notmatch '<div class="alert alert-danger">(Revise os dados informados antes de invocar o endpoint\.|Informe o endereco do equipamento\.)</div>' -or
                $response.Content -match 'data-invocation-success="true"') {
                throw "A invocação sem endereço não confirmou a rejeição."
            }
            Add-Result "EdgeCases" "OfficialApi/Invoke sem endereco" "PASS" "Endereço vazio rejeitado."
        }
        catch {
            Add-Result "EdgeCases" "OfficialApi/Invoke sem endereco" "FAIL" $_.Exception.Message
        }
    } else {
        Add-Result "EdgeCases" "OfficialApi/Invoke" "FAIL" "Formulário de invocação ausente."
    }
}

function Invoke-SessionEnd {
    foreach ($action in @('/Session/Clear', '/Auth/LocalLogout')) {
        try {
            # Obter outro token após Clear: a geração anterior já não é válida.
            $page = Invoke-WebRequest "$AppUrl/Session/Status" -WebSession $webSession -UseBasicParsing
            $forms = @(Get-HtmlForms $page.Content | Where-Object { $_.Action -eq $action -and $_.Method -eq 'POST' })
            if ($forms.Count -ne 1) { throw "Formulário ausente ou duplicado." }
            $tokens = @($forms[0].Fields | Where-Object Name -eq '__RequestVerificationToken')
            if ($tokens.Count -ne 1 -or -not $tokens[0].Value) { throw "Token de formulário ausente ou duplicado." }
            $body = @{ __RequestVerificationToken = $tokens[0].Value }
            $response = Invoke-WebRequest "$AppUrl$action" -Method Post -ContentType 'application/x-www-form-urlencoded' -Body $body -WebSession $webSession -UseBasicParsing
            $html = [Net.WebUtility]::HtmlDecode($response.Content)
            if ($action -eq '/Session/Clear') {
                if ($html -notmatch 'Sessão ausente' -or $html -notmatch 'action="/Auth/LocalLogout"' -or
                    $html -notmatch 'Conexão com o equipamento removida da PoC') {
                    throw "A limpeza não confirmou a separação das sessões."
                }
            } else {
                $protected = Invoke-WebRequest "$AppUrl/Session/Status" -WebSession $webSession -UseBasicParsing
                if ($protected.Content -notmatch 'action="/Auth/LocalLogin[?"]' -or
                    $protected.Content -match 'action="/Auth/LocalLogout"') {
                    throw "A página protegida não exigiu novo login."
                }
            }
            Add-Result "SessionEnd" $action "PASS" "Estado de autenticação confirmado."
        } catch {
            Add-Result "SessionEnd" $action "FAIL" $_.Exception.Message
        }
    }
}

function Invoke-CallbackRoutes {
    # O dispositivo não compartilha cookies nem cabeçalhos com os formulários MVC.
    $deviceSession = New-Object Microsoft.PowerShell.Commands.WebRequestSession
    $callbackPayloads = @(
        @{ Method = "POST"; Path = "/new_user_identified.fcgi"; Body = @{ user_id = 1; user_name = "Ada" }; ContentType = "application/x-www-form-urlencoded" },
        @{ Method = "POST"; Path = "/new_card.fcgi"; Body = @{ card = "1234567890"; user_id = 1 }; ContentType = "application/x-www-form-urlencoded" },
        @{ Method = "POST"; Path = "/new_biometric_image.fcgi"; Body = "stub-biometric"; ContentType = "application/octet-stream" },
        @{ Method = "POST"; Path = "/new_qrcode.fcgi"; Body = @{ qrcode = "QR-CODE-1"; user_id = 1 }; ContentType = "application/x-www-form-urlencoded" },
        @{ Method = "POST"; Path = "/new_biometric_template.fcgi"; Body = "stub-template"; ContentType = "application/octet-stream" },
        @{ Method = "POST"; Path = "/new_uhf_tag.fcgi"; Body = @{ tag = "UHF-1" }; ContentType = "application/x-www-form-urlencoded" },
        @{ Method = "POST"; Path = "/new_user_id_and_password.fcgi"; Body = @{ user_id = 1 }; ContentType = "application/x-www-form-urlencoded" },
        @{ Method = "POST"; Path = "/device_is_alive.fcgi"; Body = @{ alive = $true }; ContentType = "application/json" },
        @{ Method = "POST"; Path = "/card_create.fcgi"; Body = @{ user_id = 1; card = "1234567890" }; ContentType = "application/json" },
        @{ Method = "POST"; Path = "/fingerprint_create.fcgi"; Body = @{ user_id = 1 }; ContentType = "application/json" },
        @{ Method = "POST"; Path = "/template_create.fcgi"; Body = @{ user_id = 1 }; ContentType = "application/json" },
        @{ Method = "POST"; Path = "/face_create.fcgi"; Body = @{ user_id = 1 }; ContentType = "application/json" },
        @{ Method = "POST"; Path = "/pin_create.fcgi"; Body = @{ user_id = 1; pin = "1234" }; ContentType = "application/json" },
        @{ Method = "POST"; Path = "/password_create.fcgi"; Body = @{ user_id = 1; password = "admin" }; ContentType = "application/json" },
        @{ Method = "POST"; Path = "/new_rex_log.fcgi"; Body = @{ event = "rex" }; ContentType = "application/json" },
        @{ Method = "POST"; Path = "/api/notifications/user_image"; Body = @{ user_id = 1; payload = "image" }; ContentType = "application/json" },
        @{ Method = "POST"; Path = "/api/notifications/template"; Body = @{ user_id = 1; payload = "template" }; ContentType = "application/json" },
        @{ Method = "POST"; Path = "/api/notifications/card"; Body = @{ user_id = 1; payload = "card" }; ContentType = "application/json" },
        @{ Method = "POST"; Path = "/api/notifications/operation_mode"; Body = @{ mode = "standalone" }; ContentType = "application/json" },
        @{ Method = "POST"; Path = "/api/notifications/pin"; Body = @{ user_id = 1; pin = "1234" }; ContentType = "application/json" },
        @{ Method = "POST"; Path = "/api/notifications/password"; Body = @{ user_id = 1; password = "admin" }; ContentType = "application/json" },
        @{ Method = "POST"; Path = "/api/notifications/catra_event"; Body = @{ user_id = 1; event = "clockwise" }; ContentType = "application/json" },
        @{ Method = "POST"; Path = "/api/notifications/usb_drive"; Body = @{ usb_drive = @{ event = "export ok" } }; ContentType = "application/json" }
    )

    foreach ($callback in $callbackPayloads) {
        $uri = [Uri]::new([Uri]$AppUrl, $callback.Path).AbsoluteUri
        try {
            $body = $callback.Body
            if ($callback.ContentType -eq "application/json") {
                $body = $body | ConvertTo-Json -Depth 5
            }
            $response = Invoke-WebRequest -Uri $uri -WebSession $deviceSession -Method $callback.Method -Body $body -ContentType $callback.ContentType -MaximumRedirection 0 -UseBasicParsing
            if ($response.StatusCode -ne 200) { throw "Código HTTP inesperado: $($response.StatusCode)." }
            if ($callback.Path -like '/new_*' -and $callback.Path -ne '/new_rex_log.fcgi') {
                if ($response.Headers['Content-Type'] -notlike 'application/json*' -or
                    $response.Content -cnotmatch '^\s*\{\s*"result"\s*:\s*\{\s*"event"\s*:\s*14\s*\}\s*\}\s*$') {
                    throw "Decisão de identificação divergente."
                }
            } elseif ($response.RawContentLength -ne 0) {
                throw "Confirmação de recebimento com corpo inesperado."
            }
            Add-Result "Callbacks" $callback.Path "PASS" "POST 200 com resposta verificada."
        }
        catch {
            Add-Result "Callbacks" $callback.Path "FAIL" $_.Exception.Message
        }
    }
}

function Assert-PushHistory {
    param([Guid]$CommandId, [string]$Status, [string]$Payload, [string]$Result)

    $history = Invoke-WebRequest -Uri "$AppUrl/PushCenter" -WebSession $webSession -UseBasicParsing
    $rows = @([regex]::Matches($history.Content, '(?s)<tr\b[^>]*>.*?</tr>') |
        Where-Object { $_.Value -match "<td>$CommandId</td>" })
    if ($rows.Count -ne 1 -or $rows[0].Value -cnotmatch "<span[^>]*>$Status</span>" -or
        $rows[0].Value -notmatch '<td>smoke-correlated</td>') {
        throw "Histórico Push divergente para o estado $Status."
    }
    $details = Invoke-WebRequest -Uri "$AppUrl/PushCenter/Details/$CommandId" -WebSession $webSession -UseBasicParsing
    if ($details.Content -notmatch "<dd[^>]*>$CommandId</dd>" -or
        $details.Content -cnotmatch ">Status</dt>\s*<dd[^>]*>$Status</dd>") {
        throw "Detalhes Push divergentes para o estado $Status."
    }
    foreach ($panel in @('payload','raw')) {
        $expected = if ($panel -eq 'payload') { $Payload } else { $Result }
        $values = [regex]::Matches($details.Content, "<pre id=`"push-center-details-$panel`"[^>]*>([^<]*)</pre>")
        if ($values.Count -ne 1 -or [Net.WebUtility]::HtmlDecode($values[0].Groups[1].Value) -cne $expected) {
            throw "Conteúdo divergente no painel Push $panel."
        }
    }
}

function Assert-PushResult {
    param([string]$Url, [string]$Body, [int]$Expected)
    try {
        $response = Invoke-WebRequest -Uri $Url -Method Post -ContentType "application/json" -Body $Body -UseBasicParsing -MaximumRedirection 0
        $code = [int]$response.StatusCode
    } catch {
        if (-not $_.Exception.Response) { throw }
        $code = [int]$_.Exception.Response.StatusCode
    }
    if ($code -ne $Expected) { throw "Resultado Push: esperado HTTP $Expected, recebido $code." }
}

function Invoke-CorrelatedPush {
    param([string]$Status)
    $target = "Push: queue → poll → $Status"
    try {
        $queuePage = Invoke-WebRequest -Uri "$AppUrl/PushCenter" -WebSession $webSession -UseBasicParsing
        $form = Select-PreferredForm -Forms (Get-HtmlForms $queuePage.Content) -FieldName "QueueCommand.Payload" -ActionPattern "/PushCenter/Queue"
        if (-not $form) { throw "Formulário de fila ausente." }
        $payload = @{}
        foreach ($field in $form.Fields) { $payload[$field.Name] = $field.Value }
        $marker = [Guid]::NewGuid().ToString("N")
        $payload["QueueCommand.DeviceId"] = "smoke-correlated"
        $payload["QueueCommand.CommandType"] = "custom"
        $payload["QueueCommand.UserId"] = "1"
        $payload["QueueCommand.Payload"] = (@{ smoke = $marker } | ConvertTo-Json -Compress)
        $queued = Invoke-WebRequest -Uri "$AppUrl/PushCenter/Queue" -Method Post -ContentType 'application/x-www-form-urlencoded' -WebSession $webSession -Body $payload -UseBasicParsing
        if ($queued.Content -notmatch 'class="alert alert-success">Comando push enfileirado com sucesso\.</div>') {
            throw "A Central Push não confirmou o enfileiramento."
        }
        $poll = Invoke-WebRequest -Uri "$AppUrl/push?device_id=smoke-correlated" -UseBasicParsing
        $commandId = [Guid]::Empty
        if (-not [Guid]::TryParse([string]$poll.Headers["X-ControlID-Command-Id"], [ref]$commandId) -or
            ($poll.Content | ConvertFrom-Json).smoke -ne $marker) {
            throw "O poll não retornou o comando sintético enfileirado."
        }
        $original = $payload['QueueCommand.Payload']
        Assert-PushHistory $commandId 'delivery_uncertain' $original 'Sem JSON bruto disponível.'
        $secondPoll = Invoke-WebRequest -Uri "$AppUrl/push?device_id=smoke-correlated" -UseBasicParsing
        if ($secondPoll.Content -notmatch '^\s*\{\s*\}\s*$' -or $secondPoll.Headers['X-ControlID-Command-Id']) {
            throw "O segundo poll não confirmou fila vazia."
        }
        $resultUrl = "$AppUrl/result?device_id=smoke-correlated&command_id=$commandId"
        $body = @{ result = $Status } | ConvertTo-Json -Compress
        $other = if ($Status -eq 'completed') { 'failed' } else { 'completed' }
        Assert-PushResult "$resultUrl&status=invalid" $body 400
        Assert-PushHistory $commandId 'delivery_uncertain' $original 'Sem JSON bruto disponível.'
        Assert-PushResult "$resultUrl&status=$Status" $body 200
        Assert-PushHistory $commandId $Status $original $body
        # Repetição idêntica é idempotente; estado ou corpo divergente não sobrescreve a confirmação.
        Assert-PushResult "$resultUrl&status=$Status" $body 200
        Assert-PushResult "$resultUrl&status=$other" $body 409
        Assert-PushResult "$resultUrl&status=$Status" '{"result":"changed"}' 409
        Assert-PushHistory $commandId $Status $original $body
        Add-Result "Callbacks" $target "PASS" "Entrega única, estado, conteúdo, repetição e conflitos verificados."
    }
    catch {
        Add-Result "Callbacks" $target "FAIL" $_.Exception.Message
    }
}

function Write-Report {
    $total = ($results | Measure-Object).Count
    $passed = ($results | Where-Object { $_.Status -eq "PASS" } | Measure-Object).Count
    $failed = ($results | Where-Object { $_.Status -eq "FAIL" } | Measure-Object).Count
    $skipped = ($results | Where-Object { $_.Status -eq "SKIP" } | Measure-Object).Count

    $lines = New-Object System.Collections.Generic.List[string]
    $lines.Add("# Smoke test localhost da PoC Control iD")
    $lines.Add("")
    $lines.Add("Data: $(Get-Date -Format "yyyy-MM-dd HH:mm:ss zzz")")
    $lines.Add("")
    $lines.Add("## Resumo")
    $lines.Add("")
    $lines.Add("- Total: $total")
    $lines.Add("- PASS: $passed")
    $lines.Add("- FAIL: $failed")
    $lines.Add("- SKIP: $skipped")
    $lines.Add("")

    foreach ($group in ($results | Group-Object Phase | Sort-Object Name)) {
        $lines.Add("## $($group.Name)")
        $lines.Add("")
        foreach ($item in $group.Group) {
            $lines.Add("- [$($item.Status)] $($item.Target): $($item.Detail)")
        }
        $lines.Add("")
    }

    # Mantemos BOM explicito para que PowerShell 5 e visualizadores do Windows
    # leiam o relatorio em UTF-8 sem corromper acentuacao nas evidencias de QA.
    [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($reportFullPath)) | Out-Null
    [IO.File]::WriteAllLines($reportFullPath, $lines, [Text.UTF8Encoding]::new($true))
    return @{
        Total = $total
        Passed = $passed
        Failed = $failed
        Skipped = $skipped
    }
}

try {
    Assert-SmokePortFree -Uri $AppUrl
    Assert-SmokePortFree -Uri $StubUrl
    Invoke-CheckedDotnetBuild -Project $stubProject
    Invoke-CheckedDotnetBuild -Project $appProject

    $stubArguments = "tools/ControlIdDeviceStub/bin/Debug/net10.0/ControlIdDeviceStub.dll --urls $StubUrl"
    $stubProcess = Start-HiddenDotnetProcess -Arguments $stubArguments -WorkingDirectory $root -Environment @{
        "CONTROLID_STUB_URL" = $StubUrl
    }
    $processes.Add($stubProcess)
    Wait-HttpEndpoint -Url "$StubUrl/__stub/status" -Process $stubProcess

    $appArguments = "bin/Debug/net10.0/Integracao.ControlID.PoC.dll --urls $AppUrl"
    $appEnvironment = @{
        "ASPNETCORE_ENVIRONMENT" = "Development"
        "Push__Origins__0__RemoteIp" = ([Uri]$AppUrl).DnsSafeHost
        "Push__Origins__0__DeviceId" = "smoke-correlated"
        "DataProtection__KeyPath" = "$smokeDatabasePath-keys"
        "Demo__StubUrl" = $StubUrl
        "ConnectionStrings__DefaultConnection" = "Data Source=$smokeDatabasePath"
        "Database__ApplyMigrationsOnStartup"   = "true"
    }
    $appProcess = Start-HiddenDotnetProcess -Arguments $appArguments -WorkingDirectory $root -Environment $appEnvironment
    $processes.Add($appProcess)
    Wait-HttpEndpoint -Url "$AppUrl/health/ready" -Process $appProcess

    if (-not (Ensure-LocalAuthentication)) {
        $summary = Write-Report
        Write-Host "Smoke interrompido no bootstrap de autenticacao. PASS=$($summary.Passed) FAIL=$($summary.Failed) SKIP=$($summary.Skipped)"
        exit 1
    }

    Submit-FormsFromPage -Path "/" -Phase "Bootstrap" -RequiredAction "/Home/ConnectToDevice"
    Submit-FormsFromPage -Path "/Auth/Login" -Phase "Bootstrap" -RequiredAction "/Auth/Login"
    Submit-FormsFromPage -Path "/Session/Status" -Phase "Bootstrap" -RequiredAction "/Session/Validate"
    if ($results | Where-Object { $_.Status -eq "FAIL" }) {
        Write-Report | Out-Null
        throw "Falha na preparação da sessão do simulador. Consulte o relatório."
    }

    $getPages = @(
        "/Auth/Status",
        "/Users", "/Users/Details/1", "/Users/Create", "/Users/Edit/1", "/Users/Delete/1",
        "/Groups", "/Groups/Details/1", "/Groups/Create", "/Groups/Edit/1", "/Groups/Delete/1",
        "/Cards", "/Cards/Details/1", "/Cards/Create", "/Cards/Edit/1", "/Cards/Delete/1",
        "/BiometricTemplates", "/BiometricTemplates/Details/1", "/BiometricTemplates/Create", "/BiometricTemplates/Edit/1", "/BiometricTemplates/Delete/1",
        "/QRCodes", "/QRCodes/Details/1", "/QRCodes/Create", "/QRCodes/Edit/1", "/QRCodes/Delete/1",
        "/Devices", "/Devices/Details/1", "/Devices/Create", "/Devices/Edit/1", "/Devices/Delete/1",
        "/AccessRules", "/AccessRules/Details/1", "/AccessRules/Create", "/AccessRules/Edit/1", "/AccessRules/Delete/1",
        "/AccessLogs", "/AccessLogs/Details/1",
        "/ChangeLogs", "/ChangeLogs/Details/1",
        "/Catra", "/Catra/Details/1", "/Catra/Delete/1",
        "/Config", "/Config/Details/1", "/Config/Create", "/Config/Edit/1", "/Config/Delete/1", "/Config/Diagnostics", "/Config/Official",
        "/Hardware/Status", "/Hardware/Gpio", "/Hardware/DoorState", "/Hardware/RelayAction", "/Hardware/ValidateBiometry",
        "/System/Info", "/System/HashPassword", "/System/LoginCredentials", "/System/Network", "/System/Vpn",
        "/Media", "/Media/Details/1", "/Media/Upload", "/Media/Delete/1", "/Media/AdMode",
        "/Logo", "/Logo/Details/1", "/Logo/Upload", "/Logo/Delete/1",
        "/AdvancedOfficial", "/AdvancedOfficial/ExportObjects", "/AdvancedOfficial/NetworkInterlock", "/AdvancedOfficial/CameraCapture", "/AdvancedOfficial/FacialEnroll", "/AdvancedOfficial/RemoteLedControl",
        "/DocumentedFeatures",
        "/OfficialObjects",
        "/ProductSpecific",
        "/RemoteActions", "/RemoteActions/Authorization", "/RemoteActions/Enroll", "/RemoteActions/Details?action=open_door",
        "/OfficialEvents",
        "/PushCenter"
    )

    foreach ($page in $getPages) {
        try {
            $response = Invoke-WebRequest -Uri ([Uri]::new([Uri]$AppUrl, $page).AbsoluteUri) -WebSession $webSession -Method Get -UseBasicParsing
            Add-Result "Pages" $page "PASS" "GET $($response.StatusCode)"
        }
        catch {
            Add-Result "Pages" $page "FAIL" $_.Exception.Message
        }
    }

    foreach ($module in @('Users','Groups','Cards','BiometricTemplates','QRCodes','Devices','AccessRules','Config')) {
        Invoke-CrudLifecycle $module
    }
    Invoke-ConfigurationLifecycle
    Submit-FormsFromPage -Path '/Hardware/RelayAction' -Phase 'Forms' -RequiredAction '/Hardware/RelayAction'
    $postPages = @(
        "/Config/Diagnostics",
        "/Hardware/Gpio", "/Hardware/DoorState",
        "/System/HashPassword", "/System/LoginCredentials", "/System/Network", "/System/Vpn",
        "/AdvancedOfficial/ExportObjects", "/AdvancedOfficial/NetworkInterlock", "/AdvancedOfficial/CameraCapture", "/AdvancedOfficial/FacialEnroll", "/AdvancedOfficial/RemoteLedControl",
        "/DocumentedFeatures",
        "/OfficialObjects",
        "/ProductSpecific",
        "/RemoteActions/Authorization", "/RemoteActions/Enroll",
        "/PushCenter", "/OfficialEvents"
    )

    foreach ($page in $postPages) {
        Submit-FormsFromPage -Path $page -Phase "Forms"
    }

    foreach ($upload in @('/System/UploadSslCertificate','/System/UploadVpnFile',
        '/AdvancedOfficial/TestImage','/AdvancedOfficial/SetImageList',
        '/ProductSpecific/UploadSipAudio','/ProductSpecific/UploadAccessAudio')) {
        if (@($results | Where-Object { $_.Phase -eq 'Multipart' -and $_.Target -eq $upload }).Count -ne 1) {
            Add-Result 'Multipart' $upload 'FAIL' 'Formulário obrigatório ausente ou duplicado.'
        }
    }
    Invoke-OfficialCatalog
    Invoke-CorrelatedPush 'completed'
    Invoke-CorrelatedPush 'failed'
    Invoke-CallbackRoutes
    Invoke-EdgeCases
    Invoke-SessionEnd

    $summary = Write-Report
    Write-Host "Smoke concluido. PASS=$($summary.Passed) FAIL=$($summary.Failed) SKIP=$($summary.Skipped)"

    if ($summary.Failed -gt 0) {
        exit 1
    }
}
finally {
    foreach ($process in $processes) {
        if ($null -ne $process -and -not $process.HasExited) {
            Stop-Process -Id $process.Id -Force
            $process.WaitForExit(5000) | Out-Null
        }
    }

    foreach ($databaseArtifact in @($smokeDatabasePath, "$smokeDatabasePath-shm", "$smokeDatabasePath-wal")) {
        for ($attempt = 1; $attempt -le 20 -and (Test-Path -LiteralPath $databaseArtifact); $attempt++) {
            try {
                Remove-Item -LiteralPath $databaseArtifact -Force -ErrorAction Stop
            }
            catch [System.IO.IOException] {
                if ($attempt -eq 20) {
                    Write-Warning "Nao foi possivel remover o banco temporario do smoke: $databaseArtifact"
                    break
                }

                Start-Sleep -Milliseconds 250
            }
        }
    }
}
