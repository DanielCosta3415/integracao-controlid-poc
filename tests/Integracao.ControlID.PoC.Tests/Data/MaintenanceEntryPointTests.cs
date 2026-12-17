using System.Reflection;
using Integracao.ControlID.PoC.Data;
using Integracao.ControlID.PoC.Services.Database;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace Integracao.ControlID.PoC.Tests.Data;

public sealed class MaintenanceEntryPointTests
{
    [Fact]
    public void MaintenanceCommands_CopyCommittedDataAndRefuseOverwrite() => WithSnapshot((entry, snapshot, command) =>
    {
        command.CommandText = "PRAGMA user_version = 18;";
        command.ExecuteNonQuery();
        var error = Assert.Throws<TargetInvocationException>(() => entry.Invoke(null, [snapshot]));
        Assert.IsType<IOException>(error.InnerException);
        using var restored = new SqliteConnection($"Data Source={snapshot[2]};Mode=ReadOnly;Pooling=False");
        restored.Open();
        using var probe = restored.CreateCommand();
        probe.CommandText = "PRAGMA user_version;";
        Assert.Equal(17L, probe.ExecuteScalar());
    });

    [Fact]
    public void RestoreVerification_AcceptsFreshSnapshotWithoutKeyMaterial()
    {
        Assert.SkipWhen(new[] { "POC_RESTORE_KEY_PATH", "POC_RESTORE_CERTIFICATE_PATH", "POC_RESTORE_CERTIFICATE_PASSWORD_FILE" }
            .Any(key => !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(key))),
            "The synthetic restore must not use the host's recovery credentials.");
        WithSnapshot((entry, snapshot, _) =>
        {
            entry.Invoke(null, [new[] { "sqlite-verify-restore", snapshot[2] }]);
            var incomplete = Path.ChangeExtension(snapshot[2], "incomplete.db");
            File.WriteAllBytes(incomplete, []);
            var error = Assert.Throws<TargetInvocationException>(() =>
                entry.Invoke(null, [new[] { "sqlite-verify-restore", incomplete }]));
            Assert.Equal(1, Assert.IsType<SqliteException>(error.InnerException).SqliteErrorCode);
        });
    }

    private static void WithSnapshot(Action<MethodInfo, string[], SqliteCommand> verify)
    {
        var root = Directory.CreateTempSubdirectory("poc-cli-");
        try
        {
            var source = Path.Combine(root.FullName, "source.db");
            var copy = Path.Combine(root.FullName, "snapshot.db");
            using var connection = new SqliteConnection($"Data Source={source};Pooling=False");
            connection.Open();
            using var context = new IntegracaoControlIDContext(
                new DbContextOptionsBuilder<IntegracaoControlIDContext>()
                    .UseSqlite(connection)
                    .EnableServiceProviderCaching(false)
                    .Options,
                new SensitiveDataProtector(new EphemeralDataProtectionProvider()));
            context.Database.Migrate();
            using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA user_version = 17;";
            command.ExecuteNonQuery();

            var entry = typeof(Program).Assembly.EntryPoint;
            Assert.NotNull(entry);
            string[] snapshot = ["sqlite-snapshot", source, copy];
            entry.Invoke(null, [snapshot]);
            Assert.True(File.Exists(copy));
            entry.Invoke(null, [new[] { "sqlite-verify-source", copy }]);
            verify(entry, snapshot, command);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }
}
