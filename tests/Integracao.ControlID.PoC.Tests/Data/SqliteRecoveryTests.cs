using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Integracao.ControlID.PoC.Data;
using Integracao.ControlID.PoC.Services.Database;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace Integracao.ControlID.PoC.Tests.Data;

public sealed class SqliteRecoveryTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SnapshotReadsCommittedWalAndRestoreRequiresCorrectKeysAndUniqueIndexes(bool encryptKeyRing)
    {
        var directory = Directory.CreateTempSubdirectory("controlid-recovery-");
        try
        {
            var source = Path.Combine(directory.FullName, "source.db");
            var snapshot = Path.Combine(directory.FullName, "snapshot.db");
            var keyRing = directory.CreateSubdirectory("keys");
            var otherKeyRing = directory.CreateSubdirectory("other-keys");
            const string purpose = "recovery-test";
            using var rsa = RSA.Create(2048);
            var request = new CertificateRequest("CN=RecoveryFixture", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(1));
            var provider = DataProtectionProvider.Create(keyRing, builder =>
            {
                builder.SetApplicationName(purpose);
                if (encryptKeyRing)
                    builder.ProtectKeysWithCertificate(certificate);
            });
            using var connection = new SqliteConnection($"Data Source={source};Pooling=False");
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA journal_mode=WAL; PRAGMA wal_autocheckpoint=0;";
            command.ExecuteNonQuery();
            Assert.Throws<InvalidDataException>(() => SqliteMaintenanceCommand.VerifyBeforeMigration(source));
            using var context = new IntegracaoControlIDContext(
                // The model's converters capture this fixture's temporary key ring.
                new DbContextOptionsBuilder<IntegracaoControlIDContext>()
                    .UseSqlite(connection)
                    .EnableServiceProviderCaching(false)
                    .Options,
                new SensitiveDataProtector(provider));
            context.Database.Migrate();
            var protectedValue = new SensitiveDataProtector(provider)
                .Protect("synthetic-value", SensitiveDataColumnCatalog.SessionString.Purpose);
            context.Database.ExecuteSql(
                $"""
                INSERT INTO Sessions (DeviceAddress, SessionString, DeviceName, DeviceSerial, Username, CreatedAt, IsActive)
                VALUES ('https://example.invalid', {protectedValue}, 'fixture', 'serial', 'fixture', CURRENT_TIMESTAMP, 1);
                """);

            SqliteMaintenanceCommand.Snapshot(source, snapshot);
            SqliteMaintenanceCommand.VerifyBeforeMigration(snapshot);
            if (encryptKeyRing)
            {
                var pfx = Path.Combine(directory.FullName, "fixture.pfx");
                var passwordFile = Path.Combine(directory.FullName, "fixture.pass");
                var password = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
                File.WriteAllBytes(pfx, certificate.Export(X509ContentType.Pkcs12, password));
                File.WriteAllText(passwordFile, password);
                Assert.Equal(1, SqliteMaintenanceCommand.Verify(snapshot, keyRing.FullName, pfx, passwordFile, purpose));
                File.WriteAllText(passwordFile, Guid.NewGuid().ToString("N"));
                Assert.ThrowsAny<CryptographicException>(() =>
                    SqliteMaintenanceCommand.Verify(snapshot, keyRing.FullName, pfx, passwordFile, purpose));
                Assert.ThrowsAny<CryptographicException>(() =>
                    SqliteMaintenanceCommand.Verify(snapshot, keyRing.FullName, pfx, null, purpose));
                return;
            }
            Assert.Equal(1, SqliteMaintenanceCommand.Verify(snapshot, keyRing.FullName, null, null, purpose));
            Assert.Throws<InvalidDataException>(() => SqliteMaintenanceCommand.Verify(snapshot, null, null, null, purpose));
            Assert.ThrowsAny<CryptographicException>(() =>
                SqliteMaintenanceCommand.Verify(snapshot, otherKeyRing.FullName, null, null, purpose));

            using var restored = new SqliteConnection($"Data Source={snapshot};Pooling=False");
            restored.Open();
            using var change = restored.CreateCommand();
            change.CommandText = "DROP INDEX UX_Users_NormalizedUsername;";
            change.ExecuteNonQuery();
            Assert.Throws<InvalidDataException>(() =>
                SqliteMaintenanceCommand.Verify(snapshot, keyRing.FullName, null, null, purpose));
            change.CommandText = "ALTER TABLE Users RENAME COLUMN Phone TO MissingPhone;";
            change.ExecuteNonQuery();
            var error = Assert.Throws<SqliteException>(() =>
                SqliteMaintenanceCommand.Verify(snapshot, keyRing.FullName, null, null, purpose));
            Assert.Contains("src.Phone", error.Message);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }
}
