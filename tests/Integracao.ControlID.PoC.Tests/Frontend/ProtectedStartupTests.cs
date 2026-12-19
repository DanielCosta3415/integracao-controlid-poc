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
    [Fact]
    public async Task Staging_enforces_https_and_secure_cookie_defaults_with_isolated_storage()
    {
        var root = Directory.CreateTempSubdirectory("poc-staging-");
        try
        {
            var pfx = Path.Combine(root.FullName, "fixture.pfx");
            using var rsa = RSA.Create(2048);
            var request = new CertificateRequest("CN=Fixture", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            var now = DateTimeOffset.UtcNow;
            using var certificate = request.CreateSelfSigned(now.AddMinutes(-5), now.AddHours(1));
            var password = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
            File.WriteAllBytes(pfx, certificate.Export(X509ContentType.Pkcs12, password));

            // Synthetic configuration only; this does not verify volume encryption on the host.
            var settings = new Dictionary<string, string?>
            {
                ["AllowedHosts"] = "poc.invalid",
                ["ConnectionStrings:DefaultConnection"] = $"Data Source={root.FullName}/fixture.db;Pooling=False",
                ["Database:ApplyMigrationsOnStartup"] = "true",
                ["Database:Encryption:RequireEncryptedVolume"] = "true",
                ["Database:Encryption:EncryptedVolumeAttested"] = "true",
                ["Database:Encryption:RequireProtectedSensitiveColumns"] = "true",
                ["DataProtection:KeyPath"] = root.CreateSubdirectory("keys").FullName,
                ["DataProtection:CertificatePath"] = pfx,
                ["DataProtection:CertificatePassword"] = password,
                ["Security:RequireHttps"] = "true",
                ["Security:HttpsPort"] = "443",
                ["OpenApi:Enabled"] = "false",
                ["Observability:Metrics:AllowAnonymous"] = "false",
                ["CallbackSecurity:RequireSharedKey"] = "true",
                ["CallbackSecurity:RequireSignedRequests"] = "true",
                ["CallbackSecurity:SharedKey"] = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)),
                ["ControlIDApi:RequireAllowedDeviceHosts"] = "true",
                ["ControlIDApi:AllowedDeviceHosts:0"] = "device.invalid",
                ["ControlIDApi:RequireHttpsDeviceUrls"] = "true",
                ["Auth:CookieName"] = null,
                ["Session:CookieName"] = null,
                ["Session:IdleTimeout"] = null,
                ["Serilog:WriteTo:1:Name"] = "Console"
            };
            using var factory = new WebApplicationFactory<Program>();
            using var app = factory.WithWebHostBuilder(builder =>
            {
                builder.UseEnvironment("Staging");
                foreach (var pair in settings)
                    builder.UseSetting(pair.Key, pair.Value);
                builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(settings));
            });
            using var client = app.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
            var token = TestContext.Current.CancellationToken;
            using var redirect = await client.GetAsync("http://poc.invalid/Auth/LocalLogin", token);
            Assert.Equal(System.Net.HttpStatusCode.PermanentRedirect, redirect.StatusCode);
            Assert.Equal(new Uri("https://poc.invalid/Auth/LocalLogin"), redirect.Headers.Location);
            using var login = await client.GetAsync(redirect.Headers.Location, token);
            Assert.Equal(System.Net.HttpStatusCode.OK, login.StatusCode);
            Assert.True(login.Headers.Contains("Strict-Transport-Security"));
            using var health = await client.GetAsync("http://poc.invalid/health/live", token);
            Assert.Equal(System.Net.HttpStatusCode.OK, health.StatusCode);

            var auth = app.Services.GetRequiredService<Microsoft.Extensions.Options.IOptionsMonitor<
                Microsoft.AspNetCore.Authentication.Cookies.CookieAuthenticationOptions>>().Get("Cookies");
            var session = app.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<
                Microsoft.AspNetCore.Builder.SessionOptions>>().Value;
            Assert.Equal(".IntegracaoControlID.Auth", auth.Cookie.Name);
            Assert.Equal(".IntegracaoControlID.Session", session.Cookie.Name);
            Assert.Equal(TimeSpan.FromMinutes(30), session.IdleTimeout);
            foreach (var cookie in new[] { auth.Cookie, session.Cookie })
            {
                Assert.True(cookie.HttpOnly);
                Assert.Equal(Microsoft.AspNetCore.Http.CookieSecurePolicy.Always, cookie.SecurePolicy);
                Assert.Equal(Microsoft.AspNetCore.Http.SameSiteMode.Strict, cookie.SameSite);
            }
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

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
