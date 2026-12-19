using Integracao.ControlID.PoC.Services.Analytics;
using Integracao.ControlID.PoC.Services.Navigation;
using Integracao.ControlID.PoC.Services.Observability;
using Integracao.ControlID.PoC.Services.Security;
using Integracao.ControlID.PoC.Tests.TestSupport;
using Microsoft.AspNetCore.Http;

namespace Integracao.ControlID.PoC.Tests.Services.Observability;

[Collection(nameof(OperationalMetricsCollection))]
public sealed class BoundedMetricsTests : IDisposable
{
    public BoundedMetricsTests() => OperationalMetrics.ResetForTests();

    public void Dispose() => OperationalMetrics.ResetForTests();

    [Fact]
    public void ConcurrentGaugeWriters_RespectCardinalityAndKeepUniqueSeries()
    {
        Parallel.For(0, 4096, new ParallelOptions { MaxDegreeOfParallelism = 4 }, i =>
            OperationalMetrics.RecordGauge("test.depth", i, ("queue", $"q-{i}")));
        var gauges = OperationalMetrics.CaptureSnapshot().Gauges;
        Assert.Equal(2048, gauges.Count);
        Assert.Equal(gauges.Count, gauges.Select(g => g.Tags["queue"]).Distinct().Count());
    }

    [Fact]
    public void FullRegistries_RejectNewSeriesButKeepUpdatingExistingSeries()
    {
        const int limit = 2048;
        for (var i = 0; i < limit; i++)
        {
            OperationalMetrics.RecordHttpRequest("GET", $"/route-{i}", 200, 3);
            OperationalMetrics.RecordGauge("test.depth", i, ("queue", $"q-{i}"));
        }

        OperationalMetrics.RecordHttpRequest("GET", "/overflow", 200, 100);
        OperationalMetrics.RecordGauge("test.depth", 100, ("queue", "overflow"));
        OperationalMetrics.RecordHttpRequest("GET", "/ROUTE-0?sample=1", 204, 2);
        OperationalMetrics.RecordGauge("test.depth", 42, ("queue", "Q-0"));

        var snapshot = OperationalMetrics.CaptureSnapshot();
        Assert.Equal(limit, snapshot.Counters.Count);
        Assert.Equal(limit, snapshot.Histograms.Count);
        Assert.Equal(limit, snapshot.Gauges.Count);
        Assert.DoesNotContain(snapshot.Counters, c => c.Tags["path"] == "/overflow");
        Assert.DoesNotContain(snapshot.Histograms, h => h.Tags["path"] == "/overflow");
        Assert.DoesNotContain(snapshot.Gauges, g => g.Tags["queue"] == "overflow");
        Assert.Equal(2L, Assert.Single(snapshot.Counters, c => c.Tags["path"] == "/route-0").Value);
        var duration = Assert.Single(snapshot.Histograms, h => h.Tags["path"] == "/route-0");
        Assert.Equal(2L, duration.Count);
        Assert.Equal(5d, duration.Sum);
        Assert.Equal(3d, duration.Max);
        Assert.Equal(42d, Assert.Single(snapshot.Gauges, g => g.Tags["queue"] == "q-0").Value);
    }

    [Theory]
    [InlineData(99, "unknown", "unknown")]
    [InlineData(100, "1xx", "unknown")]
    [InlineData(199, "1xx", "unknown")]
    [InlineData(200, "2xx", "success")]
    [InlineData(299, "2xx", "success")]
    [InlineData(300, "3xx", "redirect")]
    [InlineData(399, "3xx", "redirect")]
    [InlineData(400, "4xx", "blocked_or_invalid")]
    [InlineData(499, "4xx", "blocked_or_invalid")]
    [InlineData(500, "5xx", "server_error")]
    [InlineData(599, "5xx", "server_error")]
    [InlineData(600, "unknown", "unknown")]
    public void ProductFlow_UsesSameStatusAndOutcomeForCountAndDuration(int status, string group, string outcome)
    {
        OperationalMetrics.RecordProductFlow("activation", "dashboard_viewed", "view", status, 1.5);

        var snapshot = OperationalMetrics.CaptureSnapshot();
        var counter = Assert.Single(snapshot.Counters);
        var histogram = Assert.Single(snapshot.Histograms);
        Assert.Equal(group, counter.Tags["status_group"]);
        Assert.Equal(outcome, counter.Tags["outcome"]);
        Assert.Equal(group, histogram.Tags["status_group"]);
        Assert.Equal(outcome, histogram.Tags["outcome"]);
    }

    [Theory]
    [InlineData(" ", "unknown")]
    [InlineData("/", "/")]
    [InlineData("///?ignored=1", "/")]
    [InlineData("/Events///!!!#ignored", "/events/unknown")]
    public void CallbackIngress_NormalizesEmptyOrInvalidDimensions(string path, string expected)
    {
        OperationalMetrics.RecordCallbackIngress(" ", path, "!!!", 409);

        var tags = Assert.Single(OperationalMetrics.CaptureSnapshot().Counters).Tags;
        Assert.Equal(expected, tags["path"]);
        Assert.Equal("unknown", tags["event_family"]);
        Assert.Equal("unknown", tags["outcome"]);
    }
}

public sealed class MetricsAndClassificationTests
{
    [Theory]
    [InlineData(null)]
    [InlineData(" ")]
    [InlineData("/")]
    [InlineData("///#Auth/Login")]
    public void EmptyRoute_IsAlwaysADashboardView(string? path)
    {
        Assert.True(ProductAnalyticsEventClassifier.TryClassify("POST", path, out var result));
        Assert.Equal(new ProductAnalyticsEvent("dashboard_viewed", "activation", "view"), result);
    }

    [Theory]
    [InlineData("get", "/Auth", "auth_flow_used", "activation", "view")]
    [InlineData("POST", "/Auth/Unlisted/123?next=/Login", "auth_flow_used", "activation", "submit")]
    [InlineData("GET", " //AUTH// Register #ignored", "local_registration_viewed", "activation", "view")]
    [InlineData("POST", "/auth/register", "local_registration_submitted", "activation", "submit")]
    [InlineData("GET", "/Auth/Login", "device_login_viewed", "device_session", "view")]
    [InlineData("POST", "/Auth/LocalLogout", "logout_requested", "device_session", "submit")]
    [InlineData("POST", "/Auth/Logout", "logout_requested", "device_session", "submit")]
    [InlineData("GET", "/Monitor/Index", "event_monitoring_used", "callbacks_monitoring", "view")]
    [InlineData("POST", "/MonitorWebhook/Receive", "event_monitoring_used", "callbacks_monitoring", "submit")]
    [InlineData("POST", "/api/events?device_id=fixture", "event_monitoring_used", "callbacks_monitoring", "submit")]
    [InlineData("POST", "/result?command_id=fixture", "push_flow_used", "push", "submit")]
    [InlineData("GET", "/Auth/Status", "auth_status_viewed", "device_session", "view")]
    [InlineData("GET", "/OfficialApi?next=/Invoke", "official_catalog_explored", "official_api", "view")]
    public void Classifier_UsesOnlyNormalizedRouteAndMethod(
        string method, string path, string name, string flow, string action)
    {
        Assert.True(ProductAnalyticsEventClassifier.TryClassify(method, path, out var result));
        Assert.Equal(new ProductAnalyticsEvent(name, flow, action), result);
    }

    [Theory]
    [InlineData(" ", "")]
    [InlineData("SyntheticDevicePanel", "Synthetic Device Panel")]
    public void MissingContext_UsesFallbackSectionAndDisconnectedPanel(string controller, string section)
    {
        var shell = CreateShell().BuildShellContext(null, controller, "Index", "Test", "Sample");

        Assert.Null(shell.CurrentModule);
        Assert.Null(shell.CurrentDomain);
        Assert.Equal(section, shell.SectionLabel);
        var panel = shell.ConnectionPanel;
        Assert.Equal("/", panel.ReturnUrl);
        Assert.False(panel.IsDeviceConnected);
        Assert.False(panel.IsSessionActive);
        Assert.Empty(panel.BaseAddress);
        Assert.Empty(panel.DeviceName);
        Assert.Empty(panel.DeviceSerial);
        Assert.Empty(panel.DeviceFirmware);
        Assert.Equal("physical-unverified", panel.ConnectionOrigin);
    }

    [Theory]
    [InlineData("https://device.test:443", null, " ", false)]
    [InlineData("https://device.test:443", null, "synthetic", true)]
    [InlineData("https://device.test:8443", 8443, "synthetic", true)]
    public void ConnectedPanel_SeparatesSessionStateFromAddressAndOmitsDefaultPort(
        string address, int? port, string sessionValue, bool active)
    {
        var context = new DefaultHttpContext { Session = new TestSession() };
        context.Session.SetString("ControlID_DeviceAddress", address);
        context.Session.SetString("ControlID_SessionString", sessionValue);
        context.Session.SetString("ControlID_SessionDeviceOrigin", new Uri(address).GetLeftPart(UriPartial.Authority));
        context.Session.SetString("ControlID_ConnectionOrigin", "simulated");

        var panel = CreateShell().BuildConnectionPanel(context, " ");

        Assert.True(panel.IsDeviceConnected);
        Assert.Equal(active, panel.IsSessionActive);
        Assert.Equal("simulated", panel.ConnectionOrigin);
        Assert.Equal("https", panel.Scheme);
        Assert.Equal("device.test", panel.Host);
        Assert.Equal(port, panel.Port);
        Assert.Equal("/", panel.ReturnUrl);
    }

    [Theory]
    [InlineData("", "?page=2", "/?page=2")]
    [InlineData("/Devices", "", "/Devices")]
    [InlineData("/Devices", "?page=2", "/Devices?page=2")]
    public void Shell_ReturnUrlPreservesRequestQuery(string path, string query, string expected)
    {
        var context = new DefaultHttpContext { Session = new TestSession() };
        context.Request.Path = new PathString(path);
        context.Request.QueryString = new QueryString(query);

        var shell = CreateShell().BuildShellContext(context, "Devices", "Index", "Test", "Sample");

        Assert.Equal(expected, shell.ConnectionPanel.ReturnUrl);
    }

    private static PageShellService CreateShell() => new(new NavigationCatalogService(), new ControlIdInputSanitizer());
}
