# Banco de dados e estado de execução

> **Referência** · Público: desenvolvimento e operação · Responsável: Engenharia · Última validação: 2026-08-12.

Esta é a fonte canônica para o comportamento operacional do SQLite: arquivos
criados em runtime, WAL, concorrência, inicialização, migrações pendentes e
comandos seguros. O inventário de entidades, índices, retenção, backup e
restauração permanece em
[Modelo de dados, integridade e recuperação](data-model-and-recovery.md).

O projeto usa SQLite local por padrão. A cadeia de conexão
`DefaultConnection` fica em `appsettings.json` e aponta para
`integracao_controlid.db`.

## Estado criado durante a execução

Os arquivos abaixo são estado local e não devem ser versionados:

- `integracao_controlid.db`
- `integracao_controlid.db-shm`
- `integracao_controlid.db-wal`
- `Logs/`
- `artifacts/`
- `bin/`
- `obj/`

Esses caminhos já estão cobertos por `.gitignore`.

### Política de concorrência

Em cada conexão, a PoC aplica espera ocupada de 5 segundos, chaves estrangeiras
e `synchronous=NORMAL`. No início, `SqliteRuntimePolicy` solicita
`journal_mode=WAL`, que permite leitores durante uma gravação e reduz falhas de
contenção. O arquivo continua local; compartilhamento de rede e sincronização em
nuvem não são topologias homologadas para o banco em uso.

## Aplicação do esquema

O esquema local está versionado em `Data/Migrations/` pelo EF Core. O `Program.cs` executa `Database.Migrate()` somente quando `Database:ApplyMigrationsOnStartup=true`; quando a opção não é informada, o padrão é habilita-la apenas em `Development`.

A migração inicial usa `CREATE TABLE IF NOT EXISTS` para preservar bancos SQLite locais já existentes desta PoC. As tabelas `MonitorEvents` e `PushCommands` fazem parte das migrações versionadas e não são criadas manualmente pelo `Program.cs`.

Iniciar a aplicação com migrações automáticas habilitadas pode criar ou atualizar o banco local, mesmo sem alterar arquivos rastreados pelo Git. Antes de validar alterações de esquema em um banco com dados importantes, faça backup do arquivo SQLite local.

Regra de evolução:

- alterações de esquema devem ser feitas por migrações versionadas do EF Core ou scripts `.sql` revisáveis;
- não introduza criação manual de tabelas no `Program.cs`; o mecanismo de evolução é o histórico de migrações;
- não remova colunas/tabelas locais sem plano de migração e backup do SQLite local;
- `MonitorEvents` e `PushCommands` podem conter payloads pessoais/sensíveis e devem seguir a política de retenção em [docs/seguranca-privacidade/privacy-and-data-retention.md](../seguranca-privacidade/privacy-and-data-retention.md).

## Comandos seguros

Use estes comandos para validação sem tocar em dados de produção:

```powershell
dotnet restore .\Integracao.ControlID.PoC.sln --locked-mode
dotnet build .\Integracao.ControlID.PoC.sln --no-restore -v:minimal
dotnet test .\tests\Integracao.ControlID.PoC.Tests\Integracao.ControlID.PoC.Tests.csproj --no-build -v:minimal
dotnet test .\tests\Integracao.ControlID.PoC.E2E\Integracao.ControlID.PoC.E2E.csproj --no-build -v:minimal
dotnet format .\Integracao.ControlID.PoC.sln --verify-no-changes --no-restore -v:minimal
dotnet list .\Integracao.ControlID.PoC.sln package --vulnerable --include-transitive
```

## Comandos que alteram estado local

Estes comandos são esperados para criar arquivos locais, processos ou relatórios:

```powershell
dotnet run --project .\Integracao.ControlID.PoC.csproj
powershell -ExecutionPolicy Bypass -File .\tools\smoke-localhost.ps1
```

O teste smoke inicia o stub local, executa fluxos HTTP e grava relatórios em
`artifacts/`. Uma evidência só entra no [histórico](../historico/relatorios/README.md)
após sanitização e revisão humana.

## Cópia de segurança local

Antes de validar mudanças de schema em um banco local com dados importantes, gere uma cópia segura:

```powershell
powershell -ExecutionPolicy Bypass -File .\tools\backup-sqlite.ps1
powershell -ExecutionPolicy Bypass -File .\tools\restore-smoke-sqlite.ps1
```

Com a aplicação compilada, o script gera um snapshot SQLite on-line em
`artifacts/backups/`, sem copiar separadamente WAL e SHM. Os backups podem
conter dados pessoais, sessões, logs e payloads brutos; não os versione nem
compartilhe sem autorização.

O fluxo protegido exige EFS na área temporária do Windows e grava o backup
final com DPAPI. O ensaio aplica migrações na cópia temporária, verifica
integridade, esquema e valores protegidos, remove a cópia e guarda o manifesto.

Restrinja permissões locais de SQLite, logs e backups no host com:

```powershell
powershell -ExecutionPolicy Bypass -File .\tools\harden-local-state.ps1
```

O mapa completo de tabelas, índices, riscos de integridade e procedimento de restauração está em [docs/dados/data-model-and-recovery.md](data-model-and-recovery.md).

## Requisitos para ambientes não Development

Ambientes fora de `Development` devem configurar:

- `AllowedHosts` sem wildcard `*`.
- `CallbackSecurity:RequireSharedKey=true`.
- `CallbackSecurity:SharedKey` com valor secreto via User Secrets, variável de ambiente ou cofre externo.
- `CallbackSecurity:RequireSignedRequests=true`.
- `ControlIDApi:RequireAllowedDeviceHosts=true`, com os hosts permitidos configurados.
- `OpenApi:Enabled=false`.

Sem esses valores, a aplicação falha na inicialização para evitar exposição acidental dos callbacks e endpoints push.

## Primeiro início e arquivos gerados

```mermaid
flowchart TD
    Start["Processo inicia"] --> Config["Valida configuração segura"]
    Config --> Pending["Compara migrações aplicadas e pendentes"]
    Pending -->|Development ou opt-in| Migrate["Aplica migrações"]
    Pending -->|Sem opt-in| ReadyFail["Readiness não saudável"]
    Migrate --> Ready["Readiness saudável"]
    Ready --> Runtime["Cria logs e opera SQLite"]
```

| Caminho | Quando surge | Tratamento |
| --- | --- | --- |
| `integracao_controlid.db` | Primeiro acesso ao contexto após migração | Estado local; nunca versionar |
| `integracao_controlid.db-wal`/`-shm` | SQLite em modo WAL | Preservar com o banco ativo em contenção; não copiar separadamente para o snapshot |
| `Logs/` | Inicialização do Serilog | Aplicar retenção e mascaramento |
| `artifacts/` | Smoke, backup e gates | Evidência local, fora do Git |

Inspeção do estado local, sem sobrescrever o banco ativo:

```powershell
Get-Item .\integracao_controlid.db* -ErrorAction SilentlyContinue
dotnet ef migrations list --project .\Integracao.ControlID.PoC.csproj --no-build
powershell -ExecutionPolicy Bypass -File .\tools\restore-smoke-sqlite.ps1
```

Não abra o banco ativo com ferramenta que altere journal, schema ou pragmas. Para
investigação, trabalhe sobre uma cópia protegida e registre a origem.

## Compatibilidade do host

| Ambiente | Comportamento esperado | Atenção |
| --- | --- | --- |
| Windows local | SQLite, DPAPI e fortalecimento de ACL disponíveis | OneDrive e antivírus podem aumentar latência ou bloquear arquivos |
| Linux local ou contêiner | SQLite funciona; permissões seguem usuário e volume Linux | DPAPI e ACL do Windows não se aplicam |
| Volume persistente | Banco e logs sobrevivem à troca do contêiner | Validar proprietário, espaço, backup e restauração |
| Compartilhamento de rede | Não homologado para o arquivo SQLite ativo | Bloqueio e semântica de arquivo podem ser incompatíveis |

Registre caminho absoluto, sistema de arquivos, usuário do processo e estratégia
de cópia antes de tratar um host como candidato operacional.

## Navegação documental

- [Voltar ao índice deste domínio](README.md).
- [Abrir a central de documentação](../README.md).
