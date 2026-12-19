using Integracao.ControlID.PoC.Data;
using Integracao.ControlID.PoC.Models.Database;
using Integracao.ControlID.PoC.Options;
using Integracao.ControlID.PoC.Services.Database;
using Integracao.ControlID.PoC.Tests.TestSupport;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Integracao.ControlID.PoC.Tests.Services.Database;

public sealed class SqliteRuntimePolicyTests
{
    [Fact]
    public async Task IgnoredJournalPragma_ReportsUnknownWithoutClosingCallerConnection()
    {
        var token = TestContext.Current.CancellationToken;
        await using var context = CreateContext(":memory:");
        await context.Database.OpenConnectionAsync(token);
        var connection = Assert.IsType<Microsoft.Data.Sqlite.SqliteConnection>(context.Database.GetDbConnection());
        var policy = new SqliteRuntimePolicy(Microsoft.Extensions.Options.Options.Create(new SqliteRuntimeOptions()));
        SQLitePCL.strdelegate_authorizer ignoreJournal = (_, action, name, _, _, _) =>
            action == SQLitePCL.raw.SQLITE_PRAGMA && string.Equals(name, "journal_mode", StringComparison.OrdinalIgnoreCase)
                ? SQLitePCL.raw.SQLITE_IGNORE : SQLitePCL.raw.SQLITE_OK;
        Assert.Equal(SQLitePCL.raw.SQLITE_OK, SQLitePCL.raw.sqlite3_set_authorizer(connection.Handle!, ignoreJournal, null));

        Assert.Equal("unknown", await policy.ApplyAsync(context, token));
        Assert.Equal(System.Data.ConnectionState.Open, connection.State);
    }

    [Fact]
    public async Task ApplyAsync_EnablesWalForFileDatabase()
    {
        var databasePath = BuildTemporaryDatabasePath();
        try
        {
            await using var context = CreateContext(databasePath);
            await context.Database.EnsureCreatedAsync(TestContext.Current.CancellationToken);
            var policy = new SqliteRuntimePolicy(Microsoft.Extensions.Options.Options.Create(new SqliteRuntimeOptions()));

            var journalMode = await policy.ApplyAsync(context, TestContext.Current.CancellationToken);

            Assert.Equal("wal", journalMode, ignoreCase: true);
            Assert.Equal(System.Data.ConnectionState.Closed, context.Database.GetDbConnection().State);
        }
        finally
        {
            DeleteDatabaseFiles(databasePath);
        }
    }

    [Fact]
    public async Task ConcurrentWriters_CompleteWithoutLockedDatabaseErrors()
    {
        var databasePath = BuildTemporaryDatabasePath();
        try
        {
            await using (var setup = CreateContext(databasePath))
            {
                await setup.Database.EnsureCreatedAsync(TestContext.Current.CancellationToken);
                var policy = new SqliteRuntimePolicy(Microsoft.Extensions.Options.Options.Create(new SqliteRuntimeOptions()));
                await policy.ApplyAsync(setup, TestContext.Current.CancellationToken);
            }

            var writes = Enumerable.Range(1, 20).Select(async index =>
            {
                await using var context = CreateContext(databasePath);
                context.Configs.Add(new ConfigLocal
                {
                    Group = "concurrency",
                    Key = $"key-{index}",
                    Value = index.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    CreatedAt = DateTime.UtcNow
                });
                await context.SaveChangesAsync(TestContext.Current.CancellationToken);
            });

            await Task.WhenAll(writes);

            await using var verification = CreateContext(databasePath);
            Assert.Equal(20, await verification.Configs.CountAsync(TestContext.Current.CancellationToken));
        }
        finally
        {
            DeleteDatabaseFiles(databasePath);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Sensitive_column_probe_preserves_connection_ownership_after_schema_error_and_retry(bool alreadyOpen)
    {
        var path = BuildTemporaryDatabasePath();
        try
        {
            var token = TestContext.Current.CancellationToken;
            await using var context = CreateContext(path);
            var connection = context.Database.GetDbConnection();
            if (alreadyOpen)
                await connection.OpenAsync(token);
            var initialState = connection.State;
            var store = new SensitiveDataProtectionStore(context, TestDataProtection.CreateSensitiveDataProtector());
            await Assert.ThrowsAsync<Microsoft.Data.Sqlite.SqliteException>(() => store.HasUnprotectedValuesAsync(token));
            Assert.Equal(initialState, connection.State);
            await context.Database.EnsureCreatedAsync(token);
            Assert.False(await store.HasUnprotectedValuesAsync(token));
            Assert.Equal(initialState, connection.State);
        }
        finally
        {
            DeleteDatabaseFiles(path);
        }
    }

    private static IntegracaoControlIDContext CreateContext(string databasePath)
    {
        var options = new DbContextOptionsBuilder<IntegracaoControlIDContext>()
            .UseSqlite($"Data Source={databasePath};Default Timeout=5;Foreign Keys=True;Pooling=False")
            .Options;
        return new IntegracaoControlIDContext(options, TestDataProtection.CreateSensitiveDataProtector());
    }

    private static string BuildTemporaryDatabasePath()
    {
        return Path.Combine(Path.GetTempPath(), $"controlid-sqlite-{Guid.NewGuid():N}.db");
    }

    private static void DeleteDatabaseFiles(string databasePath)
    {
        foreach (var suffix in new[] { string.Empty, "-wal", "-shm" })
        {
            var path = databasePath + suffix;
            if (File.Exists(path))
                File.Delete(path);
        }
    }
}
