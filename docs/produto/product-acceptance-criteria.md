# Critérios de aceite, requisitos e rastreabilidade

> **Referência** · Público: produto, QA e desenvolvimento · Responsável: Produto · Última validação: 2026-08-12.

Este documento transforma o mapeamento de produto, os fluxos críticos e as regras observadas no código em critérios de aceite objetivos e rastreáveis.

Escopo: PoC ASP.NET Core MVC para integração operacional com a Access API da Control iD. Este documento não cria regra de negócio nova; quando uma regra depende de equipamento real, licença, firmware ou decisão futura, ela é marcada como lacuna.

Fontes usadas: [README.md](../../README.md), [docs/integracao-controlid/monitor-implementation.md](../integracao-controlid/monitor-implementation.md), [docs/integracao-controlid/push-implementation.md](../integracao-controlid/push-implementation.md), [docs/integracao-controlid/operation-modes-implementation.md](../integracao-controlid/operation-modes-implementation.md), controllers MVC, serviços de integração, entidades locais e suíte `tests/Integracao.ControlID.PoC.Tests`.

## Atores e casos de uso

Esta visão funcional usa Mermaid para representar casos de uso de forma legível
no GitHub. As autorizações confiáveis continuam nos controllers e nas políticas;
uma ligação no desenho não substitui RBAC nem segurança máquina a máquina.

```mermaid
flowchart LR
    Visitor["Visitante sem conta"]
    Operator["Operador autenticado"]
    Admin["Administrador autenticado"]
    Device["Equipamento Control iD"]
    External["Sistema externo autorizado"]
    Maintainer["Mantenedor ou QA"]

    subgraph PoC["Casos de uso da PoC"]
        Bootstrap(["Cadastrar o primeiro administrador"])
        LocalAuth(["Entrar e sair da PoC"])
        Connect(["Conectar e autenticar no equipamento"])
        Diagnose(["Consultar painel, catálogo e diagnóstico"])
        ReadApi(["Executar consultas permitidas"])
        Administer(["Administrar objetos, configurações e hardware"])
        HighImpact(["Confirmar operação de alto impacto"])
        Push(["Gerenciar fila Push"])
        Ingress(["Receber callbacks, Monitor e resultados"])
        Privacy(["Consultar categorias do titular"])
        Validate(["Executar stub, testes e gates"])
    end

    Visitor --> Bootstrap
    Visitor --> LocalAuth
    Operator --> LocalAuth
    Operator --> Connect
    Operator --> Diagnose
    Operator --> ReadApi
    Admin --> LocalAuth
    Admin --> Connect
    Admin --> Diagnose
    Admin --> ReadApi
    Admin --> Administer
    Admin --> HighImpact
    Admin --> Push
    Admin --> Privacy
    Device --> Ingress
    External --> Ingress
    Maintainer --> Validate
    Maintainer --> Diagnose
```

O primeiro cadastro só fica disponível enquanto não existe conta local. Depois
dele, novos cadastros exigem administrador. `Operator` não recebe permissão para
escritas administrativas ou ações físicas apenas por conseguir navegar na PoC.

## Fluxos críticos e critérios de aceite

### F01 - Conexão, login e sessão

Critérios:

- AC-F01-01: Dado que não há dispositivo conectado, quando o usuário tenta autenticar no equipamento, então a PoC deve rejeitar a ação com mensagem funcional, e não deve criar sessão local.
- AC-F01-02: Dado que há dispositivo conectado, quando o login retorna sucesso e contém `session`, então a PoC deve armazenar a sessão ASP.NET e redirecionar para a tela inicial.
  Uma falha de gravação restrita ao aviso temporário não deve repetir a chamada
  ao equipamento nem desfazer o vínculo. O mesmo vale para a remoção do vínculo
  no logout. Verificação: `Persistent_feedback_write_failure_preserves_session_results_without_repeating_device_calls`.
- AC-F01-03: Se o login não devolver um objeto JSON, omitir ou repetir `session`, incluir `error` na raiz ou declarar conteúdo binário, a PoC deve exibir erro funcional e preservar o vínculo anterior sem expor tokens. Se o carregamento de mensagens temporárias falhar antes do envio, não deve iniciar o login remoto. Testes: `InvalidLoginResponse_RejectsNewTokensAndReusesOnlyThePreviousBinding` e `Login_unavailable_feedback_does_not_open_a_session_or_replace_the_binding`.
- AC-F01-04: Dada uma sessão vinculada à origem atual, quando o usuário solicita a validação, a PoC deve chamar `session-is-valid`. Apenas uma resposta afirmativa confirma a validade. O painel e a tela de sessão devem indicar sessão inativa ou ausente se faltar o vínculo ou se o protocolo, o host ou a porta efetiva divergirem. Omitir a porta padrão não muda a origem.
- AC-F01-05: Dada uma resposta negativa explícita à validação, a PoC deve descartar o token e seu vínculo, preservar o equipamento e a conta local e impedir nova consulta até a autenticação no equipamento. Se a resposta for inconclusiva ou a comunicação falhar, deve informar a falha sem confirmar validade nem apagar o token. Sem sessão, validar ou limpar deve gerar aviso sem chamada autenticada. Verificação: `DeviceValidation_DiscardsOnlyConfirmedExpiredSessions` e `DeviceSession_RequiresProtectedPostAndClearsOnlyTheLocalConnection`.
  No painel de modos, a rejeição explícita no POST deve impedir as duas leituras complementares e oferecer novo login. Apenas abrir o painel não deve remover o vínculo. Verificação: `ModeValidation_OnlyExplicitExpiryStopsFurtherDeviceRequests` e `DelayedExpiry_CannotOverwriteNewLogin_WhenAnotherWriteIsQueued`.
- AC-F01-06: Dado que o logout é acionado por navegação GET fora da própria origem, quando a requisição chega, então a PoC deve bloquear o logout e pedir confirmação pela interface.
  A mensagem deve aparecer uma vez, sem chamada ao dispositivo. Ao confirmar pelo formulário protegido, a PoC deve retirar o token local do equipamento mesmo em caso de falha, preservar a conta local e o endereço e informar se a resposta foi aceita. Repetir sem sessão não deve chamar o equipamento. Testes: `CrossSiteLogout_ShowsConfirmationAndPreservesDeviceSession` e `DeviceLogout_ReportsOutcomeAndNeverRetriesOrEndsLocalAccount`.
- AC-F01-07: Dada uma conexão com o equipamento, quando o usuário confirma a limpeza por POST com token antifalsificação válido, então a PoC remove endereço, token, origens de conexão e de sessão, nome, número de série e firmware, sem chamar o logout remoto nem encerrar a conta local. Uma segunda limpeza deve emitir um aviso. Sem o token antifalsificação, a operação deve retornar HTTP 400 e preservar a conexão.

### F02 - Catálogo e invocação da API oficial

Critérios:

- AC-F02-01: Dado que um endpoint oficial existe no catálogo, quando o usuário abre a tela técnica, então a PoC deve exibir método, rota, query/body esperados e exemplos quando disponíveis.
- AC-F02-02: Dado que o endpoint selecionado é servido pela própria PoC, como callback, monitor ou push, quando o usuário tenta invocá-lo pela tela técnica, então a PoC deve informar que ele é um endpoint de entrada local e não deve chamar o equipamento.
- AC-F02-03: Dado que a chamada oficial exige sessão, quando não há sessão Control iD ativa, então a PoC deve bloquear a invocação com mensagem segura.
- AC-F02-04: Dado que o corpo JSON informado é inválido, quando o usuário tenta invocar endpoint com corpo, então a PoC deve rejeitar a entrada antes de chamar o equipamento.
- AC-F02-05: Dado que a resposta oficial é binária ou não textual, quando a chamada retorna, então a PoC deve preservar os bytes para download sem conversão Base64 intermediária e não deve renderizá-los como texto inseguro.

- AC-F02-06: Dado que há uma conexão ativa, quando a consulta de um slot de logo falha, a tela deve indicar indisponibilidade sem oferecer a exclusão desse slot. Uma resposta bem-sucedida sem conteúdo indica um slot vazio. Se todas as consultas falharem, a tela deve orientar a verificação da conexão sem exibir o conteúdo das respostas.

### F03 - Objetos oficiais

Critérios:

- AC-F03-01: Dado que o usuário seleciona um objeto oficial, quando carrega exemplos, então a PoC deve manter o objeto selecionado e apresentar metadados do catálogo.
- AC-F03-02: Dado JSON válido em `load-objects`, `create-objects`, `create-or-modify-objects` ou `modify-objects`, quando há conexão ativa, então a PoC deve montar o payload oficial e chamar o equipamento.
- AC-F03-03: Dado JSON inválido em qualquer operação de objeto, quando o formulário é enviado, então a PoC deve exibir erro e não deve chamar o equipamento.
- AC-F03-04: Dado operação `destroy-objects`, quando a confirmação textual não corresponde a `DESTROY <objeto>`, então a PoC deve bloquear a chamada.
- AC-F03-05: Dado operação `destroy-objects` com JSON válido e confirmação correta, quando há conexão ativa, então a PoC pode chamar o equipamento e deve exibir a resposta oficial.
- AC-F03-06: Nas consultas de grupos, regras de acesso, cartões, dispositivos e QR Codes, um ID ausente ou nulo não equivale a zero. Grupos exigem ID positivo. As demais telas aceitam zero explícito. Sem correspondência, a consulta de detalhes retorna HTTP 404. A lista de dispositivos preserva registros sem ID válido para diagnóstico, mas não oferece ações para eles. As demais listas omitem esses registros.
- AC-F03-07: Se o objeto for desconhecido, faltarem valores obrigatórios ou o filtro de alteração ou exclusão estiver vazio ou indicar outro objeto, a PoC deve informar o erro sem enviar a operação, mesmo com confirmação textual válida.

### F04 - Operações administrativas de alto impacto

Critérios:

- AC-F04-01: Dado ação de reboot, modo update, remoção de admins, reset de fábrica, alteração de rede ou destroy de objeto, quando a confirmação textual está ausente ou incorreta, então a PoC deve bloquear a chamada e preservar o estado remoto.
- AC-F04-02: Dado confirmação correta e conexão ativa, quando o usuário executa uma operação administrativa, então a PoC deve chamar o endpoint oficial correspondente e exibir sucesso ou erro sanitizado.
- AC-F04-03: Dado alteração de rede aplicada com sucesso, quando IP/porta podem mudar, então a mensagem deve orientar reconexão.
- AC-F04-04: Dado reset de fábrica, quando `keepNetworkInfo` é informado, então a PoC deve enviar esse valor ao endpoint oficial sem inferir outro comportamento.

### Atividade de operação de alto impacto

```mermaid
flowchart TD
    Start(["Administrador solicita a operação"])
    Authorized{"Controller confirma papel Administrator?"}
    Phrase{"Frase esperada confere exatamente?"}
    Input{"Entrada e sessão são válidas?"}
    Snapshot["Registrar contexto mínimo e estado anterior quando disponível"]
    Invoke["Invocar uma única vez o endpoint oficial"]
    Success{"Resposta oficial indica sucesso?"}
    ReRead["Reler estado quando o contrato permitir"]
    Audit["Registrar resultado sanitizado e correlation ID"]
    Block["Bloquear sem chamar o equipamento"]
    Fail["Exibir erro seguro e preservar evidência"]
    End(["Fluxo encerrado"])

    Start --> Authorized
    Authorized -->|"Não"| Block
    Authorized -->|"Sim"| Phrase
    Phrase -->|"Não"| Block
    Phrase -->|"Sim"| Input
    Input -->|"Não"| Block
    Input -->|"Sim"| Snapshot
    Snapshot --> Invoke
    Invoke --> Success
    Success -->|"Sim"| ReRead
    Success -->|"Não ou incerto"| Fail
    ReRead --> Audit
    Fail --> Audit
    Block --> End
    Audit --> End
```

Não existe repetição automática genérica nesse fluxo. Se a resposta for incerta,
o operador deve conciliar o estado remoto antes de tentar novamente.

### F05 - Modos de operação Standalone, Pro e Enterprise

Critérios:

- AC-F05-01: Dado que há conexão ativa, quando a tela de modos abre, então a PoC deve ler `general.online`, `general.local_identification`, `online_client.server_id`, sessão e informações do sistema quando disponíveis.
- AC-F05-02: Dado `online=0` e `local_identification=1`, quando o estado é resolvido, então o modo deve ser apresentado como Standalone.
- AC-F05-03: Dado `online=1` e `local_identification=1`, quando o estado é resolvido, então o modo deve ser apresentado como Pro.
- AC-F05-04: Dado `online=1` e `local_identification=0`, quando o estado é resolvido, então o modo deve ser apresentado como Enterprise.
- AC-F05-05: Dado aplicação de Standalone, quando há sessão/conexão, então a PoC deve enviar `set-configuration` com `online=0` e `local_identification=1`.
- AC-F05-06: Dado aplicação de Pro ou Enterprise, quando não há `server_id` existente, então a PoC deve criar ou resolver o servidor online antes de enviar `set-configuration`.
- AC-F05-07: Dado upgrade de licença, quando senha/licença é enviada, então a PoC deve chamar o endpoint oficial de upgrade e exibir a resposta, sem garantir ativação real sem equipamento/licença compatível.

### F06 - Monitor, callbacks e eventos oficiais

Critérios:

- AC-F06-01: Dado callback com IP permitido, tamanho permitido, chave compartilhada válida e assinatura HMAC válida quando exigidas, quando o endpoint recebe a requisição, então a PoC deve persistir evento com `EventType`, `DeviceId`, `UserId`, `Payload` e status `received`, sem duplicar o corpo em `RawJson`.
- AC-F06-02: Dado shared key obrigatória ausente ou inválida, quando o callback chega, então a PoC deve rejeitar a requisição e não persistir evento.
- AC-F06-03: Dado payload acima de `CallbackSecurity:MaxBodyBytes`, quando o callback chega, então a PoC deve responder rejeição por tamanho e não persistir evento.
- AC-F06-04: Dado corpo binário ou imagem, quando o callback é aceito, então a PoC deve salvar o conteúdo em Base64.
- AC-F06-05: Dado limpeza de eventos, quando a confirmação textual não corresponde a `LIMPAR EVENTOS`, então a PoC deve bloquear a exclusão.
- AC-F06-06: Dado limpeza de eventos com confirmação correta, quando executada, então a PoC deve remover somente o histórico local de eventos.

### F07 - Push: fila, polling e resultado

Critérios:

- AC-F07-01: Dado payload JSON válido, quando o usuário enfileira comando no Push Center, então a PoC deve criar `PushCommandLocal` com status `queued`.
- AC-F07-02: Dado payload JSON inválido, quando o usuário tenta enfileirar comando, então a PoC deve rejeitar antes de persistir.
- AC-F07-03: Dado comando `queued` elegível e origem vinculada, quando o equipamento chama `GET /push`, então a PoC deve reservar o comando, marcar `delivery_uncertain` e retornar payload JSON e `X-ControlID-Command-Id`.
- AC-F07-04: Dada ausência de comando elegível ou de vínculo único, quando o poll válido passa pela segurança de ingresso, então a PoC deve retornar `{}` sem consumir a fila.
- AC-F07-05: Dado `POST /result` com `command_id` em `delivery_uncertain` e mesma origem, então a PoC deve preservar o payload original, gravar o resultado separado e atualizar estado e data; resultado não associável ou divergente retorna `409`.
- AC-F07-06: Dado `POST /result` sem `command_id`, quando o resultado chega, então a PoC deve criar registro do tipo `result` com status `completed` se nenhum status for informado.
- AC-F07-07: Dado evento legado em `POST /Push/Receive` com JSON inválido, quando o corpo é recebido, então a PoC deve persistir o corpo bruto como `legacy_push_event` com status `received`.
- AC-F07-08: Dado limpeza da fila Push, quando a confirmação textual não corresponde a `LIMPAR PUSH`, então a PoC deve bloquear a exclusão.
- AC-F07-09: Dado resultado avulso ou evento legado com chave idempotente e origem vinculada, quando rota, origem e chave são repetidas, então a PoC deve aceitar o evento equivalente sem alteração e rejeitar divergência com `409`.

### F08 - Privacidade, segurança de entrada e execução

Critérios:

- AC-F08-01: Dado ambiente diferente de `Development`, quando a aplicação inicia sem `AllowedHosts` explícito, então o startup deve falhar para evitar exposição ampla.
- AC-F08-02: Dado ambiente diferente de `Development`, quando a chave compartilhada ou a assinatura HMAC obrigatória não está configurada corretamente, então a inicialização deve falhar.
- AC-F08-03: Dado payload com dado pessoal ou sensível, quando for persistido em Monitor ou Push, então a PoC deve trata-lo como dado local sensível e não deve versionar exemplos reais.
- AC-F08-04: Dado log ou mensagem ao usuário, quando ocorre falha técnica, então a PoC deve preferir mensagem segura/sanitizada e registrar detalhe técnico apenas no log.
- AC-F08-05: Dado rajada de callbacks ou push acima do limite configurado, quando a origem excede `CallbackSecurity:RateLimit`, então a PoC deve responder `429` sem persistir novo payload.
- AC-F08-06: Dado um segredo acidental com padrão reconhecido, quando a CI executa, então o secret scan deve falhar antes da auditoria de release.

### F09 - Banco local e evolução do esquema

Critérios:

- AC-F09-01: Dado banco SQLite local inexistente, quando a aplicação inicia com `Database:ApplyMigrationsOnStartup=true` ou executa o modo exclusivo de migração, então as migrações devem criar o esquema local necessário.
- AC-F09-02: Dado banco SQLite local já existente da PoC, quando a migration inicial roda, então a criação idempotente deve preservar tabelas existentes.
- AC-F09-03: Dado alteração futura de schema, quando implementada, então deve haver migration versionada ou script SQL revisável.
- AC-F09-04: Dado tabelas `MonitorEvents` e `PushCommands`, quando armazenam payloads reais, então devem seguir a política de privacidade e retenção documentada.

## Requisitos rastreáveis

### REQ-001 - Conexão e sessão Control iD

- Descrição: permitir conexão operacional, login, validação e encerramento de sessão com o equipamento.
- Fonte/evidência: [README.md](../../README.md), `Controllers/AuthController.cs`, `Controllers/SessionController.cs`.
- Prioridade: Crítica.
- Fluxo associado: F01.
- Regra de negócio associada: endpoints autenticados dependem de dispositivo e sessão ativos.
- Critérios de aceite: AC-F01-01 a AC-F01-07.
- Dados válidos: endereço de dispositivo em sessão, credenciais informadas, resposta com `session`.
- Dados inválidos: ausência de dispositivo, resposta sem `session`, sessão expirada.
- Estados esperados: sem dispositivo, autenticado, sessão válida, sessão expirada, sessão limpa.
- Erros esperados: falha de login, resposta inesperada, falha de validação de sessão.
- Permissões esperadas: usuário local autenticado pode conectar e fazer
  login/logout oficial pelo `AuthController`; validação e limpeza administrativa
  pelo `SessionController` exigem o papel `Administrator`.
- Testes existentes: `AuthControllerTests.cs` e `SessionControllerTests.cs`.
- Testes ausentes: homologação com equipamento real para expiração e encerramento da sessão oficial.

### REQ-002 - Catálogo e invocação da API oficial

- Descrição: expor catálogo assistido de endpoints oficiais e invocação segura contra o equipamento.
- Fonte/evidência: `Controllers/OfficialApiController.cs`, [Services/ControlIDApi/README.md](../../Services/ControlIDApi/README.md), `Services/ControlIDApi/*`.
- Prioridade: Alta.
- Fluxo associado: F02.
- Regra de negócio associada: callbacks/push são servidos pela PoC e não devem ser invocados como chamada outbound ao equipamento.
- Critérios de aceite: AC-F02-01 a AC-F02-06.
- Dados válidos: endpoint catalogado, query/body compatíveis, sessão ativa.
- Dados inválidos: endpoint inexistente, JSON inválido, ausência de sessão.
- Estados esperados: endpoint selecionado, chamada pronta, resposta textual, resposta binária, erro sanitizado.
- Erros esperados: endpoint inválido, timeout, falha HTTP, payload inválido.
- Permissões esperadas: usuário local autenticado; a invocação oficial exige o papel `Administrator`.
- Testes existentes: `OfficialApiContractDocumentationServiceTests.cs`, `OfficialApiBinaryFileResultFactoryTests.cs`.
- Testes ausentes: integração/controller para bloqueio de endpoints servidos pela PoC, JSON inválido e ausência de sessão.

### REQ-003 - Operação de objetos oficiais

- Descrição: permitir CRUD técnico de objetos oficiais com validação de JSON e proteção para destruição.
- Fonte/evidência: `Controllers/OfficialObjectsController.cs`, `Views/OfficialObjects/Index.cshtml`, `Helpers/HighImpactOperationGuard.cs`.
- Prioridade: Alta.
- Fluxo associado: F03.
- Regra de negócio associada: `destroy-objects` exige confirmação `DESTROY <objeto>`.
- Critérios de aceite: AC-F03-01 a AC-F03-07.
- Dados válidos: objeto do catálogo, JSON de filtro/valores válido, confirmação correta para destroy.
- Dados inválidos: JSON inválido, objeto não selecionado, confirmação ausente/incorreta.
- Estados esperados: objeto selecionado, erro local, resposta oficial exibida.
- Erros esperados: JSON inválido, sem conexão, falha oficial.
- Permissões esperadas: usuário local autenticado; operações de escrita exigem o papel `Administrator`.
- Testes existentes: `HighImpactOperationGuardTests.cs` e `OfficialObjectsControllerTests.cs`.
- Testes ausentes: homologação de escrita e destruição com equipamento real em bancada controlada.

### REQ-004 - Operações administrativas de alto impacto

- Descrição: proteger reboot, rede, modo update, reset de fábrica, remoção de admins e limpezas locais contra ação acidental.
- Fonte/evidência: `Controllers/SystemController.cs`, `Controllers/OfficialEventsController.cs`, `Controllers/PushCenterController.cs`, `Helpers/HighImpactOperationGuard.cs`.
- Prioridade: Crítica.
- Fluxo associado: F04.
- Regra de negócio associada: operações destrutivas ou de alto impacto exigem frase de confirmação.
- Critérios de aceite: AC-F04-01 a AC-F04-04, AC-F06-05, AC-F07-08.
- Dados válidos: frase exata esperada, conexão/sessão quando aplicável.
- Dados inválidos: frase vazia, frase incorreta, sem conexão.
- Estados esperados: bloqueado por confirmação, executado, erro oficial, histórico local preservado ou limpo.
- Erros esperados: confirmação requerida, sem conexão, falha oficial.
- Permissões esperadas: usuário local com o papel `Administrator`.
- Testes existentes: `HighImpactOperationGuardTests.cs`, `SystemControllerTests.cs`, `OfficialEventsControllerTests.cs` e `PushCenterControllerTests.cs`.
- Testes ausentes: homologação das operações remotas em equipamento real, sem executá-las fora de bancada controlada.

### REQ-005 - Modos Standalone, Pro e Enterprise

- Descrição: detectar e aplicar perfis de operação do equipamento com base em configurações oficiais.
- Fonte/evidência: [docs/integracao-controlid/operation-modes-implementation.md](../integracao-controlid/operation-modes-implementation.md), `Controllers/OperationModesController.cs`, `Services/OperationModes/*`.
- Prioridade: Alta.
- Fluxo associado: F05.
- Regra de negócio associada: o modo é inferido por `general.online` + `general.local_identification`; a fonte de verdade é o equipamento.
- Critérios de aceite: AC-F05-01 a AC-F05-07.
- Dados válidos: `online` e `local_identification` como `0`/`1`, `server_id` existente ou dados para criação, senha de licença quando aplicável.
- Dados inválidos: combinação desconhecida, ausência de conexão, licença inválida, falha ao criar servidor online.
- Estados esperados: Standalone, Pro, Enterprise, desconhecido/indisponível, aplicado com resposta oficial.
- Erros esperados: falha de leitura, falha de sessão, falha ao aplicar modo, licença não aceita.
- Permissões esperadas: usuário local com o papel `Administrator`.
- Testes existentes: `OperationModesPayloadFactoryTests.cs`, `OperationModesProfileResolverTests.cs`.
- Testes ausentes: controller/integration tests com stub para transições, server_id e resposta oficial; E2E com equipamento real.

### REQ-006 - Monitor e callbacks

- Descrição: receber, validar, persistir e consultar eventos enviados pelo equipamento.
- Fonte/evidência: [docs/integracao-controlid/monitor-implementation.md](../integracao-controlid/monitor-implementation.md), `Controllers/OfficialCallbacksController.cs`, `Services/Callbacks/*`, `Services/Database/MonitorEventRepository.cs`.
- Prioridade: Crítica.
- Fluxo associado: F06.
- Regra de negócio associada: callbacks devem passar por validação de tamanho, IP, chave compartilhada e assinatura HMAC quando configuradas.
- Critérios de aceite: AC-F06-01 a AC-F06-06.
- Dados válidos: body textual/binário dentro do limite, IP permitido, shared key correta quando exigida.
- Dados inválidos: chave compartilhada ausente ou incorreta, assinatura inválida ou repetida, IP bloqueado e payload acima do limite.
- Estados esperados: `received`, rejeitado, persistido, limpo localmente.
- Erros esperados: `401/403` conforme política de segurança, `413` por tamanho, erro de persistência.
- Permissões esperadas: origem HTTP autorizada por IP, chave compartilhada e assinatura; usuário `Administrator` para consulta e limpeza.
- Testes existentes: `CallbackSecurityEvaluatorTests.cs`, `CallbackRequestBodyReaderTests.cs`, `CallbackIngressServiceTests.cs`, `OfficialEventsControllerTests.cs`.
- Testes ausentes: teste E2E com equipamento real e URL pública; testes de UI para listagem/detalhe.

### REQ-007 - Push

- Descrição: manter fila persistida para comandos buscados pelo equipamento e registrar resultados.
- Fonte/evidência: [docs/integracao-controlid/push-implementation.md](../integracao-controlid/push-implementation.md), `Controllers/PushCenterController.cs`, `Controllers/PushController.cs`, `Services/Database/PushCommandRepository.cs`.
- Prioridade: Crítica.
- Fluxo associado: F07.
- Regra de negócio associada: o vínculo `Push:Origins` complementa a segurança de ingresso dos callbacks; o poll não confirma a execução.
- Critérios de aceite: AC-F07-01 a AC-F07-09.
- Dados válidos: JSON de payload, `device_id`, `command_id` GUID, status opcional.
- Dados inválidos: JSON inválido na fila UI, shared key inválida quando exigida, payload acima do limite.
- Estados esperados: `queued`, `reserved`, `delivery_uncertain`, `completed`, `failed` e `received` para eventos legados. Estados históricos não voltam à fila automaticamente.
- Erros esperados: rejeição por segurança, erro de persistência, fila vazia retorna `{}`.
- Permissões esperadas: usuário `Administrator` para enfileirar ou limpar; origem HTTP autorizada para `/push`, `/result` e `/Push/Receive`.
- Testes existentes: `PushCenterControllerTests.cs`, `PushControllerTests.cs`, `PushCommandRepositoryTests.cs`, `PushIdempotencyKeyResolverTests.cs`.
- Testes ausentes: E2E com equipamento real e teste integrado em ambiente exposto controlado; a concorrência entre consultas simultâneas já é coberta por reivindicação atômica no SQLite e teste dedicado.

### REQ-008 - Privacidade, segurança e execução fora de desenvolvimento

- Descrição: impedir exposição acidental de callbacks/push e tratar payloads locais como dados sensíveis.
- Fonte/evidência: [README.md](../../README.md), [docs/seguranca-privacidade/privacy-and-data-retention.md](../seguranca-privacidade/privacy-and-data-retention.md), `Program.cs`, `Options/CallbackSecurityOptions.cs`.
- Prioridade: Crítica.
- Fluxo associado: F08.
- Regra de negócio associada: fora de `Development`, `AllowedHosts`, chave compartilhada, assinatura HMAC, OpenAPI desabilitado e lista de hosts permitidos do equipamento devem estar configurados com padrões seguros.
- Critérios de aceite: AC-F08-01 a AC-F08-04.
- Dados válidos: `AllowedHosts` explícito, chave compartilhada e assinatura obrigatórias, segredo fora do repositório, hosts e IPs permitidos quando aplicável, e OpenAPI desabilitado.
- Dados inválidos: wildcard em ambiente exposto, segredo ausente, payload real versionado.
- Estados esperados: startup permitido, startup bloqueado, callback aceito/rejeitado.
- Erros esperados: falha de configuração no startup, rejeição de ingress.
- Permissões esperadas: gestão de configuração por operador técnico; segredo nunca versionado.
- Testes existentes: testes de avaliação e assinatura de callbacks, contratos de segurança de inicialização e rate limit, auditoria NuGet, varredura de segredos na CI e DAST local com gate de severidade ZAP.
- Testes ausentes: homologação da configuração e repetição do DAST em um ambiente de staging controlado.

### REQ-009 - Banco local e esquema

- Descrição: manter schema local versionado e compatível com bancos SQLite da PoC.
- Fonte/evidência: [docs/dados/database-and-runtime-state.md](../dados/database-and-runtime-state.md), `Data/Migrations/*`, `Program.cs`.
- Prioridade: Alta.
- Fluxo associado: F09.
- Regra de negócio associada: alterações futuras de schema devem ser versionadas e revisáveis.
- Critérios de aceite: AC-F09-01 a AC-F09-04.
- Dados válidos: SQLite local, migrations EF Core, payloads locais persistidos.
- Dados inválidos: mudança de schema sem migration/script, exclusão sem plano de backup.
- Estados esperados: banco criado, banco existente preservado, migration registrada.
- Erros esperados: falha de acesso ao SQLite, schema incompatível pré-existente.
- Permissões esperadas: escrita local na área de trabalho; sem credencial de produção.
- Testes existentes: `SqliteTestDatabase.cs`, `PushCommandRepositoryTests.cs`, `CallbackIngressServiceTests.cs`, validação de script de migration.
- Testes ausentes: teste automatizado aplicando migration em banco legado parcial.

## Matriz de rastreabilidade

| Requisito | Fluxo | Código | Teste existente | Critérios | Risco | Mitigação |
| --- | --- | --- | --- | --- | --- | --- |
| REQ-001 | F01 | `HomeController`, `AuthController`, `SessionController` | `tests/Integracao.ControlID.PoC.Tests/Controllers/AuthControllerTests.cs`; `tests/Integracao.ControlID.PoC.Tests/Controllers/SessionControllerTests.cs`; `tests/Integracao.ControlID.PoC.Tests/Frontend/ConnectedApplicationTests.DeviceSession.cs`; `tests/Integracao.ControlID.PoC.Tests/Controllers/HomeConnectionTests.cs` | AC-F01-01 a AC-F01-07 | Sessão inválida liberar ação autenticada | Manter testes dos controladores e smoke com stub; homologar expiração no equipamento real |
| REQ-002 | F02 | `OfficialApiController`, `LogoController`, `Services/ControlIDApi/*` | `tests/Integracao.ControlID.PoC.Tests/Services/ControlIDApi/OfficialApiContractDocumentationServiceTests.cs`; `tests/Integracao.ControlID.PoC.Tests/Services/ControlIDApi/OfficialApiInvokerServiceTests.cs`; `tests/Integracao.ControlID.PoC.Tests/GuardianApi/LogoFlowTests.cs` | AC-F02-01 a AC-F02-06 | Chamar endpoint errado ou expor resposta insegura | Ampliar contrato por endpoint crítico e cobrir a orquestração do controlador |
| REQ-003 | F03 | `OfficialObjectsController`, `HighImpactOperationGuard` e controladores de cadastro | `tests/Integracao.ControlID.PoC.Tests/Controllers/OfficialObjectsControllerTests.cs`; `tests/Integracao.ControlID.PoC.Tests/Helpers/HighImpactOperationGuardTests.cs`; `tests/Integracao.ControlID.PoC.Tests/GuardianApi/RecordIdentityTests.cs`; `tests/Integracao.ControlID.PoC.Tests/Frontend/RazorComponentTests.Records.cs`; `tests/Integracao.ControlID.PoC.Tests/GuardianApi/OfficialObjectCoverageTests.cs` | AC-F03-01 a AC-F03-07 | Exibir ou excluir o registro errado | Validar a identidade, o JSON e a confirmação de exclusão |
| REQ-004 | F04 | `SystemController`, `OfficialEventsController`, `PushCenterController` | `tests/Integracao.ControlID.PoC.Tests/Controllers/SystemControllerTests.cs`; `tests/Integracao.ControlID.PoC.Tests/Controllers/OfficialEventsControllerTests.cs`; `tests/Integracao.ControlID.PoC.Tests/Controllers/PushCenterControllerTests.cs` | AC-F04-01 a AC-F04-04 | Reinicialização, restauração ou rede alterada por erro humano | Exigir frase de confirmação e manter testes por ação |
| REQ-005 | F05 | `OperationModesController`, `OperationModesPayloadFactory`, `OperationModesProfileResolver` | `tests/Integracao.ControlID.PoC.Tests/Services/OperationModes/OperationModesPayloadFactoryTests.cs`; `tests/Integracao.ControlID.PoC.Tests/Services/OperationModes/OperationModesProfileResolverTests.cs` | AC-F05-01 a AC-F05-07 | Aplicar modo incorreto no equipamento | Adicionar teste do controlador com stub e preservar roteiro manual por firmware |
| REQ-006 | F06 | `OfficialCallbacksController`, `CallbackIngressService`, `CallbackSecurityEvaluator`, `MonitorEventRepository` | `tests/Integracao.ControlID.PoC.Tests/Services/Callbacks/CallbackIngressServiceTests.cs`; `tests/Integracao.ControlID.PoC.Tests/Services/Callbacks/CallbackSecurityEvaluatorTests.cs`; `tests/Integracao.ControlID.PoC.Tests/Services/Callbacks/CallbackRequestBodyReaderTests.cs` | AC-F06-01 a AC-F06-06 | Persistir payload não autorizado ou perder evento crítico | Validar chave compartilhada, IP, assinatura, limite e fluxo integrado |
| REQ-007 | F07 | `PushCenterController`, `PushController`, `PushCommandRepository` | `tests/Integracao.ControlID.PoC.Tests/Controllers/PushControllerTests.cs`; `tests/Integracao.ControlID.PoC.Tests/Controllers/PushCenterControllerTests.cs`; `tests/Integracao.ControlID.PoC.Tests/Services/Database/PushCommandRepositoryTests.cs` | AC-F07-01 a AC-F07-09 | Entrega duplicada, payload inválido ou fila apagada | Manter testes de concorrência e homologar com equipamento real |
| REQ-008 | F08 | `Program.cs`, `CallbackSecurityOptions`, documentos de privacidade | `tests/Integracao.ControlID.PoC.Tests/Controllers/CallbackRateLimitingContractTests.cs`; `tests/Integracao.ControlID.PoC.Tests/Middlewares/SecurityHeadersMiddlewareTests.cs`; `tests/Integracao.ControlID.PoC.Tests/Helpers/PrivacyLogHelperTests.cs` | AC-F08-01 a AC-F08-06 | Exposição pública sem chave compartilhada ou vazamento de dados | Preservar testes de inicialização, limite de requisições, logs e revisão LGPD |
| REQ-009 | F09 | `Data/Migrations/*`, `IntegracaoControlIDContext`, `Program.cs` | `tests/Integracao.ControlID.PoC.Tests/Data/OperationalIndexMigrationTests.cs`; `tests/Integracao.ControlID.PoC.Tests/Services/Database/RepositoryFailureContractTests.cs` | AC-F09-01 a AC-F09-04 | Banco local incompatível ou esquema não rastreado | Manter migração idempotente e adicionar cenário de banco legado parcial |

## Definição de Preparado

Uma mudança só está pronta para implementação quando:

- o objetivo funcional está claro e vinculado a um requisito `REQ-*`;
- o fluxo afetado está identificado;
- critérios de aceite `AC-*` existem ou foram adicionados;
- dados válidos, inválidos e estados esperados estão conhecidos;
- dependências internas e externas estão mapeadas;
- impactos de API, banco, UI e docs foram avaliados;
- riscos de segurança, privacidade e operação foram classificados;
- comportamento ambíguo está marcado como lacuna, não como requisito fechado;
- testes existentes e testes ausentes estão listados.

## Definição de Pronto

Uma mudança só está concluída quando:

- código ou documentação foram implementados no escopo aprovado;
- requisitos e critérios de aceite associados foram atendidos;
- contratos públicos foram preservados ou versionados;
- testes relevantes foram criados ou ajustados;
- build, format, testes e auditorias aplicáveis foram executados;
- segurança de ingress, secrets e mensagens de erro foi avaliada;
- LGPD/privacidade e retenção local foram consideradas quando houver payload pessoal/sensível;
- documentação funcional e operacional foi atualizada;
- observabilidade/logs foram considerados para falhas relevantes;
- riscos residuais e testes não executados foram documentados;
- arquivos alterados foram listados no fechamento da tarefa.

## Critérios de aceite e validação externa

| Lacuna | Impacto | Prioridade | Recomendação |
| --- | --- | --- | --- |
| Autenticação e sessão sem homologação física | A suíte cobre os controllers, mas não comprova o comportamento de expiração no firmware real | Alta | Homologar login, expiração e logout em equipamento de bancada |
| Operações críticas sem homologação física | `SystemControllerTests` protege confirmações e chamadas simuladas, mas não valida efeitos no equipamento | Alta | Homologar reinicialização, rede, restauração de fábrica, recuperação e remoção de administradores em bancada controlada |
| Operation Modes sem teste de controller com stub | Payloads têm teste, mas orquestração pode regredir | Alta | Criar integração com stub para Standalone, Pro e Enterprise |
| Concorrência Push dependente do SQLite | A reivindicação atômica e os testes concorrentes cobrem a PoC local, mas não outro mecanismo de persistência | Baixa | Reavaliar o contrato se o banco ou a topologia de implantação mudar |
| Status de `/result` é livre | Relatórios podem ficar inconsistentes | Média | Definir enum/normalização se o produto exigir relatórios formais |
| RBAC sem homologação de identidade corporativa | Os papéis `Administrator` e `Operator` protegem a PoC local, mas não integram um provedor corporativo | Média | Definir federação de identidade somente se a PoC evoluir para uso produtivo |
| Retenção depende de acionamento operacional | O expurgo confirmado por período existe, mas não há agendamento automático | Alta | Definir responsável, periodicidade e evidência no ambiente operacional |
| Smoke/E2E dependente de equipamento real | Aceite final de integração depende de ambiente físico | Crítica | Bloquear release com `tools/test-readiness-gates.ps1 -RequireHardwareContract` e registrar modelo, firmware, licença, rede e URL pública |
| Secret scan automatizado com heurística local | Falsos negativos ainda são possíveis sem ferramenta externa dedicada | Média | Bloquear release ampliado com `-RequireExternalScanners`; revisar achados manualmente antes de produção |
| Observabilidade online | `/metrics` exige app rodando e credencial local de administrador | Alta | Bloquear release operacional com `-RunObservabilityOnline -RequireObservabilityMetrics` |
| FinOps/capacidade | Storage, logs, backups, build minutes e terceiros podem crescer sem budget | Alta | Bloquear release operacional com `-RequireFinOpsCapacity` ou `-ReleaseGate` e revisar [docs/operacao/finops-capacity.md](../operacao/finops-capacity.md) |
| Release sem exceções | Depende de container build, ambiente físico, credencial local, app rodando, FinOps/capacidade e ferramentas externas | Crítica | Usar `tools/test-readiness-gates.ps1 -ReleaseGate`; qualquer dependência ausente ou warning estrito deve falhar o gate |

## Estratégia de validação

Unitária:

- validar helpers de confirmação, sanitização e factories de payload;
- validar resolução de modos por combinações `online`/`local_identification`;
- validar segurança de callback por IP, shared key e tamanho;
- validar repositórios com SQLite em memória.

Integração:

- controller tests para login/sessão, objetos oficiais, operações administrativas e modos;
- testes de migration aplicando schema em banco vazio e banco legado parcial;
- testes de Push com polling e resultado usando repositório real em SQLite.

Contrato:

- snapshots ou asserts estruturados para endpoints catalogados em `OfficialApiCatalogService`;
- validar exemplos de payload documentados contra payloads gerados por factories;
- garantir que endpoints servidos pela PoC não sejam tratados como chamadas outbound.

E2E/smoke:

- manter `tools/smoke-localhost.ps1` com stub local para happy path e edge cases;
- adicionar smoke com shared key obrigatória;
- executar roteiro manual com equipamento real para callbacks, push e modos.

Manual guiada:

- validar conexão, login, sessão e logout;
- aplicar cada modo em bancada controlada;
- enviar callbacks reais e confirmar persistência;
- enfileirar Push, aguardar `GET /push` e validar `POST /result`;
- testar confirmações de alto impacto sem executar ação real sempre que possível;
- registrar modelo, firmware, IP, URL pública, licença e limitações observadas.

## Recomendações para próximas implementações/testes

1. Criar testes de controller para `OperationModesController` e ampliar os testes de integração dos fluxos oficiais restantes.
2. Validar a heurística do secret scan com amostras controladas antes de qualquer uso com credenciais reais.
3. Homologar os papéis locais e decidir se um provedor corporativo de identidade será necessário fora do laboratório.
4. Agendar operacionalmente o expurgo já disponível para `MonitorEvents` e `PushCommands`, com responsável e evidência.
5. Manter o smoke local com chave compartilhada, assinatura, callbacks oficiais e ciclo Push completo com stub.
6. Criar guia operacional de homologação física com equipamento real, incluindo versão de firmware, modo, rede e evidências esperadas.

## Estado verificável dos requisitos

| Requisito | Estado técnico | Evidência automatizada | Evidência externa ainda necessária | Responsável |
| --- | --- | --- | --- | --- |
| REQ-001 | Implementado | `AuthControllerTests`, `SessionControllerTests` e smoke | Login físico em firmware-alvo | Backend/QA |
| REQ-002 | Implementado | Testes de catálogo, invocador e contrato com stub | Variações reais da Access API | Integração |
| REQ-003 | Implementado com guardas | `OfficialObjectsControllerTests` e `HighImpactOperationGuardTests` | CRUD controlado em bancada | Integração/QA |
| REQ-004 | Implementado com RBAC | Testes de controllers e segurança | Aprovação operacional dos procedimentos | Product Owner |
| REQ-005 | Implementado na PoC | Testes de payload e resolução de perfil | Homologação por modelo, firmware e licença | Integração |
| REQ-006 | Implementado | Testes de callback, HMAC e repositório | Callback real e URL alcançável | Integração/AppSec |
| REQ-007 | Implementado | Testes de workflow, idempotência, concorrência e stub | Ciclo físico completo | Integração/Operação |
| REQ-008 | Implementado tecnicamente | Testes de segurança, privacidade e startup | Aprovação DPO/jurídico e ambiente | AppSec/DPO |
| REQ-009 | Implementado | Testes de migração, repositórios e restore-smoke | RTO/RPO e restore no alvo | Dados/SRE |

O estado só pode mudar quando a evidência correspondente estiver disponível. Uma
linha “implementada” não transforma dependência externa em homologação concluída.
Revisões devem manter o vínculo requisito → fluxo → código → teste → risco.

## Cópia de conteúdo no navegador

Quando a primeira cópia funcionar e a segunda for recusada enquanto o botão
ainda exibir “Copiado”, o botão deve passar por “Falhou” e voltar a “Copiar”.
O teste em `tests/Integracao.ControlID.PoC.E2E/CriticalJourneysTests.Interactions.cs`
dispara o segundo clique ao observar o primeiro aviso. A área de transferência
é simulada; o teste não altera o conteúdo copiado pelo usuário.

## Reenvio de formulários de cadastro e acionamento

Dado um comando de relé, catraca, abertura remota ou catálogo manual,
quando a API retornar HTTP 200 com erro explícito, então a PoC não deve
confirmar a operação nem reenviá-la. Uma ação negada pelo intertravamento
impede a confirmação do conjunto. Evidências:
`Device_refusal_with_http_200_never_confirms_or_repeats_action` e
`Interlock_outcome_reflects_each_action_even_on_http_success`.

No formulário de relé, dado um número de porta válido, quando a resposta se
perder ou indicar recusa explícita, então a tela deve orientar a conferir a
saída antes de repetir, sem novo envio automático. Mesmo no retorno positivo,
a tela confirma a resposta da API, não a abertura física. Entradas inválidas
não devem gerar comandos. Evidência: `Relay_posts_only_the_selected_door_once_and_reports_the_outcome`
e `Relay_does_not_confirm_negative_or_inconclusive_response`.

Na Central Push, o mesmo envio deve criar uma única linha, inclusive se
o banco for reaberto antes de uma repetição com o mesmo ID. A repetição não
pode trocar o destino nem reativar uma reserva, entrega incerta ou comando
finalizado. Consulte os [testes de recuperação da fila](../../tests/Integracao.ControlID.PoC.Tests/Services/Push/PushCommandWorkflowServiceTests.cs).

O envio pelo navegador deve aceitar o usuário relacionado em branco.
Após reiniciar o servidor com a mesma base e o mesmo chaveiro, um comando
com entrega incerta deve permanecer visível, sem nova entrega. Depois de
uma confirmação tardia válida e outro reinício, o mesmo resultado deve
ser aceito sem duplicação e o divergente deve retornar HTTP 409.

Dado um único comando na fila compartilhada por dois processos locais,
quando ambos recebem consultas em paralelo, então apenas um deve entregar
o comando. Se chegarem resultados finais incompatíveis, um deve receber
HTTP 200 e o outro, HTTP 409. Mesmo após reiniciar o processo principal,
alterar somente o corpo do resultado vencedor deve gerar HTTP 409 em ambos.
Veja o [ensaio de concorrência local](../dados/data-model-and-recovery.md#disputa-entre-dois-servidores-locais).

Dado um formulário já submetido, quando a mesma referência é reenviada à
mesma ação protegida na sessão, então a PoC responde com HTTP 409 sem nova
chamada ao equipamento, inclusive após perda de resposta. Um formulário
novo permite outra decisão com os mesmos dados. A reserva antecede a ação:
mesmo um erro de preenchimento pode exigir o formulário reapresentado.

Escopo: ações MVC de criação marcadas com `SingleSubmission`, criação ou
alteração de objetos oficiais, configuração on-line e aplicação dos modos
Pro e Enterprise, abertura de catraca, acionamento de saída e
execução de ação remota. No catálogo manual, a ação MVC de invocação
compartilha uma janela entre os comandos, independentemente do dispositivo
ou do identificador escolhido. A proteção não oferece execução única no
dispositivo. A sessão guarda referências aleatórias, sem dados do formulário.
Na 16ª reserva da mesma ação, a PoC encerra o lote, libera as referências
e exige uma versão nova do formulário para essa ação. Reenviar a primeira
referência após o 17º envio continua gerando HTTP 409. Uma aba antiga ainda
não enviada também pode expirar. Outras ações mantêm seus próprios limites.

A perda da sessão invalida o formulário vinculado ao contexto anterior
(HTTP 400), mas não recupera o resultado do comando. Formulários emitidos
antes desta versão precisam ser reabertos. A coordenação é local: não há
deduplicação entre sessões, réplicas ou decisões com nova referência.

Abrir a tela de invocação inicializa o contexto web sem autenticar no
equipamento. Dois envios simultâneos do mesmo formulário de login manual
devem gerar apenas uma chamada mesmo antes da seleção de equipamento.
No catálogo, dada a mesma referência, repetir uma consulta permitida como
`load-objects` não consome a reserva. Após enviar um comando, repetir o envio
com a mesma referência deve retornar HTTP 409, inclusive se mudar a caixa
do identificador. O formulário devolvido permite uma nova decisão. Operações
novas ficam protegidas por padrão. Consulte a
[lista de consultas repetíveis](../../Services/Security/CatalogSubmissionAttribute.cs).

Evidência: [testes de reenvio](../../tests/Integracao.ControlID.PoC.Tests/Frontend/ConnectedApplicationTests.FormReplay.cs).

## Formulários em abas antigas

Dado um formulário aberto antes de uma nova conexão, de um novo login no
equipamento ou da limpeza da conexão, quando o operador o envia depois da
mudança, então a PoC deve responder com HTTP 400 antes de chamar o equipamento.
Isso inclui a troca de sessão no mesmo endereço. Ao reabrir a tela e conferir o
destino, o operador pode enviar o formulário atual. A saída da conta local
continua disponível com um token antifalsificação válido.

Evidência: testes HTTP de login, criação, edição, exclusão e saída local em
[ConnectedApplicationTests.DeviceSession.cs](../../tests/Integracao.ControlID.PoC.Tests/Frontend/ConnectedApplicationTests.DeviceSession.cs).
O controle não cancela operações já iniciadas.

Na mesma instância e com o mesmo cookie de sessão, se o login no equipamento
entrar primeiro na fila e for bem-sucedido, o cadastro antigo em espera deve
receber HTTP 400 sem chegar ao destino. Se o cadastro entrar primeiro, o login
deve aguardar a conclusão da requisição. Nos dois casos, com uma operação
ativa e outra em espera, a terceira recebe HTTP 429 sem chamada ao equipamento.

## Falhas sem confirmação de resultado

**Edição por ID.** Nos formulários de usuários, grupos, dispositivos, cartões,
QR Codes, regras de acesso, templates e grupos de configuração, um POST com
sessão e token antifalsificação válidos deve rejeitar identificação ausente,
inválida, repetida na mesma fonte ou conflitante entre fontes com HTTP 400,
sem chamar `modify_objects.fcgi`. Um erro em outro campo deve manter o
formulário e sua mensagem de validação. Com dados válidos, conferir na leitura
seguinte que só o registro selecionado mudou.
Testes: `Edit_requires_consistent_identity_and_preserves_the_target`,
`Edit_with_valid_identity_and_invalid_name_redisplays_the_field_error` e
`Edit_changes_only_the_selected_group_when_another_group_exists`.

**Exclusão por ID.** Nos formulários de usuários, grupos, dispositivos,
cartões, QR Codes, regras de acesso, templates, grupos de configuração,
eventos de catraca, fotos e logotipos, a confirmação deve identificar o
equipamento como destino. Sem ID inteiro válido, com valores conflitantes
entre fontes ou repetidos na mesma fonte, o POST autenticado com token
antifalsificação válido deve retornar 400 sem enviar a exclusão. Para um
ID consistente, verificar o destino, o ID transmitido e o retorno da PoC.
Teste: `Delete_requires_one_consistent_identity_before_contacting_device`.

**Identificação ausente.** Nas listagens de usuários, configurações e
históricos de acesso, alterações e catraca, uma linha sem identificação
deve permanecer visível como “Sem ID”, sem ações individuais. Não confundir
ausência com um zero informado pelo equipamento. Teste:
`Unidentified_rows_never_borrow_the_actions_of_an_explicit_zero`.

**Históricos.** Ao consultar acessos, alterações ou eventos da catraca, uma
coleção válida e vazia deve mostrar o estado vazio sem alerta. Se a coleção
estiver ausente ou tiver IDs duplicados, a tela deve indicar indisponibilidade,
sem contagem zero, detalhes ou próxima página. A prévia de exclusão de evento
ambíguo não deve abrir. Eventos e contadores da catraca são leituras distintas:
um resultado HTTP inválido em uma delas não invalida a outra.
Testes: `History_reads_distinguish_invalid_empty_and_confirmed_pages` e
`Unconfirmed_counters_do_not_hide_confirmed_events`.

**Consulta de cadastros.** Dada uma sessão conectada, quando a consulta de usuários,
dispositivos, cartões, QR Codes, grupos ou regras de acesso não confirmar a coleção,
a tela deve indicar “Consulta indisponível”, sem contagem zero, mensagem de lista
vazia ou ações por registro. Ao recarregar com resposta válida, deve apresentar
os registros da página ou o estado vazio, sem manter o alerta anterior.
Teste HTTP: `Catalog_read_failure_never_reports_empty_and_recovers`.

**Identidade ambígua.** Nos seis cadastros acima e em templates biométricos,
se a resposta trouxer duas linhas com o mesmo ID numérico ou duas chaves de
identificação na mesma linha, a lista deve ficar indisponível. As consultas
GET de detalhes, edição e exclusão devem retornar HTTP 404 sem abrir o registro.
Isso inclui duplicatas no registro extra da paginação. Uma nova leitura válida
deve permitir abrir o registro novamente.
Teste HTTP: `Ambiguous_identity_never_opens_a_record_or_publishes_a_partial_page`.

**Navegação entre leituras.** Se uma página posterior ficar vazia, a lista
deve informar que o resultado se limita àquela página e permitir voltar à
anterior. Os links devem preservar o prefixo da aplicação e os filtros, inclusive
valores repetidos, e indicar um único número de página. Detalhes, edição e
exclusão não devem exibir paginação. Se a nova resposta contiver somente outro
ID, a consulta individual deve retornar 404, sem abrir o registro substituto.
Testes: `Navigation_rechecks_identity_and_distinguishes_an_empty_page_from_an_empty_catalog`
e `DirectoryLayout_RendersPaginationOnceWithEncodedFilter`.

- Em Templates biométricos, somente uma consulta concluída com uma coleção
  válida e vazia deve apresentar o estado vazio da página. Se a resposta for
  inconclusiva, exibir “Consulta indisponível”, sem contagem, registros parciais
  nem ações por registro. Uma nova consulta válida deve restaurar a lista.
  Testes: `Biometric_read_failure_is_inconclusive_until_valid_reload` e
  `Lookahead_is_validated_before_trimming`.
- Em Templates biométricos, testar também as seis combinações de criação,
  edição e exclusão com e sem confirmação. Conferir o registro por metadados
  e preservar outro registro de controle. Não devolver o template em erro.
  Teste: `Biometric_write_reconciles_by_metadata_without_echoing_template`.
- Na catraca, sem ação explícita, sem sentido para a liberação ou com relé
  inválido, não enviar comandos. Os valores sugeridos na tela não devem
  completar uma requisição incompleta. Teste:
  `Incomplete_turnstile_form_never_defaults_to_a_movement`.
- Para comando de catraca, exclusão de evento e envio ou exclusão de logo,
  distinguir confirmação de resposta perdida. Não repetir automaticamente.
  Arquivo inválido não deve chegar ao equipamento. Testes:
  `Peripheral_write_shows_one_outcome_without_replay` e
  `Logo_upload_distinguishes_invalid_file_from_missing_confirmation`.
- A matriz de `ConnectedApplicationTests.Writes.cs` combina seis cadastros
  (usuários do equipamento, dispositivos, grupos, regras de acesso, cartões e
  QR Codes), três operações (criar, editar e excluir) e duas respostas
  (recebida ou perdida após a gravação). Em cada uma das 36 combinações,
  exigir uma única escrita, destino correto quando houver redirecionamento,
  aviso sem repetição ao recarregar a lista e preservação de outro registro.
  Isso não mede todas as falhas possíveis nem comprova compatibilidade física.
- Dados nome e matrícula válidos, o formulário de usuário aceita e-mail,
  telefone, senha e status vazios. Contatos inválidos impedem o envio. Se a
  preparação da senha falhar, informar que a gravação não foi enviada, sem
  devolver a senha. Em Dispositivos, nome e IP bastam para enviar o cadastro;
  número de série, firmware, status e descrição são opcionais na PoC.
- Em Regras de Acesso, Cartões e QR Codes, dada uma criação, edição ou exclusão no
  simulador, a confirmação deve aparecer uma única vez na lista. Se a resposta
  se perder após a gravação, deve aparecer um aviso, sem sucesso nem reenvio.
  A releitura deve mostrar a alteração e preservar outro registro independente.
  Testes: `Rule_write_reports_confirmation_once_and_preserves_other_rules`,
  `Qr_write_reports_confirmation_once_and_preserves_other_codes` e
  `Card_write_reports_confirmation_once_and_preserves_other_cards`.
- Na edição de cartões, preservar zeros iniciais recebidos como texto e ler
  valores inteiros sem sinal de até 64 bits sem arredondamento. Não converter
  números fracionários em identificadores. Teste:
  `Card_edit_preserves_identifiers_without_rounding`.
- Dado um administrador conectado, quando o simulador aplicar a criação,
  a edição ou a exclusão de um grupo e a resposta se perder, a PoC deve
  enviar uma única gravação e orientar a conferência da lista, sem anunciar
  sucesso. A releitura deve refletir a mudança. O log do invocador deve
  identificar o tipo da exceção sem expor a mensagem de transporte ou a sessão.
  Evidência simulada: `Lost_group_acknowledgement_requires_reconciliation_without_replay`.
- Dada uma gravação seguida de exceção antes do envio dos cabeçalhos,
  quando o middleware gerar a página de erro, então deve orientar a consulta
  do estado antes de repetir a operação. O evento 1002 deve permitir correlacionar
  o erro sem incluir a mensagem da exceção nem sua causa interna.
- Para a mesma falha não tratada em `/push`, `/result`, `/Push/Receive` e
  caminhos terminados em `.fcgi`, a resposta deve ser HTTP 500 em JSON,
  inclusive com barra final e preferência por HTML. Esse critério não altera
  respostas explícitas dos controladores.
- Evidências: `tests/Integracao.ControlID.PoC.Tests/Middlewares/ExceptionHandlingMiddlewareTests.cs`
  e `tests/Integracao.ControlID.PoC.Tests/Controllers/PushControllerTests.cs`.
  Os testes simulam falhas locais, não a execução de comandos no equipamento.

## Manutenção automatizada da rastreabilidade

Cada linha `REQ-*` da matriz deve citar ao menos um arquivo de teste existente.
`tools/validate-documentation.ps1` verifica IDs, caminhos e ausência de referência
obsoleta. A presença do arquivo não comprova o critério: a revisão humana deve
confirmar que os testes exercitam o comportamento descrito e registrar lacunas
como tais. Mudança de rota, regra, DTO ou teste exige atualizar esta matriz na
mesma entrega.

## Navegação documental

- [Voltar ao índice deste domínio](README.md).
- [Abrir a central de documentação](../README.md).
