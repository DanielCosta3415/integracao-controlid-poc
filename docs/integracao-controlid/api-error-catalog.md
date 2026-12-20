# Catálogo de erros da integração

> **Referência** · Público: usuários técnicos, desenvolvimento, QA e suporte · Responsável: Engenharia · Última validação: 2026-08-12.

Este catálogo relaciona sintomas da PoC com a camada que pode ter falhado. A
Access API não possui um único envelope de erro universal para todos os produtos
e firmwares; preserve a resposta sanitizada e valide o contrato específico antes
de interpretar um campo como definitivo.

## Camadas de erro

Em caso de exceção não tratada, as rotas de API, Push e callbacks
identificadas pelo middleware recebem JSON. Nas páginas MVC, o servidor
usa HTML quando o cabeçalho `Accept` inclui `text/html` ou
`application/xhtml+xml` com qualidade diferente de zero. Sem essa indicação,
a resposta de erro é JSON. A recusa explícita de HTML (`text/html;q=0`)
prevalece mesmo quando o navegador aceita XHTML.

No envio de vídeo MP4, cada bloco precisa conter a quantidade de bytes
prevista para sua posição, inclusive o último. Se a leitura terminar antes,
a PoC não envia o bloco incompleto nem solicita a ativação do vídeo.
Blocos anteriores podem já ter sido recebidos pelo equipamento. Confira
o estado do dispositivo e a integridade do arquivo antes de repetir a operação.

Na consulta da OpenVPN, as informações gerais, o estado da conexão e a
presença do arquivo vêm de três consultas. Se a estrutura das informações
gerais não permitir a leitura dos campos, a tela exibe um aviso sem confirmar
a conexão ou a presença do arquivo. Se apenas o código numérico de estado
for fracionário ou exceder a faixa de um inteiro de 32 bits, o estado fica
indefinido e a consulta do arquivo ainda pode ser exibida.

Se a resposta não confirmar os dois indicadores (`enabled` e `login_enabled`),
a tela mostra ambos como “Indefinido” e desabilita o botão de salvar.
Repita a consulta antes de alterar a configuração. Essa proteção do formulário
não substitui a autorização no servidor. O POST de configuração exige os dois
campos booleanos (`Enabled` e `LoginEnabled`); valores ausentes ou inválidos
não são enviados ao equipamento. Um valor explícito `false` é válido.
Os painéis técnicos da VPN apresentam apenas os indicadores interpretados,
o estado e o resumo da operação, sem reproduzir o corpo bruto das respostas.

No painel de conexão, “não foi possível identificar o equipamento” indica
que a resposta não confirmou a identidade esperada. O endereço anterior
permanece selecionado, se houver. HTTP 202 não confirma uma conexão.

No login e no logout do equipamento, a mensagem “verifique a conexão e a
sessão do equipamento” indica uma falha de estado na PoC. Não é um código
oficial da Control iD nem comprova senha incorreta. O diagnóstico registra
o tipo da exceção e uma referência pseudonimizada do destino.

Nos avisos de resposta inesperada durante a conexão ou o login no
equipamento, `ResponseLength` indica o tamanho do corpo lido em bytes,
não a quantidade de caracteres do texto. O aviso não reproduz o corpo.

| Camada | Exemplos | Responsável inicial |
| --- | --- | --- |
| Interface/entrada | Campo obrigatório, JSON inválido, confirmação ausente | Usuário/Produto |
| Conta local | Credencial inválida, papel insuficiente, cookie expirado | Segurança da PoC |
| Contexto do equipamento | URL ausente, equipamento não conectado, sessão ausente | Integração |
| Rede | DNS, conexão recusada, TLS, tempo limite | Infraestrutura |
| Access API | HTTP não 2xx, erro funcional, resposta inesperada | Integração/Fornecedor |
| Ingresso | IP, chave, HMAC, repetição, limite de corpo/taxa | Segurança/Plataforma |
| Persistência | SQLite indisponível, restrição de integridade, disco | Dados/SRE |
| Efeito físico | Relé, porta, catraca, sensor, licença | Operação física/Fornecedor |

### Consulta indisponível em cadastros

Para aceitar a página de usuários, dispositivos, cartões, QR Codes, grupos ou
regras de acesso, a PoC exige HTTP 200 e um objeto JSON sem a chave `error`,
com uma única ocorrência da propriedade solicitada, do tipo matriz.
Uma matriz vazia confirma uma página vazia. Corpo ausente, coleção nula,
duplicada ou de tipo incorreto não confirmam a consulta. Essa validação
precede a paginação e não certifica todos os campos individuais.

Nesses cadastros e em templates biométricos, IDs numéricos repetidos na mesma
resposta (inclusive `1` e `"01"`) ou propriedades de identificação repetidas
na mesma linha (inclusive `id` e `ID`) tornam a leitura inconclusiva.
Templates exigem ainda a chave exata `id` com valor inteiro válido.
A verificação não compara páginas obtidas em requisições distintas.

### Históricos e contadores

As listas de acessos, alterações e eventos da catraca exigem, respectivamente,
`access_logs`, `change_logs` e `catra_events` no resultado HTTP 200 de
`load_objects.fcgi`. Aplicam-se as mesmas verificações de coleção e de IDs
duplicados dos cadastros. Uma resposta inconclusiva não comprova ausência de
eventos. Os contadores de `get_catra_info.fcgi` são independentes: a PoC só
apresenta valores interpretáveis de um objeto HTTP 200 sem a chave `error`.
O modelo da tela não recebe mais o corpo bruto em `CatraInfoRawJson`.

## Respostas HTTP locais

Um HTTP 400 na validação antifalsificação pode indicar que o formulário
pertence a um contexto anterior. A PoC associa ao token uma referência
aleatória de sessão, sem endereço nem credenciais do equipamento. A referência
muda ao conectar, autenticar no equipamento ou limpar a conexão. Essa
verificação ocorre antes da ação MVC e não altera o protocolo `.fcgi`.

Nos formulários MVC de edição ou exclusão por ID numérico do equipamento, HTTP 400
pode indicar ID ausente, inválido, em formato de lista, repetido na mesma fonte ou divergente
entre rota, consulta e formulário. A PoC não encaminha essa alteração.
O mesmo código pode indicar falha de antifalsificação. Não desative essa
proteção para repetir o pedido.

Na leitura de templates, a PoC exige uma resposta do equipamento com HTTP
200, JSON não binário, sem a propriedade `error` na raiz e com uma única
coleção `templates`. Cada item deve ter um único `id` inteiro, inclusive
quando representado como texto. IDs repetidos invalidam a resposta, mesmo
no item extra da paginação. Trata-se de um critério da PoC, não de uma
garantia do fabricante. A tela MVC pode retornar HTTP 200 com aviso quando
a leitura do equipamento falhar.

Na catraca, o redirecionamento pode ocorrer inclusive após uma entrada
inválida, sem envio. Em caso de confirmação incerta, consulte o
[procedimento para catraca, logotipo e biometria](../operacao/troubleshooting-controlid.md#catraca-logotipo-ou-biometria-sem-confirmação).

Em Usuários, Dispositivos, Grupos, Regras de Acesso, Cartões e QR Codes,
a perda da resposta após uma gravação pode resultar em um
formulário com aviso (HTTP 200 na criação ou edição) ou em redirecionamento
com aviso na lista (exclusão). Nenhum desses retornos confirma o efeito no
equipamento. Confira [o usuário ou dispositivo](../operacao/troubleshooting-controlid.md#usuário-ou-dispositivo-sem-confirmação),
[o grupo](../operacao/troubleshooting-controlid.md#grupo-sem-confirmação-após-uma-alteração)
ou [a regra e o cartão](../operacao/troubleshooting-controlid.md#regras-de-acesso-e-cartões-sem-confirmação) antes de repetir.

| Status | Significado provável na PoC | Conduta |
| ---: | --- | --- |
| 200 | Chamada local aceita; não prova efeito físico | Validar corpo, releitura, evento e hardware. |
| 400 | Entrada inválida ou contrato não atendido | Corrigir campo, tipo, JSON ou confirmação. |
| 401 | Login local ausente ou chave compartilhada inválida no ingresso | Identificar a rota e usar a credencial apropriada. |
| 403 | Papel insuficiente, origem/IP ou assinatura não permitida | Não remover a proteção; corrigir identidade/topologia. |
| 404 | Rota, ID local ou endpoint não encontrado | Conferir método, caminho e versão. |
| 408 | Tempo limite representado pelo equipamento/proxy | Diagnosticar rede e disponibilidade. |
| 409 | Formulário já enviado ou expirado após 16 reservas da mesma ação | Confira o estado no equipamento. Uma aba antiga pode expirar mesmo sem envio. O conflito local não confirma a primeira tentativa. Reabra a tela antes de iniciar outra operação. |
| 409 | Repetição de nonce, conflito de resultado/evento Push ou titular ambíguo na exportação | Identificar a rota: usar nonce novo quando aplicável, conciliar o Push ou refinar pelo ID da conta. Não reenviar escrita às cegas. |
| 413 | Corpo ou resposta acima do limite | Reduzir lote/mídia ou revisar limite com justificativa. |
| 429 | Limitação de taxa ou fila de sessão e formulários cheia | Aguarde a operação em andamento, confira o estado e reabra o formulário antes de decidir se deve repetir o envio. Caso contrário, investigue o volume e a origem das chamadas. |
| 500 | Erro interno não tratado | Usar correlação, registros seguros e procedimento de incidente. |
| 502 | Resposta externa inválida ou acima do contrato do gateway/invocador | Preservar metadados e comparar firmware. |
| 503 | Dependência, SQLite ou circuito indisponível | Restabelecer dependência e validar prontidão. |

## Mensagens funcionais da PoC

| Mensagem/sintoma | Interpretação | Próxima ação |
| --- | --- | --- |
| “Nenhum dispositivo conectado” | Não existe URL de equipamento no contexto ASP.NET | Conectar pelo painel após teste de rede. |
| “É necessário conectar-se e autenticar...” | A operação exige equipamento e `session` oficial | Conectar, fazer login e validar sessão. |
| “A resposta do dispositivo não continha uma sessão válida” | `login.fcgi` não retornou `session` utilizável | Conferir credenciais, firmware e corpo sanitizado. |
| “Esta operação exige uma sessão ativa” | Endpoint catalogado exige `session` | Fazer novo login oficial. |
| “Sessão inválida ou expirada.” | A validação recebeu uma resposta negativa explícita e descartou o token local do equipamento | Autenticar novamente no equipamento. |
| “Inválida” após validar no painel de modos | A PoC interrompeu as leituras com a sessão rejeitada e manteve o endereço | Selecionar “Entrar no equipamento” sem encerrar a conta local. |
| “Encerramento remoto não confirmado.” | O logout falhou ou retornou uma resposta inesperada. A PoC removeu o token do equipamento. | Verificar o estado na bancada. A conta local permanece conectada. |
| “Não foi possível confirmar a validade da sessão.” | Resposta inconclusiva: raiz que não é um objeto JSON, indicador ambíguo ou presença de `error` na raiz | Verificar o contrato e repetir a validação. O token mantido não comprova validade. |
| “Erro ao validar sessão.” | Falha interna durante a validação ou ao preparar o resultado | Conferir o estado da conexão antes de repetir. A mensagem não confirma expiração. Correlacionar a ocorrência pelo tipo da falha, sem registrar a exceção completa. |
| “Tempo limite excedido...” | A chamada ultrapassou `ConnectionTimeoutSeconds` | Diagnosticar rede/dispositivo; não repetir escrita automaticamente. |
| “Circuito temporariamente aberto” ou equivalente | Limite de falhas transitórias atingido | Corrigir causa e aguardar `BreakDurationSeconds`. |
| “Este endpoint é um callback...” | Rota é servida pela PoC e não deve ser invocada contra o equipamento | Configurar o equipamento para chamá-la. |
| “Revise os dados...” | ModelState ou validação local falhou | Corrigir entrada antes de chamar o equipamento. |
| “Acesso negado” | Papel local não atende à ação | Usar conta administrativa autorizada. |

## Erros da Access API

Respostas oficiais podem usar status HTTP, JSON com `error`, campos de sucesso ou
corpo textual/binário. O tratamento deve considerar o endpoint e o firmware.

Exemplos documentados oficialmente:

- `login.fcgi` deve retornar `session`; ausência indica resposta incompatível;
- cadastro facial remoto pode retornar `FACE_EXISTS` e `match_user_id` quando a
  face corresponde a outro usuário;
- operações de objeto podem rejeitar campo, tipo, vínculo ou unicidade;
- ações de produto podem falhar por modelo, licença, porta ou parâmetro;
- em chamadas assíncronas, o resultado pode chegar depois pelo Monitor em vez de
  estar no corpo original.

Referência: [cadastro remoto](https://www.controlid.com.br/docs/access-api-pt/acoes/cadastro-remoto-biometria-facial-cartao/).

## Validação por tipo de operação

| Tipo | Antes | Depois | Retentativa automática |
| --- | --- | --- | --- |
| Leitura | Sessão, filtro, limite e endpoint | Validar esquema e paginação | Somente se contrato e política permitirem. A PoC não faz retentativa. |
| Criação | Unicidade, vínculos e lote | Reler IDs e campos | Não; pode duplicar. |
| Modificação | Estado anterior e carga útil mínima | Reler campos alterados | Não; pode sobrescrever estado. |
| Exclusão | Confirmação, dependências e backup | Confirmar ausência e avaliar retenções | Nunca automaticamente. |
| Ação física | Produto, porta, sentido e autorização | Observar evento/sensor | Nunca automaticamente. |
| Configuração | Instantâneo anterior e retorno | Reler configuração | Não automaticamente. |
| Push | Comando e dispositivo alvo | Correlacionar resultado | Somente com idempotência comprovada. |

## Resposta inesperada

Para relé, catraca, abertura remota e invocação manual de `execute-actions`,
a PoC só aceita a resposta como positiva se receber HTTP 200
com um objeto JSON sem `error`. Quando presentes, os indicadores `success` e
`executed` devem ser booleanos verdadeiros. Essa é uma verificação defensiva
local, não uma exigência de que todo firmware envie esses campos. Uma resposta
inconclusiva não prova que a saída permaneceu inativa. Quando há uma lista
`actions`, ela deve ser não vazia e cada item deve indicar `status: allowed`.
Por precaução, a PoC exige os mesmos nomes de ação na ordem enviada. Isso
não identifica portas distintas quando os itens repetem o mesmo nome.
Uma recusa, um item ambíguo ou uma propriedade duplicada impede a confirmação.
Segundo a [documentação da Control iD](https://www.controlid.com.br/docs/access-api-en/actions/remote-door-and-turnstile-opening/),
pode não haver corpo de resposta sem intertravamento de rede. A PoC trata
esse caso como inconclusivo, não como prova de recusa.

Quando o fluxo espera JSON e recebe outro conteúdo:

1. registre status, tipo de mídia de `Content-Type` sem parâmetros, tamanho, rota sem consulta, firmware e correlação;
2. preserve o corpo somente em local restrito e minimizado;
3. verifique se a resposta é binária prevista para mídia/relatório;
4. compare a página oficial e a matriz de compatibilidade;
5. crie teste de contrato antes de ajustar o analisador ou DTO;
6. não exponha rastreamento de pilha ou corpo bruto ao usuário.

## Dados permitidos em registros e chamados

Permitidos quando necessários:

- ID interno da definição do endpoint;
- método e caminho sem consulta sensível;
- status HTTP, duração e tamanho;
- referência pseudonimizada de equipamento/usuário;
- modelo, firmware e classe de licença;
- `X-Correlation-ID`.

Proibidos:

- senha, `session`, chave compartilhada e assinatura;
- cabeçalho de autenticação completo;
- foto, biometria, cartão, QR Code e documento;
- carga útil integral de usuário ou evento;
- IP/serial real em canal público.

## Critério de escalonamento

Escalone para o fornecedor quando o contrato oficial e a rede estiverem
confirmados, a falha for reproduzível no firmware real e houver evidência
sanitizada. Escalone internamente para segurança em caso de 401/403 inesperado,
repetição, segredo suspeito ou exposição; para SRE em 5xx/prontidão; e para operação
física quando HTTP indicar sucesso sem efeito.

O roteiro detalhado está em [troubleshooting-controlid.md](../operacao/troubleshooting-controlid.md) e os contratos em
[integration-contracts.md](integration-contracts.md).

## Navegação documental

- [Voltar ao índice deste domínio](README.md).
- [Abrir a central de documentação](../README.md).
