using System.Net;
using System.Text.Json;
using Integracao.ControlID.PoC.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Integracao.ControlID.PoC.Tests.Frontend;

public sealed class StartupContractTests
{
    [Fact]
    public void MissingProxyList_PreservesFrameworkTrustDefaults()
    {
        using var factory = new PocWebApplicationFactory();
        using var app = factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("ForwardedHeaders:Enabled", "true");
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(
                new Dictionary<string, string?> { ["ForwardedHeaders:KnownProxies"] = null }));
        });
        var options = app.Services.GetRequiredService<IOptions<ForwardedHeadersOptions>>().Value;
        Assert.Equal(new ForwardedHeadersOptions().KnownProxies.ToArray(), options.KnownProxies.ToArray());
        Assert.Equal(ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto | ForwardedHeaders.XForwardedHost,
            options.ForwardedHeaders);
        Assert.Equal(1, options.ForwardLimit);
    }

    private static readonly WebApplicationFactoryClientOptions NoRedirect = new() { AllowAutoRedirect = false };

    [Theory]
    [InlineData(true, HttpStatusCode.OK, "Healthy")]
    [InlineData(false, HttpStatusCode.ServiceUnavailable, "Unhealthy")]
    public async Task Health_probes_distinguish_process_from_migration_readiness(
        bool migrate, HttpStatusCode expected, string state)
    {
        using var factory = new PocWebApplicationFactory();
        using var app = factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Database:ApplyMigrationsOnStartup", migrate.ToString());
            builder.UseSetting("Database:Encryption:RequireProtectedSensitiveColumns", "false");
            builder.UseSetting("Security:RequireHttps", "true");
            builder.UseSetting("Security:HttpsPort", "8443");
        });
        using var client = app.CreateClient(NoRedirect);
        await CheckProbeAsync(client, "live", HttpStatusCode.OK, "Healthy");
        await CheckProbeAsync(client, "ready", expected, state);
        using var scope = app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<IntegracaoControlIDContext>();
        var pending = await db.Database.GetPendingMigrationsAsync(TestContext.Current.CancellationToken);
        Assert.Equal(!migrate, pending.Any());
        using var redirect = await client.GetAsync("/Auth/LocalLogin?test=1", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.PermanentRedirect, redirect.StatusCode);
        Assert.Equal(new Uri("https://localhost:8443/Auth/LocalLogin?test=1"), redirect.Headers.Location);
    }

    [Fact]
    public async Task Development_defaults_migrate_the_isolated_database_without_trusting_extra_proxies()
    {
        using var factory = new PocWebApplicationFactory();
        using var app = factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("ForwardedHeaders:Enabled", "true");
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(
                new Dictionary<string, string?> { ["Database:ApplyMigrationsOnStartup"] = null }));
        });
        using var client = app.CreateClient(NoRedirect);
        await CheckProbeAsync(client, "ready", HttpStatusCode.OK, "Healthy");
        var options = app.Services.GetRequiredService<IOptions<ForwardedHeadersOptions>>().Value;
        Assert.All(options.KnownProxies, address => Assert.True(IPAddress.IsLoopback(address)));
        using var scope = app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<IntegracaoControlIDContext>();
        Assert.Empty(await db.Database.GetPendingMigrationsAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public void Migration_only_mode_requires_migrations_to_be_enabled()
    {
        using var factory = new PocWebApplicationFactory();
        using var app = factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Database:ApplyMigrationsOnStartup", "false");
            builder.UseSetting("Database:ExitAfterMigrations", "true");
        });
        var error = Assert.Throws<InvalidOperationException>(() => app.CreateClient(NoRedirect));
        Assert.Contains("Database:ExitAfterMigrations requires Database:ApplyMigrationsOnStartup=true", error.Message);
    }

    [Fact]
    public async Task Protection_on_empty_fixture_database_leaves_readiness_healthy()
    {
        using var factory = new PocWebApplicationFactory();
        using var app = factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Database:ApplyMigrationsOnStartup", "true");
            builder.UseSetting("Database:Encryption:ProtectLegacyDataOnStartup", "true");
            builder.UseSetting("Database:Encryption:RequireProtectedSensitiveColumns", "true");
        });
        using var client = app.CreateClient(NoRedirect);
        await CheckProbeAsync(client, "ready", HttpStatusCode.OK, "Healthy");
    }

    private static async Task CheckProbeAsync(HttpClient client, string path, HttpStatusCode code, string state)
    {
        using var result = await client.GetAsync("/health/" + path, TestContext.Current.CancellationToken);
        Assert.Equal(code, result.StatusCode);
        Assert.True(result.Headers.CacheControl?.NoStore);
        using var json = JsonDocument.Parse(await result.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        var field = Assert.Single(json.RootElement.EnumerateObject());
        Assert.Equal("status", field.Name);
        Assert.Equal(state, field.Value.GetString());
    }

    [Fact]
    public async Task Proxy_configuration_bounds_forwarding_depth_and_ignores_invalid_addresses()
    {
        using var factory = new PocWebApplicationFactory();
        using var app = factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("ForwardedHeaders:Enabled", "true");
            builder.UseSetting("Database:Encryption:RequireProtectedSensitiveColumns", "true");
            builder.UseSetting("ForwardedHeaders:ForwardLimit", "99");
            builder.UseSetting("ForwardedHeaders:KnownProxies:0", "192.0.2.19");
            builder.UseSetting("ForwardedHeaders:KnownProxies:1", "invalid");
        });
        var options = app.Services.GetRequiredService<IOptions<ForwardedHeadersOptions>>().Value;
        Assert.Equal(10, options.ForwardLimit);
        Assert.Contains(IPAddress.Parse("192.0.2.19"), options.KnownProxies);
        Assert.DoesNotContain(IPAddress.Any, options.KnownProxies);
        using var client = app.CreateClient(NoRedirect);
        await CheckProbeAsync(client, "live", HttpStatusCode.OK, "Healthy");
    }

    [Theory]
    [InlineData("/js/site.js?v=fixture", true)]
    [InlineData("/js/site.js", false)]
    public async Task Only_versioned_static_assets_receive_immutable_cache_policy(string url, bool immutable)
    {
        using var factory = new PocWebApplicationFactory();
        using var client = factory.CreateClient(NoRedirect);
        using var response = await client.GetAsync(url, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var policy = response.Headers.CacheControl;
        Assert.Equal(immutable, policy?.Extensions.Any(e => e.Name == "immutable") == true);
        if (immutable)
        {
            Assert.NotNull(policy);
            Assert.True(policy.Public);
            Assert.Equal(TimeSpan.FromDays(365), policy.MaxAge);
        }
    }
}
