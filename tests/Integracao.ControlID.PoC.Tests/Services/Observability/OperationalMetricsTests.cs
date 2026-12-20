using Integracao.ControlID.PoC.Middlewares;
using Integracao.ControlID.PoC.Services.Observability;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;

namespace Integracao.ControlID.PoC.Tests.Services.Observability;

// In-process MVC tests also write to this process-wide registry between reset and snapshot.
[CollectionDefinition(nameof(OperationalMetricsCollection), DisableParallelization = true)]
public sealed class OperationalMetricsCollection;

[Collection(nameof(OperationalMetricsCollection))]
public class OperationalMetricsTests
{
    [Theory]
    [InlineData("""{"actions":[{"action":"sec_box","status":"allowed"}]}""", true)]
    [InlineData("""{"actions":[{"action":"sec_box","status":"denied"}]}""", false)]
    [InlineData("""{"actions":[{"action":"door","status":"allowed"}]}""", false)]
    [InlineData("""{"actions":[{"status":"allowed"}]}""", false)]
    [InlineData("""{"actions":[{"action":1,"status":"allowed"}]}""", false)]
    [InlineData("""{"actions":[{"status":"allowed"},{"status":"denied"}]}""", false)]
    [InlineData("""{"actions":[{"status":"allowed","success":false}]}""", false)]
    [InlineData("""{"actions":[{"status":"denied","status":"allowed"}]}""", false)]
    [InlineData("""{"actions":[{"status":null}]}""", false)]
    [InlineData("""{"actions":[{}]}""", false)]
    [InlineData("""{"actions":[null]}""", false)]
    [InlineData("""{"actions":[]}""", false)]
    [InlineData("""{"actions":{}}""", false)]
    public async Task Interlock_outcome_reflects_each_action_even_on_http_success(string json, bool allowed)
    {
        OperationalMetrics.ResetForTests();
        var device = new GuardianApi.DeviceScenario();
        device.Handler.EnqueueJson(json);
        var result = await device.Api.InvokeAsync("execute-actions", new
        {
            actions = new[] { new { action = "sec_box", parameters = "id=1" } }
        }, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(200, result.StatusCode);
        Assert.Equal(allowed, result.Success);
        Assert.Single(device.Handler.Requests);
        var counter = Assert.Single(OperationalMetrics.CaptureSnapshot().Counters,
            c => c.Name == "controlid.official_api.invocations" && c.Tags["endpoint_id"] == "execute-actions");
        Assert.Equal(allowed ? "success" : "unconfirmed", counter.Tags["outcome"]);
        Assert.Equal(1, counter.Value);
    }

    [Fact]
    public void RecordHttpRequest_CapturesPrometheusSafePathWithoutRawIdentifiers()
    {
        OperationalMetrics.ResetForTests();

        OperationalMetrics.RecordHttpRequest(
            "GET",
            "/Users/Details/123?session=secret",
            StatusCodes.Status500InternalServerError,
            12.34);

        var snapshot = OperationalMetrics.CaptureSnapshot();
        var counter = Assert.Single(snapshot.Counters, metric => metric.Name == "controlid.http.requests");
        var histogram = Assert.Single(snapshot.Histograms, metric => metric.Name == "controlid.http.request.duration");

        Assert.Equal("/users/details/{id}", counter.Tags["path"]);
        Assert.Equal("5xx", counter.Tags["status_group"]);
        Assert.Equal(counter.Tags.ToArray(), histogram.Tags.ToArray());
        Assert.Equal(1, counter.Value);
        Assert.Equal(1, histogram.Count);

        var prometheus = PrometheusMetricsWriter.Format(snapshot);
        var labelValues = counter.Tags.Values.Concat(histogram.Tags.Values);

        Assert.Contains("path=\"/users/details/{id}\"", prometheus, StringComparison.Ordinal);
        Assert.DoesNotContain(labelValues, value => value.Contains("123", StringComparison.Ordinal));
        Assert.DoesNotContain(labelValues, value => value.Contains("secret", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task RecordHttpRequest_BoundsArbitraryUnmatchedPathsToOneSeries()
    {
        OperationalMetrics.ResetForTests();

        var middleware = new RequestLoggingMiddleware(context =>
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return Task.CompletedTask;
        }, NullLogger<RequestLoggingMiddleware>.Instance);
        await Parallel.ForEachAsync(Enumerable.Range(0, 5000), TestContext.Current.CancellationToken, async (index, _) =>
        {
            var context = new DefaultHttpContext();
            context.Request.Method = "GET";
            context.Request.Path = $"/missing/fixture-{index}";
            await middleware.InvokeAsync(context);
        });

        var snapshot = OperationalMetrics.CaptureSnapshot();
        var counter = Assert.Single(snapshot.Counters, metric => metric.Name == "controlid.http.requests");
        var histogram = Assert.Single(snapshot.Histograms, metric => metric.Name == "controlid.http.request.duration");

        Assert.Equal("/unmatched", counter.Tags["path"]);
        Assert.Equal(5000, counter.Value);
        Assert.Equal(5000, histogram.Count);
    }

    [Fact]
    public void RecordGauge_UsesOneSeriesWhenTagOrderChanges()
    {
        OperationalMetrics.ResetForTests();

        OperationalMetrics.RecordGauge("controlid.test.gauge", 1, ("scope", "local"), ("kind", "files"));
        OperationalMetrics.RecordGauge("controlid.test.gauge", 2, ("kind", "files"), ("scope", "local"));

        var gauge = Assert.Single(
            OperationalMetrics.CaptureSnapshot().Gauges,
            metric => metric.Name == "controlid.test.gauge");
        Assert.Equal(2, gauge.Value);
    }

    [Fact]
    public void PrometheusFormat_RendersCountersAndDurationSummary()
    {
        OperationalMetrics.ResetForTests();

        OperationalMetrics.RecordPushOperation("poll", "empty");
        OperationalMetrics.RecordOfficialApiInvocation("system-information", "POST", "success", StatusCodes.Status200OK, 8.5);

        var prometheus = PrometheusMetricsWriter.Format(OperationalMetrics.CaptureSnapshot());

        Assert.Contains("controlid_push_operations_total{operation=\"poll\",outcome=\"empty\"} 1", prometheus);
        Assert.Contains("controlid_official_api_invocations_total", prometheus);
        Assert.Contains("controlid_official_api_duration_milliseconds_count", prometheus);
        Assert.Contains("controlid_observability_snapshot_unix_time_seconds", prometheus);
    }

    [Fact]
    public void RecordProductFlow_CapturesPrivacySafeProductLabels()
    {
        OperationalMetrics.ResetForTests();

        OperationalMetrics.RecordProductFlow(
            "official_api",
            "official_endpoint_invoked",
            "submit",
            StatusCodes.Status200OK,
            42.5);

        var prometheus = PrometheusMetricsWriter.Format(OperationalMetrics.CaptureSnapshot());
        var productFlowMetrics = string.Join(
            '\n',
            prometheus.Split('\n').Where(line => line.StartsWith("controlid_product_flow_", StringComparison.Ordinal)));

        Assert.Contains("controlid_product_flow_events_total", prometheus);
        Assert.Contains("event=\"official_endpoint_invoked\"", prometheus);
        Assert.Contains("flow=\"official_api\"", prometheus);
        Assert.Contains("outcome=\"success\"", prometheus);
        Assert.Contains("controlid_product_flow_duration_milliseconds_count", prometheus);
        Assert.DoesNotContain("user_id", productFlowMetrics, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("session", productFlowMetrics, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("password", productFlowMetrics, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void RuntimeCapacityMetrics_CaptureSafeStorageAndProcessGaugesWithoutPaths()
    {
        OperationalMetrics.ResetForTests();

        var root = Directory.CreateTempSubdirectory("controlid-capacity-test-").FullName;
        try
        {
            var databasePath = Path.Combine(root, "integracao_controlid.db");
            File.WriteAllBytes(databasePath, new byte[] { 1, 2, 3 });
            var logsDirectory = Directory.CreateDirectory(Path.Combine(root, "Logs")).FullName;
            File.WriteAllText(Path.Combine(logsDirectory, "app_log.txt"), "safe log");

            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ConnectionStrings:DefaultConnection"] = $"Data Source={databasePath}",
                    ["Logging:File:Path"] = logsDirectory
                })
                .Build();

            RuntimeCapacityMetricsProvider.RecordSnapshot(new CapacityTestServiceProvider(
                configuration,
                new CapacityTestHostEnvironment(root)));

            var prometheus = PrometheusMetricsWriter.Format(OperationalMetrics.CaptureSnapshot());

            Assert.Contains("controlid_runtime_process_memory_bytes", prometheus);
            Assert.Contains("controlid_runtime_managed_heap_bytes", prometheus);
            Assert.Contains("controlid_runtime_storage_local_bytes{scope=\"sqlite\"}", prometheus);
            Assert.Contains("controlid_runtime_storage_local_bytes{scope=\"logs\"}", prometheus);
            Assert.Contains("controlid_runtime_disk_free_percent", prometheus);
            Assert.DoesNotContain(root, prometheus, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("integracao_controlid.db", prometheus, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("app_log.txt", prometheus, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("invalid-connection")]
    [InlineData("Default Timeout=invalid")]
    [InlineData("Default Timeout=999999999999999999999999")]
    [InlineData("Mode=ReadOnly")]
    [InlineData("DataSource=alternate.db")]
    [InlineData("Filename=alternate.db")]
    [InlineData("Data Source=integracao_controlid.db;Filename=alternate.db")]
    public void Storage_counts_sidecars_and_falls_back_to_local_database(string? connectionString)
    {
        var root = Directory.CreateTempSubdirectory("capacity-fixture-");
        try
        {
            var path = Path.Combine(root.FullName, "integracao_controlid.db");
            File.WriteAllBytes(path, [1]);
            File.WriteAllBytes(path + "-wal", [2, 3]);
            File.WriteAllBytes(path + "-shm", [4, 5, 6]);
            File.WriteAllBytes(Path.Combine(root.FullName, "alternate.db"), [1, 2, 3, 4]);
            var output = StorageSnapshot(root, connectionString);
            var bytes = connectionString?.EndsWith("alternate.db", StringComparison.Ordinal) == true ? 4 : 6;
            Assert.Contains($"controlid_runtime_storage_local_bytes{{scope=\"sqlite\"}} {bytes}\n", output);
            Assert.Contains("controlid_runtime_storage_scan_truncated{scope=\"sqlite\"} 0\n", output);
            Assert.DoesNotContain(root.Name, output);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(100, 0)]
    [InlineData(101, 1)]
    public void Storage_scan_marks_only_incomplete_totals_as_truncated(int count, int truncated)
    {
        var root = Directory.CreateTempSubdirectory("capacity-limit-");
        try
        {
            var logs = root.CreateSubdirectory("Logs");
            for (var i = 0; i < count; i++)
                File.WriteAllBytes(Path.Combine(logs.FullName, $"{i}.log"), [1, 2]);
            var output = StorageSnapshot(root, null);
            Assert.Contains("controlid_runtime_storage_local_bytes{scope=\"logs\"} 200\n", output);
            Assert.Contains($"controlid_runtime_storage_scan_truncated{{scope=\"logs\"}} {truncated}\n", output);

            // A misconfigured data source can point at a directory instead of a database.
            var misconfigured = StorageSnapshot(root, "Data Source=Logs");
            Assert.Contains($"controlid_runtime_storage_scan_truncated{{scope=\"sqlite\"}} {truncated}\n", misconfigured);
            Assert.DoesNotContain(root.Name, misconfigured);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(" ", 3)]
    [InlineData("absent/nested/logs", 0)]
    public void Storage_resolves_empty_or_missing_locations_without_leaking_paths(string location, int expected)
    {
        var root = Directory.CreateTempSubdirectory("capacity-path-");
        try
        {
            File.WriteAllBytes(Path.Combine(root.FullName, "sample"), [1, 2, 3]);
            var output = StorageSnapshot(root, "Data Source=.", location);
            Assert.Contains($"controlid_runtime_storage_local_bytes{{scope=\"logs\"}} {expected}\n", output);
            Assert.Contains("controlid_runtime_storage_local_bytes{scope=\"sqlite\"} 3\n", output);
            Assert.Contains("controlid_runtime_disk_measurement_available{scope=\"logs\"}", output);
            Assert.DoesNotContain(root.Name, output);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public void Storage_without_configuration_uses_default_locations_under_host_root()
    {
        var root = Directory.CreateTempSubdirectory("capacity-default-");
        try
        {
            var logs = root.CreateSubdirectory("Logs");
            File.WriteAllBytes(Path.Combine(logs.FullName, "fixture"), [1, 2]);
            using var services = new ServiceCollection()
                .AddSingleton<IHostEnvironment>(new CapacityTestHostEnvironment(root.FullName))
                .BuildServiceProvider();
            OperationalMetrics.ResetForTests();
            RuntimeCapacityMetricsProvider.RecordSnapshot(services);
            var output = PrometheusMetricsWriter.Format(OperationalMetrics.CaptureSnapshot()).ReplaceLineEndings("\n");
            Assert.Contains("controlid_runtime_storage_local_bytes{scope=\"logs\"} 2\n", output);
            Assert.Contains("controlid_runtime_storage_local_bytes{scope=\"sqlite\"} 0\n", output);
            Assert.DoesNotContain(root.Name, output);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    private static string StorageSnapshot(DirectoryInfo root, string? connectionString, string? logsPath = null)
    {
        OperationalMetrics.ResetForTests();
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:DefaultConnection"] = connectionString,
                ["Logging:File:Path"] = logsPath,
                ["Observability:CapacityMaxFilesPerScope"] = "1"
            }).Build();
        RuntimeCapacityMetricsProvider.RecordSnapshot(new CapacityTestServiceProvider(
            configuration, new CapacityTestHostEnvironment(root.FullName)));
        return PrometheusMetricsWriter.Format(OperationalMetrics.CaptureSnapshot()).ReplaceLineEndings("\n");
    }

    private sealed class CapacityTestServiceProvider : IServiceProvider
    {
        private readonly IConfiguration _configuration;
        private readonly IHostEnvironment _environment;

        public CapacityTestServiceProvider(IConfiguration configuration, IHostEnvironment environment)
        {
            _configuration = configuration;
            _environment = environment;
        }

        public object? GetService(Type serviceType)
        {
            if (serviceType == typeof(IConfiguration))
                return _configuration;

            if (serviceType == typeof(IHostEnvironment))
                return _environment;

            return null;
        }
    }

    private sealed class CapacityTestHostEnvironment : IHostEnvironment
    {
        public CapacityTestHostEnvironment(string contentRootPath)
        {
            ContentRootPath = contentRootPath;
        }

        public string EnvironmentName { get; set; } = Environments.Development;
        public string ApplicationName { get; set; } = "Integracao.ControlID.PoC.Tests";
        public string ContentRootPath { get; set; }
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
