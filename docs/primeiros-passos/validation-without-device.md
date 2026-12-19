# Validação sem equipamento físico

> **Referência** · Público: desenvolvimento, QA, produto e avaliação técnica · Responsável: Engenharia · Última validação: 2026-08-12.

Este guia define até onde a PoC pode ser desenvolvida e validada sem um controle
de acesso físico da Control iD. O simulador aumenta a confiança em código,
contratos e interface, mas não converte comportamento simulado em homologação de
firmware ou hardware.

## O que pode ser concluído sem aparelho

| Frente | Evidência disponível | Limite |
| --- | --- | --- |
| Compilação e análise estática | .NET, formatação, Semgrep e gates locais | Não mede comportamento eletromecânico |
| Regras e segurança | Testes xUnit, fuzz determinístico, rate limit, HMAC e sanitização | Não valida configuração embarcada |
| Contratos HTTP | Stub, schemas, fixtures e contrato PowerShell | Respostas são representações controladas |
| Banco local | SQLite real temporário, migrações, WAL e concorrência | Não usa dados de produção |
| Jornadas web | Playwright autenticado, axe e referências visuais | Não comprova interação física |
| Desempenho de software | Percentis, vazão, CPU e memória contra massa sintética | Não mede LAN, firmware nem armazenamento do aparelho |
| Resiliência | Timeout, rede interrompida, 4xx, 5xx, JSON inválido e excesso de tamanho | Não reproduz todas as falhas elétricas ou de firmware |
| Documentação e operação | Runbooks, gates, rollback e matriz de evidência | RTO/RPO reais ainda exigem exercício operacional |

## Ensaio do cliente de bancada

Na raiz, com a porta local livre, execute sem credenciais reais:

```powershell
pwsh -NoProfile -File tools/contract-controlid-stub.ps1 -StubUrl http://127.0.0.1:16614 -StrictContract
```

O simulador exercita o mesmo script usado na bancada. O ensaio compara o código
de saída e a sequência de etapas relatadas em 47 cenários. Após cada ensaio,
confere também a ordem de chegada e a quantidade de chamadas por rota no
simulador. Cada etapa prevista deve ocorrer uma única vez. A sonda usa
Windows PowerShell por padrão. Para repetir com PowerShell 7, acrescente
`-ProbeShell pwsh`. Use caminhos diferentes em `-ReportPath` para comparar
os relatórios, que incluem o nome do executável e o hash da sonda.

Antes dos 47 cenários, o ensaio estrito verifica se o simulador detecta
uma sessão ausente e outra anterior ao último reinício. Essas duas chamadas
de controle não fazem parte da matriz. Em seguida, cada cenário deve terminar
com `probe_query_mismatches` igual a zero, mesmo quando se espera uma falha.
A sessão sintética inclui caracteres reservados para verificar a codificação
da URL. Consulte as [regras de consulta do simulador](stub-scenarios.md).

| Condição simulada | Resultado esperado |
| --- | --- |
| Sucesso | Login, validação, informações do sistema e logout, nessa ordem |
| Login com uma lista de objetos em vez de um objeto | Falha no login; a sonda não usa o token da lista nem tenta logout |
| Validade em uma lista ou booleano isolado | Falha na validação, sem consultar o sistema; tentativa de logout com a sessão aberta pela sonda |
| Produto e versão válidos, mas série duplicada ou `error` na raiz | Falha na identificação e tentativa de logout |
| Produto e versão válidos com `error` e outra versão apenas nos metadados | Sucesso; os campos aninhados não substituem os da raiz |
| JSON válido declarado como binário no login, na validação ou na identificação | Falha na etapa correspondente. Sem logout no primeiro caso; nos demais, tentativa de logout com a sessão obtida no login |
| Login recusado (HTTP 401 ou 429) ou dois tokens na mesma resposta | Interrupção sem logout nem nova tentativa: não há token inequívoco para enviar |
| Acesso negado (HTTP 403), sessão expirada, JSON inesperado, campo de validade duplicado ou validade positiva com erro | Falha de validação, sem consulta ao sistema, seguida de tentativa de logout |
| JSON inválido na consulta ao sistema | Falha nessa consulta, seguida de tentativa de logout |
| Resposta atrasada em 5 s com prazo de 2 s no cliente | Interrupção da consulta pelo cliente, seguida de logout |
| Logout com erro no corpo, objeto inesperado com tipo incorreto ou objeto vazio binário | Falha do ensaio individual mesmo após a leitura bem-sucedida |

Dos 47 cenários, 24 combinam seis condições com as quatro etapas abaixo.
As condições são queda da conexão, HTTP 504, HTTP 503, JSON truncado,
HTTP 202 e HTTP 204 sem corpo. O relatório usa o formato
`cenário@etapa`, por exemplo, `network-drop@login.fcgi`.

| Etapa afetada | Comportamento exigido da sonda |
| --- | --- |
| Login | Interromper sem repetir o login. Sem token confirmado, não enviar logout. Isso não prova que o equipamento deixou de abrir uma sessão. |
| Validação da sessão | Não consultar o sistema. Tentar logout uma única vez. |
| Informações do sistema | Não repetir a consulta. Tentar logout uma única vez. |
| Logout | Aceitar apenas o HTTP 204 entre essas seis condições. Nos demais casos, registrar falha sem repetir o logout. Nenhum desses resultados comprova a revogação remota. |

Uma falha esperada no relatório individual só conta como sucesso do conjunto
se ocorrer na etapa prevista. HTTP 504 não comprova o tempo limite do cliente.
Para avançar à bancada, consulte a [matriz de validação](../integracao-controlid/endpoint-validation-matrix.md).

## Gravações no simulador

Além da matriz da sonda, o contrato local executa três testes nos modos
estrito e permissivo:

1. Envia um lote de usuários com uma chave repetida no segundo item.
   Exige HTTP 400 e consulta os IDs para verificar que nem o primeiro item foi salvo.
2. Envia lotes de grupos com um primeiro item válido e um segundo item
   nulo ou numérico. Exige HTTP 400, confere o nome e o ID do grupo original
   e verifica se um lote válido subsequente recebe o ID 2. No modo permissivo,
   repete a verificação para a criação com atualização de registros existentes.
3. Retém o último byte de uma gravação HTTP até confirmar a chegada ao
   simulador. Reinicia a massa com 100 usuários e só então conclui o envio.
   A gravação deve retornar o ID 2 da massa anterior. A nova deve manter
   os IDs de 1 a 100 e os contadores zerados antes da consulta.

Separadamente, os testes em
`tests/Integracao.ControlID.PoC.Tests/Tools/StubStateBoundaryTests.cs`
provocam uma exceção ao copiar o último item de um lote em memória.
Comparam os registros antes e depois, verificam o próximo ID e repetem
uma atualização de vínculos com chave composta após retirar o item inválido.
Essa falha é produzida no teste unitário, não por uma requisição ao equipamento.

O modo permissivo também verifica se o simulador permanece sem chamada SIP
após receber JSON inválido ou um ramal ausente ou de tipo incorreto.
Para grupos fictícios, testa a rejeição de filtros de escrita vazios ou
nulos e consulta os dados depois de uma alteração e de uma exclusão
válidas para conferir que o grupo fora do filtro foi preservado.
Esses testes usam apenas a memória da instância local dedicada. Não execute
o procedimento de reinicialização em um equipamento físico.

## Percurso reproduzível

1. Restaure e compile a solução em modo bloqueado.
2. Inicie o simulador em loopback.
3. Inicie a PoC em `Development`.
4. Registre uma conta local fictícia e autentique-se como administrador.
5. Conecte a PoC ao simulador com `stub-admin` e `stub-password`.
6. Use `/Development/Simulator` para escolher cenário, perfil e massa.
7. Execute contrato, testes, cobertura, benchmark e smoke.
8. Preserve somente relatórios sanitizados em `artifacts/`.

```powershell
dotnet restore .\Integracao.ControlID.PoC.sln --locked-mode
dotnet build .\Integracao.ControlID.PoC.sln --no-restore -v:minimal
dotnet test .\tests\Integracao.ControlID.PoC.Tests\Integracao.ControlID.PoC.Tests.csproj --no-build -v:minimal
dotnet test .\tests\Integracao.ControlID.PoC.E2E\Integracao.ControlID.PoC.E2E.csproj --no-build -v:minimal
powershell -ExecutionPolicy Bypass -File .\tools\contract-controlid-stub.ps1
powershell -ExecutionPolicy Bypass -File .\tools\performance-baseline.ps1 -FailOnBudget
powershell -ExecutionPolicy Bypass -File .\tools\test-readiness-gates.ps1 -RunCoverage -RunPerformanceBaseline
```

## Evidências mínimas

- compilação sem avisos;
- testes unitários e E2E aprovados;
- cobertura igual ou superior aos pisos versionados;
- contrato do simulador aprovado após restauração final para `normal`;
- comparação visual dentro da tolerância de 3%;
- zero violação crítica ou séria detectada pelo axe nas jornadas auditadas;
- benchmark dentro do orçamento local;
- Semgrep, OSV, auditoria NuGet e análise de segredos sem bloqueio;
- documentação, manutenibilidade e espaços em branco aprovados.

## Limite inevitável

Exigem equipamento real: compatibilidade por modelo e firmware, negociação TLS
do aparelho, capacidade da LAN, leitor facial/cartão/QR, relés, catraca, display,
áudio, câmera, reinicialização, recuperação, reset, callbacks originados pelo
firmware, modo on-line sob carga e efeitos de licença. Registre modelo, firmware,
licença, topologia e evidência no contrato físico; não marque esses itens como
aprovados com base apenas no stub.

## Critério de promoção

Uma capacidade sai de “simulada” para “homologada” somente quando a matriz em
[docs/integracao-controlid/endpoint-validation-matrix.md](../integracao-controlid/endpoint-validation-matrix.md) referencia execução em aparelho compatível,
data, firmware e resultado. A ausência de hardware não impede evolução da PoC,
mas impede a declaração de compatibilidade física definitiva.

## Navegação documental

- [Voltar ao índice deste domínio](README.md).
- [Abrir a central de documentação](../README.md).
