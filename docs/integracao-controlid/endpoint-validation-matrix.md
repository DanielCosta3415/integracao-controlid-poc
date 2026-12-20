# Matriz de validação dos endpoints

> **Referência** · Público: produto, integração, QA e release · Responsável: Engenharia · Última validação: 2026-08-12.

Esta matriz separa implementação, simulação e homologação. O catálogo executável
em `OfficialApiDocumentationSeedCatalog` continua sendo a fonte dos paths,
métodos, corpos e requisitos de sessão.

## Níveis de evidência

| Nível | Significado |
| --- | --- |
| `CÓDIGO` | Rota e transformação existem e compilam |
| `TESTE` | Regra ou contrato tem teste automatizado isolado |
| `STUB` | Jornada HTTP foi executada contra o simulador |
| `E2E` | Interface autenticada executou a família no navegador |
| `FÍSICO` | Equipamento, firmware e licença foram registrados em homologação |

## Cobertura por família

| Família | Exemplos oficiais | Evidência sem hardware | Evidência física necessária |
| --- | --- | --- | --- |
| Sessão | `login.fcgi`, `logout.fcgi`, `session_is_valid.fcgi` | CÓDIGO, TESTE, STUB, E2E | Expiração e limite do firmware |
| Sistema | `system_information.fcgi`, data/hora, hash e credenciais | CÓDIGO, TESTE, STUB, E2E | Relógio, reboot e efeito real |
| Objetos | `load_objects.fcgi`, `create_objects.fcgi`, `modify_objects.fcgi`, `destroy_objects.fcgi` | CÓDIGO, TESTE, STUB, E2E | Campos por firmware e atomicidade |
| Usuários e credenciais | usuários, cartões, QR Codes, biometria e fotos | CÓDIGO, TESTE, STUB parcial, E2E de consulta | Leitores, imagem, biometria e retenção |
| Acesso | regras, grupos, áreas, portais, horários e ações remotas | CÓDIGO, TESTE, STUB parcial | Relé, porta, catraca e anti-passback |
| Monitor/callback | monitor, identificação, autorização e eventos | CÓDIGO, TESTE, STUB, smoke | Origem do firmware e topologia real |
| Push | `/push`, `/result` e recepção local | CÓDIGO, TESTE, STUB, smoke | Polling e idempotência do aparelho |
| Configuração | rede, VPN, SSL, modo on-line e iDCloud | CÓDIGO, TESTE, STUB parcial | Rede, certificado e serviço externo |
| Mídia | logo, foto, áudio, vídeo e screenshot | CÓDIGO, TESTE, STUB parcial, E2E de tela | Codec, display, câmera e áudio |
| Produto/licença | iDFace, iDFlex, iDBox, Pro e Enterprise | CÓDIGO, TESTE, perfis STUB | Modelo, firmware e licença específicos |
| Alto impacto | reset, recovery, remoção de admins e reboot | CÓDIGO e TESTE de bloqueio | Execução manual aprovada e rollback |

No download de logotipos, se o equipamento não informar o tipo de conteúdo,
a PoC usa `image/png` e a extensão `.png`. Esse padrão não converte os bytes
nem comprova o formato da imagem recebida.

## Regras de atualização

1. Não promover `STUB` para `FÍSICO` por inferência.
2. Registrar no mínimo modelo, serial pseudonimizado, firmware, licença, data,
   topologia, endpoint, entrada sanitizada, status e efeito observado.
3. Operações destrutivas exigem confirmação humana e ambiente descartável.
4. Resposta divergente deve atualizar contrato, fixture e teste somente após
   confirmar documentação/firmware; não adapte silenciosamente a regra.
5. Dado pessoal ou biométrico real não entra no repositório nem no relatório.

## Lacunas físicas atuais

Antes da bancada, execute o [ensaio sintético](../primeiros-passos/validation-without-device.md).

Para avaliar reenvios, use primeiro os testes de
[cadastro e acionamento](../produto/product-acceptance-criteria.md#reenvio-de-formulários-de-cadastro-e-acionamento).
No catálogo manual, compare a repetição de uma consulta de grupos fictícios
com a repetição de uma criação no simulador. Conte as chamadas de saída,
não apenas as respostas da PoC: duas consultas devem chegar ao simulador,
mas só uma criação por referência. Valide a passagem entre lotes apenas
em software: no teste de histórico, a primeira referência continua recusada
após 17 reservas, sem bloquear formulários válidos de outra ação.
Na bancada isolada e autorizada, use um cadastro fictício e confira a
contagem de registros e chamadas antes e depois de reenviar o mesmo
formulário. Espere um único envio ao dispositivo e HTTP 409 local na
repetição. Se o primeiro resultado for incerto, interrompa e concilie o
estado. Não reproduza o ensaio em portas ou catracas em operação.

Na bancada autorizada, abra um formulário de login sem preenchê-lo. Em outra
aba do mesmo navegador, reconecte-se. Na primeira, use apenas dados fictícios
e confirme HTTP 400 local e ausência de chamada a `/login.fcgi` no intervalo
do envio. Registre somente horários, resultado e contagem de chamadas. Se não
houver como observar a saída, marque essa parte como não verificada. O ensaio
com simulador não comprova o comportamento do firmware.

Para conferir uma edição em modo de leitura, escolha dois registros
sintéticos distintos, abra cada formulário pela listagem e compare o ID e
os campos com o registro selecionado. Cancele sem salvar. No simulador,
confirme que alterar o segundo registro preserva o primeiro. Essa evidência
não comprova proteção contra edições simultâneas no equipamento.

Para conferir o destino de uma exclusão, abra a prévia de um registro
sintético autorizado, confira o equipamento e a identificação e cancele.
Não confirme a operação na bancada de leitura. Teste IDs omitidos, repetidos
e conflitantes somente no simulador. Uma prévia não comprova a execução
física nem a possibilidade de restaurar o registro.

Para os históricos suportados, compare uma consulta conhecida com outra
sem resultados. Confira o nome da coleção, o estado vazio e o retorno à
lista. Na catraca, registre separadamente a disponibilidade dos eventos e
dos contadores, sem capturar dados pessoais, excluir eventos ou liberar
giros. Mantenha os casos de resposta malformada no simulador.

Na bancada autorizada, compare uma página conhecida com outra sem resultados
para cada cadastro suportado. Confira a coleção e o status HTTP por modelo e
firmware, sem guardar identificadores pessoais. Verifique também a recuperação
após restabelecer a sessão. Registre separadamente os casos sem suporte e os
não executados. A simulação de falhas não comprova compatibilidade física.

Com dados sintéticos já autorizados, compare o ID do registro na listagem
com o retornado na consulta individual. Quando houver mais de 100 registros,
confira a transição entre as páginas em uma base estável. Registre apenas
contagens e divergências, sem copiar IDs. Não provoque duplicatas no aparelho:
o teste de respostas ambíguas pertence ao ambiente simulado.

Para avaliar leituras sucessivas, abra a segunda página e volte à primeira.
Confira os filtros, o endereço base e a ausência de navegação entre páginas
nas telas individuais. Se houver alteração concorrente já prevista no ensaio,
registre se a página ficou vazia e se o retorno à anterior funcionou.
Sem mudança observada, marque esse caso como não executado. Não exclua
registros para provocar o cenário.

Na leitura biométrica, compare uma página válida sem registros com uma
consulta indisponível. Quando houver mais de 100 registros de teste, confira
a transição para a página seguinte. A validação de identidade inclui o
registro extra de cada resposta, mas não garante unicidade entre consultas
independentes. Registre somente a contagem, o resultado e a versão do
firmware, sem guardar o conteúdo dos templates.

Na catraca, registre separadamente a aceitação do comando, o efeito
observado pelo responsável e o evento correspondente. Não deduza movimento
de uma resposta HTTP. Uma confirmação perdida exige interromper o ensaio,
sem repetir o acionamento. O simulador não movimenta mecanismos e o retorno
de uma imagem de exemplo não comprova que o equipamento gravou o logotipo.
Para biometria, as amostras fictícias verificam o transporte e a interface,
não a capacidade de reconhecimento.

Para usuários, dispositivos, grupos, regras, cartões e QR Codes, use somente registros sintéticos em bancada
autorizada, isolada de portas e usuários reais. Mantenha um segundo registro
inalterado como controle. Compare a lista e a leitura direta no equipamento
após cada operação autorizada. Confira tipo e prioridade da regra, vínculo
e formato da credencial, matrícula de teste e endereço do dispositivo.
Não altere o dispositivo responsável pela comunicação da bancada.
Se a confirmação faltar, interrompa a sequência e
reconcilie o estado sem reenviar. Uma leitura indisponível é inconclusiva.
Registre modelo, firmware, licença, operação, resultado e divergências,
sem identificadores pessoais ou credenciais. Os testes de perda de resposta
no simulador não validam o comportamento do firmware.
Em rede autorizada e isolada, repita o percurso de leitura por combinação de
modelo, firmware e licença, com conta de teste e sem alterar a configuração.
Compare a sequência relatada com os eventos do equipamento, quando disponíveis.
Verifique separadamente expiração e encerramento remoto: limpar a conexão na
interface da PoC não encerra a sessão no equipamento. Se o logout falhar,
registre o encerramento como não confirmado e solicite ao responsável pela
bancada que verifique e encerre a sessão antes de repetir o ensaio.

Para verificar a expiração sem alterar o equipamento:

1. Na tela de sessão, confirme uma validação positiva com a conta de teste.
2. Aguarde o prazo de inatividade documentado para o equipamento, sem outras chamadas. Se a conta local expirar primeiro ou o prazo for desconhecido, registre o resultado como inconclusivo.
3. Valide novamente. Somente uma resposta negativa explícita comprova esse ramo do fluxo. Confira se o endereço permanece disponível e a sessão do equipamento aparece como ausente.
4. Repita a validação e confirme o aviso local. Use apenas contagens e horários de chamadas para verificar que não houve outra consulta. Se não for possível observar a comunicação, marque essa verificação como pendente.
5. Autentique-se novamente no equipamento, valide e encerre a sessão de teste. Não registre tokens, URLs com parâmetros ou respostas integrais.

Em ensaio separado, valide pelo painel de modos sem aplicar um perfil ou
alterar a licença. Confira se a mensagem e o resumo correspondem à mesma
consulta de validade e se o painel omite campos adicionais. Não conte as
consultas de configuração e identificação como novas validações. Se não houver
contagem confiável por rota no equipamento, registre essa limitação.

Em bancada isolada, abra o painel com uma sessão de teste válida e aguarde
a expiração conforme o firmware. Isole a contagem do POST de validação,
sem incluir a abertura do painel. Se houver resposta negativa explícita,
espere uma consulta de validade e nenhuma leitura posterior de configuração
ou identificação nesse POST. Confirme que o endereço permanece disponível,
entre novamente e valide a sessão. Registre data, modelo, firmware, contagens
e resultado, sem URL, token ou conteúdo das respostas. Se o equipamento
devolver apenas um erro, registre o caso de rejeição explícita como não verificado.

Nenhuma família possui declaração universal de homologação física. O limite está
registrado em [docs/integracao-controlid/device-compatibility-matrix.md](device-compatibility-matrix.md) e
[docs/operacao/residual-risk-closure.md](../operacao/residual-risk-closure.md). A PoC está pronta para levar a execução até o
aparelho, mas compatibilidade definitiva continua condicionada ao equipamento.

## Navegação documental

- [Voltar ao índice deste domínio](README.md).
- [Abrir a central de documentação](../README.md).
