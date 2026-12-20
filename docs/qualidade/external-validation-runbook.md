# Validação externa de segurança, dependências, DAST e acessibilidade

> **Runbook** · Público: QA, AppSec e release · Responsável: QA · Última validação: 2026-08-12.

Escopo: padronizar execução de SAST, OSV, DAST baseline e acessibilidade sem
versionar credenciais, sem enviar payloads pessoais a terceiros e sem depender de
comandos informais. Este guia operacional complementa `tools/test-readiness-gates.ps1`.

## Ferramentas esperadas

| Frente | Comando | Uso | Observação |
| --- | --- | --- | --- |
| SAST | `semgrep` | Executa regras locais em `.semgrep.yml` | Não usa conjunto de regras remoto por padrão. |
| Dependências OSV | `osv-scanner` | Avalia lockfiles e manifests por vulnerabilidades conhecidas | Complementa `dotnet list package --vulnerable`. |
| Linha de base DAST | `zap-baseline.py` ou `zap.bat` | Varre aplicação local/homologação controlada | Exige `EXTERNAL_SCAN_BASE_URL`; no Windows, o pacote ZAP pode expor apenas `zap.bat`, usado em varredura rápida sem interface gráfica. |
| Acessibilidade | `axe` | Varre página inicial do app em execução | Exige `EXTERNAL_SCAN_BASE_URL`; não coleta dado pessoal. |

Instale as ferramentas por canais oficiais ou imagem/container aprovados pelo
ambiente. O repositório não instala scanners automaticamente porque isso altera o
host do operador e pode exigir rede, licenças, trust store ou proxy corporativo.

## Comandos

Inventário local das ferramentas:

```powershell
powershell -ExecutionPolicy Bypass -File .\tools\external-security-scans.ps1 -InventoryOnly
```

Executar scanners disponíveis sem exigir todos:

```powershell
# Defina antes de iniciar a app local usada pelo scan para evitar 429 durante DAST/a11y.
$env:Auth__RateLimit__PermitLimit = "1000"
$env:Security__InteractiveRateLimit__PermitLimit = "5000"
dotnet run --project .\Integracao.ControlID.PoC.csproj --no-build --launch-profile Integracao.ControlID.PoC
```

Em outro terminal:

```powershell
powershell -ExecutionPolicy Bypass -File .\tools\external-security-scans.ps1 -BaseUrl http://127.0.0.1:5000/Auth/LocalLogin
```

O orquestrador executa axe antes do ZAP para que a varredura ativa não esgote o
rate limit antes da auditoria de acessibilidade. Depois do ZAP, o gate interpreta
o resumo HTML e falha quando houver alerta alto ou médio; alertas baixos e
informativos permanecem no artefato para revisão humana.

Bloquear release quando qualquer ferramenta ou URL obrigatória faltar:

```powershell
$env:EXTERNAL_SCAN_BASE_URL = "http://127.0.0.1:5000/Auth/LocalLogin"
powershell -ExecutionPolicy Bypass -File .\tools\test-readiness-gates.ps1 -RunExternalScanners -RequireExternalScanners
```

O `-ReleaseGate` também ativa `-RunExternalScanners` e `-RequireExternalScanners`.
Para release operacional, registre ownership, data, status e local restrito dos
relatórios em `externalValidation.*` dentro de `ops.local.json`; o readiness
operacional falha se os status permanecerem pendentes.

## Contrato de equipamento

O gate executa sempre `tools/contract-controlid-stub.ps1`, que sobe o stub local
Control iD e valida `login.fcgi`, `session_is_valid.fcgi` e
`system_information.fcgi` sem credenciais reais.

Contrato com equipamento físico real continua opt-in e deve falhar quando exigido
sem configuração:

```powershell
$env:CONTROLID_DEVICE_URL = "http://<ip-ou-host-do-equipamento>:8080"
$env:CONTROLID_USERNAME = "<usuario-autorizado>"
$env:CONTROLID_PASSWORD = "<senha-autorizada>"
$env:CONTROLID_EXPECTED_PRODUCT = "<produto-do-inventário>"
$env:CONTROLID_EXPECTED_VERSION = "<versão-do-inventário>"
powershell -ExecutionPolicy Bypass -File .\tools\test-readiness-gates.ps1 -RequireHardwareContract
```

Não use credenciais reais em docs, commits, reports versionados ou screenshots.

O gate padrão não acessa o equipamento, mesmo com as variáveis definidas.
Use `-RequireHardwareContract` somente com autorização; `-ReleaseGate` também
ativa essa verificação. A sonda direta sem a opção é apenas diagnóstica.
Obtenha os valores esperados de uma fonte independente antes do ensaio.
A comparação de `product_name` e `version` distingue maiúsculas de minúsculas
e desconsidera apenas espaços nas extremidades.

Em `CONTROLID_DEVICE_URL`, informe somente protocolo HTTP ou HTTPS, host
e porta válida, com barra final opcional. A sonda recusa a porta zero e
caminhos, inclusive os que se reduziriam à raiz, antes de enviar o login.

Para conferir uma unidade específica, defina `CONTROLID_EXPECTED_SERIAL`
no ambiente com o número de série do inventário independente. No modo de
bancada, se essa variável estiver definida e não vazia, a resposta deve
incluir ao menos um campo textual de série na raiz: `serial`, `device_serial`
ou `sn`. Todos os campos de série presentes devem corresponder ao valor
esperado, sem converter números nem remover zeros iniciais. Espaços nas
extremidades são ignorados; maiúsculas e minúsculas são distintas.

Sem essa configuração, o teste não distingue duas unidades do mesmo
produto e versão. O relatório indica se a série foi conferida sem exibir
o valor. O equipamento declara esses dados após o login: essa comparação
não autentica o destino antes do envio das credenciais. Confira a origem
e o certificado antes do ensaio e não publique identificadores da unidade.

Antes do login, a sonda de bancada recusa loopback, endereços não especificados
e inventário ausente ou com marcadores do simulador. Para nomes DNS, verifica
todos os endereços resolvidos nessa etapa. Uma recusa nessa pré-verificação
não produz relatório. Se a identificação divergir após o login, a sonda
registra falha e tenta encerrar a sessão.

### Como conferir a execução

Os gates de prontidão e observabilidade exibem um identificador em
**Hardware run**. Procure em `artifacts/reports/hardware/` o arquivo Markdown
com esse identificador no nome e no campo `RunId`. Somente a saída zero da
sonda com relatório completo da mesma execução permite prosseguir. As etapas
são login, validação da sessão, identificação e logout, nessa ordem.
Uma resposta de logout aceita não prova revogação remota.

O gate compara a data do relatório com o início e o fim do subprocesso
no computador que executa a sonda. A comparação considera o fuso informado
e inclui os dois segundos de fronteira, pois o relatório não registra frações
de segundo. Uma data fora desse intervalo ou um horário de término anterior
ao de início bloqueia a aprovação. Não se usa o relógio do equipamento.

Se houver divergência, preserve o relatório e confira a sincronização do
relógio do computador. Após a correção, repita o ensaio autorizado com um
novo identificador. Não edite a data da evidência. A leitura isolada do
arquivo verifica o formato, mas não reconstitui a janela do subprocesso.

### Se a sonda não terminar

Nos gates de prontidão e observabilidade, a espera pelo subprocesso é de
90 segundos. Esse orçamento inclui as quatro chamadas HTTP (10 segundos
por chamada, por padrão) e dá margem à inicialização e à resolução de nomes.
O prazo não se aplica à execução avulsa da sonda. Após o limite, o gate
solicita o encerramento apenas do processo iniciado por ele e aguarda até
5 segundos pela saída e até 2 segundos pelo fechamento dos canais de saída.
Não há nova tentativa automática.

1. Considere a execução reprovada, mesmo se o arquivo mostrar quatro sucessos.
2. Preserve o `RunId` e o relatório, se existir. O gate descarta a saída bruta
   do subprocesso para evitar exposição de dados.
3. Verifique a conectividade, o DNS e o estado da sessão pela administração
   autorizada do equipamento. Interromper o processo pode impedir o logout.
4. Confirme o encerramento local e resolva a causa antes de iniciar outra
   execução autorizada. Nunca reutilize o relatório que excedeu o prazo.

O ensaio automatizado usa um prazo reduzido de 10 segundos por processo
travado. Além do caso normal de interrupção, simula uma falha ao confirmar
o fechamento dos canais após o encerramento real do processo local.
Verifica o código interno 124, a preservação das duas causas, a ausência de
detalhes privados no diagnóstico e a recuperação com outro identificador.
Não simula uma recusa do sistema operacional em encerrar o processo.

A sonda avulsa continua usando o arquivo com sufixo `latest` por padrão.
Nunca reutilize um arquivo anterior para aprovar uma execução sem relatório.
Preserve a evidência da rodada com a revisão do código e o registro de bancada.
O identificador correlaciona arquivos; não é assinatura nem prova de origem.

Para testar o leitor e as falhas de inventário sem equipamento, execute
`powershell -NoProfile -ExecutionPolicy Bypass -File .\tests\scripts\controlid-hardware-report.ps1`.
Para repetir no PowerShell 7, execute
`pwsh -NoProfile -File .\tests\scripts\controlid-hardware-report.ps1`.
O teste inclui dois tipos de subprocesso:

- O gate original recusa loopback antes do login.
- Em diretório isolado, cópias da política e da sonda executam com respostas
  HTTP em memória. O teste confere as credenciais fictícias no corpo do login
  e o uso da sessão apenas na validação e no logout.

| Resultado do subprocesso | Evidência | Decisão esperada |
| --- | --- | --- |
| Saída zero | Quatro etapas aprovadas, na ordem correta, com o identificador atual e data dentro da execução | Aceitar no ensaio |
| Saída zero | Identificador correto, mas data anterior ou posterior à execução | Recusar |
| Saída zero | Arquivo ausente ou identificador divergente | Recusar |
| Saída não zero | Relatório completo com todas as etapas aprovadas | Recusar |
| Processo travado após a gravação | Relatório completo com todas as etapas aprovadas | Recusar e encerrar a sonda |
| Falha no logout | Três etapas aprovadas e falha no encerramento | Recusar |

Os arquivos em diretórios com prefixo `synthetic-` sob `artifacts/test-readiness/`
não são evidências de bancada, mesmo quando o relatório interno indica sucesso.
O ensaio não mede TLS, DNS, latência de rede nem efeitos no equipamento.

Use rede de bancada isolada e prefira HTTPS com certificado válido.
DNS pode mudar entre consultas; o nome e a versão não autenticam o aparelho.
Confirme a unidade, o firmware e os efeitos físicos por evidência independente.

## Artefatos

Todos os relatórios ficam fora do Git:

- `artifacts/external-scans/external-security-scans-latest.md`
- `artifacts/external-scans/semgrep.json`
- `artifacts/external-scans/osv-scanner.json`
- `artifacts/external-scans/zap-baseline.html`
- `artifacts/external-scans/zap-baseline.json`
- `artifacts/external-scans/axe.console.txt`
- `artifacts/reports/controlid-stub-contract-latest.md`
- `artifacts/reports/controlid-device-contract-latest.md`

## Regras de privacidade

- Não enviar banco SQLite, logs, backups, payloads brutos ou imagens para scanners
  remotos sem aprovação humana e avaliação DPO.
- Rodar DAST/a11y contra ambiente local, preview isolado ou staging controlado.
- Usar dados fictícios nos fluxos varridos.
- Revisar qualquer achado antes de publicar relatório fora do time técnico.

## Versões e reprodutibilidade

Antes da execução, registre versões sem instalar ou atualizar automaticamente:

```powershell
semgrep --version
osv-scanner --version
zap-baseline.py --help
axe --version
dotnet --info
```

Se um comando não existir, marque o scanner como bloqueado e use o canal oficial
aprovado pela organização para instalação. O relatório deve conter ferramenta,
versão, origem, hash da imagem quando aplicável, commit, URL sem credenciais,
horário, duração e parâmetros.

## Triagem de achados

| Estado | Significado | Evidência mínima |
| --- | --- | --- |
| Confirmado | Comportamento reproduzível e aplicável | Regra, local seguro e impacto |
| Falso positivo | Regra não se aplica ao fluxo real | Justificativa revisável |
| Aceito temporariamente | Risco real com mitigação compensatória | Dono, prazo e aprovação |
| Bloqueado | Ferramenta ou ambiente ausente | Dependência e próximo passo |

Achado crítico ou alto bloqueia release até correção ou aceite humano formal.
Não publique payload ofensivo, cookie, segredo ou dado pessoal como evidência.

## Controle de versões e artefatos

| Campo obrigatório | Exemplo seguro |
| --- | --- |
| Ferramenta e versão | `semgrep <versão-validada>` |
| Origem | Site oficial, pacote ou imagem aprovada |
| Configuração | Arquivo de regras e opções sem segredo |
| Alvo | URL local ou de homologação autorizada |
| Resultado | Código de saída, totais por severidade e falso positivo justificado |
| Artefato | Caminho restrito para SARIF, JSON, HTML ou log sanitizado |

Não fixe neste documento uma versão que ainda não tenha sido instalada e
validada. O relatório de cada execução é a fonte da versão efetiva; mudança de
versão exige nova linha de base para evitar comparar regras diferentes como se
fossem o mesmo controle.

## Navegação documental

- [Voltar ao índice deste domínio](README.md).
- [Abrir a central de documentação](../README.md).
