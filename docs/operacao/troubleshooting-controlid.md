# Diagnóstico da integração Control iD

> **Runbook** · Público: usuários, integração, suporte e SRE · Responsável: Plataforma/SRE · Última validação: 2026-08-12.

Este guia organiza o diagnóstico por sintoma e preserva evidências sem expor
credenciais, sessões, biometria, fotos ou endereços internos. Ele cobre a PoC e a
comunicação com a Access API; defeito físico, cabeamento, fonte, fechadura ou
firmware deve seguir também o procedimento do fornecedor.

## Triagem em cinco minutos

1. Confirme se a pessoa está autenticada localmente e qual papel possui.
2. Consulte `/health/live` e `/health/ready`.
3. Verifique se há equipamento no contexto e se a sessão oficial está válida.
4. Identifique a direção da falha: PoC para equipamento ou equipamento para PoC.
5. Registre horário, ambiente, endpoint, status HTTP, duração e
   `X-Correlation-ID`, sem copiar carga útil sensível.

```mermaid
flowchart TD
    Start["Falha observada"] --> Ui{"A interface abre?"}
    Ui -->|"Não"| Health["Verificar processo e verificações de saúde"]
    Ui -->|"Sim"| Local{"Login local válido?"}
    Local -->|"Não"| LocalAuth["Validar conta, status, senha e limitação de taxa"]
    Local -->|"Sim"| Direction{"Quem iniciou a chamada?"}
    Direction -->|"PoC"| Outbound["Conexão, sessão, lista de permissões, tempo limite e resposta"]
    Direction -->|"Equipamento"| Inbound["Rota, DNS/NAT, IP, chave, HMAC e limite"]
    Outbound --> Evidence["Registrar evidência sanitizada"]
    Inbound --> Evidence
```

## Sintomas da interface e da conta local

Se a aplicação não inicia ao carregar o PKCS#12, confira a montagem e a
permissão de leitura do certificado e do arquivo de senha. Uma senha direta
preenchida prevalece sobre o arquivo. Confira a origem sem imprimir o segredo
e não substitua o chaveiro existente. Veja as
[regras de configuração](../seguranca-privacidade/security-hardening.md).

| Sintoma | Causa provável | Como confirmar | Ação segura |
| --- | --- | --- | --- |
| Redirecionamento contínuo para `/Auth/LocalLogin` | Cookie ausente, expirado ou HTTPS/cookie incompatível | Verificar ambiente, URL usada e horário | Entrar novamente pela mesma origem; corrigir TLS/configuração, não enfraquecer o cookie. |
| “Usuário local, e-mail ou senha inválidos” | Identificador incorreto, senha incorreta ou conta não ativa | Conferir apenas o identificador e o status em ambiente restrito | Usar credencial correta; não registrar a senha. |
| HTTP 429 no login | Limitação de taxa `LocalAuth` | Correlacionar horário/IP sem dado pessoal integral | Aguardar a janela; investigar automação ou abuso antes de aumentar limite. |
| Acesso negado | Conta `Operator` tentou ação administrativa | Conferir papel e atributo `Authorize` da rota | Usar administrador autorizado; não remover o controle. |
| Administrador perdeu a senha | Não há redefinição sem senha atual | Consultar [local-account-administration.md](../seguranca-privacidade/local-account-administration.md) | Preservar o banco e seguir recuperação aprovada; não editar hash diretamente. |

## Conexão da PoC para o equipamento

| Sintoma | Causa provável | Evidência | Próxima ação |
| --- | --- | --- | --- |
| “Nenhum dispositivo conectado” | URL ainda não foi validada e armazenada na sessão | Painel mostra “Sem equipamento” | Testar host/protocolo/porta e conectar pelo painel. |
| Identificação não confirmada | `system_information.fcgi` sem nome e série utilizáveis, com erro, campos repetidos ou status diferente de 200 | Status e tamanho da resposta, sem corpo integral | Comparar firmware e contrato oficial; registrar variação. |
| Tempo limite excedido | Rota, firewall, porta, dispositivo lento ou indisponível | `Test-NetConnection`, duração e log correlacionado | Corrigir rede/serviço; não repetir escrita automaticamente. |
| Circuito aberto | Falhas transitórias repetidas atingiram o limite | Métricas/logs por referência de endpoint | Aguardar a janela, corrigir causa e testar leitura segura. |
| Host bloqueado | Lista de permissões de saída não contém o equipamento | Configuração `AllowedDeviceHosts` | Adicionar somente host aprovado; não desligar proteção contra SSRF. |
| HTTP não 2xx | Credencial, sessão, endpoint, licença ou carga útil recusada | Status e resposta minimizada | Consultar [api-error-catalog.md](../integracao-controlid/api-error-catalog.md) e a página oficial do endpoint. |

Comandos não destrutivos:

```powershell
Test-NetConnection <host-do-equipamento> -Port <porta>
Resolve-DnsName <host-do-equipamento>
$env:CONTROLID_DEVICE_URL = "http://<host>:<porta>"
$env:CONTROLID_USERNAME = "<usuario-autorizado>"
$env:CONTROLID_PASSWORD = "<senha-autorizada>"
$env:CONTROLID_EXPECTED_PRODUCT = "<produto-do-inventário>"
$env:CONTROLID_EXPECTED_VERSION = "<versão-do-inventário>"
powershell -ExecutionPolicy Bypass -File .\tools\contract-controlid-device.ps1 -RequireHardwareContract
```

O script físico valida login, sessão, informações e logout. Execute somente em
bancada autorizada; variáveis reais permanecem fora do Git.

## Sessão oficial inválida

Em `/Auth/Status`, “Sair do equipamento” não encerra a conta local da PoC.
Se o encerramento remoto não for confirmado, peça ao responsável pelo
equipamento que verifique a sessão. Repetir a ação após a limpeza local
não reenvia o token. Em um computador compartilhado, encerre também a conta local.

Se a interface solicitar que você verifique a conexão e a sessão, confira o
equipamento selecionado antes de autenticar novamente. Em caso de falha no
logout, a remoção do token na PoC não comprova o encerramento no equipamento.
Correlacione o horário e o tipo da falha sem registrar credenciais.

1. Confirme que a sessão ASP.NET ainda contém um equipamento.
2. Abra a validação de sessão, que consulta `session_is_valid.fcgi`.
3. Se a resposta confirmar que a sessão é inválida, faça novo login oficial em `/Auth/Login`. A PoC descarta o token e seu vínculo, mas mantém o endereço e a conta local. Se a consulta falhar ou for inconclusiva, confira a comunicação e o formato de resposta antes de repetir a validação.
4. Se o login falhar, valide credenciais no equipamento e versão do firmware.
5. Não reutilize uma `session` copiada de outro navegador ou ambiente.

Se a validação for inconclusiva mesmo com HTTP 200, verifique se a raiz
da resposta é um objeto JSON. Uma lista com um único item ou um booleano
isolado não atende ao contrato. Registre apenas o tipo da raiz e o status,
sem copiar o conteúdo. Se o login falhar antes de qualquer chamada remota,
confira também se a aplicação conseguiu carregar as mensagens temporárias.
O carregamento prévio não garante a gravação posterior nem a entrega da
mensagem ao navegador. Se faltar a confirmação, consulte o estado da sessão
antes de repetir o login. Não repita uma operação física com base apenas
na ausência de um aviso.

Se houver um registro de “Falha ao gravar aviso temporário”, confira o tipo
de falha e o identificador de correlação. Verifique a disponibilidade do
chaveiro e a possibilidade de gravar os cabeçalhos sem copiar cookies para
o chamado. O MVC mantém o resultado da ação quando falha apenas a gravação
do aviso por erro de E/S, criptografia ou estado inválido. Antes do envio dos
cabeçalhos, a PoC tenta expirar o cookie de avisos anterior uma única vez.
Se a limpeza também falhar ou a resposta não chegar ao navegador, um aviso
antigo poderá reaparecer. Confira o estado atual antes de agir.

### Catraca, logotipo ou biometria sem confirmação

Em Templates biométricos, “Consulta indisponível” não significa que não há
registros. Confira a sessão e a comunicação e repita apenas a leitura.
Uma página vazia também não comprova a exclusão de um registro específico:
confira o ID no equipamento correto antes de decidir sobre uma nova escrita.

Se o comando não foi enviado, revise a ação e os campos correspondentes.
Se o resultado for incerto, não repita a ação. Peça ao responsável pela
bancada que confirme a movimentação e confira os eventos. Para logotipos,
releia a posição selecionada. Para biometria, compare apenas os metadados
do registro, sem copiar o template para o chamado. O campo é limpo após
erro e precisa ser preenchido novamente se houver novo envio autorizado.
Uma consulta indisponível não comprova exclusão.

### HTTP 400 após mudar de equipamento em outra aba

Confira o destino em `/Session/Status`. Reabra a tela pela navegação da PoC,
confirme o registro no equipamento correto e só então preencha o novo
formulário. Não reenvie a página antiga. Se o problema persistir, verifique
os cookies da sessão e a validação antifalsificação sem copiar tokens para
o chamado. O código 400 isolado não identifica a causa.

### Edição ou exclusão recusada ou ação indisponível

“Sem ID” indica que a linha não possui identificação utilizável. Não substitua
o ID por zero. Em caso de HTTP 400, recarregue a lista, confira o equipamento
conectado e reabra o formulário a partir do registro atual. Não reutilize
uma aba antiga após mudar de equipamento. Se houver dúvida sobre a identidade ou o
resultado de uma tentativa anterior, interrompa a operação e consulte o
estado atual antes de qualquer nova gravação.

### Contadores disponíveis, mas histórico indisponível

Confira separadamente os resultados de `get_catra_info.fcgi` e
`load_objects.fcgi` para `catra_events`. Um contador de giros não confirma
o conteúdo de uma página de eventos. Se apenas o histórico estiver disponível,
não interprete a ausência de contadores como zero. Verifique o suporte do
modelo e a permissão de leitura. Não acione a catraca como diagnóstico.

### Consulta indisponível em uma lista de cadastros

Confira a sessão, a permissão de leitura e o status de `load_objects.fcgi`.
Verifique se a coleção solicitada está presente uma única vez, sem registrar
o corpo da resposta. Recarregue a página após corrigir a causa. Não recrie
registros com base em uma leitura inconclusiva.

Se a lista estiver indisponível e a consulta individual retornar 404, confira
também a unicidade dos IDs na resposta, inclusive no registro extra. O 404
isolado não prova que o registro foi excluído. Não envie gravações para
resolver uma divergência de leitura.

Uma página vazia após avançar na lista não comprova que o cadastro inteiro
esteja vazio. Volte à página anterior e refaça a consulta com os mesmos filtros.
Se houver divergência, confirme a identidade do registro antes de editar ou
excluir. A paginação por deslocamento não congela a base entre as leituras.

### Usuário ou dispositivo sem confirmação

Se a preparação da senha falhar, a PoC pode ter consultado o equipamento,
mas não enviou a criação ou edição do usuário. Confira a sessão e a
disponibilidade do serviço antes de tentar novamente.

Se o aviso pedir conferência, abra a lista pelo menu sem reenviar o formulário.
Compare a matrícula ou o IP com o registro esperado no equipamento correto.
Uma lista indisponível não confirma a exclusão. Não registre senha, matrícula,
IP ou conteúdo do formulário em chamados. Esses usuários pertencem ao
equipamento, não à administração de contas locais da PoC.

### Regras de acesso e cartões sem confirmação

Se houver aviso após salvar ou excluir, volte à lista por meio do menu.
Compare o ID, o tipo e a prioridade da regra ou o vínculo do cartão ou do QR Code com
o usuário de teste. Se a consulta falhar, não interprete a lista vazia como
prova de exclusão. Suspenda novas gravações até verificar o equipamento.
Não anexe o valor do cartão nem dados do titular ao chamado.

### Grupo sem confirmação após uma alteração

Se o formulário ou a lista pedir uma conferência, abra **Grupos** novamente
sem reenviar o formulário. Compare o nome e, quando conhecido, o ID com
o estado esperado. O nome informado na edição não comprova a gravação.
Se a leitura falhar ou houver nomes iguais, não repita a operação até
confirmar o estado no equipamento com o responsável.

### Erro interno após enviar uma operação

Uma resposta HTTP 500 não comprova que a gravação ou o comando falhou.
Antes de reenviar, confira o registro local ou o estado do equipamento.
Se não puder confirmar o resultado, encaminhe os identificadores de rastreio
e correlação ao suporte. Não envie credenciais nem o corpo da requisição.

O evento 1002 do middleware registra o tipo da exceção e os identificadores,
sem anexar a exceção. Se a resposta já começou, o middleware não a substitui:
o cliente pode receber uma resposta incompleta. Verifique também os registros
do servidor em ambiente restrito. Erros tratados pelo próprio controlador
podem ter formato diferente e não gerar o evento 1002.

No painel de modos, **Aguardando autenticação** indica que o endereço já
está disponível. Use **Entrar no equipamento**. Se aparecer **Aguardando
equipamento**, use **Conectar equipamento** antes de entrar.

Se o login devolver dois tokens, a PoC não escolhe um deles. Um vínculo
anterior ainda visível não comprova que o novo login funcionou. Na bancada,
confira com o responsável se ficaram sessões abertas e registre apenas
modelo, firmware, horário e resultado. Não copie os tokens para o relatório.

A sessão Control iD deve ser reutilizada nas chamadas, mas sua validade é
definida pelo equipamento. A documentação oficial trata `login.fcgi` como a
origem da sessão: [fazer login](https://www.controlid.com.br/docs/access-api-pt/gerenciamento-secao/fazer-login/).

## Callbacks e Monitor não chegam

| Verificação | Resultado esperado |
| --- | --- |
| URL no equipamento | Host, porta e caminho apontam para PoC/proxy alcançável. |
| Rota | O tópico existe em `/api/notifications/{topic}` ou no callback `.fcgi` esperado. |
| DNS/NAT | O equipamento resolve e alcança o endereço; `localhost` não aponta para o servidor remoto. |
| IP permitido | A origem observada está em `AllowedRemoteIps` ou é loopback permitido somente no laboratório. |
| Chave/HMAC | Headers, timestamp e nonce foram gerados pelo proxy/origem confiável. |
| Corpo | Está abaixo de `CallbackSecurity:MaxBodyBytes`. |
| Banco | `/health/ready` confirma SQLite disponível. |
| Limitação de taxa | Não há rejeição 429 por excesso de eventos. |

Status comuns no ingresso:

- `401`: chave compartilhada ausente ou inválida;
- `403`: IP/origem não permitida ou assinatura rejeitada;
- `409`: timestamp/nonce repetido ou capacidade anti-replay atingida;
- `413`: corpo acima do limite;
- `429`: taxa excedida;
- `500`/`503`: falha interna ou persistência indisponível.

Quando o equipamento não produz HMAC, use o proxy assinador. Não desative
assinatura fora de `Development` para contornar a rejeição.

## Push parado ou duplicado

1. Confira o IP remoto efetivo em `Push:Origins` e se há comando `queued` para
   o dispositivo vinculado ou sem destino.
2. Verifique a periodicidade do `GET /push`. Resposta `{}` indica ausência de
   comando elegível ou de vínculo único; `403` também pode indicar que o
   dispositivo alegado diverge do vínculo.
3. `reserved` indica reserva; `delivery_uncertain` indica resposta preparada.
   Nenhum dos dois confirma execução. Confira o cabeçalho
   `X-ControlID-Command-Id` para correlacionar o `POST /result`.
4. Diante de `409`, confira origem, ID, estado e divergência de resultado. Uma
   chave idempotente não confirma um comando no lugar de `command_id`.
5. Concilie o estado no equipamento antes de autorizar qualquer reenvio físico.

Consulte [push-implementation.md](../integracao-controlid/push-implementation.md) para estados, concorrência e segurança.

Ao conciliar com a listagem de logs de acesso, use o período em UTC. A data
final inclui o dia inteiro em UTC; não compare esse limite diretamente com a
meia-noite local do equipamento.

## Modo on-line entra em contingência

Em Pro/Enterprise, três falhas de comunicação consecutivas podem levar o terminal
à contingência, conforme a documentação oficial e o valor configurado. O banco
local do equipamento precisa estar atualizado para autorizar com segurança.

1. Corrija a disponibilidade do servidor e da rota de retorno.
2. Garanta resposta HTTP de sucesso a `/device_is_alive.fcgi`.
3. Confirme a notificação de mudança de modo pelo Monitor.
4. Releia `online`, `local_identification` e `server_id`.
5. Reconcilie acessos ocorridos em contingência.

Siga [equipment-contingency-runbook.md](equipment-contingency-runbook.md) para continuidade física.

## Resposta inesperada ou JSON inválido

- Preserve status, tipo de mídia sem parâmetros, tamanho e identificador de correlação.
- Se a sonda falhar com HTTP 200, confira se o equipamento ou um intermediário
  declarou a resposta JSON como `application/octet-stream`. Não copie o corpo
  para o relatório. Após falha no login, verifique em bancada se ficou uma
  sessão aberta: a sonda não usa tokens de respostas binárias.
- Não cole corpo completo se ele contiver usuário, cartão, foto ou biometria.
- Compare o modelo/firmware com [device-compatibility-matrix.md](../integracao-controlid/device-compatibility-matrix.md).
- Valide o endpoint no catálogo local e na documentação oficial vigente.
- Registre como divergência de contrato; não invente campo ou conversão silenciosa.
- O invocador mantém resposta bruta quando possível, mas consumidores de JSON
  devem tratar documento nulo.

## Ação física retorna sucesso, mas nada acontece

1. Confirme se o produto usa `door`, `catra` ou `sec_box`.
2. Verifique número de porta, sentido, relé, SecBox e tempo configurado.
3. Confirme licença, modo e firmware.
4. Observe sensor/relé e evento de Monitor, não apenas HTTP 2xx.
5. Se a PoC não confirmar o comando, verifique se o intertravamento informou
   `denied` para alguma ação. Consulte o estado da saída antes de
   qualquer nova tentativa. Uma perda de resposta pode ocorrer após o acionamento.
6. Revise cabeamento e alimentação com responsável físico.
7. Não repita indiscriminadamente; uma segunda execução pode liberar acesso.

## Verificações da PoC

```powershell
dotnet build .\Integracao.ControlID.PoC.sln --no-restore -v:minimal
dotnet test .\tests\Integracao.ControlID.PoC.Tests\Integracao.ControlID.PoC.Tests.csproj --no-build -v:minimal
dotnet test .\tests\Integracao.ControlID.PoC.E2E\Integracao.ControlID.PoC.E2E.csproj --no-build -v:minimal
powershell -ExecutionPolicy Bypass -File .\tools\contract-controlid-stub.ps1
powershell -ExecutionPolicy Bypass -File .\tools\observability-check.ps1 -OfflineValidateOnly
powershell -ExecutionPolicy Bypass -File .\tools\scan-secrets.ps1
```

## Evidência para escalonamento

Registre somente:

- data, fuso, ambiente e commit;
- modelo, firmware e classe de licença, com serial pseudonimizado;
- endpoint/método e finalidade;
- status HTTP, duração, tamanho e `X-Correlation-ID`;
- direção do fluxo e topologia;
- resultado das verificações de saúde e do contrato seguro;
- hipótese, ações tentadas e resultado;
- localização restrita da evidência detalhada.

Não registre senha, chave, `session`, cabeçalho de autorização, carga útil integral,
foto, template biométrico, cartão ou QR Code. Incidentes seguem
[incident-response-and-dr.md](incident-response-and-dr.md).

## Navegação documental

- [Voltar ao índice deste domínio](README.md).
- [Abrir a central de documentação](../README.md).
