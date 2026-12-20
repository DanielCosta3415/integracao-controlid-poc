# Push: implementação na PoC

> **Referência** · Público: desenvolvimento, QA e operação · Responsável: Engenharia · Última validação: 2026-08-12.

Este documento explica como a funcionalidade Push foi implementada dentro da PoC de integração com a API de controle de acesso da Control iD.

Na PoC, Push representa o fluxo em que o equipamento consulta a aplicação para buscar comandos pendentes e depois devolve o resultado da execução. Isso é diferente do Monitor, em que o equipamento envia notificações diretamente para a PoC.

## Visão geral

O Push foi implementado como uma fila persistida em SQLite.

O ciclo principal é:

```text
Usuário enfileira comando na PoC
  -> comando fica com status queued
  -> equipamento chama GET /push a partir de uma origem vinculada
  -> PoC reserva o comando e registra delivery_uncertain antes de responder
  -> equipamento executa comando
  -> equipamento chama POST /result
  -> PoC confirma o resultado associado como completed ou failed
```

A tela operacional principal é `PushCenter`.

## Arquivos envolvidos

| Arquivo | Papel na funcionalidade |
| --- | --- |
| `Controllers/PushCenterController.cs` | Adapta a central web e os endpoints oficiais servidos pela PoC para HTTP/MVC. |
| `Controllers/PushController.cs` | Mantém rotas legadas, redirecionamentos e recebimento antigo em `POST /Push/Receive`. |
| `Services/Push/PushCommandWorkflowService.cs` | Centraliza regras de fila, status, parsing legado, entrega e registro de resultado. |
| `Services/Push/PushCommandStatuses.cs` | Define os status persistidos usados pelo fluxo Push. |
| `Models/Database/PushCommandLocal.cs` | Entidade persistida na tabela `PushCommands`. |
| `Models/ControlIDApi/PushCommand.cs` | Modelo de API para representar comando/evento Push. |
| `Services/Database/PushCommandRepository.cs` | Repositório responsável por inserir, consultar, atualizar e remover comandos Push. |
| `ViewModels/Push/PushQueueCommandViewModel.cs` | Campos usados para enfileirar um novo comando. |
| `ViewModels/Push/PushEventListViewModel.cs` | Dados da listagem da central Push. |
| `ViewModels/Push/PushEventViewModel.cs` | Dados de detalhe de um comando/evento Push. |
| `Views/PushCenter/Index.cshtml` | Tela de criação de comando e histórico da fila. |
| `Views/PushCenter/Details.cshtml` | Tela de inspeção de payload e JSON bruto. |
| `Services/ControlIDApi/OfficialApiCatalogService.cs` | Cataloga `GET /push`, `POST /result` e endpoints relacionados a Push. |

## Relações entre as classes do Push

```mermaid
classDiagram
    class PushCenterController {
        +Index()
        +Queue(model)
        +Poll(deviceId, legacyDeviceId)
        +Result(commandId)
        +Clear(confirmationPhrase)
        +Purge(retentionDays, confirmationPhrase)
    }
    class PushController {
        +Receive()
        +Clear(confirmationPhrase)
    }
    class PushCommandWorkflowService {
        +QueueAsync(model)
        +QueueOnceAsync(model, commandId)
        +DeliverNextAsync(deviceId)
        +StoreResultAsync(commandId, body, deviceId, userId, status, eventId)
        +StoreLegacyEventAsync(body, eventId, origin)
        +ClearAsync()
        +PurgeOlderThanAsync(cutoffUtc)
    }
    class PushCommandRepository {
        +AddPushCommandAsync(command)
        +ClaimNextPendingCommandForDeliveryAsync(deviceId)
        +MarkDeliveryUncertainAsync(id, deviceId)
        +ConfirmResultAsync(id, deviceId, status, result)
    }
    class PushIdempotencyKeyResolver {
        +TryResolve(request, endpoint, origin, eventId)
    }
    class PushCommandStatuses {
        <<static>>
        +Queued
        +Reserved
        +DeliveryUncertain
        +Completed
        +Failed
        +Received
    }
    class PushCommandLocal {
        +Guid CommandId
        +string Status
        +string Payload
        +string DeviceId
        +DateTime CreatedAt
        +DateTime UpdatedAt
    }
    class PushQueueCommandViewModel
    class CallbackRequestBodyReader
    class CallbackSecurityEvaluator
    class CallbackSignatureValidator

    PushCenterController --> PushCommandWorkflowService
    PushCenterController --> PushIdempotencyKeyResolver
    PushCenterController --> CallbackRequestBodyReader
    PushCenterController --> CallbackSecurityEvaluator
    PushCenterController --> CallbackSignatureValidator
    PushController --> PushCommandWorkflowService
    PushController --> CallbackRequestBodyReader
    PushController --> CallbackSecurityEvaluator
    PushController --> CallbackSignatureValidator
    PushCommandWorkflowService --> PushCommandRepository
    PushCommandWorkflowService --> PushCommandStatuses
    PushCommandWorkflowService --> PushCommandLocal
    PushCommandWorkflowService --> PushQueueCommandViewModel
    PushCommandRepository --> PushCommandLocal
```

Os controllers adaptam HTTP e autorização; as regras de status, JSON,
idempotência e persistência ficam no workflow e no repositório. As rotas anônimas
continuam protegidas pelos controles próprios de ingresso.

## Endpoints implementados

### Central web

| Rota | Controller | Finalidade |
| --- | --- | --- |
| `GET /PushCenter` | `PushCenterController.Index` | Lista comandos/eventos e exibe formulário para enfileirar comando. |
| `GET /PushCenter/Details/{id}` | `PushCenterController.Details` | Exibe payload, JSON bruto e metadados de um item. |
| `POST /PushCenter/Queue` | `PushCenterController.Queue` | Cria comando pendente para o equipamento consumir. |
| `POST /PushCenter/Clear` | `PushCenterController.Clear` | Limpa a fila persistida. |

### Endpoints oficiais servidos pela PoC

| Rota | Controller | Finalidade |
| --- | --- | --- |
| `GET /push` | `PushCenterController.Poll` | Entrega o próximo comando pendente para um equipamento. |
| `POST /result` | `PushCenterController.Result` | Recebe o resultado de execução de um comando Push. |

Essas rotas aparecem no catálogo oficial como:

| ID no catálogo | Rota | Descrição |
| --- | --- | --- |
| `push-poll` | `GET /push` | Endpoint servido pela PoC para o equipamento buscar comandos pendentes. |
| `push-result` | `POST /result` | Endpoint servido pela PoC para o equipamento devolver o resultado. |
| `change-idcloud-code` | `/change_idcloud_code.fcgi` | Endpoint oficial relacionado a Push/iDCloud, invocado no equipamento. |

### Rotas legadas

`PushController` mantém compatibilidade com rotas antigas:

| Rota | Comportamento |
| --- | --- |
| `GET /Push` | Redireciona para `PushCenter/Index`. |
| `GET /Push/Details/{id}` | Redireciona para `PushCenter/Details/{id}`. |
| `POST /Push/Receive` | Recebe um evento Push legado, tenta interpretar JSON e persiste como item recebido. |
| `POST /Push/Clear` | Limpa comandos e redireciona para a central. |

## Como um comando é enfileirado

O usuário preenche o formulário da central com:

| Campo | Origem |
| --- | --- |
| `DeviceId` | Dispositivo de destino. |
| `CommandType` | Tipo lógico do comando. |
| `UserId` | Usuário relacionado, opcional. O campo vazio ou omitido é persistido como texto vazio. |

O resumo da Central Push conta os registros exibidos, não todo o banco.
“Na fila” corresponde a `queued`; “Entrega incerta” corresponde a
`delivery_uncertain` e não comprova execução. Os estados históricos
`pending` e `delivered` aparecem separadamente. “Atualizar” recarrega a
tela sem alterar registros; a limpeza exige confirmação própria.
| `Payload` | JSON que será entregue ao equipamento. |

`PushCenterController.Queue` valida o `ModelState` e usa a referência aleatória
do formulário validado como identificador da intenção. Não aceita um ID
escolhido pelo operador. `PushCommandWorkflowService.QueueOnceAsync` valida o
JSON e cria um `PushCommandLocal` com:

```text
Status = queued
RawJson = push-queue:v2
Payload = Payload
CreatedAt = DateTime.UtcNow
CommandId = referência validada do formulário
```

O método `PushCommandRepository.TryInsertOnceAsync` usa a chave primária do
SQLite para impedir uma segunda inserção, mesmo se a primeira gravação
terminar antes de a sessão web ser salva. O conflito local retorna HTTP 409,
sem substituir o destino, a carga ou o resultado. A chamada programática
`QueueAsync` sem referência continua gerando um ID por chamada.

A proteção no banco exige a mesma referência, a mesma base e a existência
do registro. Um formulário novo representa outra decisão. Após uma
interrupção, consulte o histórico antes de enfileirar novamente. A chave
não comprova entrega nem substitui a validação de origem do equipamento.

## Como o equipamento busca comandos

O equipamento chama:

```text
GET /push?device_id=<id-do-equipamento>
```

A PoC também aceita o parâmetro legado:

```text
GET /push?deviceid=<id-do-equipamento>
```

Configure a associação de IP remoto a dispositivo no servidor, por exemplo:

```json
{
  "Push": {
    "Origins": [
      { "RemoteIp": "192.0.2.10", "DeviceId": "device-1" }
    ]
  }
}
```

Use um IP distinto por dispositivo e um vínculo único por `DeviceId`. O vínculo
usa o IP remoto efetivo da conexão; em topologias com proxy, verifique o IP que a
PoC realmente recebe. Não use apenas a query para identificar o equipamento.
`device_id` e `deviceid` são opcionais; valores vazios, repetidos ou conflitantes
geram `400`, e uma alegação diferente do vínculo gera `403`. Sem vínculo único,
o poll aceito pelos controles de ingresso responde `{}` sem consumir a fila.

Entre os comandos `queued` da fila atual, concorrem os destinados ao equipamento
vinculado e os sem destino. A ordem é por `CreatedAt`, com desempate por
`CommandId`. A atualização condicional reserva um comando como `reserved` e
grava o destino efetivo, inclusive para comando sem destino original. Em seguida,
a PoC grava `delivery_uncertain` e responde com o `Payload` JSON, o cabeçalho
`X-ControlID-Command-Id` e `Cache-Control: no-store`. Isso não comprova recebimento.

Se não houver comando, a PoC retorna:

```json
{}
```

## Como o resultado é recebido

Depois de executar o comando, o equipamento pode chamar:

```text
POST /result?command_id=<guid>
```

O corpo da requisição é lido como texto bruto.

O fluxo de `PushCenterController.Result` é:

1. Após os controles de ingresso e a leitura limitada do corpo, validar os
   identificadores, a origem e o status. Status ausente, vazio, `completed` ou
   `success` vira `completed`; `failed`, `error` ou `fail` vira `failed`.
   Outro valor gera `400`.
2. Com `command_id`, aceitar apenas um comando da fila atual em
   `delivery_uncertain`, da mesma origem vinculada. O resultado é armazenado
   separadamente do payload original. Repetir o mesmo status normalizado e corpo
   após a conclusão retorna `200`; ID desconhecido, estado incompatível, origem
   não associada ou resultado divergente geram `409`. Alegação de dispositivo
   diferente da origem vinculada gera `403`.
3. Sem `command_id`, registrar um resultado avulso; ele nunca confirma a entrega
   de um comando. Com chave idempotente válida, repetir o mesmo evento não altera
   o registro; conteúdo divergente gera `409`. Sem chave, cada aceite cria registro.

`Idempotency-Key` ou `idempotency_key` exige origem vinculada. A chave deve ter
até 128 caracteres, sem caracteres de controle, não pode ser vazia ou repetida
e, se vier nos dois lugares, deve coincidir. Seu escopo é a rota de ingresso e a
origem; ela identifica eventos, não substitui `command_id`.

Exemplo:

```text
POST /result?command_id=00000000-0000-0000-0000-000000000001&status=completed
```

## Sequência ponta a ponta

```mermaid
sequenceDiagram
    actor Admin as Administrador
    participant UI as PushCenter MVC
    participant Workflow as PushCommandWorkflowService
    participant Repo as PushCommandRepository
    participant DB as SQLite
    participant Device as Equipamento Control iD
    participant Security as Segurança de ingresso

    Admin->>UI: Enfileira payload JSON e destino
    UI->>Workflow: QueueOnceAsync(model, commandId)
    Workflow->>Workflow: Valida JSON e cria command_id
    Workflow->>Repo: Persiste status queued
    Repo->>DB: INSERT transacional
    DB-->>UI: Comando confirmado

    Device->>Security: GET /push com controles de origem
    Security->>UI: Requisição permitida
    UI->>Workflow: DeliverNextAsync com origem vinculada
    Workflow->>Repo: Reserva atômica do próximo queued
    Repo->>DB: UPDATE queued para reserved
    alt Comando elegível
        Repo->>DB: UPDATE reserved para delivery_uncertain
        UI-->>Device: Payload JSON e identificador após commit
        Device->>Device: Executa o comando
        Device->>Security: POST /result com command_id
        Security->>UI: Corpo limitado e autenticado
        UI->>Workflow: StoreResultAsync(...)
        Workflow->>Repo: Atualiza o mesmo registro
        Repo->>DB: UPDATE status, resultado separado e UpdatedAt
        DB-->>Device: 200 somente após persistência
    else Fila vazia
        DB-->>Device: Retorna objeto JSON vazio
    end
```

Uma interrupção pode deixar a reserva em `reserved` ou a resposta preparada em
`delivery_uncertain`. Não há reenfileiramento automático: concilie o estado
com o equipamento antes de decidir um reenvio.

## Persistência local

Os comandos ficam na tabela `PushCommands`.

As migrações versionadas do EF Core criam e evoluem a tabela quando são aplicadas, seja na inicialização configurada, seja no modo exclusivo de migração:

```text
PushCommands(
  CommandId,
  ReceivedAt,
  CommandType,
  RawJson,
  Status,
  Payload,
  DeviceId,
  UserId,
  CreatedAt,
  UpdatedAt
)
```

Campos principais:

| Campo | Uso |
| --- | --- |
| `CommandId` | Identificador GUID do comando/evento. |
| `ReceivedAt` | Data/hora de recebimento ou registro. |
| `CommandType` | Tipo do comando, por exemplo `custom`, `result` ou tipo enviado no evento legado. |
| `RawJson` | Marcador interno da fila atual e, após o resultado associado, também o corpo da resposta; no legado pode guardar o envelope bruto. |
| `Status` | Estado operacional do item. |
| `Payload` | Comando original, ou conteúdo recebido quando o registro é avulso ou legado. |
| `DeviceId` | Dispositivo alvo ou origem. |
| `UserId` | Usuário relacionado, quando houver. |
| `CreatedAt` | Data/hora de criação local. |
| `UpdatedAt` | Data/hora da última atualização. |

## Estados usados pela PoC

| Status | Quando aparece |
| --- | --- |
| `queued` | Comando da fila atual aguardando reserva. |
| `reserved` | Reserva persistida para um equipamento. |
| `delivery_uncertain` | Resposta preparada; recebimento e execução não confirmados. |
| `completed` | Resultado de sucesso aceito. |
| `failed` | Resultado de falha aceito. |
| `received` | Evento recebido pela rota legada `POST /Push/Receive`. |
| `pending`, `delivered` e outros valores antigos | Histórico; não são convertidos nem retomados automaticamente como comandos da fila atual. |

## Recebimento legado em `/Push/Receive`

A rota `POST /Push/Receive` aceita um corpo bruto e tenta interpretar alguns campos JSON:

| Campo tentado | Uso |
| --- | --- |
| `command_type`, `type` ou `event` | Define `CommandType`. |
| `status` | Não altera o estado local `received`. |
| `device_id` ou `deviceid` | Metadado usado quando não há vínculo de origem. |
| `user_id` ou `userid` | Define `UserId`. |
| `payload` ou `data` | Define `Payload`. |

Com origem vinculada e chave idempotente válida, a PoC aceita a repetição do
mesmo evento sem sobrescrevê-lo. Uma repetição divergente retorna `409`.

Se o corpo não for um objeto JSON, a PoC o salva como evento opaco
`legacy_push_event` em `received`, nunca como comando de fila.

## Relação com Monitor

Push e Monitor compartilham a área de observabilidade da PoC, mas não usam a mesma tabela.

| Funcionalidade | Tabela | Direção principal |
| --- | --- | --- |
| Monitor | `MonitorEvents` | Equipamento envia eventos para a PoC. |
| Push | `PushCommands` | Equipamento busca comandos na PoC e devolve resultado. |

Essa separação deixa mais claro o ciclo de vida:

| Monitor | Push |
| --- | --- |
| Evento recebido e registrado. | Comando criado, entregue e finalizado. |
| Foco em callbacks/notificações. | Foco em fila de comandos. |
| UI principal: `OfficialEvents`. | UI principal: `PushCenter`. |

## Segurança e considerações operacionais

Os endpoints oficiais servidos pela PoC (`GET /push` e `POST /result`) e o endpoint legado `POST /Push/Receive` passam por `CallbackSecurityEvaluator`.

A mesma configuração de ingress usada por callbacks também vale para Push:

| Opção | Efeito no Push |
| --- | --- |
| `CallbackSecurity:MaxBodyBytes` | Rejeita chamadas com `Content-Length` acima do limite configurado. |
| `CallbackSecurity:AllowedRemoteIps` | Restringe os IPs que podem consultar `/push`, enviar `/result` ou chamar `/Push/Receive`. |
| `CallbackSecurity:AllowLoopback` | Mantém validação local/stub possível mesmo com lista de IPs restrita. |
| `CallbackSecurity:RequireSharedKey` | Exige o header configurado em `SharedKeyHeaderName`. |
| `CallbackSecurity:SharedKeyHeaderName` | Define o nome do header, por padrão `X-ControlID-Callback-Key`. |
| `CallbackSecurity:RequireSignedRequests` | Exige assinatura HMAC validada depois da leitura limitada do corpo. |
| `CallbackSecurity:SignatureHeaderName`, `TimestampHeaderName`, `NonceHeaderName` | Definem os cabeçalhos de assinatura, carimbo de data e hora e nonce. |
| `CallbackSecurity:RateLimit:PermitLimit` | Limita chamadas de callbacks/push por IP remoto. |
| `CallbackSecurity:RateLimit:WindowSeconds` | Define a janela do rate limit dos ingressos. |

O endpoint legado `POST /Push/Receive` também limita o corpo lido a aproximadamente 1 MB. A limpeza manual da fila persistida exige confirmação textual na UI para evitar perda acidental de histórico local.

`POST /result` e `POST /Push/Receive` usam o mesmo leitor limitado dos callbacks (`CallbackRequestBodyReader`), portanto o limite configurado em `CallbackSecurity:MaxBodyBytes` vale mesmo quando a requisição chega sem `Content-Length`.

Para uso fora de PoC, continue recomendando:

- habilitar `RequireSharedKey=true` e `RequireSignedRequests=true`, provisionando `SharedKey` fora do repositório;
- restringir IPs de origem;
- usar HTTPS em uma URL acessível pelo equipamento;
- registrar tentativa de polling e resultados com mais metadados;
- monitorar a concorrência entre consultas simultâneas se a persistência ou a topologia mudar.

## Cobertura de testes

No estado atual, a funcionalidade Push é validada por smoke tests locais e por testes unitários dedicados para `PushCommandWorkflowService`, `PushCenterController`, `PushController` e `PushCommandRepository`.

A suíte cobre:

| Cenário | Cobertura |
| --- | --- |
| Enfileirar comando válido | Cria item `queued`. |
| Enfileirar payload inválido | Rejeita antes de persistir. |
| Poll de origem vinculada com comando elegível | Retorna payload e registra `delivery_uncertain`. |
| Resultado sem `command_id` | Cria registro avulso `result`; com chave válida, só a repetição equivalente é aceita. |
| Evento legado inválido | Persiste corpo bruto como `legacy_push_event` com status `received`. |
| Evento legado JSON estruturado | Extrai metadados e payload sem aceitar estado informado pelo remetente. |
| Segurança de ingress | Rejeita requisição sem shared key quando obrigatória. |

## Limitações atuais

| Ponto | Observação |
| --- | --- |
| Equipamento real | O ciclo completo depende de um dispositivo consultando `GET /push` e enviando `POST /result`. |
| Autenticação dos endpoints Push | Usa `CallbackSecurityEvaluator`; a robustez depende de configurar shared key/IPs em ambientes expostos. |
| Status padronizados | Confirme os valores usados pelo firmware antes de ativar o fluxo; status fora do contrato são rejeitados. |
| Concorrência | A reserva condicional no SQLite evita entrega duplicada. O [ensaio com dois processos locais](../dados/data-model-and-recovery.md#disputa-entre-dois-servidores-locais) cobre consultas e confirmações concorrentes. Outra persistência ou topologia exige nova validação. |

## Máquina de estados

```mermaid
stateDiagram-v2
    [*] --> queued: comando enfileirado
    queued --> reserved: GET /push reserva atomicamente
    reserved --> delivery_uncertain: resposta preparada
    delivery_uncertain --> completed: POST /result confirma sucesso
    delivery_uncertain --> failed: POST /result informa falha
    completed --> completed: repetição idempotente
    failed --> failed: repetição idempotente
```

O diagrama representa comandos da fila atual, não resultados avulsos nem eventos
legados. O expurgo por idade usa `UpdatedAt` ou, na ausência, `ReceivedAt`, e
alcança apenas `completed`, `failed` e `received`. Limpeza integral é uma ação
administrativa distinta e exige confirmação.

## Recuperação operacional

| Sintoma | Verificação | Ação segura |
| --- | --- | --- |
| Poll retorna vazio | Vínculo em `Push:Origins`, fila `queued` e segurança do ingresso | Corrigir contexto; não duplicar comando manualmente |
| Mesmo comando aparece duas vezes | Chave idempotente e transação de claim | Interromper produtor e preservar evidência |
| Resultado não atualiza | `command_id`, body limite e commit SQLite | Reprocessar apenas a resposta idempotente |
| Comando fica `reserved` ou `delivery_uncertain` | Conectividade e execução física | Conciliar com o equipamento antes de qualquer reenvio |
| Banco falha | Readiness, permissões e espaço | Restaurar persistência; não responder falso ACK |

Após recuperação, execute o contrato com stub, confira métricas de fila e registre
correlation ID, command ID e decisão de reenvio sem payload sensível.

## Contrato de estados

| Estado canônico local | Origem | Significado |
| --- | --- | --- |
| `queued` | Enfileiramento | Disponível para reserva pelo equipamento vinculado |
| `reserved` | Poll elegível | Destino fixado; resposta ainda não preparada |
| `delivery_uncertain` | Preparação da resposta | Execução ainda não confirmada |
| `completed` / `failed` | Resultado aceito | Estado terminal; apenas repetição equivalente é aceita |
| `received` | Recebimento legado | Evento legado persistido sem ciclo de fila moderno |

Na atualização, inventarie os dispositivos e proxies que consultam ou enviam
resultados. Confirme o vínculo pelo IP efetivo e o uso de `command_id` e dos
status aceitos. Concilie os registros históricos antes de qualquer reemissão;
o estado antigo por si só não comprova a execução física.

## Navegação documental

- [Voltar ao índice deste domínio](README.md).
- [Abrir a central de documentação](../README.md).
