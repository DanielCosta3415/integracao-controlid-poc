using System.Reflection;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Integracao.ControlID.PoC.Helpers;
using Integracao.ControlID.PoC.Services.Security;
using Microsoft.Data.Sqlite;

namespace Integracao.ControlID.PoC.Tests.Data;

// The CLI reads bootstrap variables from the process. Do not overlap other test collections.
[CollectionDefinition(nameof(OfflineStartupCollection), DisableParallelization = true)]
public sealed class OfflineStartupCollection;

[Collection(nameof(OfflineStartupCollection))]
public sealed class OfflineStartupTests
{
    [Fact]
    public void Migration_only_mode_requires_migrations_to_be_enabled()
    {
        // Maintenance mode disposes the host before HTTP starts. Observe the entry point directly.
        RunOffline(false, (entry, args, connection, _) =>
        {
            var failure = Assert.Throws<TargetInvocationException>(() => entry.Invoke(null, [args]));
            var error = Assert.IsType<InvalidOperationException>(failure.InnerException);
            Assert.Equal("Database:ExitAfterMigrations requires Database:ApplyMigrationsOnStartup=true.", error.Message);
            Assert.False(File.Exists(connection.DataSource));
        });
    }

    [Fact]
    public void MigrationOnlyThenProvisioning_CreatesOneAdministratorAndRejectsReprovisioning()
        => RunOffline(true, VerifyProvisioning);

    private static void RunOffline(bool migrate, Action<MethodInfo, string[], SqliteConnectionStringBuilder, string> verify)
    {
        var entry = typeof(Program).Assembly.EntryPoint;
        Assert.NotNull(entry);
        var password = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
        var settings = new Dictionary<string, string?>(OperatingSystem.IsWindows()
            ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal)
        {
            ["CONTROLID_BOOTSTRAP_USERNAME"] = "fixture-admin",
            ["CONTROLID_BOOTSTRAP_NAME"] = "Test Fixture",
            ["CONTROLID_BOOTSTRAP_EMAIL"] = "fixture@example.test",
            ["CONTROLID_BOOTSTRAP_PASSWORD"] = password,
            ["DataProtection__CertificatePassword"] = Convert.ToHexString(RandomNumberGenerator.GetBytes(24)),
            ["CallbackSecurity__SharedKey"] = Convert.ToHexString(RandomNumberGenerator.GetBytes(32))
        };
        // Isolate logging sinks and host options inherited through configuration providers.
        string[] sections = ["Auth", "Serilog", "ForwardedHeaders", "DataProtection", "ControlIDApi",
            "CallbackSecurity", "Database", "ConnectionStrings", "Observability", "Security", "OpenApi"];
        foreach (string key in Environment.GetEnvironmentVariables().Keys)
        {
            var normalized = key.Replace("__", ":");
            foreach (var prefix in new[] { "ASPNETCORE_", "DOTNET_" })
                if (normalized.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    normalized = normalized[prefix.Length..];
            if (sections.Contains(normalized.Split(':')[0], StringComparer.OrdinalIgnoreCase))
                settings.TryAdd(key, null);
        }
        var original = settings.Keys.ToDictionary(key => key, key => Environment.GetEnvironmentVariable(key));
        var root = Directory.CreateTempSubdirectory("poc-offline-");
        var previousLogger = Serilog.Log.Logger;
        try
        {
            var pfx = Path.Combine(root.FullName, "fixture.pfx");
            using var rsa = RSA.Create(2048);
            var request = new CertificateRequest("CN=Fixture", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            var now = DateTimeOffset.UtcNow;
            using var certificate = request.CreateSelfSigned(now.AddMinutes(-5), now.AddHours(1));
            File.WriteAllBytes(pfx, certificate.Export(X509ContentType.Pkcs12, settings["DataProtection__CertificatePassword"]));
            foreach (var pair in settings.OrderBy(pair => pair.Value != null))
                Environment.SetEnvironmentVariable(pair.Key, pair.Value);

            var connection = new SqliteConnectionStringBuilder
            {
                DataSource = Path.Combine(root.FullName, "fixture.db"),
                Pooling = false
            };
            // Simulated configuration only; this fixture does not attest to the host volume.
            string[] args =
            [
                "--environment=Testing", $"--contentRoot={root.FullName}",
                $"--ConnectionStrings:DefaultConnection={connection}",
                $"--DataProtection:KeyPath={Path.Combine(root.FullName, "keys")}",
                $"--DataProtection:CertificatePath={pfx}",
                "--AllowedHosts=fixture.invalid", "--Security:RequireHttps=true",
                "--ForwardedHeaders:Enabled=false",
                "--OpenApi:Enabled=false", "--Observability:Metrics:AllowAnonymous=false",
                "--Database:Encryption:RequireProtectedSensitiveColumns=true",
                "--Database:Encryption:RequireEncryptedVolume=true",
                "--Database:Encryption:EncryptedVolumeAttested=true",
                "--CallbackSecurity:RequireSignedRequests=true", "--CallbackSecurity:RequireSharedKey=true",
                "--ControlIDApi:RequireAllowedDeviceHosts=true", "--ControlIDApi:RequireHttpsDeviceUrls=true",
                "--ControlIDApi:AllowedDeviceHosts:0=fixture.invalid",
                $"--Database:ApplyMigrationsOnStartup={migrate}", "--Database:ExitAfterMigrations=true"
            ];
            verify(entry, args, connection, password);
        }
        finally
        {
            foreach (var pair in original)
                Environment.SetEnvironmentVariable(pair.Key, pair.Value);
            Serilog.Log.Logger = previousLogger;
            root.Delete(recursive: true);
        }
    }

    private static void VerifyProvisioning(MethodInfo entry, string[] args, SqliteConnectionStringBuilder connection, string password)
    {
        entry.Invoke(null, [args]);
        using var db = new SqliteConnection(connection.ToString());
        db.Open();
        using var query = db.CreateCommand();
        query.CommandText = "SELECT COUNT(*) FROM Users";
        Assert.Equal(0L, query.ExecuteScalar());

        string[] provision = [.. args, "--Auth:ProvisionAdministrator=true"];
        entry.Invoke(null, [provision]);
        Environment.SetEnvironmentVariable("CONTROLID_BOOTSTRAP_PASSWORD", Convert.ToHexString(RandomNumberGenerator.GetBytes(24)));
        var failure = Assert.Throws<TargetInvocationException>(() => entry.Invoke(null, [provision]));
        Assert.Contains("empty user table", Assert.IsType<InvalidOperationException>(failure.InnerException).Message);
        Assert.Equal(1L, query.ExecuteScalar());
        query.CommandText = "SELECT Role, PasswordHash FROM Users";
        using var reader = query.ExecuteReader();
        Assert.True(reader.Read());
        Assert.Equal(AppSecurityRoles.Administrator, reader.GetString(0));
        Assert.True(CryptoHelper.VerifyPassword(password, reader.GetString(1)));
    }
}
