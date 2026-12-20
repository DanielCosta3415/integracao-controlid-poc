# Linha de base de desempenho e capacidade

> **Referência** · Público: desenvolvimento, QA, SRE e FinOps · Responsável: QA · Última validação: 2026-08-13.

Este documento governa medições reproduzíveis sem hardware. Ele complementa
[docs/operacao/finops-capacity.md](../operacao/finops-capacity.md); números do simulador não representam limite de um
equipamento Control iD.

## Melhorias protegidas

- paginação oficial de 100 itens com um registro adicional para detectar a
  próxima página; a página é lida uma vez por chamada e reutilizada na resposta.
  Em requisições GET do MVC, somente a ação `Index` aplica o número de página
  da consulta. Detalhes, edição e exclusão mantêm a primeira janela limitada;
- páginas locais limitadas e consultas `AsNoTracking()`;
- transferência binária direta em blocos, limitada a 256 MiB;
- respostas JSON paginadas sem cópia adicional de `JsonDocument`;
- até quatro chamadas simultâneas por equipamento e fila máxima de 16;
- índice de expiração de nonces com remoção por vencimento e identificador em
  O(log n) após falha de persistência, em vez de busca linear. A contrapartida
  é consultar o menor vencimento em O(log n) em vez de O(1) e alocar um nó por
  reserva. Esses custos teóricos não representam uma medição de latência;
- galeria de logos paralela sob o limitador por equipamento;
- SQLite com solicitação de `WAL`, espera ocupada de 5 s, chaves estrangeiras e
  `synchronous=NORMAL`. Confira o campo `JournalMode` no log de inicialização:
  `wal` confirma o modo, `memory` indica o diário em memória, `disabled` indica
  que a política não solicitou a mudança e `unknown` indica ausência de resposta
  útil. Nesse último caso, consulte `PRAGMA journal_mode;` na conexão antes de
  assumir que o banco opera em WAL;
- simulador sem serialização intermediária na resposta de objetos;
- cancelamento propagado nos downloads e no upload de vídeo;
- proteção retroativa linear por `rowid` e readiness sem contagens completas recorrentes;
- filtros e paginação de `access_logs` enviados ao equipamento antes da materialização;
- consultas independentes de GPIO, VPN, catraca, hardware e modos executadas em paralelo sob o limitador;
- lote facial limitado a 20 arquivos e 20 MiB agregados;
- métricas, circuit breaker e varreduras de capacidade com cardinalidade e frequência limitadas.

## Concorrência na sessão do equipamento

Na mesma instância, as ações marcadas com `DeviceSessionWriteAttribute`
(conectar, autenticar no equipamento, validar, limpar e encerrar a sessão
local ou remota) compartilham uma fila por faixa de cookies de sessão com
os formulários MVC marcados com `ValidateAntiForgeryTokenAttribute`.
Isso inclui formulários locais: um envio demorado pode atrasar outro na
mesma faixa. O formulário em espera passa pela validação antifalsificação
com o estado atualizado; a fila não elimina envios duplicados válidos.
A proteção começa antes de `UseSession` e termina após a persistência, para
que uma validação atrasada não sobrescreva um login posterior. Novas ações
que escrevam nesse estado também devem receber o atributo.

São 1.024 faixas, cada uma com uma operação em execução e uma em espera.
O excesso recebe HTTP 429 sem efetuar a ação. A espera respeita o cancelamento
da requisição e depende da duração da operação anterior. Cookies distintos
podem disputar a mesma faixa sem compartilhar dados. Rotas sem essas marcações, requisições
sem cookie de sessão e processos distintos não são coordenados. Não extrapole
essa garantia para várias réplicas. Teste de integração:
`DelayedExpiry_CannotOverwriteNewLogin_WhenAnotherWriteIsQueued` e
`Device_forms_and_login_are_ordered_before_reading_session`.

## Método

`tools/performance-baseline.ps1` inicia um stub isolado, recria massas de 100,
1.000 e 10.000 registros, aquece o endpoint, coleta 20 amostras sequenciais e
executa uma rajada de 20 requisições. Cada leitura solicita a última página de
100 usuários; dessa forma, o simulador atravessa o conjunto até o deslocamento
correspondente, em vez de medir somente o custo constante da primeira página. O
relatório inclui p50, p95, p99, req/s, bytes, CPU, memória e delta de memória. A
massa de 100.000 é opcional com `-IncludeMaximumDataset`.

```powershell
powershell -ExecutionPolicy Bypass -File .\tools\performance-baseline.ps1 -FailOnBudget
```

Artefatos ignorados pelo Git:

- `artifacts/performance/baseline-latest.md`;
- `artifacts/performance/baseline-latest.json`.

## Resultado de referência

Execução local em 2026-08-13:

| Massa | p95 observado | Vazão observada | Memória do stub |
| ---: | ---: | ---: | ---: |
| 100 | 1,86 ms | 53,75 req/s | 63,73 MiB |
| 1.000 | 1,10 ms | 61,70 req/s | 73,84 MiB |
| 10.000 | 1,17 ms | 61,99 req/s | 124,54 MiB |
| 100.000 | 5,00 ms | 48,49 req/s | 506,15 MiB |

Os valores variam por máquina e carga concorrente. O orçamento bloqueante e
deliberadamente tolerante é p95 de até 1.000 ms e memória de até 768 MiB. Ele
detecta regressões graves; comparação fina exige mesma máquina, SDK, processo e
amostra.

## Complexidade esperada

| Operação | Tempo | Espaço adicional |
| --- | --- | --- |
| Busca de endpoint no catálogo indexado | `O(1)` | `O(1)` |
| Paginação de `load_objects` | `O(offset + pageSize)` | `O(pageSize)` |
| Create-or-modify no stub | `O(n + m)` | `O(n)` para índice |
| Destruição de objetos no stub | `O(n)` | `O(n)` para sobreviventes |
| Proteção retroativa por coluna | `O(n)` | `O(100)` por lote |
| Relatório local de privacidade | uma viagem ao SQLite para oito contagens | `O(25)` parâmetros candidatos |
| Sanitização de consulta | `O(c)` | `O(c)` |
| Leitura/stream binário | `O(bytes)` | `O(buffer)` de aproximadamente 80 KiB |
| Limpeza de nonce expirado | `O(k log n)` | `O(n)` |
| Listagem SQLite paginada | Dependente de índice e limite | `O(pageSize)` |

## Interpretação e limite

Não compare esses números diretamente com SLA de produção. O teste físico deve
medir latência de LAN, tamanho real de payload, concorrência aceita pelo firmware,
tempo de mídia, reinicialização e efeitos de licença. Regressão local acima do
orçamento bloqueia a entrega; resultado dentro dele não elimina o gate físico.

## Navegação documental

- [Voltar ao índice deste domínio](README.md).
- [Abrir a central de documentação](../README.md).
