using System.Net;
using System.Text.RegularExpressions;
using Integracao.ControlID.PoC.Data;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Integracao.ControlID.PoC.Tests.Frontend;

public sealed class RenderedApplicationContractTests : IClassFixture<PocWebApplicationFactory>
{
    private readonly PocWebApplicationFactory _factory;

    public RenderedApplicationContractTests(PocWebApplicationFactory factory)
    {
        _factory = factory;
    }

    [Fact]
    public async Task Register_RendersPasswordPolicyAndSecurityHeadersThroughRealPipeline()
    {
        using var client = _factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false
        });

        using var response = await client.GetAsync("/Auth/Register", TestContext.Current.CancellationToken);
        var html = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        response.EnsureSuccessStatusCode();
        Assert.Contains("Content-Security-Policy", response.Headers.Select(header => header.Key));
        Assert.Contains("no-store", response.Headers.CacheControl?.ToString(), StringComparison.Ordinal);
        Assert.Contains("data-val-length-min=\"12\"", html, StringComparison.Ordinal);
        Assert.Contains("data-val-length-max=\"128\"", html, StringComparison.Ordinal);
        Assert.Contains("id=\"mainContent\"", html, StringComparison.Ordinal);
        Assert.DoesNotContain(" onsubmit=", html, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("", true)]
    [InlineData("invalid", false)]
    [InlineData("00000000", true)]
    public async Task Registration_validates_optional_phone_before_persisting(string? phone, bool accepted)
    {
        using var factory = new PocWebApplicationFactory();
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        const string path = "/Auth/Register";
        var ct = TestContext.Current.CancellationToken;
        var html = await client.GetStringAsync(path, ct);
        var token = Regex.Match(html, """name="__RequestVerificationToken"[^>]*value="([^"]+)""");
        Assert.True(token.Success);
        var password = Guid.NewGuid().ToString("N");
        var fields = new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = WebUtility.HtmlDecode(token.Groups[1].Value),
            ["Username"] = "fixture",
            ["Name"] = "Registration Fixture",
            ["Email"] = "fixture@example.invalid",
            ["Password"] = password,
            ["ConfirmPassword"] = password
        };
        if (phone != null)
            fields["Phone"] = phone;
        using var body = new FormUrlEncodedContent(fields);
        using var response = await client.PostAsync(path, body, ct);
        using var scope = factory.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<IntegracaoControlIDContext>().Users.AsNoTracking();
        if (accepted)
        {
            Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
            Assert.Equal(phone ?? string.Empty, (await users.SingleAsync(ct)).Phone);
        }
        else
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Contains("Telefone inválido.", WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync(ct)));
            Assert.False(await users.AnyAsync(ct));
        }
    }

    [Fact]
    public async Task Readiness_UsesMigratedIsolatedDatabase()
    {
        using var client = _factory.CreateClient();

        using var response = await client.GetAsync("/health/ready", TestContext.Current.CancellationToken);
        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        response.EnsureSuccessStatusCode();
        Assert.Contains("\"status\"", body, StringComparison.Ordinal);
        Assert.DoesNotContain("sqlite-runtime-state", body, StringComparison.Ordinal);
        Assert.DoesNotContain("duration", body, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task DetailedHealth_RequiresAuthenticatedAdministrator()
    {
        using var client = _factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false
        });

        using var response = await client.GetAsync("/health/details", TestContext.Current.CancellationToken);

        Assert.Equal(System.Net.HttpStatusCode.Redirect, response.StatusCode);
        Assert.StartsWith("/Auth/LocalLogin", response.Headers.Location?.PathAndQuery, StringComparison.Ordinal);
    }

    [Fact]
    public async Task OpenApi_RendersVersionedDocumentInIsolatedDevelopmentPipeline()
    {
        using var client = _factory.CreateClient();

        using var response = await client.GetAsync("/swagger/v1/swagger.json", TestContext.Current.CancellationToken);
        var document = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        response.EnsureSuccessStatusCode();
        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
        Assert.Contains("\"title\": \"Integracao Control iD PoC\"", document, StringComparison.Ordinal);
        Assert.Contains("\"version\": \"v1\"", document, StringComparison.Ordinal);
        Assert.Contains("\"paths\"", document, StringComparison.Ordinal);
    }
}

public sealed class PocWebApplicationFactory : WebApplicationFactory<Program>
{
    private readonly string _directoryPath = Path.Combine(
        Path.GetTempPath(),
        "controlid-poc-web-tests-" + Guid.NewGuid().ToString("N"));

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        Directory.CreateDirectory(_directoryPath);
        var databasePath = Path.Combine(_directoryPath, "web-test.db");

        builder.UseEnvironment("Development");
        builder.ConfigureAppConfiguration((_, configuration) =>
        {
            configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:DefaultConnection"] = $"Data Source={databasePath}",
                ["DataProtection:KeyPath"] = Path.Combine(_directoryPath, "data-protection-keys"),
                ["Session:CookieSecure"] = "SameAsRequest",
                ["CallbackSecurity:RequireSharedKey"] = "false",
                ["CallbackSecurity:RequireSignedRequests"] = "false",
                ["ControlIDApi:RequireAllowedDeviceHosts"] = "false",
                ["OpenApi:Enabled"] = "true"
            });
        });
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (!disposing || !Directory.Exists(_directoryPath))
            return;

        try
        {
            Directory.Delete(_directoryPath, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
