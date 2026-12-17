using System.Net;
using System.Security.Claims;
using Integracao.ControlID.PoC.Middlewares;
using Integracao.ControlID.PoC.Services.Observability;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Patterns;
using Microsoft.Extensions.Logging;

namespace Integracao.ControlID.PoC.Tests.Services.Observability;

[Collection(nameof(OperationalMetricsCollection))]
public sealed class RequestDiagnosticTests : IDisposable
{
    public RequestDiagnosticTests() => OperationalMetrics.ResetForTests();

    public void Dispose() => OperationalMetrics.ResetForTests();

    [Theory]
    [InlineData(true, 200, LogLevel.Information)]
    [InlineData(true, 503, LogLevel.Warning)]
    [InlineData(false, 404, LogLevel.Information)]
    public async Task Completion_UsesRouteTemplateWithoutRequestValues(bool matched, int status, LogLevel level)
    {
        var context = new DefaultHttpContext();
        context.Request.Method = "GET";
        context.Request.Path = "/devices/private-marker";
        context.Request.QueryString = new QueryString("?q=query-marker");
        context.Connection.RemoteIpAddress = IPAddress.Parse("192.0.2.1");
        context.User = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(ClaimTypes.Name, "identity-marker")], "fixture"));
        var log = new RequestLog();
        var middleware = new RequestLoggingMiddleware(http =>
        {
            if (matched)
                http.SetEndpoint(new RouteEndpoint(_ => Task.CompletedTask, RoutePatternFactory.Parse("/devices/{id}"),
                    0, EndpointMetadataCollection.Empty, "fixture"));
            http.Response.StatusCode = status;
            return Task.CompletedTask;
        }, log);

        await middleware.InvokeAsync(context);

        var entry = Assert.Single(log.Entries);
        Assert.Equal(level, entry.Level);
        Assert.Contains(matched ? "/devices/{id}" : "unmatched", entry.Message);
        foreach (var value in new[] { "private-marker", "query-marker", "identity-marker", "192.0.2.1" })
            Assert.DoesNotContain(value, entry.Message);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task EmptyTemplate_UsesMatchedWithoutExposingPath(bool hasIdentity)
    {
        var context = new DefaultHttpContext();
        context.Request.Method = "GET";
        context.Request.Path = "/private-marker";
        context.User = hasIdentity
            ? new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "subject-marker")], "fixture"))
            : new ClaimsPrincipal();
        context.SetEndpoint(new RouteEndpoint(_ => Task.CompletedTask, RoutePatternFactory.Parse(""),
            0, EndpointMetadataCollection.Empty, "fixture"));
        var log = new RequestLog();
        await new RequestLoggingMiddleware(_ => Task.CompletedTask, log).InvokeAsync(context);
        var message = Assert.Single(log.Entries).Message;
        Assert.Contains("GET matched =>", message);
        Assert.DoesNotContain("private-marker", message);
        Assert.DoesNotContain("subject-marker", message);
    }

    [Theory]
    [InlineData("/auth/locallogin", true)]
    [InlineData("/unknown-fixture", false)]
    public async Task Failure_RethrowsOriginalAndRecordsExactlyOneHttpFailure(string path, bool classified)
    {
        var context = new DefaultHttpContext();
        context.Request.Method = "POST";
        context.Request.Path = path;
        var failure = new InvalidOperationException("fixture");
        var log = new RequestLog();
        var middleware = new RequestLoggingMiddleware(_ => Task.FromException(failure), log);
        Assert.Same(failure, await Assert.ThrowsAsync<InvalidOperationException>(() => middleware.InvokeAsync(context)));
        Assert.Empty(log.Entries);
        var snapshot = OperationalMetrics.CaptureSnapshot();
        var http = Assert.Single(snapshot.Counters, entry => entry.Tags.ContainsKey("path"));
        Assert.Equal(1L, http.Value);
        Assert.Equal("5xx", http.Tags["status_group"]);
        Assert.Equal("/unmatched", http.Tags["path"]);
        var flows = snapshot.Counters.Where(entry => entry.Tags.ContainsKey("event"));
        if (classified)
        {
            var flow = Assert.Single(flows);
            Assert.Equal("local_login_submitted", flow.Tags["event"]);
            Assert.Equal("server_error", flow.Tags["outcome"]);
        }
        else
            Assert.Empty(flows);
    }

    private sealed class RequestLog : ILogger<RequestLoggingMiddleware>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];
        public bool IsEnabled(LogLevel logLevel) => true;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Entries.Add((level, formatter(state, exception)));
    }
}
