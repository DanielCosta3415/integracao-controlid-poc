using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using Integracao.ControlID.PoC.Data;
using Integracao.ControlID.PoC.Models.Database;
using Integracao.ControlID.PoC.Options;
using Integracao.ControlID.PoC.Services.Database;
using Integracao.ControlID.PoC.Tests.TestSupport;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging.Abstractions;

namespace Integracao.ControlID.PoC.Tests.Services.Database;

public sealed class RecoveryBoundaryTests
{
    // Substitute only provider identification; this is not a second database engine.
    private sealed class OtherProvider : IDatabaseProvider
    {
        public string Name => "Fixture.OtherProvider";
        public bool IsConfigured(IDbContextOptions options) => true;
    }

    [Fact]
    public void NonSqliteProvider_DoesNotInspectOrOpenTheConnectionDuringConstruction()
    {
        using var connection = new UnsupportedConnection();
        var options = new DbContextOptionsBuilder<IntegracaoControlIDContext>()
            .UseSqlite(connection)
            .ReplaceService<IDatabaseProvider, OtherProvider>()
            .Options;
        using var context = new IntegracaoControlIDContext(options, TestDataProtection.CreateSensitiveDataProtector());

        Assert.Equal("Fixture.OtherProvider", context.Database.ProviderName);
        Assert.Equal(0, connection.StateReads);
        Assert.Equal(0, connection.OpenAttempts);
    }

    [Fact]
    public void Identity_interceptor_leaves_other_providers_untouched()
    {
        using var connection = new UnsupportedConnection();
        SqliteIdentityNormalizationInterceptor.Register(connection);
        Assert.Equal(ConnectionState.Closed, connection.State);
        Assert.Equal(0, connection.OpenAttempts);
    }

    [Fact]
    public async Task Registration_rejects_non_native_connections_before_opening_or_writing()
    {
        using var connection = new UnsupportedConnection();
        var options = new DbContextOptionsBuilder<IntegracaoControlIDContext>()
            .UseSqlite(connection)
            .Options;
        await using var context = new IntegracaoControlIDContext(options, TestDataProtection.CreateSensitiveDataProtector());
        var repository = new UserRepository(context, NullLogger<UserRepository>.Instance);
        var candidate = new UserLocal { Username = "fixture", Email = "fixture@example.test" };

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            repository.RegisterLocalUserAsync(candidate, allowAdditionalUsers: false,
                allowBootstrapAdministrator: true, cancellationToken: TestContext.Current.CancellationToken));

        Assert.Contains("requires SQLite", error.Message);
        Assert.Empty(context.ChangeTracker.Entries());
        Assert.Equal(0, connection.OpenAttempts);
    }

    private sealed class UnsupportedConnection : DbConnection
    {
        [AllowNull]
        public override string ConnectionString { get; set; } = "Data Source=:memory:";
        public override string Database => "fixture";
        public override string DataSource => ":memory:";
        public override string ServerVersion => "1.0";
        public int StateReads { get; private set; }
        public override ConnectionState State
        {
            get
            {
                StateReads++;
                return ConnectionState.Closed;
            }
        }
        public int OpenAttempts { get; private set; }
        public override void Open()
        {
            OpenAttempts++;
            throw new NotSupportedException();
        }
        public override void Close() { }
        public override void ChangeDatabase(string databaseName) => throw new NotSupportedException();
        protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel) => throw new NotSupportedException();
        protected override DbCommand CreateDbCommand() => throw new NotSupportedException();
    }

    [Fact]
    public void Snapshot_MissingSourceDoesNotCreateEitherDatabase()
    {
        var source = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.db");
        var destination = source + ".snapshot";

        var error = Assert.Throws<SqliteException>(() => SqliteMaintenanceCommand.Snapshot(source, destination));

        Assert.Equal(14, error.SqliteErrorCode);
        Assert.False(File.Exists(source));
        Assert.False(File.Exists(destination));
    }

    [Fact]
    public void Verification_RejectsInconsistentIndexBeforeAndAfterMigration()
    {
        using var file = new TemporaryDatabase();
        file.Execute("CREATE TABLE Probe (Value TEXT); INSERT INTO Probe VALUES ('a'), ('b');");
        // Build a deliberately misordered index in the disposable fixture only.
        using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = file.Path,
            Pooling = false
        }.ToString()))
        {
            connection.Open();
            connection.CreateCollation("NOCASE", (a, b) => string.CompareOrdinal(b, a));
            using var command = connection.CreateCommand();
            command.CommandText = "CREATE INDEX ProbeIndex ON Probe(Value COLLATE NOCASE);";
            command.ExecuteNonQuery();
        }

        var original = Assert.Throws<InvalidDataException>(() => SqliteMaintenanceCommand.VerifyBeforeMigration(file.Path));
        var restored = Assert.Throws<InvalidDataException>(() => file.Verify());

        Assert.Contains("integrity check", original.Message);
        Assert.Contains("integrity check", restored.Message);
    }

    [Fact]
    public void Verify_RejectsOrphanEvenWhenIntegrityAndInitialSchemaPass()
    {
        using var file = new TemporaryDatabase();
        file.Execute("""
            PRAGMA foreign_keys = OFF;
            CREATE TABLE ParentProbe (Id INTEGER PRIMARY KEY);
            CREATE TABLE ChildProbe (ParentId INTEGER REFERENCES ParentProbe(Id));
            INSERT INTO ChildProbe VALUES (42);
            """);

        SqliteMaintenanceCommand.VerifyBeforeMigration(file.Path);
        var error = Assert.Throws<InvalidDataException>(() => file.Verify());
        Assert.Contains("foreign key", error.Message);
    }

    [Fact]
    public async Task DisabledWal_DoesNotOpenOrCreateDatabase()
    {
        var path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.db");
        await using var context = CreateContext(path);
        var policy = new SqliteRuntimePolicy(Microsoft.Extensions.Options.Options.Create(
            new SqliteRuntimeOptions { WriteAheadLoggingEnabled = false }));

        Assert.Equal("disabled", await policy.ApplyAsync(context, TestContext.Current.CancellationToken));
        Assert.Equal(ConnectionState.Closed, context.Database.GetDbConnection().State);
        Assert.False(File.Exists(path));
    }

    [Theory]
    [InlineData(1, "full", 100, 2)]
    [InlineData(90000, "unsupported", 60000, 1)]
    public async Task Runtime_ClampsPragmasAndPreservesCallerOwnedConnection(
        int timeout, string mode, int expectedTimeout, int expectedSync)
    {
        var settings = Microsoft.Extensions.Options.Options.Create(new SqliteRuntimeOptions
        {
            BusyTimeoutMilliseconds = timeout,
            SynchronousMode = mode
        });
        var options = new DbContextOptionsBuilder<IntegracaoControlIDContext>()
            .UseSqlite("Data Source=:memory:;Foreign Keys=False")
            .AddInterceptors(new SqliteConnectionPragmaInterceptor(settings))
            .Options;
        await using var context = new IntegracaoControlIDContext(options, TestDataProtection.CreateSensitiveDataProtector());
        var token = TestContext.Current.CancellationToken;
        await context.Database.OpenConnectionAsync(token);
        var connection = context.Database.GetDbConnection();

        var result = await new SqliteRuntimePolicy(settings).ApplyAsync(context, token);

        Assert.Equal("memory", result, ignoreCase: true);
        Assert.Equal(ConnectionState.Open, connection.State);
        await using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA busy_timeout;";
        Assert.Equal((long)expectedTimeout, Assert.IsType<long>(await command.ExecuteScalarAsync(token)));
        command.CommandText = "PRAGMA synchronous;";
        Assert.Equal((long)expectedSync, Assert.IsType<long>(await command.ExecuteScalarAsync(token)));
        command.CommandText = "PRAGMA foreign_keys;";
        Assert.Equal(1L, Assert.IsType<long>(await command.ExecuteScalarAsync(token)));
    }

    [Fact]
    public async Task SearchPushCommands_CombinesTypeUserStatusAndInclusiveDates()
    {
        using var db = new SqliteTestDatabase();
        var repo = new PushCommandRepository(db.Context, NullLogger<PushCommandRepository>.Instance);
        var start = DateTime.UnixEpoch;
        PushCommandLocal Row(int minute, string type = "sync", string user = "42", string status = "pending") =>
            new() { CommandId = Guid.NewGuid(), CommandType = type, UserId = user, Status = status, ReceivedAt = start.AddMinutes(minute) };

        var first = Row(0);
        var last = Row(2);
        db.Context.PushCommands.AddRange(first, last, Row(-1), Row(3), Row(1, type: "other"),
            Row(1, user: "420"), Row(1, status: "done"));
        await db.Context.SaveChangesAsync(TestContext.Current.CancellationToken);
        db.Context.ChangeTracker.Clear();

        var results = await repo.SearchPushCommandsAsync("sync", "pending", 42, start, start.AddMinutes(2));

        Assert.Equal(new[] { last.CommandId, first.CommandId }, results.Select(row => row.CommandId));
        Assert.Empty(db.Context.ChangeTracker.Entries());
    }

    [Fact]
    public async Task AddUser_RejectsUsernameMatchingExistingEmailAndReleasesTransaction()
    {
        using var db = new SqliteTestDatabase();
        var repo = new UserRepository(db.Context, NullLogger<UserRepository>.Instance);
        await repo.AddUserAsync(new UserLocal { Username = "alpha", Email = "alpha@example.test" });
        var candidate = new UserLocal { Username = " ALPHA@example.test ", Email = "beta@example.test" };

        await Assert.ThrowsAsync<InvalidOperationException>(() => repo.AddUserAsync(candidate));

        Assert.Null(db.Context.Database.CurrentTransaction);
        Assert.Equal(1, await repo.CountUsersAsync());
        await repo.AddUserAsync(new UserLocal { Username = "beta", Email = candidate.Email });
        Assert.Equal(2, await repo.CountUsersAsync());
    }

    [Fact]
    public async Task SignedEvent_UnrelatedPrimaryKeyConflictIsNotADuplicateReceipt()
    {
        using var db = new SqliteTestDatabase();
        var repo = new MonitorEventRepository(db.Context, NullLogger<MonitorEventRepository>.Instance);
        var token = TestContext.Current.CancellationToken;
        await db.Context.Database.ExecuteSqlRawAsync("""
            CREATE TABLE ReceiptProbe (Id INTEGER PRIMARY KEY);
            INSERT INTO ReceiptProbe VALUES (1);
            CREATE TRIGGER ConflictProbe BEFORE INSERT ON MonitorEvents BEGIN
                INSERT INTO ReceiptProbe VALUES (1);
            END;
            """, token);
        var receipt = new MonitorEventLocal { EventId = Guid.NewGuid() };

        var error = await Assert.ThrowsAsync<DbUpdateException>(() => repo.TryAddSignedEventAsync(receipt, token));

        Assert.Equal(1555, Assert.IsType<SqliteException>(error.InnerException).SqliteExtendedErrorCode);
        Assert.Equal(EntityState.Detached, db.Context.Entry(receipt).State);
        Assert.Null(await repo.GetMonitorEventByIdAsync(receipt.EventId));
    }

    private static IntegracaoControlIDContext CreateContext(string path)
    {
        var connection = new SqliteConnectionStringBuilder { DataSource = path, Pooling = false };
        var options = new DbContextOptionsBuilder<IntegracaoControlIDContext>().UseSqlite(connection.ToString()).Options;
        return new IntegracaoControlIDContext(options, TestDataProtection.CreateSensitiveDataProtector());
    }

    private sealed class TemporaryDatabase : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"{Guid.NewGuid():N}.db");

        public void Execute(string sql)
        {
            using var context = CreateContext(Path);
            context.Database.EnsureCreated();
            using var command = context.Database.GetDbConnection().CreateCommand();
            context.Database.OpenConnection();
            command.CommandText = sql;
            command.ExecuteNonQuery();
        }

        public int Verify() => SqliteMaintenanceCommand.Verify(Path, null, null, null, "RecoveryBoundaryTests");

        public void Dispose()
        {
            foreach (var suffix in new[] { "", "-wal", "-shm", "-journal" })
                File.Delete(Path + suffix);
        }
    }
}
