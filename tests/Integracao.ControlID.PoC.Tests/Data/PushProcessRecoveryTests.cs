using System.Diagnostics;
using System.Security.Cryptography;
using Integracao.ControlID.PoC.Data;
using Integracao.ControlID.PoC.Services.Database;
using Integracao.ControlID.PoC.Services.Push;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Integracao.ControlID.PoC.Tests.Data;

public sealed class PushProcessRecoveryTests
{
    private const string Application = "Synthetic.Push.Recovery";
    private const string Payload = """{"fixture":"synthetic-push-marker"}""";
    private readonly CancellationToken _token = TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Recovery_observes_only_committed_results_and_requires_original_keys(bool commit)
    {
        var root = Directory.CreateTempSubdirectory("poc-push-recovery-");
        try
        {
            var keys = root.CreateSubdirectory("keys");
            var source = Path.Combine(root.FullName, "source.db");
            var copy = Path.Combine(root.FullName, "copy.db");
            var id = Guid.NewGuid();
            await using (var db = Open(source, keys, create: true))
            {
                await db.Database.MigrateAsync(_token);
                await db.Database.ExecuteSqlRawAsync("PRAGMA journal_mode=WAL;", _token);
                var workflow = Workflow(db);
                var queued = await workflow.QueueOnceAsync(new() { DeviceId = "fixture", Payload = Payload }, id);
                Assert.True(queued!.IsQueued);
                Assert.Equal(id, (await workflow.DeliverNextAsync("fixture"))!.CommandId);
                await using var transaction = await db.Database.BeginTransactionAsync(_token);
                Assert.NotNull(await workflow.StoreResultAsync(id, "{}", "fixture", "", "completed"));
                if (commit)
                    await transaction.CommitAsync(_token);

                // Uma conexão externa não deve observar o resultado ainda em transação.
                await RunMaintenance(root, keys, "sqlite-snapshot", source, copy);
            }

            var output = await RunMaintenance(root, keys, "sqlite-verify-restore", copy);
            Assert.Contains("Protected values verified: 2.", output);
            Assert.Throws<InvalidDataException>(() =>
                SqliteMaintenanceCommand.Verify(copy, null, null, null, Application));
            Assert.ThrowsAny<CryptographicException>(() =>
                SqliteMaintenanceCommand.Verify(copy, keys.FullName, null, null, Application + ".other"));
            Assert.ThrowsAny<CryptographicException>(() =>
                SqliteMaintenanceCommand.Verify(copy, root.CreateSubdirectory("other").FullName, null, null, Application));

            await using var restored = Open(copy, keys, create: false);
            var recovery = Workflow(restored);
            var row = Assert.Single(await recovery.GetAllAsync());
            Assert.Equal(id, row.CommandId);
            Assert.Equal(Payload, row.Payload);
            Assert.Equal(commit ? PushCommandStatuses.Completed : PushCommandStatuses.DeliveryUncertain, row.Status);
            Assert.Null(await recovery.DeliverNextAsync("fixture"));
            Assert.Null(await recovery.StoreResultAsync(id, "{}", "other", "", "completed"));
            Assert.NotNull(await recovery.StoreResultAsync(id, "{}", "fixture", "", "completed"));
            Assert.Null(await recovery.StoreResultAsync(id, "{}", "fixture", "", "failed"));
            Assert.Equal(PushCommandStatuses.Completed, (await recovery.GetByIdAsync(id))!.Status);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    private static IntegracaoControlIDContext Open(string path, DirectoryInfo keys, bool create)
    {
        var connection = new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Pooling = false,
            Mode = create ? SqliteOpenMode.ReadWriteCreate : SqliteOpenMode.ReadWrite
        };
        var provider = DataProtectionProvider.Create(keys, builder =>
        {
            builder.SetApplicationName(Application);
            if (!create)
                builder.DisableAutomaticKeyGeneration();
        });
        // Os conversores do modelo capturam o protetor: não reutilizar o modelo da origem.
        var options = new DbContextOptionsBuilder<IntegracaoControlIDContext>()
            .UseSqlite(connection.ToString()).EnableServiceProviderCaching(false).Options;
        return new IntegracaoControlIDContext(options, new SensitiveDataProtector(provider));
    }

    private static PushCommandWorkflowService Workflow(IntegracaoControlIDContext db) =>
        new(new PushCommandRepository(db, NullLogger<PushCommandRepository>.Instance),
            NullLogger<PushCommandWorkflowService>.Instance);

    private async Task<string> RunMaintenance(DirectoryInfo root, DirectoryInfo keys, params string[] args)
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
        foreach (var arg in args)
            start.ArgumentList.Add(arg);
        start.Environment.Clear();
        foreach (var name in new[] { "PATH", "SystemRoot", "DOTNET_ROOT", "TEMP", "TMP", "TMPDIR", "HOME", "USERPROFILE" })
            start.Environment[name] = Environment.GetEnvironmentVariable(name);
        start.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        start.Environment["POC_RESTORE_APPLICATION_NAME"] = Application;
        start.Environment["POC_RESTORE_KEY_PATH"] = keys.FullName;
        using var process = Process.Start(start)!;
        var stdout = process.StandardOutput.ReadToEndAsync(_token);
        var stderr = process.StandardError.ReadToEndAsync(_token);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_token);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill();
                await process.WaitForExitAsync(CancellationToken.None);
            }
        }
        var output = await stdout;
        var error = await stderr;
        Assert.DoesNotContain("synthetic-push-marker", output + error);
        Assert.Equal(0, process.ExitCode);
        return output;
    }
}
