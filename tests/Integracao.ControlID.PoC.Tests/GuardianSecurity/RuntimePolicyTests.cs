using Integracao.ControlID.PoC.Options;
using Integracao.ControlID.PoC.Services.Security;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Integracao.ControlID.PoC.Tests.GuardianSecurity;

public class RuntimePolicyTests
{
    [Theory]
    [InlineData("AllowedHosts", null, "explicitly configured")]
    [InlineData("AllowedHosts", " ; , ", "explicitly configured")]
    [InlineData("AllowedHosts", "app.invalid; *", "explicitly configured")]
    [InlineData("AllowedHosts", "app.invalid, <host", "placeholder")]
    [InlineData("AllowedHosts", "host>", "placeholder")]
    [InlineData("AllowedHosts", "PLACEHOLDER", "placeholder")]
    [InlineData("AllowedHosts", "ChangeMe", "placeholder")]
    [InlineData("AllowedHosts", "replace-me", "placeholder")]
    [InlineData("AllowedHosts", "example.org", "placeholder")]
    [InlineData("AllowedHosts", "localhost", "placeholder")]
    [InlineData("DataProtection:KeyPath", "", "KeyPath")]
    [InlineData("DataProtection:KeyPath", "<volume>", "KeyPath")]
    [InlineData("DataProtection:CertificatePath", null, "CertificatePath")]
    [InlineData("DataProtection:CertificatePath", "example.pfx", "CertificatePath")]
    [InlineData("DataProtection:CertificatePasswordFile", " ", "certificate password")]
    [InlineData("Security:RequireHttps", "false", "RequireHttps")]
    [InlineData("Database:Encryption:RequireProtectedSensitiveColumns", "false", "RequireProtectedSensitiveColumns")]
    [InlineData("Database:Encryption:RequireEncryptedVolume", "false", "encrypted-volume")]
    [InlineData("Database:Encryption:EncryptedVolumeAttested", "false", "encrypted-volume")]
    [InlineData("CallbackSecurity:RequireSharedKey", "false", "RequireSharedKey")]
    [InlineData("CallbackSecurity:SharedKey", " ", "must be configured")]
    [InlineData("CallbackSecurity:SharedKey", " 1234567890123456789012345678901 ", "32 characters")]
    [InlineData("CallbackSecurity:SharedKey", "placeholder-123456789012345678901234", "non-placeholder")]
    [InlineData("CallbackSecurity:RequireSignedRequests", "false", "RequireSignedRequests")]
    [InlineData("OpenApi:Enabled", "true", "OpenApi")]
    [InlineData("Observability:Metrics:AllowAnonymous", "true", "AllowAnonymous")]
    [InlineData("ForwardedHeaders:KnownProxies:0", "", "KnownProxies")]
    [InlineData("ForwardedHeaders:KnownProxies:0", "localhost", "KnownProxies")]
    [InlineData("ForwardedHeaders:KnownProxies:1", "proxy.invalid", "KnownProxies")]
    [InlineData("ControlIDApi:RequireAllowedDeviceHosts", "false", "RequireAllowedDeviceHosts")]
    [InlineData("ControlIDApi:AllowedDeviceHosts:0", " ", "RequireAllowedDeviceHosts")]
    [InlineData("ControlIDApi:AllowedDeviceHosts:1", " * ", "RequireAllowedDeviceHosts")]
    [InlineData("ControlIDApi:AllowedDeviceHosts:0", "localhost", "placeholder")]
    [InlineData("ControlIDApi:RequireHttpsDeviceUrls", "false", "RequireHttpsDeviceUrls")]
    public async Task RejectsSingleUnsafeSetting(string key, string? value, string diagnostic)
    {
        await using var app = Build(key, value);
        var error = Assert.Throws<InvalidOperationException>(() => RuntimeSecurityValidator.Validate(app));
        Assert.Contains(diagnostic, error.Message);
    }

    [Theory]
    [InlineData("Development", "AllowedHosts", "*")]
    [InlineData("Staging", "ForwardedHeaders:Enabled", "false")]
    [InlineData("Production", "ForwardedHeaders:KnownProxies:1", "::1")]
    [InlineData("Production", "DataProtection:CertificatePassword", "synthetic")]
    public async Task AcceptsSupportedConfigurations(string environment, string key, string value)
    {
        await using var app = Build(key, value, environment);
        RuntimeSecurityValidator.Validate(app);
    }

    [Fact]
    public async Task MissingProxySectionFailsClosed()
    {
        await using var app = Build("omitProxy", null);
        var error = Assert.Throws<InvalidOperationException>(() => RuntimeSecurityValidator.Validate(app));
        Assert.Contains("KnownProxies", error.Message);
    }

    [Fact]
    public void RelativeFilePreservesSpacesAndOnlyTrimsTrailingLineBreaks()
    {
        Assert.Null(RuntimeSecurityValidator.ReadSecretFile(" ", Path.GetTempPath()));
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, " fixture \r\n\r\n");
            Assert.Equal(" fixture ", RuntimeSecurityValidator.ReadSecretFile(Path.GetFileName(path), Path.GetTempPath()));
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static WebApplication Build(string key, string? value, string environment = "Production")
    {
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions { EnvironmentName = environment });
        builder.WebHost.UseTestServer();
        var config = builder.Configuration;
        config.Sources.Clear();
        var settings = new Dictionary<string, string?>
        {
            ["AllowedHosts"] = "app.invalid",
            ["DataProtection:KeyPath"] = "keys",
            ["DataProtection:CertificatePath"] = "fixture.pfx",
            ["DataProtection:CertificatePasswordFile"] = "fixture.txt",
            ["Security:RequireHttps"] = "true",
            ["Database:Encryption:RequireProtectedSensitiveColumns"] = "true",
            ["Database:Encryption:RequireEncryptedVolume"] = "true",
            ["Database:Encryption:EncryptedVolumeAttested"] = "true",
            ["CallbackSecurity:RequireSharedKey"] = "true",
            ["CallbackSecurity:SharedKey"] = new string('x', 32),
            ["CallbackSecurity:RequireSignedRequests"] = "true",
            ["ForwardedHeaders:Enabled"] = "true",
            ["ControlIDApi:RequireAllowedDeviceHosts"] = "true",
            ["ControlIDApi:AllowedDeviceHosts:0"] = " device.invalid ",
            ["ControlIDApi:RequireHttpsDeviceUrls"] = "true"
        };
        if (key != "omitProxy")
            settings["ForwardedHeaders:KnownProxies:0"] = "192.0.2.1";
        settings[key] = value;
        config.AddInMemoryCollection(settings);
        builder.Services.Configure<SensitiveDataProtectionOptions>(config.GetSection("Database:Encryption"));
        builder.Services.Configure<CallbackSecurityOptions>(config.GetSection("CallbackSecurity"));
        builder.Services.Configure<ControlIdEgressOptions>(config.GetSection("ControlIDApi"));
        return builder.Build();
    }
}
