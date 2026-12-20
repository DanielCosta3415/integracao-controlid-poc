function Test-SmokeSessionFeedback {
    param([string]$Html)

    # A sessão local pode continuar presente após falha de comunicação.
    # Verifique o aviso de Session/Status antes de decodificar o texto.
    $pattern = '<div\s+class="alert alert-(?<tone>[^"]+)"\s+role="status">(?<message>[^<]*)</div>'
    $alerts = [regex]::Matches($Html, $pattern)
    if ($alerts.Count -ne 1 -or $alerts[0].Groups['tone'].Value -cne 'success') {
        return $false
    }
    return [Net.WebUtility]::HtmlDecode($alerts[0].Groups['message'].Value).Trim() -ceq 'Sessão válida!'
}
