# Modelo de dados, integridade e recuperação

> **Referência** · Público: dados, backend e SRE · Responsável: Engenharia · Última validação: 2026-08-13.

Esta é a fonte canônica para o modelo local: entidades, integridade, índices,
evolução de esquema, retenção, backup e restauração. Para arquivos criados em
runtime, WAL, inicialização e comandos de diagnóstico, consulte
[Banco de dados e estado de execução](database-and-runtime-state.md).

Revise este documento antes de mudanças em `Models/Database/`,
`Data/Migrations/`, `Services/Database/`, callbacks, Push ou retenção de
payloads.

## Inventário de persistências

| Persistência | Evidência | Uso | Observação |
| --- | --- | --- | --- |
| SQLite local | `ConnectionStrings:DefaultConnection`, `IntegracaoControlIDContext`, `Data/Migrations/` | Estado runtime da PoC, eventos, push, cadastros e auditoria local | Arquivos `integracao_controlid.db*` não devem ser versionados. |
| Arquivos de log | Serilog, `Logs/app_log.txt` | Diagnóstico operacional | Pode conter metadados sensíveis; manter retenção curta. |
| Artefatos locais | `artifacts/`, `docs/historico/relatorios/` | Relatórios de smoke, QA e backups locais | `artifacts/` fica fora do Git; evidências históricas versionadas devem usar dados fictícios e sanitizados. |
| Fila persistente local | Tabela `PushCommands` | Comandos e resultados Push | Não há broker externo; consistência e idempotência são locais. |
| Cache distribuído | Não encontrado | N/A | Não aplicável no estado atual. |
| NoSQL/search/storage externo | Não encontrado | N/A | Não aplicável no estado atual. |

## Tabelas e dados

| Tabela | Chave | Campos principais | Dados sensíveis | Retenção |
| --- | --- | --- | --- | --- |
| `AccessLogs` | `Id` | `Time`, `Event`, `DeviceId`, `UserId`, `PortalId`, `Info` | Eventos de acesso, usuário/dispositivo | Mínimo necessário para QA. |
| `AccessRules` | `Id` | `Name`, `Type`, `Priority`, `BeginTime`, `EndTime`, `Status` | Regras de acesso | Enquanto necessária para homologação. |
| `BiometricTemplates` | `Id` | `UserId`, `Template`, `Type`, `FingerPosition`, `FingerType` | Biometria/template | Alto cuidado; evitar dados reais. |
| `Cards` | `Id` | `UserId`, `Value`, `Type`, `BeginTime`, `EndTime`, `Status` | Cartões/tags | Mínimo necessário. |
| `ChangeLogs` | `Id` | `OperationType`, `TableName`, `TableId`, `Timestamp`, `PerformedBy`, `Description` | Auditoria operacional | Curto prazo local. |
| `Configs` | `Id` | `Group`, `Key`, `Value`, `Description` | Pode conter configuração sensível | Não armazenar secrets reais. |
| `Devices` | `Id` | `Name`, `Ip`, `IpAddress`, `SerialNumber`, `Firmware`, `Status`, `LastSeenAt` | IP/serial/rede | Enquanto ambiente existir. |
| `Groups` | `Id` | `Name`, `Description`, `Status` | Baixo a moderado | Conforme homologação. |
| `Logos` | `Id` | `Base64Image`, `Timestamp`, `FileName`, `Format`, `Description` | Imagem/base64 | Evitar imagens reais. |
| `Logs` | `Id` | `Level`, `Message`, `Timestamp`, `StackTrace`, `User`, `EventCode`, `Source`, `AdditionalData` | Logs podem conter metadados sensíveis | Curto prazo local. |
| `MonitorEvents` | `EventId` | `ReceivedAt`, `RawJson`, `EventType`, `DeviceId`, `UserId`, `Payload`, `Status` | Payload de callback | `Payload` guarda o conteúdo efetivo; `RawJson` fica vazio quando seria duplicado. |
| `Photos` | `Id` | `UserId`, `Base64Image`, `Timestamp`, `FileName`, `Format` | Foto/base64 | Alto cuidado; evitar dados reais. |
| `PushCommands` | `CommandId` | `ReceivedAt`, `CommandType`, `RawJson`, `Status`, `Payload`, `DeviceId`, `UserId` | Comando/resultado/payload bruto | `RawJson` só preserva envelope distinto do `Payload`; limpar após análise. |
| `QRCodes` | `Id` | `UserId`, `Value`, `BeginTime`, `EndTime`, `Status` | QR code/token | Mínimo necessário. |
| `Sessions` | `Id` | `DeviceAddress`, `SessionString`, `DeviceName`, `DeviceSerial`, `Username`, `ExpiresAt`, `IsActive` | Sessão e usuário | Curto prazo; não compartilhar DB. |
| `Syncs` | `Id` | `SyncType`, `Status`, `Message`, `StartedAt`, `FinishedAt`, `ErrorCode`, `AdditionalData` | Diagnóstico operacional | Curto prazo local. |
| `Users` | `Id` | `Name`, `Registration`, `Username`, `NormalizedUsername`, `PasswordHash`, `Salt`, `Email`, `NormalizedEmail`, `Phone`, `Status` | Dados pessoais e credenciais derivadas | Evitar dados reais; mínimo necessário. |

## Integridade e evolução

- O esquema usa chaves primárias locais, mas não declara chaves estrangeiras entre entidades. Isso evita quebrar dados importados ou simulados da Access API quando IDs remotos ainda não possuem contrato relacional fechado no projeto.
- `Users.NormalizedUsername` e `Users.NormalizedEmail` possuem índices únicos;
  a migration falha sem excluir dados caso encontre duplicidades preexistentes.
- Outros índices operacionais continuam não únicos. Novas constraints exigem
  análise de duplicidade e plano de reversão.
- `DeviceLocal` ainda possui `Ip` e `IpAddress`. O campo duplicado deve ser preservado até existir plano de migração e confirmação de compatibilidade.
- `Program.cs` só aplica `Database.Migrate()` quando configurado; fora de
  `Development`, o default e não alterar schema no startup.
- Não há mais criação ad hoc de tabelas no startup. Toda evolução deve entrar
  por migration versionada.

## Índices operacionais

A migration `AddOperationalIndexes` adiciona índices para filtros e ordenações já usados pelos repositórios e telas operacionais:

- `AccessLogs`: data, usuário, dispositivo e evento.
- `MonitorEvents`: data de recebimento, tipo, status e dispositivo.
- `PushCommands`: status/dispositivo/data, tipo, usuário e recebimento.

Na recuperação da fila Push, confira o estado antes de liberar consultas do
equipamento. A reabertura do SQLite preserva o ID e não devolve reservas
ou entregas incertas à fila. Apenas `queued` é elegível. Um backup anterior
à entrega pode conter uma versão ainda pendente de um comando já executado:
concilie com o equipamento antes de retomar. O ensaio de reabertura com base
sintética não comprova recuperação de falha de disco ou de energia.
- `Sessions`: sessões ativas por data, dispositivo e usuário.
- `ChangeLogs`, `Logs`, `Syncs`: filtros por status/tipo/nível e ordenação temporal.
- `Users`, `Devices`, `Cards`, `QRCodes`, `BiometricTemplates`, `Photos`, `Configs`: lookup por identificadores funcionais frequentes. Em `Devices`, `Ip` e `IpAddress` ficam indexados para compatibilidade, mas novas consultas locais devem preferir `Ip`.

Justificativa: reduzir full scans prováveis em telas de histórico, callbacks, push, logs e sessões sem introduzir constraints novas.

## Limites de consulta e expurgo

Repositórios locais aplicam `LocalDataQueryLimits.DefaultListLimit` em listagens e buscas para evitar full scans e renderização de volumes excessivos por acidente. Consultas somente leitura usam `AsNoTracking()`; fluxos de edição continuam carregando entidades rastreadas. Fluxos de limpeza confirmados usam operações específicas de delete em banco, sem carregar toda a tabela em memória.

Listagens remotas baseadas em `load_objects.fcgi` e abertas por GET usam páginas de 100 registros com um item adicional de lookahead. A exploração técnica por POST preserva o payload informado e não recebe paginação implícita.

Fluxos com expurgo guiado:

- `OfficialEvents/Purge`: remove `MonitorEvents` mais antigos que a janela de retenção informada, com frase `EXPURGAR EVENTOS`.
- `PushCenter/Purge`: remove `PushCommands` mais antigos que a janela de retenção informada, com frase `EXPURGAR PUSH`.

Os limites aceitos para retenção ficam entre 1 e 3650 dias.

## Migrações

Ferramenta: EF Core migrations.

Histórico atual:

- `InitialLocalSchema`: cria tabelas com `CREATE TABLE IF NOT EXISTS` para preservar bancos locais existentes.
- `AddOperationalIndexes`: cria índices com `CREATE INDEX IF NOT EXISTS` e remove com `DROP INDEX IF EXISTS`.
- `HardenLocalIdentity`: adiciona identificadores normalizados e unicidade de
  username/e-mail para eliminar corrida no bootstrap do primeiro administrador.

Regras de segurança:

- Não executar migration destrutiva sem backup e confirmação humana.
- Não remover coluna/tabela enquanto houver dados locais sem plano de migração, reversão e retenção.
- Para mudanças de alta volumetria, preferir estratégia em etapas: adicionar campo nullable, preencher de forma controlada, validar, depois tornar obrigatório se necessário.
- Scripts de reversão devem ser revisáveis e não apagar dados por padrão.

## Dados iniciais

Não há seeds versionados com dados reais ou fictícios permanentes. Os testes usam dados criados em memória e o smoke local usa stub/fakes controlados. Mantenha essa regra: dados reais de usuários, fotos, biometria, cartões, QR codes, IPs de clientes ou secrets não devem entrar no Git.

## Cópia de segurança local segura

Use o script abaixo antes de validar mudanças de schema em um SQLite local com dados importantes:

```powershell
powershell -ExecutionPolicy Bypass -File .\tools\backup-sqlite.ps1
```

Com a aplicação compilada, o script usa a API de backup on-line do SQLite para
criar um snapshot consistente em uma nova geração em `artifacts/backups/`, com
manifesto. A origem é aberta somente para leitura; os dados confirmados visíveis
ao SQLite entram no snapshot sem copiar `-wal` e `-shm` separadamente.

Para operação real, prefira o wrapper operacional, que pode espelhar o backup
para destino fora do host e executar o ensaio de restauração da própria geração:

```powershell
$env:CONTROLID_BACKUP_MIRROR_DIRECTORY = "\\servidor-seguro\backups\controlid-poc"
powershell -ExecutionPolicy Bypass -File .\tools\backup-sqlite-operational.ps1 -RunRestoreSmoke
```

No Windows, o backup protegido exige diretório temporário com ACL restrita e
EFS verificado. Sem EFS, o script falha; não use `-Unprotected` como alternativa
para dados reais. O snapshot final recebe proteção DPAPI e extensão
`.protected`. O manifesto registra o mecanismo e o escopo da proteção. Uma
cópia espelhada não prova que a identidade do ambiente-alvo consegue abri-la.

Para bancos com dados protegidos, informe `-KeyRingPath` para embutir os XML
do chaveiro com proteção DPAPI. Para o ensaio, forneça `-CertificatePath` e
`-CertificatePasswordFile` quando o chaveiro usar PKCS#12, e
`-ApplicationName` se o nome original não for o padrão. Guarde certificado
e acesso à senha separadamente, sob controle de recuperação.

A retenção por idade é simulada por padrão. Quando houver gerações vencidas, a
exclusão exige `-ApplyRetention`, a confirmação `EXCLUIR BACKUPS ANTIGOS`
e um ensaio bem-sucedido da nova geração na mesma execução. O wrapper grava
`restore-verified.marker` com caminhos relativos e hashes SHA-256 após
confirmar que os arquivos não mudaram durante o ensaio. Só expurga se encontrar
duas gerações distintas do mesmo banco com recibos ainda compatíveis com os
arquivos. Ambas são preservadas mesmo se estiverem vencidas. O caminho do banco
e o nome original da geração devem coincidir com o manifesto. Cópias renomeadas,
outras origens e manifestos antigos sem geração ficam fora da contagem e do
expurgo automático. O recibo local não substitui um ensaio no alvo.

Recomendações:

- Para contenção ou restauração real, pare os escritores e preserve juntos o
  banco ativo e seus arquivos auxiliares; isso é distinto do snapshot on-line.
- Proteja backups como dados sensíveis; eles podem conter usuários, sessões, fotos, biometria, logs e payloads brutos.
- Restrinja permissões locais de SQLite, logs e backups com `powershell -ExecutionPolicy Bypass -File .\tools\harden-local-state.ps1`.
- Não versionar backups.
- Para revisar capacidade e custo local sem apagar dados, rode `powershell -ExecutionPolicy Bypass -File .\tools\finops-capacity-check.ps1`.

## Restauração

Restore sobrescreve estado local e exige confirmação humana. Procedimento recomendado:

1. Parar a aplicação e qualquer processo que esteja usando o SQLite.
2. Fazer backup do estado atual com `tools/backup-sqlite.ps1`.
3. Validar o backup escolhido com `tools/restore-smoke-sqlite.ps1`.
4. Com confirmação humana, materializar a mesma geração validada no destino
   configurado em `ConnectionStrings:DefaultConnection`, com o chaveiro
   correspondente e sem misturar arquivos auxiliares de gerações diferentes.
   O ensaio remove sua própria cópia temporária; não a use como destino de restore.
5. Rodar `dotnet build .\Integracao.ControlID.PoC.sln --no-restore -v:minimal`.
6. Subir a aplicação em ambiente local controlado e validar os fluxos afetados.

## Atividade de backup, restauração e reversão

Na verificação da cópia restaurada, a PoC consulta as tabelas e colunas
do modelo relacional do EF Core com `LIMIT 0`. Isso detecta a ausência de
uma tabela ou coluna esperada sem ler os registros nessa etapa. Não confirma
os tipos, os valores padrão ou todas as restrições do esquema.

```mermaid
flowchart TD
    Change["Mudança de schema, implantação ou incidente"]
    Stop{"É possível parar a aplicação?"}
    Quiesce["Parar escritores e preservar o estado antes da mudança"]
    Record["Registrar origem, commit, horário e responsável"]
    Backup["Executar backup protegido e gerar manifesto"]
    Mirror{"Destino externo aprovado está disponível?"}
    External["Espelhar cópia criptografada fora do host"]
    Smoke["Executar restore-smoke em cópia temporária"]
    Valid{"Migrações, integridade, esquema e valores protegidos foram verificados?"}
    Proceed["Autorizar mudança ou restauração real"]
    Preserve["Preservar estado atual antes de sobrescrever"]
    Restore["Restaurar somente com confirmação humana"]
    Verify["Validar migrations, readiness e fluxos afetados"]
    Fail["Bloquear a mudança e investigar a cópia"]
    Evidence["Registrar resultado e risco residual"]

    Change --> Stop
    Stop -->|"Sim"| Quiesce
    Stop -->|"Não"| Record
    Quiesce --> Record
    Record --> Backup
    Backup --> Mirror
    Mirror -->|"Sim"| External
    Mirror -->|"Não"| Smoke
    External --> Smoke
    Smoke --> Valid
    Valid -->|"Não"| Fail
    Valid -->|"Sim"| Proceed
    Proceed --> Preserve
    Preserve --> Restore
    Restore --> Verify
    Verify --> Evidence
    Fail --> Evidence
```

O snapshot pode ser criado com o processo ativo. Registre o contexto e verifique
a geração antes de usá-la; a restauração real exige parar escritores e obter
confirmação humana.

RTO/RPO não estão garantidos para produção até existir validação no ambiente-alvo. Para a release operacional, `ops.local.json` deve registrar os valores aprovados, e `tools/operational-readiness-check.ps1 -RequireConfig` bloqueia status pendente. O fechamento completo está em [docs/operacao/residual-risk-closure.md](../operacao/residual-risk-closure.md).

## Teste de restauração em cópia temporária

Após compilar em Debug, execute no Windows `python tests/scripts/test_sqlite_backup.py`
para validar a cópia com uma escrita WAL pendente e a decisão de retenção
sem excluir backups. O teste também encerra um gravador sintético sem fechar
a conexão SQLite. A cópia deve conter apenas a linha confirmada, passar na
verificação de integridade e permanecer independente após nova gravação na
origem. O gravador usa uma tabela de teste, não a fila da aplicação.
Em perfil descartável já configurado para EFS, acrescente
`--protected` para incluir a ida e volta por DPAPI. O teste .NET
`SqliteRecoveryTests` verifica separadamente o chaveiro com certificado
PKCS#12 temporário e rejeita senha incorreta. Esses testes não comprovam
a recuperação em outro computador.

Para ensaiar a fila Push com banco e chaveiro temporários, após compilar:

```powershell
dotnet test tests/Integracao.ControlID.PoC.Tests --no-build --filter FullyQualifiedName~PushProcessRecoveryTests
```

O [ensaio da fila](../../tests/Integracao.ControlID.PoC.Tests/Data/PushProcessRecoveryTests.cs) executa
`sqlite-snapshot` e `sqlite-verify-restore` em processos separados.
Com o resultado confirmado no banco antes da cópia, o comando reaparece
como `completed`. Sem confirmação da transação, permanece em
`delivery_uncertain`. Nos dois casos, não há nova entrega. O teste reabre
a cópia com outro provedor de proteção, verifica a origem do resultado
tardio e exige falha se faltar o chaveiro, se ele for outro ou se o nome
da aplicação divergir. A validação do fluxo ocorre no processo de testes.
Não há reinicialização do servidor web, queda de energia ou equipamento real.

### Recibos de callbacks assinados

Para verificar a recuperação dos eventos de identificação, confirmação simples e
Monitor após compilar, execute:

```powershell
dotnet test tests/Integracao.ControlID.PoC.Tests --no-build --filter FullyQualifiedName~SignedCallbackRestartTests
```

O [teste de recibos](../../tests/Integracao.ControlID.PoC.Tests/Frontend/SignedCallbackRestartTests.cs)
usa uma chave sintética por cenário e servidores em memória com o mesmo SQLite
e chaveiro temporários. Uma solicitação sem assinatura deve receber 401 sem
gravação. A primeira entrega válida recebe 200. A repetição, inclusive após
recriar o servidor, deve receber 409 e preservar o evento original. Uma nova
assinatura com outro nonce pode identificar um novo evento de mesmo conteúdo.

Na disputa entre dois servidores, o teste sincroniza a entrada HTTP e exige
uma aceitação, um conflito e um único registro após o reinício. Isso não garante
gravações simultâneas no SQLite nem deduplicação após expurgo do recibo ou
restauração de uma cópia anterior ao evento. Não equivale a um ensaio físico.

### Interrupção do processo após a confirmação HTTP

Após compilar, execute o [teste de recuperação de callbacks](../../tests/Integracao.ControlID.PoC.Tests/Frontend/SignedCallbackProcessTests.cs):

```powershell
dotnet test tests/Integracao.ControlID.PoC.Tests --no-build --filter FullyQualifiedName~SignedCallbackProcessTests
```

O teste inicia a PoC em uma porta local dinâmica, com banco e chaveiro
temporários. Uma falha de gravação induzida no SQLite deve produzir HTTP 500
sem recibos nas rotas de identificação, sinal de vida e notificação de cartão.
Após remover a falha, o mesmo processo deve aceitar as três solicitações
assinadas originais (HTTP 200). O teste encerra o processo abruptamente e
confere os registros por uma conexão somente de leitura.

No segundo processo, repetir as solicitações deve produzir HTTP 409 sem
alterar os três recibos. Uma notificação de cartão com novo nonce deve gerar
um quarto registro, legível após outra interrupção.

O mesmo comando também testa a interrupção antes da confirmação de uma
notificação de cartão. Um gatilho exclusivo do banco temporário modifica
256 registros de controle durante a inserção. Em modo WAL, o teste observa
o crescimento do diário durante uma escrita ampliada artificialmente. Em
modo DELETE, mantém um leitor ativo e exige que o escritor bloqueie novas
leituras enquanto aguarda a confirmação. Após encerrar o processo, verifica
a integridade do SQLite, os registros de controle e o recibo anterior.
Ao reiniciar, apenas a notificação interrompida deve ser aceita uma vez.
Esses cenários não reproduzem queda de energia, falha de disco nem a
política de reenvio do firmware.

### Recibos após restaurar uma cópia anterior

O teste `Restored_snapshot_rejects_only_receipts_committed_before_its_cutoff`
integra o comando anterior. Ele captura duas cópias do SQLite em operação,
cada uma com seu chaveiro sintético. Ambas contêm um sinal de vida. Apenas
a segunda contém a notificação de cartão. A verificação de recuperação deve
falhar com um chaveiro sem as chaves originais.

| Solicitação assinada, ainda dentro da janela de tempo | Cópia anterior | Cópia posterior |
| --- | --- | --- |
| Repetir o sinal de vida | 409 | 409 |
| Reenviar a notificação de cartão | 200 | 409 |
| Repetir a mesma notificação novamente | 409 | 409 |
| Enviar uma nova notificação com outro nonce | 200 | 200 |

Uma cópia íntegra pode não conter os recibos mais recentes. Antes de retomar
o processamento, identifique o intervalo entre a cópia e a interrupção,
compare os eventos disponíveis com os registros da origem e documente
divergências. Não interprete o HTTP 200 como prova de que um efeito externo
nunca ocorreu. Se não houver histórico suficiente, encaminhe a decisão ao
responsável pela operação antes de repetir ações físicas.

### Reinicialização do servidor web

Para validar a fila pela camada HTTP sem navegador, execute após compilar:

```powershell
dotnet test tests/Integracao.ControlID.PoC.Tests --no-build --filter FullyQualifiedName~PushRestartTests
```

O [teste de reinício](../../tests/Integracao.ControlID.PoC.Tests/Frontend/PushRestartTests.cs)
recria o servidor em memória com o mesmo SQLite e chaveiro temporários. Duas
consultas aguardam uma à outra na entrada do servidor: só uma pode receber
o comando. Após o reinício, outra origem não pode confirmá-lo. Os cenários
cobrem `completed`, `failed` e a disputa entre ambos. Na disputa, uma resposta
deve ser 200 e a outra 409; o resultado vencedor deve sobreviver a novo
reinício. O teste não encerra o processo do sistema operacional.

Com a solução e o simulador compilados em Debug e o Chromium do Playwright
instalado, execute a [jornada Push](../../tests/Integracao.ControlID.PoC.E2E/CriticalJourneysTests.Push.cs):

```powershell
dotnet test tests/Integracao.ControlID.PoC.E2E --no-build --filter FullyQualifiedName~Push_restart
```

A jornada encerra e inicia duas vezes apenas o servidor web de teste, com
o mesmo SQLite e chaveiro temporários. A primeira interrupção ocorre após
a leitura da resposta de entrega e antes do resultado. A segunda ocorre
depois da confirmação tardia. Em ambos os casos, a consulta seguinte deve
vir vazia. O histórico deve manter o mesmo ID e rejeitar resultado divergente.
O cliente usa uma origem sintética em loopback. O ensaio não cobre falha
elétrica, armazenamento perdido, múltiplas réplicas ou execução física.

### Disputa entre dois servidores locais

Com os mesmos pré-requisitos, execute:

```powershell
dotnet test tests/Integracao.ControlID.PoC.E2E --no-build --filter FullyQualifiedName~Push_two_servers
```

O primeiro processo prepara a base e recebe um comando pelo navegador.
O segundo usa outra porta, o mesmo SQLite temporário e o mesmo chaveiro,
sem reaplicar migrações. Os clientes consultam a fila em paralelo e enviam
resultados incompatíveis. Apenas uma consulta recebe o comando e apenas um
resultado é aceito. Após reiniciar o primeiro processo, ambos devem reconhecer
a repetição exata, rejeitar alterações e manter a fila vazia.

O ensaio verifica o resultado observável, sem impor a ordem das gravações
nem garantir sobreposição das instruções SQL. Não comprova disponibilidade
entre máquinas, replicação, compartilhamento de sessão ou atuação física.

Para validar que um backup pode ser aberto e receber migrations sem sobrescrever o banco real:

```powershell
powershell -ExecutionPolicy Bypass -File .\tools\restore-smoke-sqlite.ps1
```

Sem `-BackupDirectory`, o script seleciona a geração mais recente em
`artifacts/backups/`. A cópia de trabalho fica em diretório temporário com
ACL restrita e EFS verificado ao abrir entrada protegida ou chaveiro embutido.
Antes de migrar, o script verifica a integridade e a presença das 17 tabelas
iniciais. Isso impede a aprovação de um arquivo vazio por recriação do esquema,
mas não comprova a presença de todas as linhas esperadas.
O script aplica migrações do EF apenas nessa cópia, verifica integridade,
chaves estrangeiras, tabelas e colunas do modelo, índices únicos de identidade e
a abertura de cada valor `dp:v1:` nas colunas catalogadas, sem gerar novas chaves.
Para verificação criptográfica, usa o chaveiro embarcado ou o indicado por
`-KeyRingPath`; uma base sem valores protegidos não testa a disponibilidade de
chaves para outra geração. A cópia temporária é removida; em
`artifacts/restore-smoke/` fica o manifesto do ensaio, não o banco restaurado.

## Proteção criptográfica do estado sensível

Antes de executar a conversão, confira o chaveiro, o nome da aplicação e o
certificado usados pela instância que lerá os dados. Os padrões do script são
`artifacts/runtime/data-protection-keys` e `Integracao.ControlID.PoC`.
Se a configuração diferir, informe `-DataProtectionKeyPath` e `-ApplicationName`.
Após a conversão, o script verifica a leitura em outro processo com esses
parâmetros e o certificado informado. Em caso de falha, preserve a cópia de
segurança e o chaveiro. A verificação não desfaz a conversão.

Novas gravações protegem, antes da persistência, sessão oficial, template
biométrico, valor de cartão e QR Code, imagem de foto, valor de configuração e
cargas de Monitor, Push e logs. O prefixo `dp:v1:` identifica o envelope
criptográfico no SQLite; a aplicação devolve o valor lógico após a abertura.

Essa proteção não cifra tabelas, índices, identificadores, datas nem o arquivo
SQLite inteiro. Fora de `Development`, o host deve atestar volume criptografado,
persistir o chaveiro e protegê-lo por certificado PKCS#12. Backups recuperáveis
precisam incluir o snapshot e acesso ao chaveiro, ao certificado e à senha
correspondentes. Preserve o conjunto `.db`, `-wal` e `-shm` apenas ao lidar
com estado ativo ou com gerações legadas que tenham sido copiadas nesse formato.

Para dados legados, não habilite conversão automática em um banco real. Execute
o procedimento confirmado, que cria backup protegido e ensaia restauração antes
da reescrita:

```powershell
powershell -ExecutionPolicy Bypass -File .\tools\protect-sensitive-sqlite-data.ps1 `
  -CertificatePath C:\secure\controlid-data-protection.pfx `
  -CertificatePasswordFile C:\secure\controlid-data-protection.password `
  -ConfirmProtection
```

`Database:Encryption:ProtectLegacyDataOnStartup` permanece `false` em arquivos
versionados. Se a conversão falhar, preserve o backup, o chaveiro e o certificado,
restaure a cópia e investigue antes de repetir.

A conversão percorre cada coluna em lotes ordenados por `rowid`, sem revarrer
linhas já protegidas. O readiness usa `SELECT EXISTS` e conserva a atestação por
`Database:Encryption:VerificationCacheSeconds` (300 segundos por padrão); a
contagem completa permanece reservada ao startup e aos procedimentos explícitos
de auditoria.

Em `Development`, o chaveiro fica em
`artifacts/runtime/data-protection-keys`, fora do Git. Testes de integração e
E2E usam diretórios temporários próprios para evitar compartilhamento de chaves
entre execuções. Apagar o chaveiro local torna irrecuperáveis os valores já
protegidos; preserve-o junto do banco sempre que o estado precisar sobreviver a
uma reinstalação ou troca de máquina.

## Riscos controlados e acompanhamento

| Severidade | Item | Controle implementado | Acompanhamento |
| --- | --- | --- | --- |
| Média | Metadados e campos não catalogados ainda podem existir no SQLite, nos logs e nas cópias locais | Proteção de colunas catalogadas, volume criptografado obrigatório fora de Development, `.gitignore`, cópias protegidas por DPAPI e permissões locais | Validar `sensitive-data-protection`, executar `tools/harden-local-state.ps1` e revisar o catálogo a cada novo campo. |
| Baixa | Restore precisa ser exercitado de forma recorrente | Procedimento documentado e smoke de restore em cópia temporária, incluindo backups `.protected` | Executar smoke regularmente antes de mudanças de schema e em preparações de release. |
| Média | Ausência de chaves estrangeiras entre tabelas locais | Preserva compatibilidade com IDs remotos | Definir o contrato relacional antes de criar restrições. |
| Baixa | Listagens remotas podem mudar entre páginas durante alterações concorrentes no equipamento | Paginação por `limit`/`offset`, lookahead de um registro, limite local e `AsNoTracking()` em leituras SQLite | Homologar ordenação estável e volume máximo por firmware no equipamento físico. |
| Média | `Ip` e `IpAddress` duplicam a finalidade em `Devices` | Campo preservado para compatibilidade; consultas novas usam `Ip`, e ambos ficam indexados | Planejar consolidação versionada sem remoção destrutiva. |
| Baixa | Sem dados iniciais formais | Testes criam dados em memória | Criar fixtures fictícias se surgirem testes de integração mais amplos. |

## Diagrama lógico e físico

As três vistas reúnem as 17 tabelas únicas do `IntegracaoControlIDContext`, suas
chaves e os campos usados nas relações e consultas principais. `Users` reaparece
na segunda vista somente como entidade-âncora. As linhas representam
associações funcionais por identificadores remotos ou valores equivalentes; o
schema atual **não possui chaves estrangeiras** entre essas tabelas. `UK` indica
unicidade real no snapshot, enquanto os demais campos de busca são índices não
únicos documentados na seção anterior.

### Identidade, sessões e credenciais físicas

```mermaid
erDiagram
    Users {
        long Id PK
        string Registration
        string Username
        string NormalizedUsername UK
        string NormalizedEmail UK
        string PasswordHash
        string Role
        string Status
    }
    Sessions {
        long Id PK
        string DeviceAddress
        string SessionString
        string Username
        datetime CreatedAt
        datetime ExpiresAt
        bool IsActive
    }
    BiometricTemplates {
        long Id PK
        long UserId
        string Template
        string Type
        string FingerPosition
    }
    Cards {
        long Id PK
        long UserId
        string Value
        string Type
        string Status
    }
    QRCodes {
        long Id PK
        long UserId
        string Value
        datetime BeginTime
        datetime EndTime
        string Status
    }
    Photos {
        long Id PK
        long UserId
        string Base64Image
        datetime Timestamp
        string FileName
    }
    Users ||--o{ Sessions : "inicia logicamente"
    Users ||--o{ Cards : "possui logicamente"
    Users ||--o{ QRCodes : "possui logicamente"
    Users ||--o{ Photos : "possui logicamente"
    Users ||--o{ BiometricTemplates : "possui logicamente"
```

`Sessions.DeviceAddress` associa a sessão ao destino por endereço textual, não
por chave para `Devices`.

### Acesso, dispositivos e integrações assíncronas

```mermaid
erDiagram
    Users {
        long Id PK
        string Registration
        string Username
    }
    Devices {
        long Id PK
        string Ip
        string IpAddress
        string SerialNumber
        string Status
        datetime LastSeenAt
    }
    Groups {
        long Id PK
        string Name
        string Status
    }
    AccessRules {
        long Id PK
        string Name
        string Type
        int Priority
        string Status
    }
    AccessLogs {
        long Id PK
        datetime Time
        int Event
        long DeviceId
        long UserId
        int PortalId
    }
    MonitorEvents {
        guid EventId PK
        datetime ReceivedAt
        string EventType
        string DeviceId
        string UserId
        string Status
    }
    PushCommands {
        guid CommandId PK
        datetime ReceivedAt
        string CommandType
        string Status
        string DeviceId
        string UserId
        datetime CreatedAt
    }

    Groups ||--o{ AccessRules : "agrupa"
    Users ||--o{ AccessLogs : "gera"
    Devices ||--o{ AccessLogs : "registra logicamente"
    Devices ||--o{ MonitorEvents : "emite"
    Devices ||--o{ PushCommands : "consulta"
    Users ||--o{ MonitorEvents : "pode identificar"
    Users ||--o{ PushCommands : "pode ser alvo"
```

### Suporte operacional sem relação estrutural

```mermaid
erDiagram
    ChangeLogs {
        long Id PK
        string OperationType
        string TableName
        long TableId
        datetime Timestamp
        string PerformedBy
    }
    Configs {
        long Id PK
        string Group
        string Key
        string Value
    }
    Logos {
        long Id PK
        string Base64Image
        datetime Timestamp
        string FileName
    }
    Logs {
        long Id PK
        string Level
        string Message
        datetime CreatedAt
        string EventCode
        string Source
    }
    Syncs {
        long Id PK
        string SyncType
        string Status
        datetime StartedAt
        datetime FinishedAt
        string ErrorCode
    }
```

Essas cinco tabelas aparecem sem arestas porque sua referência a outras áreas é
textual, genérica ou inexistente. Desenhar uma seta para elas sugeriria uma
constraint que o banco não aplica.

## Histórico de migrações

| Migração | Finalidade | Reversão e atenção |
| --- | --- | --- |
| `20260430144509_InitialLocalSchema` | Cria o schema local inicial | Reversão remove tabelas; nunca executar sobre dados reais sem aprovação |
| `20260430224746_AddOperationalIndexes` | Adiciona índices de consultas operacionais | Remoção degrada desempenho, mas não altera payload |
| `20260430233000_AddLocalUserRoles` | Introduz papéis de usuário local | Rollback afeta autorização e exige plano explícito |
| `20260803192319_HardenLocalIdentity` | Normaliza identidade e unicidade | Exige validar duplicidades antes de ambiente existente |

Toda nova migração deve ter teste sobre banco vazio e legado, impacto de lock e
volume estimado, estratégia de backup, compatibilidade com a versão anterior e
procedimento de reversão. O comando de produção permanece uma decisão humana.

## Atualização verificável do modelo

As fontes de verdade são `IntegracaoControlIDContext`, as entidades em
`Models/Database/` e as migrações versionadas. Antes de atualizar o inventário ou
o diagrama, execute somente comandos de leitura ou geração fora do banco real:

```powershell
dotnet ef dbcontext info --project .\Integracao.ControlID.PoC.csproj --no-build
dotnet ef migrations list --project .\Integracao.ControlID.PoC.csproj --no-build
```

Toda entidade nova deve aparecer no inventário, no diagrama conceitual, na
política de retenção e no mapa de arquivos. Tipo, nulabilidade e índice devem ser
confirmados no snapshot da migração; associação lógica não deve ser descrita
como chave estrangeira quando o SQLite não a impõe.

## Navegação documental

- [Voltar ao índice deste domínio](README.md).
- [Abrir a central de documentação](../README.md).
