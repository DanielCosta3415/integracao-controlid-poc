# Implantação, ambientes e resiliência

> **Runbook** · Público: plataforma, SRE e release · Responsável: Plataforma/SRE · Última validação: 2026-08-13.

Escopo: PoC ASP.NET Core 10 MVC/Razor com SQLite local e integração com equipamento
Control iD. Este documento descreve execução reproduzível fora do ambiente local
sem criar implantação automática, DNS real ou credenciais versionadas.

## Ambientes mapeados

| Ambiente | Estado | Evidência | Observação |
| --- | --- | --- | --- |
| Local | Existente | `launchSettings.json`, [README.md](../../README.md), `tools/smoke-localhost.ps1` | Usa `Development`, SQLite local e User Secrets/env vars. |
| Development | Existente | `appsettings.Development.json` | Habilita OpenAPI somente neste ambiente. |
| Homologação (`Staging`) | Configurado | `appsettings.Staging.json`, `.env.example`, Docker/Compose | Requer segredos e hosts configurados pelo ambiente. |
| Produção (`Production`) | Configurado | `appsettings.Production.json`, `.env.example`, Docker/Compose | A inicialização falha se hosts, chave compartilhada, assinatura e lista de permissões de saída não forem configurados. |
| Pré-visualização (`Preview`) | Ausente | Sem provedor ou manifesto dedicado | Use ramificação ou serviço efêmero com as mesmas variáveis de homologação. |

Não há provedor cloud versionado. Qualquer Render, Azure, AWS, GCP, Fly.io, VPS ou
Kubernetes deve ser configurado por decisão humana e sem credenciais no Git.

## Configuração obrigatória fora de Development

Use variáveis no formato nativo do ASP.NET Core. `.env.example` contém placeholders
seguros para Compose; copie para `.env` e substitua todos os valores antes de uso.

Variáveis mínimas:

- `ASPNETCORE_ENVIRONMENT=Staging` ou `Production`.
- `ASPNETCORE_URLS=http://+:8080` no container.
- `AllowedHosts` com host real, sem `*`, `localhost` ou placeholders.
- `ConnectionStrings__DefaultConnection=Data Source=/app/data/integracao_controlid.db`
  ou caminho de volume persistente equivalente.
- `DataProtection__KeyPath=/app/data/data-protection-keys` no mesmo volume
  persistente, para preservar cookies e antiforgery entre reinicializações.
- `DATA_PROTECTION_CERTIFICATE_FILE` apontando para PKCS#12 fora do repositório.
- `DATA_PROTECTION_CERTIFICATE_PASSWORD_FILE` apontando para arquivo de segredo
  montado somente no processo; não coloque a senha em `.env`.
- `Database__Encryption__RequireProtectedSensitiveColumns=true`.
- `Database__Encryption__ProtectLegacyDataOnStartup=false` na execução normal.
- `Database__Encryption__RequireEncryptedVolume=true` e
  `Database__Encryption__EncryptedVolumeAttested=true` somente após validar o
  volume criptografado no host ou provedor.
- `Security__RequireHttps=true`; o TLS externo termina no proxy confiável, que
  encaminha `X-Forwarded-Proto` após configurar `KnownProxies`.
- `Database__ApplyMigrationsOnStartup=false` na instância que atende tráfego.
- `Database__ExitAfterMigrations=false` na execução normal.
- `CallbackSecurity__RequireSharedKey=true`.
- `CallbackSecurity__SharedKey` com valor real, não placeholder, mínimo de 32 caracteres.
- `CallbackSecurity__RequireSignedRequests=true`.
- `CallbackSecurity__AllowLoopback=false` em ambiente exposto.
- `ControlIDApi__RequireAllowedDeviceHosts=true`.
- `ControlIDApi__RequireHttpsDeviceUrls=true`.
- `ControlIDApi__AllowedDeviceHosts__0` com o host/IP permitido do equipamento.
- `OpenApi__Enabled=false`.
- `Observability__Metrics__AllowAnonymous=false`.
- `Serilog__WriteTo__1__Args__retainedFileCountLimit=14` ou valor aprovado.
- `Serilog__WriteTo__1__Args__fileSizeLimitBytes=10000000` ou limite aprovado.

Reverse proxy:

- `ForwardedHeaders__Enabled=false` por padrão.
- Habilite apenas atrás de proxy confiável.
- Quando habilitar fora de Development, configure `ForwardedHeaders__KnownProxies__0`
  com IP real do proxy ou load balancer.

## Infraestrutura de contêiner

Artefatos versionados:

- `Dockerfile`: construção multiestágio com SDK `10.0.302-noble` e runtime
  `10.0.16-noble`, usuário não root, porta `8080`, volume esperado para
  `/app/data` e `/app/Logs` e healthcheck em `/health/ready`. As versões são
  separadas e fixas para permanecerem compatíveis com `global.json`; `curl` é
  instalado sem pacotes recomendados e usado exclusivamente pelo healthcheck.
- `.dockerignore`: remove Git, bin/obj, logs, artefatos, `.env` e SQLite local do
  contexto de build.
- `docker-compose.yml`: execução local/container com volumes nomeados, portas,
  healthcheck e variáveis obrigatórias.

Comandos:

```powershell
docker build -t integracao-controlid-poc:local .
docker compose config
docker compose up --build
```

Health checks:

- Liveness: `GET /health/live`, anônimo e com apenas o estado agregado.
- Readiness: `GET /health/ready`, anônimo e com apenas o estado agregado.
- Diagnóstico: `GET /health/details`, restrito a administrador.
- Métricas: `GET /metrics` com usuário administrador.

## Sequência de inicialização e prontidão

Esta sequência separa o processo exclusivo de migração do processo que recebe
tráfego. Ela representa o procedimento recomendado para ambiente persistente;
em `Development`, a configuração pode aplicar migrações no próprio startup.

```mermaid
sequenceDiagram
    actor Release as Responsável pela liberação
    participant Backup as Backup operacional
    participant Migrator as Processo exclusivo de migração
    participant Validation as Validação de configuração
    participant DB as SQLite e Data Protection
    participant App as Processo web
    participant Health as Liveness e readiness

    Release->>Backup: Gera snapshot SQLite e preserva chaves
    Backup-->>Release: Manifesto e restore-smoke válidos
    Release->>Migrator: Inicia com ApplyMigrationsOnStartup=true e ExitAfterMigrations=true
    Migrator->>Validation: Valida ambiente, hosts, ingressos e egressos
    alt Configuração insegura
        Validation-->>Release: Startup falha sem alterar tráfego
    else Configuração válida
        Migrator->>DB: Database.Migrate em processo único
        DB-->>Migrator: Migrações aplicadas
        Migrator-->>Release: Processo encerra com sucesso
        Release->>App: Inicia com ApplyMigrationsOnStartup=false
        App->>Validation: Repete validações de runtime
        App->>DB: Abre estado e aplica política SQLite
        App->>Health: Publica /health/live e /health/ready
        alt Banco acessível e sem migração pendente
            Health-->>Release: Ready para receber tráfego
        else Banco indisponível ou schema pendente
            Health-->>Release: Not ready, bloquear tráfego e investigar
        end
    end
```

Readiness saudável não substitui smoke funcional, contrato do equipamento nem
aprovação operacional. Liveness saudável indica apenas que o processo responde.

## Procedimento de implantação

1. Criar ou atualizar `.env` fora do Git com base em `.env.example`.
2. Garantir volume persistente e criptografado para `/app/data` e `/app/Logs`; a
   cópia de `/app/data` deve preservar SQLite e chaveiro. Guardar também o
   certificado e a senha em cofre ou mídia separada com acesso controlado.
3. Validar a configuração sem iniciar:

```powershell
docker compose config
```

4. Construir a imagem:

```powershell
docker build --pull -t integracao-controlid-poc:<versao> .
```

5. Em banco legado, executar `tools/protect-sensitive-sqlite-data.ps1` com
   `-ConfirmProtection`; o script cria backup protegido e ensaia a restauração
   antes de converter as colunas.
6. Depois do backup, aplicar migrations em um processo único que encerra ao
   concluir. Não execute este comando em paralelo:

```powershell
docker compose run --rm -e Database__ApplyMigrationsOnStartup=true -e Database__ExitAfterMigrations=true integracao-controlid-poc
```

7. Subir em Staging com `Database__ApplyMigrationsOnStartup=false`:

```powershell
docker compose up --build
```

8. Validar:

```powershell
powershell -ExecutionPolicy Bypass -File .\tools\observability-check.ps1 -OfflineValidateOnly
powershell -ExecutionPolicy Bypass -File .\tools\test-readiness-gates.ps1 -RunContainerBuild
```

9. Contra ambiente rodando, validar health/readiness e métricas com credencial local:

```powershell
$env:OBSERVABILITY_BASE_URL = "http://localhost:8080"
powershell -ExecutionPolicy Bypass -File .\tools\observability-check.ps1
```

10. Para release sem exceções, rode o gate estrito em ambiente preparado:

```powershell
powershell -ExecutionPolicy Bypass -File .\tools\test-readiness-gates.ps1 -ReleaseGate
```

O `-ReleaseGate` exige também `ops.local.json` preenchido fora do Git, baseado em
`ops.example.json`, para bloquear release sem ownership, on-call, RTO/RPO,
backup externo, provedor/DNS/TLS/sizing, DPO/jurídico quando aplicável,
scanners externos, FinOps/capacidade e contingência física validados.

O fechamento das lacunas externas fica em [docs/operacao/residual-risk-closure.md](residual-risk-closure.md).

## Reversão técnica

Para incidentes ativos, use também [docs/operacao/incident-response-and-dr.md](incident-response-and-dr.md), que define
severidade, comunicação, escalonamento, preservação de evidências e validação
pós-reversão.

1. Preservar volume `/app/data`, chaveiro, certificado e acesso à senha antes de trocar versão.
2. Manter a imagem anterior tagueada, por exemplo `integracao-controlid-poc:<versao-anterior>`.
3. Se o novo container falhar em `/health/ready`, parar somente o serviço novo.
4. Subir a tag anterior com o mesmo `.env` e os mesmos volumes.
5. Validar `/health/live`, `/health/ready`, login local e logs.
6. Se a falha envolver schema SQLite, restaurar cópia apenas em ambiente controlado
   usando `tools/restore-smoke-sqlite.ps1`; não sobrescreva dados reais sem
   confirmação humana.

Para preparação operacional, gere backup com restore-smoke e espelhamento:

```powershell
$env:CONTROLID_BACKUP_MIRROR_DIRECTORY = "\\servidor-seguro\backups\controlid-poc"
powershell -ExecutionPolicy Bypass -File .\tools\backup-sqlite-operational.ps1 -RunRestoreSmoke
```

## Riscos de ambiente

| Risco | Severidade | Controle atual |
| --- | --- | --- |
| Provedor de nuvem ausente | Média | Docker, Compose e guia operacional; a escolha do provedor requer decisão humana. |
| TLS/DNS fora do repo | Alta | Deve ser terminado no proxy/provedor; app bloqueia configs inseguras fora de Development. |
| Equipamento físico não disponível na CI | Alta | `-RequireHardwareContract` e `-ReleaseGate` bloqueiam release quando exigido. |
| Secrets reais fora do Git | Alta | `.env.example`, User Secrets, secret scan e validação contra placeholders. |
| SQLite local em container sem volume criptografado | Alta | Compose usa volume nomeado, a aplicação exige atestado fora de Development e a operação deve comprovar a proteção do provedor. |
| Chaves de sessão perdidas ou expostas | Alta | Chaveiro persistente protegido por certificado PKCS#12; certificado e senha acompanham backup sob controles separados. |
| Forwarded headers com proxy não confiável | Alta | Desabilitado por padrão; exige `KnownProxies` fora de Development. |

## Topologia de referência independente de provedor

```mermaid
flowchart TB
    Internet["Rede autorizada"] --> TLS["TLS e proxy reverso"]
    TLS --> App["Uma instância da PoC"]
    App --> Data["Volume persistente SQLite"]
    App --> Logs["Volume de logs com retenção"]
    App --> Device["Rede ou host Control iD permitido"]
    Data --> Backup["Destino de backup fora do host"]
    Backup --> Restore["Exercício de restauração"]
```

Essa referência não promete alta disponibilidade. SQLite pressupõe uma instância
gravadora e volume persistente. Um provedor real deve documentar CPU, memória,
armazenamento, TLS, DNS, backup, retenção, região, custo e responsável em
`ops.local.json`.

## Lista de verificação pós-implantação

1. Confirmar imagem/tag e configuração sem exibir segredos.
2. Validar `/health/live` e `/health/ready` antes de liberar tráfego.
3. Fazer login local com conta de teste autorizada e papel esperado.
4. Consultar endpoint de leitura no stub ou equipamento homologado.
5. Confirmar logs correlacionados, métricas e ausência de 5xx novos.
6. Validar volumes, espaço livre, backup e alerta de retenção.
7. Registrar horário, executor, versão, evidências e decisão de seguir ou reverter.

A reversão só termina quando a versão anterior está saudável, dados permanecem
consistentes e sinais operacionais voltaram à linha de base. Migração de schema
exige plano próprio; restaurar código não reverte dados automaticamente.

## Pacote mínimo de evidência

| Item | Conteúdo permitido | Local |
| --- | --- | --- |
| Versão | Commit, imagem e horário | Registro da liberação |
| Configuração | Nomes das variáveis e estados, nunca valores secretos | Repositório operacional restrito |
| Banco | Migração aplicada, backup e resultado de restauração | Evidência de dados restrita |
| Saúde | Estado de `live`, `ready`, métricas e erro 5xx | Painel ou relatório sanitizado |
| Integração | Modelo, firmware, licença e contrato aprovado | Evidência de bancada restrita |
| Decisão | Executor, aprovador, seguir ou reverter | Registro da liberação |

Sem provedor escolhido, este pacote é um contrato de conteúdo. Região, serviço,
TLS, cofre de segredos, limites e URL reais só devem ser preenchidos após decisão
humana registrada em `ops.local.json`.

## Navegação documental

- [Voltar ao índice deste domínio](README.md).
- [Abrir a central de documentação](../README.md).
