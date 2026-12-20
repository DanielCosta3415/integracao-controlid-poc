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
            await RunHost(root, keys, connection, async (client, token) =>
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

            await RunHost(root, keys, connection, async (client, token) =>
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
        Func<HttpClient, CancellationToken, Task> exercise)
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
                await exercise(client, timeout.Token);
                return;
            }
            throw new InvalidOperationException("O processo de teste terminou antes de anunciar a porta local.");
        }
        finally
        {
            // Simula uma interrupção após a resposta, sem desligamento gracioso do host.
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await process.WaitForExitAsync(cleanup.Token);
            await Task.WhenAll(stderr, drain).WaitAsync(cleanup.Token);
        }
    }
}
