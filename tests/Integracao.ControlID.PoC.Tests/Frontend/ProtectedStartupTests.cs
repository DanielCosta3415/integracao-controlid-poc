using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Xml.Linq;
using Integracao.ControlID.PoC.Data;
using Integracao.ControlID.PoC.Services.Database;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Integracao.ControlID.PoC.Tests.Frontend;

public sealed class ProtectedStartupTests
{
    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("direct")]
    [InlineData("incorrect")]
    public void Certificate_UsesFileOnlyWhenDirectPasswordIsBlank(string mode)
    {
        var root = Directory.CreateTempSubdirectory("poc-certificate-");
        try
        {
            var keys = root.CreateSubdirectory("keys");
            var pfx = Path.Combine(root.FullName, "fixture.pfx");
            var secretFile = Path.Combine(root.FullName, "passphrase");
            using var rsa = RSA.Create(2048);
            var request = new CertificateRequest("CN=Fixture", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            var now = DateTimeOffset.UtcNow;
            using var certificate = request.CreateSelfSigned(now.AddMinutes(-5), now.AddHours(1));
            var password = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
            File.WriteAllBytes(pfx, certificate.Export(X509ContentType.Pkcs12, password));
            if (mode != "direct")
                File.WriteAllText(secretFile, password + "\r\n");

            using var factory = new WebApplicationFactory<Program>();
            using var app = factory.WithWebHostBuilder(builder =>
            {
                builder.UseEnvironment("Development");
                builder.UseSetting("DataProtection:KeyPath", keys.FullName);
                builder.UseSetting("DataProtection:CertificatePath", pfx);
                builder.UseSetting("DataProtection:CertificatePasswordFile", secretFile);
                builder.UseSetting("DataProtection:CertificatePassword", mode == "direct" ? password : mode);
                builder.UseSetting("Serilog:WriteTo:1:Name", "Console");
                builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(
                    new Dictionary<string, string?>
                    {
                        ["ConnectionStrings:DefaultConnection"] = $"Data Source={root.FullName}/fixture.db;Pooling=False",
                        ["Database:ApplyMigrationsOnStartup"] = "true"
                    }));
            });
            if (mode == "incorrect")
            {
                Assert.ThrowsAny<CryptographicException>(() => app.CreateClient());
                Assert.Empty(keys.GetFiles("key-*.xml"));
                return;
            }
            var protector = app.Services.GetRequiredService<IDataProtectionProvider>().CreateProtector("fixture");
            var encrypted = protector.Protect("synthetic-input");
            Assert.Equal("synthetic-input", protector.Unprotect(encrypted));
            var key = XDocument.Load(Assert.Single(keys.GetFiles("key-*.xml")).FullName);
            Assert.Contains(key.Descendants(), element => element.Name.LocalName == "CipherValue");
            Assert.DoesNotContain(key.Descendants(), element => element.Name.LocalName == "masterKey");
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public void RequiredProtection_RejectsLegacyValuesBeforeServingRequests()
    {
        var root = Directory.CreateTempSubdirectory("poc-legacy-");
        try
        {
            var connectionString = $"Data Source={root.FullName}/fixture.db;Pooling=False";
            using var connection = new SqliteConnection(connectionString);
            connection.Open();
            using var db = new IntegracaoControlIDContext(
                new DbContextOptionsBuilder<IntegracaoControlIDContext>().UseSqlite(connection)
                    .EnableServiceProviderCaching(false).Options,
                new SensitiveDataProtector(new EphemeralDataProtectionProvider()));
            db.Database.Migrate();
            db.Database.ExecuteSqlRaw("""
                INSERT INTO Sessions (DeviceAddress, SessionString, DeviceName, DeviceSerial, Username, CreatedAt, IsActive)
                VALUES ('https://fixture.invalid', 'legacy-fixture', 'fixture', 'serial', 'operator', CURRENT_TIMESTAMP, 1);
                """);
            using var factory = new PocWebApplicationFactory();
            using var app = factory.WithWebHostBuilder(builder => builder.ConfigureAppConfiguration((_, config) =>
                config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ConnectionStrings:DefaultConnection"] = connectionString,
                    ["Serilog:WriteTo:1:Name"] = "Console",
                    ["Database:Encryption:RequireProtectedSensitiveColumns"] = "true",
                    ["Database:Encryption:ProtectLegacyDataOnStartup"] = "false"
                })));
            var error = Assert.Throws<InvalidOperationException>(() => app.CreateClient());
            Assert.Contains("legacy plaintext", error.Message);
            Assert.DoesNotContain("legacy-fixture", error.Message);
            using var query = connection.CreateCommand();
            query.CommandText = "SELECT SessionString FROM Sessions";
            Assert.Equal("legacy-fixture", query.ExecuteScalar());
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }
}
