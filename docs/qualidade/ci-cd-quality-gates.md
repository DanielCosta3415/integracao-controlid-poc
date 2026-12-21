# CI/CD e critérios de qualidade

> **Referência** · Público: desenvolvimento, plataforma e release · Responsável: QA · Última validação: 2026-08-13.

Este documento descreve a automação versionada para impedir regressão antes de
merge ou publicação. Ele complementa [AGENTS.md](../../AGENTS.md), [docs/qualidade/testing-strategy.md](testing-strategy.md),
[docs/operacao/deployment-runbook.md](../operacao/deployment-runbook.md) e [docs/operacao/residual-risk-closure.md](../operacao/residual-risk-closure.md).

## Provedor detectado

| Item | Estado |
| --- | --- |
| Provedor de repositório | GitHub (`origin` aponta para GitHub). |
| CI | GitHub Actions em `.github/workflows/ci.yml`. |
| SAST gerenciado | CodeQL Default Setup, configurado no GitHub com conjunto estendido. |
| CD/implantação automática | Não existe e não deve ser criado sem autorização humana. |
| Container | `Dockerfile` e `docker-compose.yml`, validados pela CI. |
| Scripts internos | `tools/*.ps1`, especialmente `test-readiness-gates.ps1`. |
| Makefile/Jenkins/GitLab/Azure/Bitbucket | Não detectados. |

## Fluxos de trabalho

### `CI`

Arquivo: `.github/workflows/ci.yml`

Disparos:

- `push` em `main`;
- `pull_request`;
- agenda semanal, segunda-feira;
- disparo manual por `workflow_dispatch`.

O Dependabot em `.github/dependabot.yml` abre no máximo dois PRs semanais por
ecossistema para NuGet e GitHub Actions. Atualizações patch/minor compatíveis são
agrupadas; atualizações major são ignoradas pela automação e exigem uma tarefa de
migração coordenada, com análise de contratos e regressão completa.

Permissões:

- `contents: read` apenas.

Jobs:

| Job | Runner | Objetivo |
| --- | --- | --- |
| `build-test-audit` | `windows-latest` | Restauração bloqueada, compilação, testes, verificação integrada, formatação, documentação, espaços em branco, segredos, prontidão, auditorias e artefatos. |
| `container-build` | `ubuntu-latest` | Validar `docker compose config` com valores de exemplo seguros e compilar o Dockerfile. |

Não há tarefa de implantação, liberação, publicação, marcação ou envio de imagem.

### CodeQL gerenciado

O Default Setup do GitHub analisa C#, JavaScript/TypeScript e workflows em push
para a ramificação padrão, pull request e agenda gerenciada. A configuração usa
o conjunto `extended`, fontes remotas e locais e runner padrão. Como esse estado
vive no provedor, valide-o com:

```powershell
powershell -ExecutionPolicy Bypass -File .\tools\audit-github-security.ps1
```

Não mantenha simultaneamente um workflow CodeQL avançado: o Default Setup
bloqueia uploads da configuração avançada e pode desabilitar o workflow.

## Critérios de qualidade obrigatórios em PR e `main`

| Gate | Comando/step | Falha quando |
| --- | --- | --- |
| Checkout reprodutível | `actions/checkout` fixado por SHA revisado, com `fetch-depth: 0` | Repositório ou histórico necessário ao diff não pode ser lido. |
| SDK pinado | `actions/setup-dotnet` fixado por SHA e `global.json` | SDK .NET correto não resolve. |
| SAST gerenciado | CodeQL gerenciado com conjunto `extended` | A análise falha, fica desativada ou não publica resultado. |
| Cache seguro | `cache: true` usando `packages.lock.json` | Lockfiles mudam sem restore consistente. |
| Restauração bloqueada | `dotnet restore ... --locked-mode` | O arquivo de bloqueio está ausente ou desatualizado. |
| Ferramentas locais | `dotnet tool restore` | O `dotnet-ef` pinado não pode ser restaurado. |
| Compilação/verificação de tipos | `dotnet build ... --no-restore` | Erro de compilação ou aviso tratado como erro. |
| Testes | `dotnet test ... --no-build` | Qualquer teste xUnit falha. |
| Chromium/Playwright | instalação pinada pelo projeto E2E | Navegador não instala ou jornada autenticada falha. |
| Cobertura | Coverlet + `tools/validate-coverage.ps1` | Global abaixo de 28% de linhas ou 16% de ramificações, ou falha em qualquer domínio crítico. |
| Manutenibilidade | `tools/maintainability-check.ps1` | Arquivo ultrapassa o orçamento versionado. |
| Desempenho | `tools/performance-baseline.ps1 -FailOnBudget` | p95 local supera 1 s ou o stub supera 768 MiB. |
| SQLite após a compilação | `python tests/scripts/test_sqlite_backup.py` | No Windows, verifica uma transação WAL pendente e a seleção de gerações para retenção. Não exige EFS no executor da CI. |
| Verificação integrada local | `tools/smoke-localhost.ps1` | No Windows, exige `Get-NetTCPConnection` para conferir os processos que escutam nas portas. Falha se a identidade divergir ou se um fluxo produzir resultado incorreto. O endereço `localhost` da aplicação é fixado em IPv4 durante o teste Push. |
| Contrato simulado Control iD | `tools/contract-controlid-stub.ps1 -StrictContract` | Falha se o simulador divergir das respostas, dos perfis, da paginação ou da exportação esperados. A sonda deve aceitar a sessão válida e rejeitar a expirada. O script retorna zero somente após validar ambos os resultados e concluir as demais verificações. |
| Formatação/análise estática | `dotnet format --verify-no-changes` | Código fora do padrão. |
| Espaços em branco | `git diff --check $base HEAD` | Espaço em branco inválido ou marcador de conflito nas alterações versionadas. |
| Documentação | `tools/validate-documentation.ps1` | Inventário, UTF-8, metadados, links, caminhos, blocos, licença ou mapa de testes ficam inconsistentes. |
| Segredos | `tools/scan-secrets.ps1` | Segredo de alta confiança encontrado. |
| Observabilidade | `tools/observability-check.ps1 -OfflineValidateOnly` | Alertas, painéis ou métricas documentadas ficam inconsistentes. |
| Operabilidade | `tools/operational-readiness-check.ps1` | Procedimentos ou `ops.example.json` ficam inconsistentes. |
| FinOps/capacidade | `tools/finops-capacity-check.ps1` | Documentos, alertas ou limites locais quebram. |
| Cadeia de suprimentos/SBOM | `tools/audit-supply-chain.ps1` | Vulnerabilidade, pacote obsoleto, correção pendente, dependência vendorizada inconsistente ou SBOM inválido. |
| Inventário SAST/DAST/a11y | `tools/external-security-scans.ps1 -InventoryOnly` | Estado das ferramentas externas não fica rastreável em artefato. |
| Vulnerabilidades NuGet | `dotnet list package --vulnerable --include-transitive` | Pacote vulnerável aparece. |
| Compose | `docker compose config` com placeholders seguros | Compose não interpola ou fica inconsistente. |
| Docker build | `docker build --pull` | Imagem não compila. |

O gate de espaços em branco usa a base do pull request, o SHA anterior em
push quando não é todo zero, ou `HEAD^` como alternativa. O comando local
`git diff --check` continua útil para mudanças não commitadas.

## Cobertura por domínio crítico

Referência local de 13/12/2026: último XML Cobertura por modificação UTC em
`artifacts/test-readiness/coverage`, SHA-256
`4A2BA41317DBC723E4B1609EA800215A41FBDD0681CC9E5E7ADCF54838AEB9B3`.
O cabeçalho informa 6.221/18.519 linhas (33,59%) e 1.557/7.107 ramificações
(21,90%). Os parâmetros só podem elevar os mínimos globais de 28% e 16%.

| Domínio | Pasta em Services e classes adicionais | Linhas | Piso | Ramificações | Piso |
| --- | --- | ---: | ---: | ---: | ---: |
| Segurança | Security + AuthController e SessionController | 381/889 (42,86%) | 42% | 167/419 (39,86%) | 39% |
| Callbacks | Callbacks + OfficialCallbacksController e MonitorWebhookController | 361/561 (64,35%) | 64% | 97/188 (51,60%) | 51% |
| Push | Push + PushController e PushCenterController | 438/597 (73,37%) | 73% | 179/242 (73,97%) | 73% |
| Privacidade | Privacy + PrivacyController | 218/247 (88,26%) | 88% | 42/58 (72,41%) | 72% |
| Persistência | Database + IntegracaoControlIDContext | 841/1.599 (52,60%) | 52% | 139/296 (46,96%) | 46% |
| API do equipamento | ControlIDApi | 1.287/1.591 (80,89%) | 80% | 286/461 (62,04%) | 62% |

Os pisos são fixos: a parte inteira de cada percentual da referência deixa
menos de um ponto percentual de folga e impede que ganhos em outra área
ocultem quedas maiores. Não são recalculados a cada execução.
O script agrupa pelo caminho do arquivo (local ou SourceLink), conta linhas
de classe com hits positivos e soma as frações de condition-coverage, sem
recontar métodos nem tirar médias de percentuais. Compara antes de arredondar.
Domínio ausente ou sem linhas ou ramificações mensuráveis reprova o gate.
Ao mover arquivos, revise os padrões e o resumo por domínio em
`artifacts/test-readiness/coverage-summary.md`.

### Cobertura complementar

Após compilar a solução e instalar o Chromium, execute na raiz, com PowerShell 7 e Node.js (validado localmente com a versão 24):

```powershell
npm.cmd ci --prefix tests/browser-coverage --ignore-scripts --no-fund
pwsh -NoProfile -File tools/test-browser-coverage.ps1
dotnet test tests/Integracao.ControlID.PoC.Tests --no-build --collect "XPlat Code Coverage" --settings tools/coverage-full.runsettings --results-directory artifacts/test-readiness/guardian-full
```

Na CI, o Chromium repete a jornada com os scripts próprios de `wwwroot/js` instrumentados pelo Istanbul. A aplicação publicada não muda. A coleta parte de todos os arquivos JavaScript dessa pasta com contadores zerados. Uma falha na jornada ou um arquivo sem linhas executadas interrompe a verificação. O resumo indica linhas e alternativas de decisão não exercitadas. A captura ocorre em pontos explícitos da jornada; eventos entre capturas que navegam para outra página podem não ser contabilizados. As respostas de envio de vídeo são simuladas no navegador.

O arquivo `razor-summary.json` registra a cobertura do JavaScript nas páginas Razor antes dos cenários isolados. O arquivo `summary.json` inclui também controles legados em uma página sintética. Nenhum desses relatórios mede a cobertura do C# nem comprova o funcionamento com equipamento físico.

O último comando é um diagnóstico local separado. Inclui a aplicação, as migrações instrumentáveis, o simulador e o proxy, sem as exclusões por arquivo do perfil histórico. Mede apenas o que roda no processo de testes; não soma execuções externas do servidor. Não combine esses percentuais com os do JavaScript ou do perfil histórico. Esses perfis não medem CSS, Docker ou equipamento físico. A retenção em PowerShell tem medição separada, sem piso percentual.

#### Testes de mutação da sessão simulada

Para verificar se as asserções detectam regressões mesmo em linhas já cobertas,
execute na raiz com Python 3 e o SDK definido em `global.json`. Restaure antes a
solução e o simulador para preencher o cache local do NuGet.

```powershell
python -X utf8 -B tests/scripts/test_stub_mutations.py
```

O diagnóstico local opcional compila uma cópia temporária do simulador com
`StubPipelineTests` e `StubRouterJourneyTests`, sem a aplicação nem o proxy.
Usa apenas os pacotes em cache. Primeiro exige a aprovação da base; depois
introduz uma alteração por vez no prazo de validade, na rotação, na consulta
de validade, no encerramento da sessão ou nos contadores após a reinicialização.
Confira o total de detecções e o código de saída: somente zero indica sucesso.
Uma mutação precisa compilar, executar o mesmo conjunto de testes e provocar
falha de asserção no método previsto. Se o alvo mudar, revise o trecho e o
comportamento esperado antes de atualizar o teste.

O teste de modelo percorre as 625 sequências de quatro ações (login, logout,
reinicialização, avanço de um segundo e logout com sessão anterior ou desconhecida).
Após cada ação, compara o estado e a validade das sessões emitidas com um
modelo de prazo absoluto de dois segundos em modo estrito. O teste usa o
roteador em memória, sem transporte HTTP. Para testar apenas a leitura dos
resultados TRX, execute `python -X utf8 -B tests/scripts/test_stub_trx.py`.

Essa amostra não mede todos os defeitos possíveis, não integra a CI nem
substitui o ensaio de sessão por modelo e versão de firmware.

#### Conferência do perfil completo

Após a aprovação dos testes, informe o diretório de anexos da mesma execução,
que contém `coverage.json` e `coverage.cobertura.xml`. Use Python 3, sem pacotes
adicionais:

```powershell
$coleta = Read-Host "Diretório de anexos indicado pelo dotnet test"
python -X utf8 -B tests/scripts/full_coverage.py "$coleta"
python -X utf8 -B tests/scripts/full_coverage.py "$coleta" --require-complete
python -X utf8 -B tests/scripts/test_full_coverage.py
```

O primeiro comando Python conta as ramificações individuais no JSON e confere
os quatro totais de linhas e ramificações com o cabeçalho do XML. Somar apenas
as condições por linha do XML pode omitir saltos. A conferência separa C# da
aplicação, Razor, simulador e proxy, mantendo todos no total. Reprova módulos
ausentes, domínios sem medição e totais divergentes. Totais iguais não provam
que os arquivos vieram da mesma execução. O segundo comando é opcional:
`--require-complete` exige igualdade entre as contagens cobertas e os totais
de linhas e ramificações, sem arredondamento. O código de saída é 0 para
cobertura integral, 1 para cobertura incompleta e 2 para erro de validação
dos relatórios. Isso não altera a política da CI. O terceiro comando testa
o diagnóstico.

Uma conferência bem-sucedida não implica cobertura integral. Em Razor, o
compilador inclui verificações de alteração de conteúdo e de valores de rota
dos auxiliares de marcação. Uma linha da view pode representar vários saltos
gerados. Investigue-os antes de atribuir uma lacuna a uma regra da aplicação.
Não publique o JSON bruto: pode conter caminhos absolutos da máquina.

Na comparação entre revisões, registre também o número absoluto de ramos.
Nas views da PoC, a escrita direta das parciais com `Html.RenderPartialAsync`,
as rotas parametrizadas com `Url.Action` e os auxiliares tipados de formulário
mudam o código que o Razor gera. Uma redução no denominador não significa que
os testes executaram os caminhos antigos. Mantenha as verificações de
codificação, paginação, associação dos campos e token antifalsificação único
por formulário POST. Testar o HTML de uma view isolada não comprova que a rota
exista, nem substitui os testes HTTP e a jornada no navegador.

### Retenção do SQLite e isolamento de testes

No Windows, execute `pwsh -NoProfile -File tools/test-powershell-coverage.ps1` em uma cópia local sem pontos de nova análise. A CI também executa essa medição. O script usa dados sintéticos e pontos de interrupção em inícios de instruções de `tools/sqlite-retention.ps1`. O percentual mede pontos atingidos, não ramificações, nem todos os scripts. Para testar a recusa da raiz antes da enumeração e de um item interno durante a inspeção, a medição simula o atributo de ponto de nova análise sem criar uma junção NTFS. A execução padrão de `python tests/scripts/test_sqlite_backup.py` testa separadamente uma junção real dentro de uma geração sintética.

Se a etapa de cobertura do .NET falhar, examine primeiro o resultado do xUnit. A CI interrompe a etapa antes de comparar os pisos quando o processo de testes falha. Os testes de métricas operacionais usam uma coleção não paralela porque consultam e reinicializam o registro global compartilhado com os servidores MVC em memória. O restante da suíte continua paralelo.

## Artefatos

A CI publica artefatos diagnósticos não sensíveis por 14 dias:

- `artifacts/smoke/**/*.md`;
- `artifacts/observability/**/*.md`;
- `artifacts/operational-readiness/**/*.md`;
- `artifacts/finops-capacity/**/*.md`;
- `artifacts/reports/**/*.md`;
- `artifacts/sbom/**/*.json`.
- `artifacts/e2e/screenshots/*.png` (somente capturas E2E; não inclui traces);
- `artifacts/browser-coverage/*/summary.json` (sem os scripts instrumentados ou as capturas de contadores);
- `artifacts/powershell-coverage/*/summary.json` (somente contadores, metadados e limites da medição);
- `artifacts/performance/**/*`;
- `artifacts/maintainability/**/*`;
- `artifacts/test-readiness/coverage/**/*`.

O gate local com cobertura separa os arquivos de cada execução em um
subdiretório próprio, para não reaproveitar relatórios anteriores.

Não publicar logs completos, bancos SQLite, backups, payloads pessoais, fotos,
biometria, cartões, QR Codes, headers de auth ou secrets.

## Reprodução local

Use os comandos abaixo a partir da raiz:

```powershell
dotnet restore .\Integracao.ControlID.PoC.sln --locked-mode
dotnet restore .\tools\ControlIdDeviceStub\ControlIdDeviceStub.csproj --locked-mode
dotnet restore .\tools\ControlIdCallbackSigningProxy\ControlIdCallbackSigningProxy.csproj --locked-mode
dotnet tool restore
dotnet build .\Integracao.ControlID.PoC.sln --no-restore -v:minimal
dotnet build .\tools\ControlIdDeviceStub\ControlIdDeviceStub.csproj --no-restore -v:minimal
dotnet build .\tools\ControlIdCallbackSigningProxy\ControlIdCallbackSigningProxy.csproj --no-restore -v:minimal
pwsh .\tests\Integracao.ControlID.PoC.E2E\bin\Debug\net10.0\playwright.ps1 install chromium
dotnet test .\tests\Integracao.ControlID.PoC.Tests\Integracao.ControlID.PoC.Tests.csproj --no-build -v:minimal
dotnet test .\tests\Integracao.ControlID.PoC.E2E\Integracao.ControlID.PoC.E2E.csproj --no-build -v:minimal
powershell -ExecutionPolicy Bypass -File .\tools\validate-coverage.ps1
powershell -ExecutionPolicy Bypass -File .\tools\maintainability-check.ps1
powershell -ExecutionPolicy Bypass -File .\tools\performance-baseline.ps1 -FailOnBudget
powershell -ExecutionPolicy Bypass -File .\tools\smoke-localhost.ps1
pwsh -NoProfile -File .\tools\contract-controlid-stub.ps1 -StrictContract
dotnet format .\Integracao.ControlID.PoC.sln --verify-no-changes --no-restore -v:minimal
dotnet format .\tools\ControlIdCallbackSigningProxy\ControlIdCallbackSigningProxy.csproj --verify-no-changes --no-restore -v:minimal
git diff --check
powershell -ExecutionPolicy Bypass -File .\tools\validate-documentation.ps1
powershell -ExecutionPolicy Bypass -File .\tools\scan-secrets.ps1
powershell -ExecutionPolicy Bypass -File .\tools\observability-check.ps1 -OfflineValidateOnly
powershell -ExecutionPolicy Bypass -File .\tools\operational-readiness-check.ps1
powershell -ExecutionPolicy Bypass -File .\tools\finops-capacity-check.ps1
powershell -ExecutionPolicy Bypass -File .\tools\audit-supply-chain.ps1
powershell -ExecutionPolicy Bypass -File .\tools\external-security-scans.ps1 -InventoryOnly
powershell -ExecutionPolicy Bypass -File .\tools\audit-github-security.ps1
```

A validação documental da CI é off-line e determinística. Para uma auditoria
manual conectada, execute também:

```powershell
powershell -ExecutionPolicy Bypass -File .\tools\validate-documentation.ps1 -CheckExternalUrls
```

Falhas de disponibilidade externa devem registrar URL, data e condição de rede;
elas não autorizam remover silenciosamente uma referência técnica ainda válida.

Para Compose local sem segredos reais, use valores de exemplo apenas para validar
interpolação:

```powershell
$env:AllowedHosts = "poc.example.internal"
$env:ControlIDApi__AllowedDeviceHosts__0 = "controlid-device.local"
$env:CallbackSecurity__SharedKey = "placeholder-shared-key-32-characters-minimum"
$env:DATA_PROTECTION_CERTIFICATE_FILE = "C:\secure\controlid-data-protection.pfx"
$env:DATA_PROTECTION_CERTIFICATE_PASSWORD_FILE = "C:\secure\controlid-data-protection.password"
$env:Database__Encryption__EncryptedVolumeAttested = "true"
docker compose config
```

## Critério manual de liberação

Para release operacional real, use:

```powershell
powershell -ExecutionPolicy Bypass -File .\tools\test-readiness-gates.ps1 -ReleaseGate
```

Esse gate é intencionalmente mais estrito que a CI de PR. Ele exige ambiente
preparado, `ops.local.json` fora do Git, observabilidade on-line, contrato físico
Control iD, analisadores externos e FinOps/capacidade sem avisos.

## Proteção aplicada à ramificação

O repositório mantém envio direto para `main` por decisão explícita do mantenedor.
A regra remota `Protect main integrity` bloqueia envio forçado e exclusão e exige
histórico linear. A CI e o CodeQL executam após
o push; portanto, esse modelo detecta regressões, mas não as impede antes de
entrarem em `main`.

O endurecimento recomendado para uma equipe com mais de um mantenedor continua
sendo exigir pull request, revisão humana e os estados `CI / build-test-audit`,
`CI / container-build` e o estado CodeQL publicado pelo Default Setup antes da
mesclagem. Essa evolução
altera o fluxo de contribuição e requer confirmação humana específica.

## Diagnóstico de falhas

| Falha | Primeiro arquivo/comando |
| --- | --- |
| Restauração bloqueada | Conferir `packages.lock.json` do projeto afetado. |
| Compilação/teste | Executar localmente o mesmo comando da etapa. |
| Verificação integrada | Abrir `artifacts/smoke/localhost-smoke-ci.md` e conferir primeiro a etapa `Bootstrap`. O teste conecta uma vez, faz login e exige confirmação de sessão válida pelo simulador. Um HTTP 200 isolado não basta. Reenviar o painel de conexão em cada tela invalida os tokens dos demais formulários e pode causar erros 400 em cascata. |
| Arquivos e formulários | Em `Multipart`, os seis formulários devem rejeitar um arquivo sintético inválido, com mensagem específica no alerta e sem exibir o nome. Se os POSTs seguintes retornarem 400, confira se cada um declara seu próprio `Content-Type`. A rejeição não comprova a instalação de certificados, configuração de VPN ou processamento de mídia no equipamento. |
| Catálogo e retornos | Em `OfficialApi`, compare a lista de rotas de recepção do teste com o contrato antes de alterar a direção de uma integração. Essas telas não devem oferecer invocação manual. Em `Callbacks`, confira separadamente a decisão de identificação (evento 14) e as confirmações sem corpo. |
| Encerramento | Em `SessionEnd`, desconectar o equipamento deve preservar a conta local. Sair da conta deve exigir nova autenticação ao acessar a página protegida. O teste obtém um novo token entre as duas ações. |
| Cadastros | Em `CRUD`, verifique usuários, grupos, cartões, templates biométricos, QR Codes, dispositivos, regras de acesso e registros de configuração. Cada ciclo cria um registro sintético, identifica o novo ID na lista e usa esse ID na edição e na exclusão. O primeiro erro interrompe apenas aquele ciclo. Não tente reproduzir essas escritas em equipamento real. |
| Configuração oficial | Em `Configuration`, a PoC deve rejeitar JSON incompleto na leitura e na escrita. No simulador descartável, confira por releitura a alteração de `general.show_logo` de `"1"` para `"0"` e de volta para `"1"`, preservando `beep_enabled`. Esses valores e o formato da confirmação pertencem ao simulador. |
| Efeito das gravações | Além do formulário e da confirmação visual, confira a lista recarregada, os detalhes antes da exclusão e o HTTP 404 posterior. As linhas preexistentes devem permanecer inalteradas. Para biometria, confira a posição do dedo sem exibir o template sintético. O teste verifica os campos visíveis no simulador, não a persistência após reinicialização nem o reconhecimento físico. |
| Central Push | Em `Callbacks`, acompanhe separadamente os comandos com resultado `completed` e `failed`. Após a retirada, a linha do comando e seus detalhes devem indicar `delivery_uncertain`; uma segunda consulta não deve entregá-lo de novo. Estado inválido retorna 400. A confirmação idêntica retorna 200; divergências de estado ou conteúdo retornam 409 sem substituir o resultado. Isso verifica a fila local, não a execução física. |
| Entradas e comunicação | Em `EdgeCases`, confirme a rejeição de endereço vazio no alerta, não no rótulo do campo. O teste de transporte reserva uma porta de loopback sem escuta e exige a mensagem de falha de comunicação. Não equivale a testar latência ou perda de pacotes em rede real. |
| Documentação | Executar `tools/validate-documentation.ps1` e corrigir a ocorrência indicada. |
| Análise de segredos | Verificar o achado sem colar segredo em issue/PR. |
| Cadeia de suprimentos | Conferir [docs/seguranca-privacidade/supply-chain-review.md](../seguranca-privacidade/supply-chain-review.md) e SBOM em `artifacts/sbom/`. |
| Observabilidade/FinOps/prontidão | Ler artefatos em `artifacts/*/*latest.md`. |
| Docker | Rodar `docker compose config` e `docker build --pull ...` localmente. |

## Limites

- A CI não executa implantação.
- A CI não usa credenciais reais nem equipamento físico.
- Scanners externos completos ficam no `-ReleaseGate` ou em ambiente preparado.
- Controles remotos podem sofrer deriva; execute `tools/audit-github-security.ps1` antes de uma liberação.
- A cobertura inicial é deliberadamente modesta e bloqueia regressão; ela não
  autoriza reduzir testes de risco nem omitir homologação física.

## Fluxo da automação

```mermaid
flowchart LR
    Event["Push, PR, agenda ou execução manual"] --> Checkout["Checkout e SDK pinado"]
    Checkout --> Restore["Restauração locked"]
    Restore --> Build["Compilação da solução, stub e proxy"]
    Build --> Tests["xUnit, Playwright, axe, cobertura, smoke e contrato stub"]
    Tests --> Quality["Formatação, manutenibilidade, desempenho, documentação e segredos"]
    Quality --> Audit["Cadeia de suprimentos e vulnerabilidades"]
    Audit --> Artifacts["Artefatos diagnósticos"]
    Event --> Container["Compose e imagem Docker"]
```

| Evento | Objetivo | Cancelamento concorrente | Implantação |
| --- | --- | --- | --- |
| Pull request | Bloquear regressão antes da revisão | Execução anterior do mesmo ref é cancelada | Nunca |
| Push em `main` | Validar estado integrado | Execução anterior do mesmo ref é cancelada | Nunca |
| Agenda semanal | Detectar deriva de dependências | Uma execução por ref | Nunca |
| Manual | Diagnóstico controlado | Conforme ref | Nunca |

O limite atual é 30 minutos para `build-test-audit` e 20 minutos para
`container-build`. Reexecução é aceitável somente para falha comprovadamente
externa; falha determinística deve ser reproduzida localmente e corrigida. Não
marque um check como opcional para contornar indisponibilidade recorrente.

## Evidência de falha intermitente

Registre job, etapa, run ID, commit, horário, duração, primeira mensagem de erro e
artefato sanitizado. Após duas recorrências equivalentes, abra ação corretiva com
responsável e prazo; não adote repetição automática ilimitada.

## Contratos de estado no GitHub

| Contexto esperado | Origem | Recomendação de proteção |
| --- | --- | --- |
| `CI / build-test-audit` | Job `build-test-audit` | Obrigatório para PR e `main` |
| `CI / container-build` | Job `container-build` | Obrigatório quando a execução Docker estiver disponível |
| Estado CodeQL publicado pelo Default Setup | GitHub Code Scanning | Obrigatório ao adotar gate preventivo antes de merge |

O estado remoto de proteção não é totalmente representável em Git. O mantenedor
deve conferir os nomes pela API do GitHub após renomear workflow ou job; um
contexto antigo não protege a ramificação. Ações de terceiros devem permanecer
fixadas por SHA revisado, com a versão legível em comentário. Qualquer atualização
deve conferir a origem da tag, revisar notas de versão e atualizar o teste
contratual e este documento na mesma entrega.

## Navegação documental

- [Voltar ao índice deste domínio](README.md).
- [Abrir a central de documentação](../README.md).
