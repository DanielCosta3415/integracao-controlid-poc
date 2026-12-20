# Cenários do simulador Control iD

> **Referência** · Público: desenvolvimento, QA e segurança · Responsável: Engenharia · Última validação: 2026-08-12.

O projeto `tools/ControlIdDeviceStub` é um servidor HTTP exclusivo de loopback.
Ele mantém estado em memória, usa dados fictícios e expõe administração em
`/__stub/*`. Essas rotas não pertencem à Access API e nunca devem ser publicadas
como contrato do fabricante.

## Corpos de requisição

No fluxo normal das rotas de dispositivo, o simulador recusa JSON malformado
ou com nomes de propriedades repetidos, inclusive em objetos aninhados.
No modo permissivo, essa garantia exige que o cliente declare o tipo JSON
(por exemplo, `application/json`). O leitor ainda tolera conteúdo não JSON
para as rotas binárias. Não use o modo permissivo para validar o tipo de mídia.

Em `/create_objects.fcgi`, informe o nome da coleção em `object` e uma
lista não vazia de objetos em `values`. No modo permissivo, `values` também
aceita um objeto individual. Nesse modo, a mesma regra vale para
`/create_or_modify_objects.fcgi`, que não faz parte do modo estrito.

O simulador verifica a estrutura de todos os itens antes de gravar. Um
item nulo, escalar ou outra lista em vez de um objeto resulta em HTTP 400
com código `invalid_body`. Mesmo que o primeiro item seja válido, o lote
recusado não inclui nem atualiza registros e não consome IDs. Um objeto
vazio ainda é um item válido para a geração de IDs. Essa verificação não
valida todos os campos de cada coleção nem descreve o firmware real.

Se ocorrer uma exceção durante o processamento dos itens em memória, o
simulador remove as inclusões do lote e restaura os registros originais
alterados pela criação com atualização. A exceção continua sendo propagada.
Essa reversão não abrange outras operações, a interrupção do processo nem
a perda da resposta HTTP após a conclusão do lote. Antes de repetir uma
operação sem confirmação, consulte o estado atual.

No modo permissivo, `/make_sip_call.fcgi` exige um objeto com `target`
textual não vazio. Destinos inválidos recebem HTTP 400 sem alterar a chamada
atual. A rota não faz parte do subconjunto estrito.

### Filtros de escrita

No modo permissivo, as rotas simuladas `/modify_objects.fcgi` e
`/destroy_objects.fcgi` exigem que `where` contenha somente a coleção
indicada em `object`, com pelo menos uma condição. Use um valor escalar
não nulo ou comparações de inteiros com `>`, `>=`, `<`, `<=`, `=`, `==`,
`!=` ou `<>`. A alteração também exige um objeto `values` não vazio.
Filtros vazios, nulos ou com operadores desconhecidos recebem HTTP 400
(`invalid_body`) sem modificar a coleção.

Consulte os registros antes de escrever: um filtro válido ainda pode
corresponder a toda a coleção. O simulador altera apenas o primeiro
registro correspondente e exclui todos os correspondentes na operação
de exclusão. Uma resposta de sucesso não garante que houve correspondência.
Confira o resultado com `/load_objects.fcgi`, que continua aceitando
consultas sem filtro. Essas duas rotas de escrita não fazem parte do modo
estrito e não definem o comportamento do firmware.

## Administração

Em `GET /__stub/status`, as métricas identificam individualmente as rotas do
simulador, inclusive as exclusivas do modo permissivo. Nos dois modos,
os caminhos desconhecidos entram em `/other`, sem
armazenar caminhos arbitrários nas estatísticas. Isso não altera o roteamento.

O campo `first_routes` contém as quatro primeiras rotas de dispositivo desde
a inicialização ou o último `/__stub/reset`, na ordem de entrada no simulador.
O limite corresponde às quatro etapas da sonda. A amostra não inclui chamadas
administrativas, parâmetros de consulta nem corpos. Rotas desconhecidas recebem
o rótulo `/other`. O total `arrivals` inclui todas as chegadas desde o último
reinício, mesmo as que ultrapassam a amostra ou ainda estão em andamento.

A sonda usa uma conexão HTTP por etapa, sem redirecionamento, para reduzir
o risco de reenvio automático após a queda de uma conexão reutilizada.
Isso acrescenta o custo de estabelecer cada conexão, inclusive TLS em HTTPS.
O contrato estrito exige uma única chegada por etapa prevista, mesmo em
`network-drop`. Se a contagem divergir, confira o cenário e os totais
esperado e recebido antes de repetir o ensaio. Não publique a consulta
com o identificador de sessão.

Uma única chegada ao simulador não garante execução única no equipamento.
Se a resposta do login se perder depois de o dispositivo criar a sessão,
a sonda não receberá o identificador necessário para encerrá-la. Antes de
repetir o ensaio, confira as sessões ativas pelo canal administrativo
autorizado ou aguarde a expiração prevista para o modelo e o firmware.
Não presuma que a queda de conexão encerrou a sessão.

O contrato estrito compara duas interrupções em uma sessão sintética por
vez. Em ambos os cenários, a sonda deve registrar falha na etapa afetada
sem repeti-la. A diferença aparece em `probe_session_active`, no retorno
de `GET /__stub/status`:

| Etapa interrompida | `network-drop` (antes de processar) | `session-response-drop` (depois de processar) |
| --- | --- | --- |
| Login, partindo de uma sessão inativa | Inativa | Ativa |
| Logout, partindo de uma sessão ativa | Ativa | Inativa |

Para reproduzir, selecione o cenário e especifique `/login.fcgi` ou
`/logout.fcgi`. Sem filtro, a primeira queda no login impede a sonda de
chegar ao logout. O indicador acompanha o login simulado e o logout com
o identificador correspondente. O comando `POST /__stub/reset` inicia uma
nova simulação sem sessão ativa.

No modo estrito, cada login processado substitui a única sessão sintética.
Sem uma falha injetada, `session_is_valid.fcgi` só retorna `true` para a
sessão ativa, com um único parâmetro `session` e sem parâmetros adicionais.
Um logout com identificador antigo não encerra a sessão atual. No modo
permissivo, a resposta padrão de validade continua positiva. Nenhum dos
modos implementa autorização geral das rotas.
Essa convenção de teste não determina quantas sessões um equipamento
real aceita nem como o firmware as encerra.

### Expiração por tempo no modo estrito

Para iniciar uma simulação com prazo de dez segundos, execute na raiz:

```powershell
dotnet run --project tools/ControlIdDeviceStub/ControlIdDeviceStub.csproj --no-launch-profile -- --Stub:StrictContract=true --Stub:SessionLifetimeSeconds=10
```

O prazo é absoluto e começa quando o simulador processa o login, mesmo se
a resposta se perder. Consultas não renovam o prazo. Ao atingir o limite,
`probe_session_active` e a consulta de validade passam a indicar sessão
inativa. Um novo login inicia outro prazo. O reset encerra a sessão e
preserva a configuração. Para observar sem receber o identificador, use
`session-response-drop` no login e consulte `GET /__stub/status` antes
e depois do prazo.

O valor padrão é zero (sem expiração automática); valores negativos são
recusados. O modo permissivo ignora prazos positivos. O contrato automatizado
de linha de comando fixa zero para evitar dependência da velocidade da máquina.
Os testes HTTP usam um relógio controlado. O cenário `session-expired` continua
sendo uma resposta forçada, independente da passagem do tempo. O prazo do
exemplo não representa uma configuração recomendada de equipamento.

No modo estrito, `probe_query_mismatches` conta requisições que divergem
da consulta esperada pela sonda de bancada. O contador é atualizado na
entrada, antes de simular atrasos ou erros. O login e a consulta de informações
não devem levar parâmetros. A validação e o logout devem levar apenas
`session`, uma vez, com o valor retornado no login. Outras rotas não entram
nessa contagem. O diagnóstico não armazena os valores da consulta.

Cada reinicialização por `/__stub/reset` zera o contador e troca a sessão
sintética no modo estrito. O valor permanece o mesmo entre logins até o
próximo reinício. O contador não bloqueia requisições nem simula revogação.
No modo permissivo, a sessão continua fixa e o contador fica em zero.

Cada chamada usa o dispositivo, o perfil, a massa de dados e o cenário
capturados na chegada. Se houver um reinício durante o processamento, uma
gravação pendente ainda pode terminar no dispositivo anterior, mas não altera
os dados nem os contadores do novo dispositivo.

Os contadores em `requests` são atualizados ao fim de cada
processamento, inclusive em caso de cancelamento. Em testes concorrentes,
a ordem de conclusão pode ser diferente da ordem de entrada. Enquanto a primeira
chamada de uma rota está em andamento, a contagem pode ser zero. Uma conclusão
tardia após o reinício não incrementa os contadores do novo cenário.

| Método e rota | Finalidade |
| --- | --- |
| `GET /__stub/status` | Estado, perfil, massa, cenário e métricas por rota |
| `GET /__stub/catalog` | Cenários, perfis e massas aceitos |
| `POST /__stub/scenario` | Aplicar falha global ou direcionada |
| `POST /__stub/reset` | Recriar estado determinístico e limpar métricas |

Schemas de entrada: `tools/ControlIdDeviceStub/contracts/`. Exemplos:
`tools/ControlIdDeviceStub/fixtures/`. A tela `/Development/Simulator` oferece o
mesmo controle somente em `Development` e para administrador local.

## Cenários disponíveis

| Cenário | Comportamento | Uso principal |
| --- | --- | --- |
| `normal` | Contrato nominal | Happy path e smoke |
| `slow` | Atraso e resposta normal | Loading, latência e cancelamento |
| `timeout` | Atraso e `504` | Tempo limite e circuito |
| `bad-request` | `400` | Entrada rejeitada |
| `unauthorized` | `401` | Sessão ausente ou inválida |
| `forbidden` | `403` | Permissão insuficiente |
| `not-found` | `404` | Recurso ausente |
| `conflict` | `409` | Conflito de estado |
| `rate-limited` | `429` com `Retry-After` | Limite de chamadas |
| `server-error` | `503` | Falha transitória e circuito |
| `duplicate-session` | Dois campos `session` distintos na resposta de login | Recusar os dois tokens e preservar o vínculo anterior |
| `validity-error` | Validade positiva acompanhada de `error` na raiz | Tratar a validação como inconclusiva |
| `array-login` | Lista com um objeto contendo um token fictício | Recusar o login e preservar o vínculo anterior |
| `array-validity` | Indicador negativo dentro de uma lista | Não descartar a sessão do painel |
| `scalar-validity` | Booleano verdadeiro sem objeto na raiz | Não confirmar a validade da sessão |
| `duplicate-validity` | Campo de validade repetido com valores opostos | Evitar confirmação pelo último valor recebido |
| `empty-success` | HTTP 204 sem corpo | Logout concluído no nível HTTP |
| `binary-empty-object` | HTTP 200 com `{}` em `application/octet-stream; name=response.json` | O nome do arquivo não altera o tipo binário no logout |
| `binary-login` | Token sintético em corpo binário com nome de arquivo terminado em `.json` | Não usar o token nem substituir o vínculo anterior |
| `binary-validity` | Indicador positivo em corpo binário | Não confirmar validade nem descartar a sessão por expiração |
| `binary-information` | Produto e versão fictícios em corpo binário | Recusar a identificação e tentar encerrar a sessão da sonda |
| `duplicate-serial` | Produto e versão com duas ocorrências de `serial` na raiz | Recusar a identificação sem escolher uma das séries |
| `information-error` | Produto e versão acompanhados de `error` na raiz | Recusar a identificação e preservar a conexão anterior |
| `nested-information` | Produto e versão com `meta.error` e `meta.version` | Aceitar a identificação pelos campos da raiz |
| `accepted-pending` | HTTP 202 sem corpo | Não confundir aceite com conclusão |
| `error-envelope` | HTTP 200 com campo de erro | Não tratar erro funcional como sucesso |
| `invalid-json` | Conteúdo não JSON com tipo JSON | Parsing defensivo |
| `truncated-json` | Documento JSON incompleto | Resposta interrompida |
| `unexpected-json` | Estrutura válida inesperada | Contrato implícito |
| `wrong-content-type` | Corpo e tipo incompatíveis | Negociação de conteúdo |
| `oversized-response` | Fluxo acima do limite | Proteção de memória |
| `session-expired` | Sessão inválida ou `401` | Reautenticação |
| `feature-unavailable` | `404` controlado | Firmware/licença sem recurso |
| `network-drop` | Conexão encerrada | Falha de transporte |
| `session-response-drop` | Conexão encerrada após processar login ou logout | Estado da sessão incerto para o cliente |

`endpoint` restringe o cenário a uma rota, `delayMs` aceita de 0 a 60.000 e
`responseBytes` controla respostas grandes entre 1 MiB e 64 MiB. O cenário
`normal` ignora os demais parâmetros.

## Perfis e massas

Na criação simples de registros com identidade numérica,
o simulador reserva os IDs explícitos do lote antes de atribuir os automáticos.
Por exemplo, em uma coleção vazia, `[{}, {"id": 1}]` recebe os IDs 2 e 1,
nessa ordem. Já em `create_or_modify_objects.fcgi`, o processamento é sequencial:
o segundo item desse exemplo atualiza o primeiro. Nesse fluxo, `"1"` e `1`
identificam o mesmo registro quando a chave é um ID numérico.
Ao atingir o limite de `Int64`, a busca recomeça no primeiro ID
positivo livre. Essa convenção do simulador não garante comportamento idêntico
no equipamento físico.

- perfis: `idface`, `idflex`, `idbox` e `legacy`;
- massas: 1, 100, 1.000, 10.000 e 100.000 registros;
- usuários, cartões e QR Codes são sintéticos e determinísticos;
- e-mails usam o domínio reservado `.invalid`;
- nenhuma foto, biometria ou credencial real é aceita como fixture.

## Exemplos

```powershell
$body = @{ name = "rate-limited"; endpoint = "/load_objects.fcgi" } | ConvertTo-Json
Invoke-RestMethod http://127.0.0.1:6600/__stub/scenario -Method Post -ContentType application/json -Body $body

$reset = @{ profile = "idface"; datasetSize = 10000 } | ConvertTo-Json
Invoke-RestMethod http://127.0.0.1:6600/__stub/reset -Method Post -ContentType application/json -Body $reset
```

Sempre finalize uma sessão manual com `POST /__stub/reset`. O script
`tools/contract-controlid-stub.ps1` já verifica catálogo, perfil, massa, falha,
latência e restauração do estado.

## Navegação documental

- [Voltar ao índice deste domínio](README.md).
- [Abrir a central de documentação](../README.md).
