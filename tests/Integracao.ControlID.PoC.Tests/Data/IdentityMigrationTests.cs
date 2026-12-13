using Integracao.ControlID.PoC.Data;
using Integracao.ControlID.PoC.Tests.TestSupport;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Integracao.ControlID.PoC.Tests.Data;

public class IdentityMigrationTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void Upgrade_NormalizesUnicodeOrRollsBackCrossAccountCollision(bool hardened, bool collision)
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        using var context = new IntegracaoControlIDContext(
            new DbContextOptionsBuilder<IntegracaoControlIDContext>().UseSqlite(connection).Options,
            TestDataProtection.CreateSensitiveDataProtector());
        var migrator = context.GetService<IMigrator>();
        migrator.Migrate(hardened ? "20260803192319_HardenLocalIdentity" : "20260430233000_AddLocalUserRoles");
        var before = context.Database.GetAppliedMigrations().ToArray();
        using var command = connection.CreateCommand();
        var columns = hardened ? ", NormalizedUsername, NormalizedEmail" : "";
        var values = hardened ? ", upper($username), upper($email)" : "";
        command.CommandText = $"""
            INSERT INTO Users (Name, Registration, Username, PasswordHash, Salt, Email, Phone, Status, CreatedAt{columns})
            VALUES ('Example', '', $username, '', '', $email, '', 'Active', '2026-01-01'{values})
            """;
        var username = command.Parameters.AddWithValue("$username", "  ação@test.invalid  ");
        var email = command.Parameters.AddWithValue("$email", "um@test.invalid");
        command.ExecuteNonQuery();
        username.Value = "segundo";
        email.Value = collision ? "AÇÃO@test.invalid" : "dois@test.invalid";
        command.ExecuteNonQuery();

        if (collision)
        {
            var error = Assert.Throws<SqliteException>(() => migrator.Migrate());
            Assert.Contains("ReviewNormalizedAccountCollisions", error.Message);
            Assert.Equal(before, context.Database.GetAppliedMigrations().ToArray());
            command.CommandText = "SELECT COUNT(*) FROM Users";
            Assert.Equal(2L, command.ExecuteScalar());
            command.CommandText = hardened
                ? "SELECT NormalizedUsername FROM Users WHERE Id = 1"
                : "SELECT COUNT(*) FROM pragma_table_info('Users') WHERE name = 'NormalizedUsername'";
            if (hardened)
                Assert.Equal("  AçãO@TEST.INVALID  ", command.ExecuteScalar());
            else
                Assert.Equal(0L, command.ExecuteScalar());
            return;
        }

        migrator.Migrate();
        command.CommandText = "SELECT NormalizedUsername FROM Users WHERE Id = 1";
        Assert.Equal("AÇÃO@TEST.INVALID", command.ExecuteScalar());
    }
}
