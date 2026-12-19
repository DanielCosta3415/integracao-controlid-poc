using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Integracao.ControlID.PoC.Services.Observability;

public sealed class RuntimeCapacityMetricsBackgroundService : BackgroundService
{
    private readonly IServiceProvider _services;
    private readonly ILogger<RuntimeCapacityMetricsBackgroundService> _logger;
    private readonly TimeSpan _interval;
    private readonly TimeProvider _clock;

    public RuntimeCapacityMetricsBackgroundService(
        IServiceProvider services,
        IConfiguration configuration,
        ILogger<RuntimeCapacityMetricsBackgroundService> logger)
        : this(services, configuration, logger, TimeProvider.System)
    {
    }

    internal RuntimeCapacityMetricsBackgroundService(
        IServiceProvider services,
        IConfiguration configuration,
        ILogger<RuntimeCapacityMetricsBackgroundService> logger,
        TimeProvider clock)
    {
        _clock = clock;
        _services = services;
        _logger = logger;
        var configuredSeconds = configuration.GetValue<int?>("Observability:CapacitySnapshotIntervalSeconds") ?? 300;
        _interval = TimeSpan.FromSeconds(Math.Clamp(configuredSeconds, 60, 3600));
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        RecordSnapshot();
        using var timer = new PeriodicTimer(_interval, _clock);

        // Disposing the timer ends a pending wait normally, including during host shutdown.
        using var shutdown = stoppingToken.Register(timer.Dispose);
        while (await timer.WaitForNextTickAsync())
            RecordSnapshot();
    }

    private void RecordSnapshot()
    {
        try
        {
            RuntimeCapacityMetricsProvider.RecordSnapshot(_services);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Não foi possível atualizar as métricas locais de capacidade.");
        }
    }
}
