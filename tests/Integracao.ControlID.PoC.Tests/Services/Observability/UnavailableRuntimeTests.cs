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
        Assert.True(worker.ExecuteTask.IsCompletedSuccessfully);
    }

    [Theory]
    [InlineData(1, 60)]
    [InlineData(420, 420)]
    [InlineData(7200, 3600)]
    public async Task CapacityWorker_RetriesAfterFailureAtBoundedIntervalAndDisposesTimer(int configured, int seconds)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Observability:CapacityMaxFilesPerScope"] = "invalid",
            ["Observability:CapacitySnapshotIntervalSeconds"] = configured.ToString(System.Globalization.CultureInfo.InvariantCulture)
        }).Build();
        using var provider = new ServiceCollection().AddSingleton<IConfiguration>(config).BuildServiceProvider();
        var log = new CapacityLog();
        var clock = new ManualTimerClock();
        using var worker = new RuntimeCapacityMetricsBackgroundService(provider, config, log, clock);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        await worker.StartAsync(timeout.Token);
        try
        {
            var tick = await clock.Ready.Task.WaitAsync(timeout.Token);
            Assert.Equal(TimeSpan.FromSeconds(seconds), tick.Due);
            Assert.Equal(tick.Due, tick.Period);
            Assert.True(log.Warning.Task.IsCompletedSuccessfully);
            Assert.False(log.Repeated.Task.IsCompleted);
            tick.Fire();
            await log.Repeated.Task.WaitAsync(timeout.Token);
            Assert.False(worker.ExecuteTask!.IsCompleted);
        }
        finally
        {
            await worker.StopAsync(timeout.Token);
        }
        Assert.True(clock.Disposed);
        Assert.True(worker.ExecuteTask!.IsCompletedSuccessfully);
    }

    private sealed class ManualTimerClock : TimeProvider, ITimer
    {
        public TaskCompletionSource<(TimeSpan Due, TimeSpan Period, Action Fire)> Ready { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Disposed { get; private set; }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Ready.SetResult((dueTime, period, () => callback(state)));
            return this;
        }

        public bool Change(TimeSpan dueTime, TimeSpan period) => throw new NotSupportedException();
        public void Dispose() => Disposed = true;
        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }

    private sealed class CapacityLog : ILogger<RuntimeCapacityMetricsBackgroundService>
    {
        public TaskCompletionSource Repeated { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<string> Warning { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool IsEnabled(LogLevel logLevel) => true;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (level == LogLevel.Warning && !Warning.TrySetResult(formatter(state, exception)))
                Repeated.TrySetResult();
        }
    }
}
