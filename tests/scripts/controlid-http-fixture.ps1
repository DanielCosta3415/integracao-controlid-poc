$calls = [Collections.Generic.List[string]]::new()

function Invoke-WebRequest {
    param([Uri]$Uri, $Method, $TimeoutSec, $MaximumRedirection, $UseBasicParsing, $Body, $ContentType)

    $calls.Add($Uri.AbsolutePath)
    if ($Uri.Authority -ne '192.0.2.1' -or $Uri.Scheme -ne 'https' -or $Uri.UserInfo -or
        $Uri.Fragment -or $Method -ne 'Post' -or $MaximumRedirection -ne 0) {
        throw "Unexpected request."
    }
    $needsSession = $Uri.AbsolutePath -in @('/session_is_valid.fcgi', '/logout.fcgi')
    $expectedQuery = if ($needsSession) { '?session=synthetic-token' } else { '' }
    if ($Uri.Query -cne $expectedQuery) { throw 'Incorrect session scope.' }
    if ($Uri.AbsolutePath -eq '/login.fcgi') {
        $credentials = [Text.Encoding]::UTF8.GetString($Body) | ConvertFrom-Json
        if ($ContentType -ne 'application/json' -or @($credentials.PSObject.Properties).Count -ne 2 -or
            $credentials.login -cne 'synthetic-user' -or $credentials.password -cne $expectedPassword) {
            throw 'Incorrect login contract.'
        }
    } elseif ($null -ne $Body) { throw 'Unexpected request body.' }
    $json = switch ($Uri.AbsolutePath) {
        '/login.fcgi' { '{"session":"synthetic-token"}' }
        '/session_is_valid.fcgi' { '{"session_is_valid":true}' }
        '/system_information.fcgi' { '{"product_name":"Lab Model","version":"1.23.4"}' }
        '/logout.fcgi' {
            if ($case -eq 'logout') { throw 'synthetic-transport-error' }
            '{}'
        }
        default { throw 'Unexpected endpoint.' }
    }
    $bytes = [Text.Encoding]::UTF8.GetBytes($json)
    return [pscustomobject]@{
        StatusCode = 200
        Headers = @{ 'Content-Type' = 'application/json' }
        RawContentLength = $bytes.Length
        RawContentStream = [IO.MemoryStream]::new($bytes)
    }
}
