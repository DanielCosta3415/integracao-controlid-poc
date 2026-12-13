$ErrorActionPreference = 'Stop'
$previous = $env:POC_BROWSER_COVERAGE
Push-Location (Join-Path $PSScriptRoot '..')
try {
    $env:POC_BROWSER_COVERAGE = Join-Path $PWD ("artifacts/browser-coverage/" + [guid]::NewGuid())
    node tests/browser-coverage/coverage.cjs prepare $env:POC_BROWSER_COVERAGE
    if ($LASTEXITCODE) { throw 'Falha na instrumentação.' }
    dotnet test tests/Integracao.ControlID.PoC.E2E --no-build
    if ($LASTEXITCODE) { throw 'Falha na jornada instrumentada.' }
    node tests/browser-coverage/coverage.cjs report $env:POC_BROWSER_COVERAGE
    if ($LASTEXITCODE) { throw 'Cobertura incompleta ou script sem execução.' }
    Write-Host "$env:POC_BROWSER_COVERAGE/summary.json"
} finally {
    $env:POC_BROWSER_COVERAGE = $previous
    Pop-Location
}
