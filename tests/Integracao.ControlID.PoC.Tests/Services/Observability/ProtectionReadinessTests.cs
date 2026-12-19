using Integracao.ControlID.PoC.Data;
using Integracao.ControlID.PoC.Options;
using Integracao.ControlID.PoC.Services.Database;
using Integracao.ControlID.PoC.Services.Observability;
using Integracao.ControlID.PoC.Tests.Frontend;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Integracao.ControlID.PoC.Tests.Services.Observability;

public sealed class ProtectionReadinessTests
{
    private sealed class VerificationClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UnixEpoch;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Theory]
    [InlineData(0, -1, false)]
    [InlineData(0, 0, true)]
    [InlineData(30, 0, true)]
    [InlineData(30, 1, false)]
    [InlineData(3600, 0, true)]
    [InlineData(3600, 1, false)]
    public async Task Readiness_requires_a_new_check_after_clock_rollback_or_cache_expiry(
        int seconds, int ticks, bool cached)
    {
        var clock = new VerificationClock();
        var state = new SensitiveDataProtectionVerificationState(clock);
        state.MarkVerified();
        clock.Now = clock.Now.AddSeconds(seconds).AddTicks(ticks);
        using var provider = new ServiceCollection().BuildServiceProvider();
        // Without a store, only a valid cached check can report healthy.
        var options = new SensitiveDataProtectionOptions
        {
            RequireProtectedSensitiveColumns = true,
            VerificationCacheSeconds = seconds == 3600 ? int.MaxValue : 1
        };
        var check = new SensitiveDataProtectionHealthCheck(provider.GetRequiredService<IServiceScopeFactory>(),
            state, Microsoft.Extensions.Options.Options.Create(options));
        var result = await check.CheckHealthAsync(new HealthCheckContext(), TestContext.Current.CancellationToken);
        Assert.Equal(cached ? HealthStatus.Healthy : HealthStatus.Unhealthy, result.Status);
        Assert.Equal(cached, result.Description?.Contains("cached", StringComparison.Ordinal));
        Assert.Equal(!cached, result.Exception is InvalidOperationException);
    }

    [Fact]
    public async Task Readiness_RechecksAfterInvalidationAndRecoversOnlyAfterProtection()
    {
        var ct = TestContext.Current.CancellationToken;
        using var root = new PocWebApplicationFactory();
        using var host = root.WithWebHostBuilder(builder =>
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Database:Encryption:RequireProtectedSensitiveColumns"] = "true",
                ["Database:Encryption:ProtectLegacyDataOnStartup"] = "true",
                ["Database:ApplyMigrationsOnStartup"] = "true"
            })));
        using var scope = host.Services.CreateScope();
        var services = scope.ServiceProvider;
        var state = services.GetRequiredService<SensitiveDataProtectionVerificationState>();
        var health = services.GetRequiredService<HealthCheckService>();
        async Task<HealthReportEntry> Check()
        {
            var report = await health.CheckHealthAsync(r => r.Name == "sensitive-data-protection", ct);
            return Assert.Single(report.Entries).Value;
        }

        Assert.True(state.IsFresh(TimeSpan.FromMinutes(5)));
        var cached = await Check();
        Assert.Equal(HealthStatus.Healthy, cached.Status);
        Assert.Contains("cached", cached.Description);

        var database = services.GetRequiredService<IntegracaoControlIDContext>();
        await database.Database.ExecuteSqlRawAsync("""
            INSERT INTO Sessions (DeviceAddress, SessionString, DeviceName, DeviceSerial, Username, CreatedAt, IsActive)
            VALUES ('https://fixture.invalid', 'legacy-fixture', 'fixture', 'serial', 'operator', CURRENT_TIMESTAMP, 1);
            """, ct);
        state.Invalidate();
        var legacy = await Check();
        Assert.Equal(HealthStatus.Unhealthy, legacy.Status);
        Assert.Null(legacy.Exception);
        Assert.DoesNotContain("legacy-fixture", legacy.Description);
        Assert.False(state.IsFresh(TimeSpan.FromMinutes(5)));

        var store = services.GetRequiredService<SensitiveDataProtectionStore>();
        Assert.Equal(1, await store.ProtectLegacyValuesAsync(ct));
        var verified = await Check();
        Assert.Equal(HealthStatus.Healthy, verified.Status);
        Assert.DoesNotContain("cached", verified.Description);
        Assert.Contains("cached", (await Check()).Description);
    }

    [Theory]
    [InlineData(true, HealthStatus.Unhealthy)]
    [InlineData(false, HealthStatus.Healthy)]
    public async Task MissingStore_FailsClosedOnlyWhenProtectionIsRequired(bool required, HealthStatus expected)
    {
        using var provider = new ServiceCollection().BuildServiceProvider();
        var state = new SensitiveDataProtectionVerificationState();
        var options = new SensitiveDataProtectionOptions { RequireProtectedSensitiveColumns = required };
        var check = new SensitiveDataProtectionHealthCheck(provider.GetRequiredService<IServiceScopeFactory>(),
            state, Microsoft.Extensions.Options.Options.Create(options));
        var result = await check.CheckHealthAsync(new HealthCheckContext(), TestContext.Current.CancellationToken);
        Assert.Equal(expected, result.Status);
        Assert.Equal(required, result.Exception is InvalidOperationException);
        Assert.DoesNotContain(nameof(SensitiveDataProtectionStore), result.Description);
        Assert.False(state.IsFresh(TimeSpan.FromHours(1)));
    }
}
