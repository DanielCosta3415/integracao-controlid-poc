Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot '../../tools/smoke-session-feedback.ps1')

$valid = '<div class="alert alert-success" role="status">Sess&#xE3;o v&#xE1;lida!</div>'
$expired = '<div class="alert alert-danger" role="status">Sessão inválida ou expirada.</div>'
if (-not (Test-SmokeSessionFeedback $valid)) { throw 'Confirmação legítima rejeitada.' }
foreach ($page in @(
    ''
    '<p>Sessão válida!</p>'
    '<div class="alert alert-danger" role="status">Sessão válida!</div>'
    '<div class="alert alert-success" role="status">Sessão em contexto</div>'
    ([Net.WebUtility]::HtmlEncode($valid))
    ($expired + '<span>Sessão válida!</span>')
    ($valid + $expired)
)) {
    if (Test-SmokeSessionFeedback $page) { throw 'Confirmação indevida de sessão.' }
}
