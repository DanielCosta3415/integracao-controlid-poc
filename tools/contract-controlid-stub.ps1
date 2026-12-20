<#
.SYNOPSIS
Verifica uma instancia dedicada do simulador Control iD em loopback.
.PARAMETER StrictContract
Exercita o subconjunto estrito de fixtures. Sem a opcao, roda apenas o smoke
permissivo; nenhum dos modos comprova compatibilidade fisica.
#>
[CmdletBinding()]
param(
    [string]$StubUrl = "http://127.0.0.1:6600",
    [string]$ReportPath = ".\artifacts\reports\controlid-stub-contract-latest.md",
    [ValidateRange(1, 300)][int]$TimeoutSec = 20,
    [switch]$StrictContract,
    [ValidateSet("powershell", "pwsh")][string]$ProbeShell = "powershell"
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"
# Negative probes deliberately exit with 1 or 2; each expected code is checked below.
$PSNativeCommandUseErrorActionPreference = $false

$baseUri = [Uri]$StubUrl
if (-not $baseUri.IsAbsoluteUri -or $baseUri.Scheme -ne "http" -or
    $baseUri.Host -notin @("127.0.0.1", "[::1]") -or $baseUri.Port -lt 1 -or
    $baseUri.AbsolutePath -ne "/" -or $baseUri.UserInfo -or $baseUri.Query -or $baseUri.Fragment) {
    throw "Informe uma URL HTTP de origem em loopback literal (127.0.0.1 ou [::1])."
}

Add-Type -AssemblyName System.Net.Http, System.IO.Compression

$root = Split-Path -Parent $PSScriptRoot
$stubDir = Join-Path $PSScriptRoot "ControlIdDeviceStub"
$stubProject = Join-Path $stubDir "ControlIdDeviceStub.csproj"
$stubDll = Join-Path $stubDir "bin\Debug\net10.0\ControlIdDeviceStub.dll"
$reportFullPath = if ([IO.Path]::IsPathRooted($ReportPath)) { $ReportPath } else { Join-Path $root $ReportPath }
$mode = if ($StrictContract) { "strict" } else { "permissive" }
$startedProcess = $null
$handler = [Net.Http.HttpClientHandler]::new()
$handler.UseProxy = $false
$handler.AllowAutoRedirect = $false
$client = [Net.Http.HttpClient]::new($handler)
$client.BaseAddress = $baseUri
$client.Timeout = [TimeSpan]::FromSeconds($TimeoutSec)
$checks = [System.Collections.Generic.List[string]]::new()

function Invoke-Fixture {
    param(
        [string]$Path,
        [string]$Method = "POST",
        [object]$Body,
        [string]$RawBody,
        [int]$Expected = 200,
        [string]$ErrorCode,
        [string]$ContentType = "application/json"
    )

    $request = [Net.Http.HttpRequestMessage]::new([Net.Http.HttpMethod]::new($Method), $Path)
    try {
        if ($PSBoundParameters.ContainsKey("Body")) {
            $RawBody = $Body | ConvertTo-Json -Depth 10 -Compress
        }
        if ($PSBoundParameters.ContainsKey("Body") -or $PSBoundParameters.ContainsKey("RawBody")) {
            $request.Content = [Net.Http.StringContent]::new($RawBody, [Text.Encoding]::UTF8, $ContentType)
        }
        $response = $client.SendAsync($request).GetAwaiter().GetResult()
        try {
            if ([int]$response.StatusCode -ne $Expected) {
                throw "$Method $($Path.Split('?')[0]): HTTP $([int]$response.StatusCode), esperado $Expected."
            }
            if ($Expected -eq 405 -and $response.Content.Headers.Allow -notcontains "POST") {
                throw "$Method $($Path.Split('?')[0]): resposta 405 sem Allow: POST."
            }
            if ($response.Content.Headers.ContentType.MediaType -eq "application/zip") {
                return ,$response.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult()
            }
            $json = $response.Content.ReadAsStringAsync().GetAwaiter().GetResult() | ConvertFrom-Json
            if ($ErrorCode -and $json.code -ne $ErrorCode) {
                throw "$Method $($Path.Split('?')[0]): codigo inesperado; esperado '$ErrorCode'."
            }
            return $json
        }
        finally {
            $response.Dispose()
        }
    }
    finally {
        $request.Dispose()
    }
}

function Test-ResetDuringWrite {
    Invoke-Fixture "/__stub/reset" -Body @{} | Out-Null
    # Hold the last byte until Kestrel has dispatched the request and the reset has finished.
    $body = '{"object":"users","values":[{"name":"fixture-before-reset"}]}'
    $header = "POST /create_objects.fcgi HTTP/1.0`r`nHost: $($baseUri.Authority)`r`nContent-Type: application/json`r`nContent-Length: $($body.Length)`r`nConnection: close`r`n`r`n"
    $address = [Net.IPAddress]::Parse($baseUri.DnsSafeHost)
    $socket = [Net.Sockets.TcpClient]::new($address.AddressFamily)
    try {
        $socket.ReceiveTimeout = $socket.SendTimeout = 10000
        $socket.Connect($address, $baseUri.Port)
        $stream = $socket.GetStream()
        $bytes = [Text.Encoding]::ASCII.GetBytes($header + $body)
        $stream.Write($bytes, 0, $bytes.Length - 1)
        $timer = [Diagnostics.Stopwatch]::StartNew()
        do {
            $before = Invoke-Fixture "/__stub/status" -Method GET
            if ($before.arrivals -eq 1) { break }
            if ($timer.Elapsed.TotalSeconds -ge 5) { throw "Pending write was not dispatched." }
            Start-Sleep -Milliseconds 25
        } while ($true)
        if ($before.requests.'/create_objects.fcgi'.count -ne 0) { throw "Write finished before the last byte." }
        Invoke-Fixture "/__stub/reset" -Body @{ profile = "legacy"; datasetSize = 100 } | Out-Null
        $stream.WriteByte($bytes[-1])
        $reader = [IO.StreamReader]::new($stream)
        try {
            $parts = $reader.ReadToEnd() -split "`r`n`r`n", 2
            if ($parts[0] -notmatch '^HTTP/1\.[01] 200 ' -or (($parts[1] | ConvertFrom-Json).ids -join ",") -ne "2") {
                throw "Late write did not complete on the original dataset."
            }
        }
        finally { $reader.Dispose() }
    }
    finally { $socket.Dispose() }

    $after = Invoke-Fixture "/__stub/status" -Method GET
    if ($after.arrivals -ne 0 -or @($after.requests.PSObject.Properties).Count -ne 0) {
        throw "Late write changed the new counters."
    }
    $users = (Invoke-Fixture "/load_objects.fcgi" -Body @{ object = "users"; fields = @("id") }).users
    if (($users.id -join ",") -ne (1..100 -join ",")) { throw "Late write changed the new dataset." }
    $checks.Add("Reset durante gravacao HTTP: dados e contadores do novo dispositivo isolados.")
}

Push-Location $root
try {
    dotnet build $stubProject --no-restore -c Debug -v:minimal
    if ($LASTEXITCODE -ne 0) { throw "Falha ao compilar o simulador." }

    $start = [Diagnostics.ProcessStartInfo]::new()
    $start.FileName = (Get-Command dotnet).Source
    $start.Arguments = "`"$stubDll`""
    $start.WorkingDirectory = $stubDir
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.WindowStyle = [Diagnostics.ProcessWindowStyle]::Hidden
    $start.EnvironmentVariables["CONTROLID_STUB_URL"] = $baseUri.GetLeftPart([UriPartial]::Authority)
    $start.EnvironmentVariables["Stub__StrictContract"] = [string][bool]$StrictContract
    $start.EnvironmentVariables["Stub__SessionLifetimeSeconds"] = "0"
    $startedProcess = [Diagnostics.Process]::Start($start)

    $deadline = [DateTime]::UtcNow.AddSeconds($TimeoutSec)
    $status = $null
    $readinessError = "resposta sem o PID esperado"
    do {
        if ($startedProcess.HasExited) { throw "O simulador encerrou antes de ficar pronto." }
        try { $status = Invoke-Fixture "/__stub/status" -Method GET } catch { $readinessError = $_.Exception.Message }
        if ($null -ne $status -and $status.process_id -eq $startedProcess.Id) { break }
        $status = $null
        Start-Sleep -Milliseconds 200
    } while ([DateTime]::UtcNow -lt $deadline)
    if ($null -eq $status -or $status.contract_mode -ne $mode -or $status.evidence -ne "synthetic") {
        throw "Nao foi possivel identificar a instancia sintetica em modo ${mode}: $readinessError."
    }

    $session = (Invoke-Fixture "/login.fcgi" -Body @{ login = "stub-admin"; password = [Guid]::NewGuid().ToString("N") }).session
    if (-not $session) { throw "Login sem sessao sintetica." }
    $sessionQuery = "?session=$([Uri]::EscapeDataString($session))"
    if (-not (Invoke-Fixture "/session_is_valid.fcgi$sessionQuery").session_is_valid) { throw "Sessao sintetica rejeitada." }
    if (-not (Invoke-Fixture "/system_information.fcgi").product_name) { throw "Identidade sintetica ausente." }
    Invoke-Fixture "/logout.fcgi$sessionQuery" | Out-Null
    $checks.Add("Sessao e informacoes do sistema: POST, respostas sinteticas verificadas.")

    if ($StrictContract) {
        $initial = Invoke-Fixture "/__stub/status" -Method GET
        if ($initial.probe_query_mismatches -ne 0) { throw "Unexpected session query in initial sequence." }
        function Assert-SessionValidity([string]$Query, [bool]$Expected) {
            $valid = (Invoke-Fixture "/session_is_valid.fcgi$Query").session_is_valid
            if ($valid -isnot [bool] -or $valid -ne $Expected) { throw "Unexpected synthetic session validity." }
        }
        Assert-SessionValidity $sessionQuery $false
        $next = (Invoke-Fixture "/login.fcgi" -Body @{ login = "stub-admin"; password = [Guid]::NewGuid().ToString("N") }).session
        if (!$next -or $next -ceq $session) { throw "Missing session rotation after logout." }
        $nextQuery = "?session=$([Uri]::EscapeDataString($next))"
        Assert-SessionValidity $nextQuery $true
        Invoke-Fixture "/logout.fcgi$sessionQuery" | Out-Null
        Assert-SessionValidity $sessionQuery $false
        Assert-SessionValidity $nextQuery $true
        $checks.Add("Sessao estrita: logout invalida a sessao e um logout antigo nao encerra a nova.")
        Invoke-Fixture "/__stub/reset" -Body @{} | Out-Null
        Invoke-Fixture "/logout.fcgi$nextQuery" | Out-Null
        Assert-SessionValidity "" $false
        $negative = Invoke-Fixture "/__stub/status" -Method GET
        if ($negative.probe_query_mismatches -ne 2) { throw "Missing or stale session was not detected." }
        Assert-SessionValidity $nextQuery $false
        $checks.Add("Consultas da sonda: sessao ausente e sessao anterior ao reset detectadas.")
        $probe = Join-Path $PSScriptRoot "contract-controlid-device.ps1"
        $syntheticPassword = [Guid]::NewGuid().ToString("N")
        foreach ($invalidDeadline in @(0, -1)) {
            try {
                & $probe -DeviceUrl $StubUrl -Username "fixture" -Password $syntheticPassword -TimeoutSec $invalidDeadline
                throw "Expected a parameter binding error for TimeoutSec."
            }
            catch [System.Management.Automation.ParameterBindingException] {
                if ($_.Exception.ParameterName -ne "TimeoutSec") { throw }
            }
        }
        $checks.Add("TimeoutSec zero e negativo recusados antes da execucao.")
        $probeRun = [Guid]::NewGuid().ToString("N")
        & (Join-Path $root "tests/scripts/controlid-hardware-policy.ps1")
        & (Join-Path $root "tests/scripts/controlid-hardware-report.ps1")
        & (Join-Path $root "tests/scripts/observability-report.ps1")
        Invoke-Fixture "/__stub/reset" -Body @{} | Out-Null
        $rejectedReport = "artifacts/reports/$probeRun/rejected-loopback.md"
        $previousProduct = $env:CONTROLID_EXPECTED_PRODUCT
        $previousVersion = $env:CONTROLID_EXPECTED_VERSION
        $previousSerial = $env:CONTROLID_EXPECTED_SERIAL
        try {
            $env:CONTROLID_EXPECTED_PRODUCT = "Model A"
            $env:CONTROLID_EXPECTED_VERSION = "1.0"
            $env:CONTROLID_EXPECTED_SERIAL = "Unit-007"
            $rejection = & $ProbeShell -NoProfile -ExecutionPolicy Bypass -File $probe -DeviceUrl $StubUrl -Username "fixture" -Password $syntheticPassword -ReportPath $rejectedReport -RequireHardwareContract
        } finally {
            $env:CONTROLID_EXPECTED_PRODUCT = $previousProduct
            $env:CONTROLID_EXPECTED_VERSION = $previousVersion
            $env:CONTROLID_EXPECTED_SERIAL = $previousSerial
        }
        if ($LASTEXITCODE -ne 2 -or ($rejection -join " ") -notmatch "non-loopback" -or
            (Test-Path -LiteralPath (Join-Path $root $rejectedReport)) -or
            (Invoke-Fixture "/__stub/status" -Method GET).arrivals -ne 0) {
            throw "Hardware mode must reject loopback before login or report creation."
        }
        $checks.Add("Modo de bancada: loopback recusado antes do login; politica de inventario verificada.")
        $probeCases = [ordered]@{
            "normal" = ""
            "session-response-drop@login.fcgi" = "login.fcgi"
            "session-response-drop@logout.fcgi" = "logout.fcgi"
            "duplicate-validity" = "session_is_valid.fcgi"
            "duplicate-session" = "login.fcgi"
            "validity-error" = "session_is_valid.fcgi"
            "array-login" = "login.fcgi"
            "array-validity" = "session_is_valid.fcgi"
            "scalar-validity" = "session_is_valid.fcgi"
            "error-envelope" = "logout.fcgi"
            "wrong-content-type" = "logout.fcgi"
            "binary-empty-object" = "logout.fcgi"
            "binary-login" = "login.fcgi"
            "binary-validity" = "session_is_valid.fcgi"
            "binary-information" = "system_information.fcgi"
            "duplicate-serial" = "system_information.fcgi"
            "information-error" = "system_information.fcgi"
            "nested-information" = ""
            "unauthorized" = "login.fcgi"
            "rate-limited" = "login.fcgi"
            "forbidden" = "session_is_valid.fcgi"
            "session-expired" = "session_is_valid.fcgi"
            "unexpected-json" = "session_is_valid.fcgi"
            "invalid-json" = "system_information.fcgi"
            "slow" = "system_information.fcgi"
        }
        # The same fault requires different cleanup depending on when a session became available.
        $steps = @("login.fcgi", "session_is_valid.fcgi", "system_information.fcgi", "logout.fcgi")
        foreach ($fault in @("network-drop", "timeout", "server-error", "truncated-json", "accepted-pending", "empty-success")) {
            foreach ($step in $steps) {
                $probeCases["$fault@$step"] = $step
            }
        }
        foreach ($probeCase in $probeCases.Keys) {
            $scenario = $probeCase.Split('@')[0]
            $targetStep = $probeCases[$probeCase]
            $failedStep = $targetStep
            if ($scenario -eq "empty-success" -and $targetStep -eq "logout.fcgi") { $failedStep = "" }
            if ($scenario -eq "nested-information") { $targetStep = "system_information.fcgi" }
            Invoke-Fixture "/__stub/reset" -Body @{} | Out-Null
            if ($targetStep) {
                $delay = if ($probeCase -eq "slow") { 5000 } else { 10 }
                Invoke-Fixture "/__stub/scenario" -Body @{ name = $scenario; endpoint = "/$targetStep"; delayMs = $delay } | Out-Null
            }
            $probeReport = "artifacts/reports/$probeRun/synthetic-device-$probeCase.md"
            $deadline = if ($probeCase -eq "slow") { 2 } else { 10 }
            & $ProbeShell -NoProfile -ExecutionPolicy Bypass -File $probe -DeviceUrl $StubUrl -Username "fixture" -Password $syntheticPassword -ReportPath $probeReport -TimeoutSec $deadline
            $expectedExit = if ($failedStep) { 1 } else { 0 }
            if ($LASTEXITCODE -ne $expectedExit) { throw "Unexpected probe status: $probeCase" }
            if (-not (Select-String -LiteralPath $probeReport -SimpleMatch "Origem: loopback. Nao comprova homologacao fisica." -Quiet)) {
                throw "Missing loopback evidence label: $probeCase"
            }
            $expected = foreach ($step in $steps) {
                if ($step -eq $failedStep) {
                    "[FAIL] $step"
                    if ($step -eq "login.fcgi") { break }
                    if ($step -eq "session_is_valid.fcgi") { "[PASS] logout.fcgi"; break }
                } else {
                    "[PASS] $step"
                }
            }
            $actual = Get-Content -LiteralPath $probeReport | Where-Object { $_ -like '- *' } |
                ForEach-Object { $_.Substring(2).Split(':')[0] }
            if (($actual -join '|') -cne ($expected -join '|')) { throw "Unexpected probe steps: $probeCase" }
            # The stub records a cancelled request in finally, potentially after the probe exits.
            $routes = @($expected | ForEach-Object { "/" + $_.Split(' ')[1] })
            $timer = [Diagnostics.Stopwatch]::StartNew()
            do {
                $sample = Invoke-Fixture "/__stub/status" -Method GET
                $received = @($sample.requests.PSObject.Properties)
                $pending = @($received | Where-Object { $_.Value.count -eq 0 })
                if (($received.Count -ge $routes.Count -and !$pending.Count) -or $timer.Elapsed.TotalSeconds -ge 5) { break }
                Start-Sleep -Milliseconds 50
            } while ($true)
            if ($received.Count -ne $routes.Count) { throw "Unexpected probe route count: $probeCase" }
            if ($sample.arrivals -ne $routes.Count) {
                throw "Unexpected probe arrival count: $probeCase (expected $($routes.Count), received $($sample.arrivals))"
            }
            if ($sample.probe_query_mismatches -ne 0) { throw "Unexpected probe session query: $probeCase" }
            if ($scenario -in @("normal", "network-drop", "session-response-drop")) {
                $active = $probeCase -in @("session-response-drop@login.fcgi", "network-drop@logout.fcgi")
                if ($sample.probe_session_active -isnot [bool] -or $sample.probe_session_active -ne $active) {
                    throw "Unexpected synthetic session state: $probeCase"
                }
            }
            if (($sample.first_routes -join '|') -cne ($routes -join '|')) { throw "Unexpected probe order: $probeCase" }
            foreach ($route in $received) {
                if ($route.Name -cnotin $routes -or $route.Value.count -ne 1) {
                    throw "Unexpected or repeated probe request: $probeCase"
                }
            }
            $checks.Add("Sonda sintetica $probeCase - $($actual -join ', ')")
        }
        Invoke-Fixture "/__stub/reset" -Body @{} | Out-Null
        $checks.Add("Consumidor de bancada: sequencia e encerramento verificados em loopback.")
        Invoke-Fixture "/not-in-fixture.fcgi" -Method PUT -Expected 404 -ErrorCode "unknown_route" | Out-Null
        Invoke-Fixture "/system_information.fcgi" -Method GET -Expected 405 -ErrorCode "invalid_method" | Out-Null
        Invoke-Fixture "/system_information.fcgi" -Body @{} -Expected 400 -ErrorCode "unexpected_body" | Out-Null
        Invoke-Fixture "/load_objects.fcgi" -Expected 400 -ErrorCode "missing_body" | Out-Null
        Invoke-Fixture "/load_objects.fcgi" -RawBody "{" -Expected 400 -ErrorCode "invalid_body" | Out-Null
        Invoke-Fixture "/load_objects.fcgi" -Body @{ object = 1 } -Expected 400 -ErrorCode "invalid_body" | Out-Null
        Invoke-Fixture "/load_objects.fcgi" -Body @{ object = "users" } -ContentType "text/plain" -Expected 415 -ErrorCode "invalid_media_type" | Out-Null
        $checks.Add("I02: 404 para rota desconhecida, 405 com Allow, 400 para corpo ausente/invalido/inesperado e 415 para tipo incorreto.")

        foreach ($profile in @("idbox", "idblock-next", "iduhf", "idface-max")) {
            $reset = Invoke-Fixture "/__stub/reset" -Body @{ profile = $profile }
            if ($reset.profile.name -ne $profile -or $reset.profile.evidence -ne "synthetic") { throw "Perfil incorreto." }
            if ($profile -eq "idblock-next") {
                Invoke-Fixture "/door_state.fcgi" -Body @{} -Expected 501 -ErrorCode "fixture_not_supported" | Out-Null
                if ((Invoke-Fixture "/get_catra_info.fcgi" -Method GET).entry -ne 6) { throw "Fixture de giro incorreta." }
            }
            else {
                $doors = (Invoke-Fixture "/door_state.fcgi" -Body @{}).doors
                $expectedDoors = if ($profile -eq "idbox") { "1,2,3,4" } else { "1" }
                if (($doors.door -join ",") -ne $expectedDoors) { throw "Portais incorretos para $profile." }
                if ($profile -eq "idface-max") {
                    if ((Invoke-Fixture "/gpio_state.fcgi" -Body @{ gpio = 2 }).gpio -ne 2) { throw "Fixture GPIO incorreta." }
                }
                else {
                    Invoke-Fixture "/gpio_state.fcgi" -Body @{ gpio = 2 } -Expected 501 -ErrorCode "fixture_not_supported" | Out-Null
                }
            }
        }
        $checks.Add("I03: quatro portais iDBox, giro iDBlock Next, rele interno iDUHF e leitura GPIO iDFace Max; rejeicoes em perfis sem fixture.")

        Invoke-Fixture "/create_objects.fcgi" -Body @{ object = "access_logs"; values = @(
            @{ id = 12; time = 1713000001; event = 7 },
            @{ id = 40; time = 1713000002; event = 7 },
            @{ id = 3;  time = 1713000001; event = 7 },
            @{ id = 99; time = 1713000003; event = 7 },
            @{ id = 98; time = 1712999999; event = 7 }
        ) } | Out-Null
        $query = @{
            object = "access_logs"; fields = @("id", "event")
            where = @{ access_logs = @{ time = @{ ">=" = 1713000000; "<" = 1713000003 } } }
            order = @("time", "descending", "id"); limit = 3; offset = 0
        }
        $page = (Invoke-Fixture "/load_objects.fcgi" -Body $query).access_logs
        $query.offset = 2
        $next = (Invoke-Fixture "/load_objects.fcgi" -Body $query).access_logs
        if (($page.id -join ",") -ne "1,12,3" -or ($next.id -join ",") -ne "3,40") {
            throw "Ordenacao global, lookahead ou segunda pagina incorretos."
        }
        foreach ($row in @($page) + @($next)) {
            if (($row.PSObject.Properties.Name -join ",") -ne "id,event") { throw "Projecao incorreta." }
        }
        $checks.Add("I05: ordem global com empate, intervalo de datas semiaberto, projecao, lookahead e segunda pagina.")

        $bytes = Invoke-Fixture "/export_objects.fcgi" -Body @{ object = "users" }
        $stream = [IO.MemoryStream]::new([byte[]]$bytes)
        try {
            $zip = [IO.Compression.ZipArchive]::new($stream, [IO.Compression.ZipArchiveMode]::Read)
            try {
                if (($zip.Entries.FullName -join ",") -ne "users.csv,cards.csv") { throw "Entradas ZIP incorretas." }
                foreach ($entry in $zip.Entries) {
                    $reader = [IO.StreamReader]::new($entry.Open())
                    try {
                        $expectedCsv = if ($entry.FullName -eq "users.csv") { "id`n1`n" } else { "id,user_id`n1,1`n" }
                        if ($reader.ReadToEnd() -cne $expectedCsv) { throw "CSV sintetico incorreto: $($entry.FullName)." }
                    }
                    finally { $reader.Dispose() }
                }
            }
            finally { $zip.Dispose() }
        }
        finally { $stream.Dispose() }
        $checks.Add("I06: application/zip aberto e entradas users.csv/cards.csv conferidas.")
    }
    else {
        Invoke-Fixture "/not-in-fixture.fcgi" -Method GET | Out-Null
        Invoke-Fixture "/system_information.fcgi" -Method GET | Out-Null
        $checks.Add("Smoke permissivo: aceita metodo alternativo e fallback; nao comprova conformidade.")
    }

    Invoke-Fixture "/__stub/reset" -Body @{} | Out-Null
    $ambiguous = '{"object":"users","values":[{"id":2},{"id":3,"\u0069d":4}]}'
    Invoke-Fixture "/create_objects.fcgi" -RawBody $ambiguous -Expected 400 -ErrorCode "invalid_body" | Out-Null
    $remaining = (Invoke-Fixture "/load_objects.fcgi" -Body @{ object = "users"; fields = @("id") }).users
    if (($remaining.id -join ",") -ne "1") { throw "Ambiguous batch changed the dataset." }
    $checks.Add("Lote com propriedade duplicada recusado sem gravacao parcial de usuarios.")
    $batchRoutes = @("/create_objects.fcgi")
    if (-not $StrictContract) { $batchRoutes += "/create_or_modify_objects.fcgi" }
    foreach ($batchRoute in $batchRoutes) {
        Invoke-Fixture "/__stub/reset" -Body @{} | Out-Null
        $readGroups = @{ object = "groups"; fields = @("id", "name") }
        $initialGroups = (Invoke-Fixture "/load_objects.fcgi" -Body $readGroups).groups
        foreach ($batch in @(
            '{"object":"groups","values":[{"id":1,"name":"changed"},null]}',
            '{"object":"groups","values":[{"name":"partial"},42]}'
        )) {
            Invoke-Fixture $batchRoute -RawBody $batch -Expected 400 -ErrorCode "invalid_body" | Out-Null
            $current = (Invoke-Fixture "/load_objects.fcgi" -Body $readGroups).groups
            if ($current.Count -ne 1 -or $current[0].id -ne 1 -or $current[0].name -cne $initialGroups[0].name) {
                throw "Partial batch write on $batchRoute."
            }
        }
        Invoke-Fixture $batchRoute -RawBody '{"object":"groups","values":[{"name":"valid"}]}' | Out-Null
        $current = (Invoke-Fixture "/load_objects.fcgi" -Body $readGroups).groups
        if ($current.Count -ne 2 -or $current[1].id -ne 2 -or $current[1].name -cne "valid") {
            throw "Unexpected batch recovery on $batchRoute."
        }
        $checks.Add("Lotes em ${batchRoute}: rejeicao sem efeitos e proximo ID preservado.")
    }
    Invoke-Fixture "/__stub/reset" -Body @{} | Out-Null
    if (-not $StrictContract) {
        foreach ($invalid in @('{"target":"101","target":"102"}', '{"target":', '{}', '{"target":42}')) {
            Invoke-Fixture "/make_sip_call.fcgi" -RawBody $invalid -Expected 400 -ErrorCode "invalid_body" | Out-Null
            if ((Invoke-Fixture "/get_sip_status.fcgi").in_call -ne $false) { throw "Invalid request activated SIP." }
        }
        $checks.Add("SIP: corpo invalido ou ambiguo recusado sem iniciar chamada.")

        $groupQuery = @{ object = "groups"; fields = @("id", "name") }
        $before = (Invoke-Fixture "/load_objects.fcgi" -Body $groupQuery).groups
        foreach ($predicate in @(@{}, @{ id = @{} }, @{ missing = $null })) {
            $mutation = @{ object = "groups"; where = @{ groups = $predicate }; values = @{ name = "unexpected" } }
            Invoke-Fixture "/modify_objects.fcgi" -Body $mutation -Expected 400 -ErrorCode "invalid_body" | Out-Null
            $mutation.Remove("values")
            Invoke-Fixture "/destroy_objects.fcgi" -Body $mutation -Expected 400 -ErrorCode "invalid_body" | Out-Null
        }
        $after = (Invoke-Fixture "/load_objects.fcgi" -Body $groupQuery).groups
        if ($before.Count -ne 1 -or $after.Count -ne 1 -or $after[0].id -ne $before[0].id -or $after[0].name -cne $before[0].name) {
            throw "Rejected filters changed the group fixture."
        }
        Invoke-Fixture "/create_objects.fcgi" -Body @{ object = "groups"; values = @(@{ id = 2; name = "new" }) } | Out-Null
        $target = @{ object = "groups"; where = @{ groups = @{ id = @{ ">" = 1 } } }; values = @{ name = "updated" } }
        Invoke-Fixture "/modify_objects.fcgi" -Body $target | Out-Null
        $updated = (Invoke-Fixture "/load_objects.fcgi" -Body $groupQuery).groups
        if ($updated.Count -ne 2 -or $updated[0].name -cne $before[0].name -or $updated[1].name -cne "updated") {
            throw "Group update escaped its filter."
        }
        $target.Remove("values")
        Invoke-Fixture "/destroy_objects.fcgi" -Body $target | Out-Null
        $remainingGroups = (Invoke-Fixture "/load_objects.fcgi" -Body $groupQuery).groups
        if ($remainingGroups.Count -ne 1 -or $remainingGroups[0].id -ne $before[0].id) { throw "Wrong group removed." }
        $checks.Add("Filtros de escrita: rejeicao sem efeitos e preservacao dos grupos fora do filtro.")
    }
    Test-ResetDuringWrite
    $catalog = Invoke-Fixture "/__stub/catalog" -Method GET
    foreach ($scenario in @("normal", "slow", "bad-request", "unauthorized", "rate-limited", "invalid-json", "oversized-response", "session-expired", "network-drop")) {
        if ($catalog.scenarios -notcontains $scenario) { throw "Cenario ausente: $scenario." }
    }
    $reset = Invoke-Fixture "/__stub/reset" -Body @{ profile = "idface"; datasetSize = 1000 }
    if ($reset.dataset_size -ne 1000 -or $reset.profile.name -ne "idface") { throw "Perfil ou massa incorreta." }
    Invoke-Fixture "/__stub/scenario" -Body @{ name = "bad-request"; endpoint = "/system_information.fcgi" } | Out-Null
    Invoke-Fixture "/system_information.fcgi" -Expected 400 | Out-Null
    Invoke-Fixture "/__stub/scenario" -Body @{ name = "slow"; endpoint = "/system_information.fcgi"; delayMs = 100 } | Out-Null
    $elapsed = Measure-Command { Invoke-Fixture "/system_information.fcgi" | Out-Null }
    if ($elapsed.TotalMilliseconds -lt 75) { throw "Latencia sintetica nao observada." }
    Invoke-Fixture "/__stub/reset" -Body @{ profile = "legacy"; datasetSize = 1 } | Out-Null
    if ((Invoke-Fixture "/system_information.fcgi").product_name -notmatch "Legacy") { throw "Identidade legacy ausente." }
    $status = Invoke-Fixture "/__stub/reset" -Body @{}
    if ($status.scenario.name -ne "normal" -or $status.contract_mode -ne $mode) { throw "Reset inconsistente." }
    $checks.Add("Cenarios, massa de 1.000 usuarios, perfil legacy, falha 400, latencia e reset verificados.")

    [void][IO.Directory]::CreateDirectory((Split-Path -Parent $reportFullPath))
    $lines = @(
        "# Control iD stub contract check"
        ""
        "Data: $(Get-Date -Format 'yyyy-MM-dd HH:mm:ss zzz')"
        "Modo: $mode. Evidencia: exclusivamente sintetica (loopback)."
        "SHA-256 do binario: $((Get-FileHash -LiteralPath $stubDll -Algorithm SHA256).Hash)"
        "SHA-256 do consumidor PowerShell: $((Get-FileHash -LiteralPath $PSCommandPath -Algorithm SHA256).Hash)"
        if ($StrictContract) {
            "SHA-256 da sonda de bancada ($ProbeShell): $((Get-FileHash -LiteralPath $probe -Algorithm SHA256).Hash)"
        }
        "Nao verifica hardware, firmware, licencas reais ou autenticacao de producao."
        ""
    )
    $lines += $checks | ForEach-Object { "- [PASS] $_" }
    [IO.File]::WriteAllLines($reportFullPath, [string[]]$lines, [Text.UTF8Encoding]::new($true))
    Write-Host "Relatorio sintetico ($mode): $reportFullPath"
}
finally {
    if ($null -ne $startedProcess) {
        if (-not $startedProcess.HasExited) {
            $startedProcess.Kill()
            $startedProcess.WaitForExit()
        }
        $startedProcess.Dispose()
    }
    $client.Dispose()
    Pop-Location
}

# Os cenarios negativos retornam 1 por contrato. A CI le LASTEXITCODE;
# sinalize sucesso apenas depois de todas as assercoes e da limpeza.
exit 0
