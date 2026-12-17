using Integracao.ControlID.PoC.Data;
using Integracao.ControlID.PoC.Services.Observability;
using Integracao.ControlID.PoC.Tests.TestSupport;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging;

namespace Integracao.ControlID.PoC.Tests.Services.Observability;

[Collection(nameof(OperationalMetricsCollection))]
public sealed class UnavailableRuntimeTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Readiness_FailsClosedWithoutCreatingMissingDatabase(bool registered)
    {
        using var database = new SqliteTestDatabase();
        var missing = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "absent.db");
        var services = new ServiceCollection();
        if (registered)
        {
            services.AddSingleton(database.SensitiveDataProtector);
            services.AddDbContext<IntegracaoControlIDContext>(options =>
                options.UseSqlite($"Data Source={missing};Mode=ReadOnly;Pooling=False"));
        }
        await using var provider = services.BuildServiceProvider();
        var probe = new SqliteReadinessHealthCheck(provider.GetRequiredService<IServiceScopeFactory>());
        var result = await probe.CheckHealthAsync(new HealthCheckContext(), TestContext.Current.CancellationToken);

        Assert.Equal(HealthStatus.Unhealthy, result.Status);
        Assert.DoesNotContain(missing, result.Description);
        Assert.False(File.Exists(missing));
        if (registered)
            Assert.Null(result.Exception);
        else
            Assert.IsType<InvalidOperationException>(result.Exception);
    }

    [Fact]
    public async Task CapacityWorker_InvalidScanLimitWarnsAndRemainsStoppable()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Observability:CapacityMaxFilesPerScope"] = "not-a-number"
        }).Build();
        using var provider = new ServiceCollection().AddSingleton<IConfiguration>(config).BuildServiceProvider();
        var log = new CapacityLog();
        using var worker = new RuntimeCapacityMetricsBackgroundService(provider, config, log);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        await worker.StartAsync(timeout.Token);
        try
        {
            var warning = await log.Warning.Task.WaitAsync(timeout.Token);
            Assert.Contains("capacidade", warning);
            Assert.DoesNotContain("not-a-number", warning);
            Assert.False(worker.ExecuteTask!.IsCompleted);
        }
        finally
        {
            await worker.StopAsync(timeout.Token);
        }
        Assert.True(worker.ExecuteTask.IsCompleted);
    }

    private sealed class CapacityLog : ILogger<RuntimeCapacityMetricsBackgroundService>
    {
        public TaskCompletionSource<string> Warning { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool IsEnabled(LogLevel logLevel) => true;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (level == LogLevel.Warning)
                Warning.TrySetResult(formatter(state, exception));
        }
    }
}
