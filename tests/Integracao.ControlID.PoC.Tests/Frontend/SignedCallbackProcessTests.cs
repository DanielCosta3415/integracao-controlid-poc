using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Integracao.ControlID.PoC.Data;
using Integracao.ControlID.PoC.Services.Callbacks;
using Integracao.ControlID.PoC.Services.Database;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace Integracao.ControlID.PoC.Tests.Frontend;

public sealed class SignedCallbackProcessTests
{
    private const string Application = "Synthetic.Callback.Recovery";
    private const string Query = "?device_id=fixture";
    private const string Payload = """{"synthetic":"process-recovery-marker"}""";
    private readonly string _key = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
    private readonly CancellationToken _token = TestContext.Current.CancellationToken;

    [Fact]
    public async Task Acknowledged_callbacks_survive_abrupt_exit_and_replay_without_duplicate_writes()
    {
        var root = Directory.CreateTempSubdirectory("poc-callback-recovery-");
        try
        {
            var keys = root.CreateSubdirectory("keys");
            var connection = new SqliteConnectionStringBuilder
            {
                DataSource = Path.Combine(root.FullName, "events.db"),
                Pooling = false
            };
            string[] paths = ["/new_user_identified.fcgi", "/device_is_alive.fcgi", "/api/notifications/card"];
            var timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
            var nonces = paths.ToDictionary(path => path, _ => Guid.NewGuid().ToString("N"));
            await RunHost(root, keys, connection, async (client, token, _) =>
            {
                // A falha deve liberar a reserva do nonce no mesmo processo.
                await using var db = new SqliteConnection(connection.ToString());
                await db.OpenAsync(token);
                await using var command = db.CreateCommand();
                command.CommandText = """
                    CREATE TRIGGER RejectReceipt BEFORE INSERT ON MonitorEvents
                    BEGIN SELECT RAISE(ABORT, 'synthetic-write-failure'); END;
                    """;
                await command.ExecuteNonQueryAsync(token);
                foreach (var path in paths)
                    await Send(client, path, timestamp, nonces[path], HttpStatusCode.InternalServerError, token);
                Assert.Empty(await ReadEvents(connection, keys));
                command.CommandText = "DROP TRIGGER RejectReceipt";
                await command.ExecuteNonQueryAsync(token);
                foreach (var path in paths)
                    await Send(client, path, timestamp, nonces[path], HttpStatusCode.OK, token);
            });

            var original = await ReadEvents(connection, keys);
            Assert.Single(original, e => e.Type == "identification:" + paths[0]);
            Assert.Single(original, e => e.Type == "callback:" + paths[1]);
            Assert.Single(original, e => e.Type == "monitor:card:" + paths[2]);
            Assert.Equal(3, original.Length);

            await RunHost(root, keys, connection, async (client, token, _) =>
            {
                foreach (var path in paths)
                    await Send(client, path, timestamp, nonces[path], HttpStatusCode.Conflict, token);
                var replayed = await ReadEvents(connection, keys);
                Assert.Equal(original.OrderBy(e => e.Id), replayed.OrderBy(e => e.Id));
                await Send(client, paths[2], timestamp, Guid.NewGuid().ToString("N"), HttpStatusCode.OK, token);
            });

            var recovered = await ReadEvents(connection, keys);
            Assert.Equal(4, recovered.Select(e => e.Id).Distinct().Count());
            Assert.Equal(4, recovered.Length);
            Assert.All(original, e => Assert.Contains(e, recovered));
            Assert.Equal("monitor:card:" + paths[2], Assert.Single(recovered.Except(original)).Type);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Interrupted_write_preserves_prior_receipt_and_allows_exactly_one_retry(bool useWal)
    {
        const string path = "/api/notifications/card";
        var root = Directory.CreateTempSubdirectory("poc-interrupted-commit-");
        try
        {
            var keys = root.CreateSubdirectory("keys");
            var connection = new SqliteConnectionStringBuilder
            {
                DataSource = Path.Combine(root.FullName, "events.db"),
                Pooling = false
            };
            var timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
            var saved = Guid.NewGuid().ToString("N");
            var interrupted = Guid.NewGuid().ToString("N");
            Guid originalId = default;
            await RunHost(root, keys, connection, async (client, token, process) =>
            {
                await Send(client, path, timestamp, saved, HttpStatusCode.OK, token);
                originalId = Assert.Single(await ReadEvents(connection, keys)).Id;

                await using var reader = new SqliteConnection(connection.ToString());
                await reader.OpenAsync(token);
                await using var command = reader.CreateCommand();
                command.CommandText = useWal ? "PRAGMA journal_mode" : "PRAGMA journal_mode=DELETE";
                Assert.Equal(useWal ? "wal" : "delete", await command.ExecuteScalarAsync(token));

                // Apenas a inserção de cartão modifica as páginas da tabela de prova.
                command.CommandText = """
                    CREATE TABLE ReceiptProbe (marker BLOB);
                    WITH RECURSIVE ids(n) AS (
                        VALUES(1) UNION ALL SELECT n+1 FROM ids WHERE n<256
                    ) INSERT INTO ReceiptProbe SELECT zeroblob(1024) FROM ids;
                    CREATE TRIGGER TraceCard AFTER INSERT ON MonitorEvents
                    WHEN NEW.EventType = 'monitor:card:/api/notifications/card'
                    BEGIN
                        UPDATE ReceiptProbe SET marker = randomblob(1024);
                    END;
                    """;
                await command.ExecuteNonQueryAsync(token);
                if (useWal)
                {
                    // Força páginas não confirmadas a sair do cache e mantém a instrução
                    // ativa por tempo limitado enquanto o processo de teste observa o WAL.
                    command.CommandText = """
                        CREATE TRIGGER SpillCard AFTER UPDATE ON ReceiptProbe
                        WHEN NEW.rowid = 1
                        BEGIN
                            INSERT INTO ReceiptProbe VALUES (zeroblob(8388608));
                            WITH RECURSIVE tick(n) AS (
                                VALUES(0) UNION ALL SELECT n+1 FROM tick WHERE n<5000000
                            ) SELECT max(n) FROM tick;
                        END;
                        PRAGMA wal_checkpoint(TRUNCATE);
                        """;
                    await command.ExecuteNonQueryAsync(token);
                }
                var journal = connection.DataSource + (useWal ? "-wal" : "-journal");
                Assert.False(File.Exists(journal) && new FileInfo(journal).Length > 0);
                using var transaction = reader.BeginTransaction(deferred: true);
                command.Transaction = transaction;
                const string query = "SELECT COUNT(*) FROM MonitorEvents";
                command.CommandText = query;
                Assert.Equal(1L, await command.ExecuteScalarAsync(token));

                await using var probe = new SqliteConnection(connection.ToString());
                await probe.OpenAsync(token);
                Assert.Equal(SQLitePCL.raw.SQLITE_OK, SQLitePCL.raw.sqlite3_exec(probe.Handle!, query));
                var pending = Send(client, path, timestamp, interrupted, HttpStatusCode.OK, token);
                try
                {
                    while (true)
                    {
                        token.ThrowIfCancellationRequested();
                        Assert.False(pending.IsCompleted);
                        var file = new FileInfo(journal);
                        if (file.Exists && file.Length > 200_000)
                        {
                            if (useWal)
                                break;
                            // No modo DELETE, o escritor pendente impede novas leituras.
                            var result = SQLitePCL.raw.sqlite3_exec(probe.Handle!, query);
                            if (result == SQLitePCL.raw.SQLITE_BUSY)
                                break;
                            Assert.Equal(SQLitePCL.raw.SQLITE_OK, result);
                        }
                        await Task.Delay(10, token);
                    }
                    Assert.Equal(1L, await command.ExecuteScalarAsync(token));
                    Assert.False(pending.IsCompleted);
                }
                finally
                {
                    if (!process.HasExited)
                        process.Kill(entireProcessTree: true);
                }
                await process.WaitForExitAsync(token);
                await Assert.ThrowsAnyAsync<HttpRequestException>(() => pending);
            }, useWal);

            await using (var recovery = new SqliteConnection(connection.ToString()))
            {
                await recovery.OpenAsync(_token);
                await using var check = recovery.CreateCommand();
                check.CommandText = "PRAGMA integrity_check";
                Assert.Equal("ok", await check.ExecuteScalarAsync(_token));
                check.CommandText = "SELECT COUNT(*) FROM ReceiptProbe WHERE marker = zeroblob(1024)";
                Assert.Equal(256L, await check.ExecuteScalarAsync(_token));
                check.CommandText = "DROP TRIGGER TraceCard";
                await check.ExecuteNonQueryAsync(_token);
            }

            Assert.Equal(originalId, Assert.Single(await ReadEvents(connection, keys)).Id);
            await RunHost(root, keys, connection, async (client, token, _) =>
            {
                await Send(client, path, timestamp, saved, HttpStatusCode.Conflict, token);
                await Send(client, path, timestamp, interrupted, HttpStatusCode.OK, token);
                await Send(client, path, timestamp, interrupted, HttpStatusCode.Conflict, token);
            });
            var recovered = await ReadEvents(connection, keys);
            Assert.Equal(2, recovered.Length);
            Assert.Single(recovered, row => row.Id == originalId);
            Assert.All(recovered, row => Assert.Equal("monitor:card:" + path, row.Type));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Restored_snapshot_rejects_only_receipts_committed_before_its_cutoff()
    {
        const string heartbeat = "/device_is_alive.fcgi";
        const string card = "/api/notifications/card";
        var root = Directory.CreateTempSubdirectory("poc-receipt-snapshot-");
        try
        {
            var keys = root.CreateSubdirectory("keys");
            var source = new SqliteConnectionStringBuilder
            {
                DataSource = Path.Combine(root.FullName, "source.db"),
                Pooling = false
            };
            var timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
            var baseline = Guid.NewGuid().ToString("N");
            var delivery = Guid.NewGuid().ToString("N");
            var before = root.CreateSubdirectory("before");
            var after = root.CreateSubdirectory("after");

            void Capture(DirectoryInfo target)
            {
                SqliteMaintenanceCommand.Snapshot(source.DataSource, Path.Combine(target.FullName, "copy.db"));
                var ring = target.CreateSubdirectory("keys");
                foreach (var key in keys.GetFiles("*.xml"))
                    key.CopyTo(Path.Combine(ring.FullName, key.Name));
            }

            await RunHost(root, keys, source, async (client, token, _) =>
            {
                await Send(client, heartbeat, timestamp, baseline, HttpStatusCode.OK, token);
                Capture(before);
                await Send(client, card, timestamp, delivery, HttpStatusCode.OK, token);
                Capture(after);
            });

            var original = await ReadEvents(source, keys);
            var control = Assert.Single(original, row => row.Type == "callback:" + heartbeat);
            var receipt = Assert.Single(original, row => row.Type == "monitor:card:" + card);
            Assert.Equal(2, original.Length);
            var unrelatedKeys = root.CreateSubdirectory("unrelated");
            foreach (var snapshot in new[] { before, after })
            {
                var includesCard = snapshot == after;
                var copy = new SqliteConnectionStringBuilder
                {
                    DataSource = Path.Combine(snapshot.FullName, "copy.db"),
                    Mode = SqliteOpenMode.ReadWrite,
                    Pooling = false
                };
                var ring = new DirectoryInfo(Path.Combine(snapshot.FullName, "keys"));
                SqliteMaintenanceCommand.VerifyBeforeMigration(copy.DataSource);
                Assert.ThrowsAny<CryptographicException>(() =>
                    SqliteMaintenanceCommand.Verify(copy.DataSource, unrelatedKeys.FullName, null, null, Application));
                Assert.Equal(includesCard ? 2 : 1,
                    SqliteMaintenanceCommand.Verify(copy.DataSource, ring.FullName, null, null, Application));
                var initial = await ReadEvents(copy, ring);
                Assert.Equal(includesCard ? 2 : 1, initial.Length);
                Assert.Contains(control, initial);
                Assert.Equal(includesCard, initial.Contains(receipt));

                async Task AssertReceipts((Guid Id, string Type)[] expected)
                {
                    var actual = await ReadEvents(copy, ring);
                    Assert.Equal(expected.OrderBy(row => row.Id), actual.OrderBy(row => row.Id));
                }

                await RunHost(snapshot, ring, copy, async (client, token, _) =>
                {
                    await Send(client, heartbeat, timestamp, baseline, HttpStatusCode.Conflict, token);
                    await AssertReceipts(initial);
                    await Send(client, card, timestamp, delivery,
                        includesCard ? HttpStatusCode.Conflict : HttpStatusCode.OK, token);
                    await AssertReceipts(original);
                    await Send(client, card, timestamp, delivery, HttpStatusCode.Conflict, token);
                    await AssertReceipts(original);
                    await Send(client, card, timestamp, Guid.NewGuid().ToString("N"), HttpStatusCode.OK, token);
                });
                var recovered = await ReadEvents(copy, ring);
                Assert.Equal(3, recovered.Length);
                Assert.All(original, row => Assert.Contains(row, recovered));
                var fresh = Assert.Single(recovered.Except(original));
                Assert.Equal(receipt.Type, fresh.Type);
                Assert.DoesNotContain(original, row => row.Id == fresh.Id);
            }
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    private async Task<(Guid Id, string Type)[]> ReadEvents(SqliteConnectionStringBuilder connection, DirectoryInfo keys)
    {
        var provider = DataProtectionProvider.Create(keys, b => b.SetApplicationName(Application).DisableAutomaticKeyGeneration());
        var readOnly = new SqliteConnectionStringBuilder(connection.ToString()) { Mode = SqliteOpenMode.ReadOnly };
        var options = new DbContextOptionsBuilder<IntegracaoControlIDContext>()
            .UseSqlite(readOnly.ToString()).EnableServiceProviderCaching(false).Options;
        await using var db = new IntegracaoControlIDContext(options, new SensitiveDataProtector(provider));
        var rows = await db.MonitorEvents.AsNoTracking().ToListAsync(_token);
        Assert.All(rows, row =>
        {
            Assert.Equal("received", row.Status);
            Assert.Equal("fixture", row.DeviceId);
            Assert.Equal(Payload, row.Payload);
        });
        return rows.Select(row => (row.EventId, row.EventType)).ToArray();
    }

    private async Task Send(HttpClient client, string path, string timestamp, string nonce, HttpStatusCode expected, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path + Query)
        {
            Content = new StringContent(Payload, Encoding.UTF8, "application/json")
        };
        request.Headers.Add("X-ControlID-Callback-Key", _key);
        request.Headers.Add("X-ControlID-Timestamp", timestamp);
        request.Headers.Add("X-ControlID-Nonce", nonce);
        request.Headers.Add("X-ControlID-Signature", CallbackSignatureCanonicalizer.ComputeSignature(
            _key, "POST", path, Query, timestamp, nonce, Encoding.UTF8.GetBytes(Payload)));
        using var response = await client.SendAsync(request, token);
        Assert.Equal(expected, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync(token);
        Assert.DoesNotContain("synthetic-write-failure", body);
        Assert.DoesNotContain("process-recovery-marker", body);
        Assert.False(body.Contains(_key, StringComparison.Ordinal));
    }

    private async Task RunHost(DirectoryInfo root, DirectoryInfo keys, SqliteConnectionStringBuilder connection,
        Func<HttpClient, CancellationToken, Process, Task> exercise, bool useWal = true)
    {
        var start = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = root.FullName,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        start.ArgumentList.Add(typeof(Program).Assembly.Location);
        start.Environment.Clear();
        foreach (var name in new[] { "PATH", "SystemRoot", "DOTNET_ROOT", "TEMP", "TMP", "TMPDIR" })
            start.Environment[name] = Environment.GetEnvironmentVariable(name);
        foreach (var name in new[] { "APPDATA", "HOME", "USERPROFILE", "DOTNET_CLI_HOME" })
            start.Environment[name] = root.FullName;
        start.Environment["ASPNETCORE_ENVIRONMENT"] = "Development";
        start.Environment["ASPNETCORE_URLS"] = "http://127.0.0.1:0";
        start.Environment["ConnectionStrings__DefaultConnection"] = connection.ToString();
        start.Environment["Database__Sqlite__WriteAheadLoggingEnabled"] = useWal.ToString();
        start.Environment["DataProtection__KeyPath"] = keys.FullName;
        start.Environment["DataProtection__ApplicationName"] = Application;
        start.Environment["CallbackSecurity__RequireSignedRequests"] = "true";
        start.Environment["CallbackSecurity__RequireSharedKey"] = "true";
        start.Environment["CallbackSecurity__SharedKey"] = _key;
        start.Environment["Serilog__WriteTo__0__Name"] = "Console";
        start.Environment["Serilog__WriteTo__0__Args__outputTemplate"] = "{Message:lj}{NewLine}";
        start.Environment["Serilog__MinimumLevel__Default"] = "Warning";
        start.Environment["Serilog__MinimumLevel__Override__Microsoft.Hosting.Lifetime"] = "Information";

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_token);
        timeout.CancelAfter(TimeSpan.FromSeconds(45));
        using var process = Process.Start(start)!;
        var stderr = process.StandardError.ReadToEndAsync(CancellationToken.None);
        Task drain = Task.CompletedTask;
        try
        {
            const string prefix = "Now listening on: http://127.0.0.1:";
            while (await process.StandardOutput.ReadLineAsync(timeout.Token) is { } line)
            {
                if (!line.StartsWith(prefix, StringComparison.Ordinal))
                    continue;
                var port = int.Parse(line.AsSpan(prefix.Length), CultureInfo.InvariantCulture);
                drain = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
                using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false })
                {
                    BaseAddress = new Uri($"http://127.0.0.1:{port}")
                };
                await exercise(client, timeout.Token, process);
                return;
            }
            throw new InvalidOperationException("O processo de teste terminou antes de anunciar a porta local.");
        }
        finally
        {
            // Encerra somente o host sintético, inclusive se uma asserção falhar.
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await process.WaitForExitAsync(cleanup.Token);
            await Task.WhenAll(stderr, drain).WaitAsync(cleanup.Token);
        }
    }
}
