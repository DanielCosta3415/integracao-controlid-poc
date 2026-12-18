using System.Diagnostics;
using System.Text.Json;
using Integracao.ControlID.PoC.Services.Observability;
using Integracao.ControlID.PoC.Services.Performance;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Integracao.ControlID.PoC.Tests.Services.Observability;

public sealed class DiagnosticResponseTests
{
    [Fact]
    public void MetricWithoutTags_OmitsEmptyLabelBraces()
    {
        var metric = new CounterMetricSnapshot("fixture", new Dictionary<string, string>(), 37);
        var text = PrometheusMetricsWriter.Format(new(DateTimeOffset.UnixEpoch, [metric], [], []));
        var sample = Assert.Single(text.Split('\n'), line => line.Contains("fixture") && !line.StartsWith('#'));
        Assert.DoesNotContain("{", sample);
        Assert.EndsWith(" 37", sample.TrimEnd());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("  ")]
    [InlineData(42)]
    public void MissingOrInvalidCorrelation_UsesCurrentTraceBeforeRequestId(object? invalid)
    {
        var http = new DefaultHttpContext { TraceIdentifier = "request-fixture" };
        http.Items[ObservabilityConstants.CorrelationIdItemName] = invalid;
        using var activity = new Activity("fixture").SetIdFormat(ActivityIdFormat.W3C).Start();
        Assert.Equal(activity.TraceId.ToString(), ObservabilityConstants.GetCorrelationId(http));
        http.Items[ObservabilityConstants.CorrelationIdItemName] = "validated-id";
        Assert.Equal("validated-id", ObservabilityConstants.GetCorrelationId(http));
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    public void BlankTimingName_LeavesExistingMeasurementsIntact(string name)
    {
        var response = new DefaultHttpContext().Response;
        ServerTimingHeaderWriter.AppendMetric(response, "first", TimeSpan.FromMilliseconds(10));
        ServerTimingHeaderWriter.AppendMetric(response, name, TimeSpan.FromSeconds(1));
        Assert.Equal("first;dur=10", response.Headers["Server-Timing"].ToString());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UnhealthyProbe_ExposesOnlyPublicFieldsAndOrdersTags(bool minimal)
    {
        var entry = new HealthReportEntry(HealthStatus.Unhealthy, "private-description",
            TimeSpan.FromMilliseconds(12), new IOException("private-error"),
            new Dictionary<string, object> { ["private-key"] = "private-value" }, ["ready", "database"]);
        var report = new HealthReport(new Dictionary<string, HealthReportEntry> { ["sqlite"] = entry }, entry.Duration);
        var http = new DefaultHttpContext();
        using var output = new MemoryStream();
        http.Response.Body = output;

        if (minimal)
            await HealthCheckResponseWriter.WriteMinimalAsync(http, report);
        else
            await HealthCheckResponseWriter.WriteAsync(http, report);

        Assert.Equal("no-store", http.Response.Headers.CacheControl.ToString());
        using var json = JsonDocument.Parse(output.ToArray());
        var root = json.RootElement;
        Assert.DoesNotContain("private-", root.GetRawText());
        Assert.Equal("Unhealthy", root.GetProperty("status").GetString());
        if (minimal)
            Assert.Single(root.EnumerateObject());
        else
        {
            var check = root.GetProperty("checks").GetProperty("sqlite");
            Assert.Equal(12, check.GetProperty("durationMs").GetInt32());
            Assert.Equal(["database", "ready"], check.GetProperty("tags").EnumerateArray().Select(x => x.GetString()));
        }
    }
}
