using Integracao.ControlID.PoC.Middlewares;
using Integracao.ControlID.PoC.Services.Observability;
using Integracao.ControlID.PoC.Tests.TestSupport;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Integracao.ControlID.PoC.Tests.Middlewares;

public sealed class ExceptionHandlingMiddlewareTests
{
    [Fact]
    public async Task InvokeAsync_ReturnsHtmlForBrowserRequestWithoutInternalDetails()
    {
        var context = CreateContext("/Home/Index", "text/html");
        var middleware = CreateMiddleware();

        await middleware.InvokeAsync(context);

        var body = await ReadResponseAsync(context);
        Assert.Equal(StatusCodes.Status500InternalServerError, context.Response.StatusCode);
        Assert.StartsWith("text/html", context.Response.ContentType, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("no-store, no-cache, max-age=0", context.Response.Headers.CacheControl);
        Assert.Contains(context.TraceIdentifier, body, StringComparison.Ordinal);
        Assert.DoesNotContain("sensitive-internal-detail", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Explicitly_rejected_html_does_not_override_json()
    {
        var context = CreateContext("/Home/Index", "application/json, text/html;q=0, application/xhtml+xml;q=0");
        await CreateMiddleware().InvokeAsync(context);
        Assert.Equal(StatusCodes.Status500InternalServerError, context.Response.StatusCode);
        Assert.StartsWith("application/json", context.Response.ContentType);
        Assert.DoesNotContain("sensitive-internal-detail", await ReadResponseAsync(context));
    }

    [Theory]
    [InlineData(null, "application/json")]
    [InlineData("", "application/json")]
    [InlineData("application/xhtml+xml", "text/html")]
    [InlineData("text/html;q=0, application/xhtml+xml;q=0.5", "application/json")]
    [InlineData("application/xhtml+xml, text/html;q=0", "application/json")]
    [InlineData("application/xhtml+xml;q=0", "application/json")]
    public async Task Error_format_respects_accepted_browser_types(string? accept, string expected)
    {
        var context = CreateContext("/Home/Index", accept);
        await CreateMiddleware().InvokeAsync(context);
        Assert.StartsWith(expected, context.Response.ContentType);
        Assert.DoesNotContain("sensitive-internal-detail", await ReadResponseAsync(context));
    }

    [Fact]
    public async Task InvokeAsync_ReturnsJsonForApiRequestWithoutInternalDetails()
    {
        var context = CreateContext("/api/notifications/card", null);
        var middleware = CreateMiddleware();

        await middleware.InvokeAsync(context);

        var body = await ReadResponseAsync(context);
        Assert.Equal(StatusCodes.Status500InternalServerError, context.Response.StatusCode);
        Assert.StartsWith("application/json", context.Response.ContentType, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("no-store, no-cache, max-age=0", context.Response.Headers.CacheControl);
        Assert.Contains("\"success\": false", body, StringComparison.Ordinal);
        Assert.DoesNotContain("sensitive-internal-detail", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task InvokeAsync_ReturnsJsonForWildcardAcceptToPreserveMachineClientContract()
    {
        var context = CreateContext("/Home/Index", "*/*");
        var middleware = CreateMiddleware();

        await middleware.InvokeAsync(context);

        var body = await ReadResponseAsync(context);
        Assert.Equal(StatusCodes.Status500InternalServerError, context.Response.StatusCode);
        Assert.StartsWith("application/json", context.Response.ContentType, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("\"success\": false", body, StringComparison.Ordinal);
        Assert.DoesNotContain("sensitive-internal-detail", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Failure_after_write_does_not_repeat_or_recommend_replay_and_logs_only_diagnostics()
    {
        var context = CreateContext("/action", "text/html");
        context.Request.Method = HttpMethods.Post;
        context.TraceIdentifier = "trace-90";
        context.Items[ObservabilityConstants.CorrelationIdItemName] = "correlation-90";
        var log = new RecordingLog<ExceptionHandlingMiddleware>(LogLevel.Error);
        var writes = 0;
        var middleware = new ExceptionHandlingMiddleware(_ =>
        {
            writes++;
            throw new IOException("private-marker", new Exception("private-cause"));
        }, log);

        await middleware.InvokeAsync(context);

        Assert.Equal(1, writes);
        Assert.Equal(500, context.Response.StatusCode);
        var body = await ReadResponseAsync(context);
        Assert.Contains("verifique o estado atual antes de repetir", body);
        Assert.DoesNotContain("Tente novamente", body);
        Assert.DoesNotContain("private-", body);
        Assert.DoesNotContain("IOException", body);
        Assert.Empty(log.Exceptions);
        var entry = Assert.Single(log.Messages);
        Assert.Equal(1002, Assert.Single(log.Events).Id);
        Assert.DoesNotContain("private-", entry);
        Assert.Contains("IOException", entry);
        foreach (var id in new[] { "trace-90", "correlation-90" })
        {
            Assert.Contains(id, entry);
            Assert.Contains(id, body);
        }
    }

    [Theory]
    [InlineData("/Push/Receive")]
    [InlineData("/PUSH/receive/")]
    [InlineData("/push/")]
    [InlineData("/result/")]
    [InlineData("/user_get_image.fcgi/")]
    public async Task Machine_errors_remain_json_even_with_browser_accept(string path)
    {
        var context = CreateContext(path, "text/html");
        await CreateMiddleware().InvokeAsync(context);
        Assert.Equal(500, context.Response.StatusCode);
        Assert.StartsWith("application/json", context.Response.ContentType);
        using var json = System.Text.Json.JsonDocument.Parse(await ReadResponseAsync(context));
        Assert.False(json.RootElement.GetProperty("success").GetBoolean());
        Assert.Equal(context.TraceIdentifier, json.RootElement.GetProperty("traceId").GetString());
        Assert.Equal("Ocorreu um erro interno no servidor.", json.RootElement.GetProperty("message").GetString());
    }

    private static ExceptionHandlingMiddleware CreateMiddleware()
    {
        return new ExceptionHandlingMiddleware(
            _ => throw new InvalidOperationException("sensitive-internal-detail"),
            NullLogger<ExceptionHandlingMiddleware>.Instance);
    }

    private static DefaultHttpContext CreateContext(string path, string? accept)
    {
        var context = new DefaultHttpContext();
        context.Request.Path = path;
        context.Response.Body = new MemoryStream();
        if (accept != null)
            context.Request.Headers.Accept = accept;

        return context;
    }

    private static async Task<string> ReadResponseAsync(HttpContext context)
    {
        context.Response.Body.Position = 0;
        using var reader = new StreamReader(context.Response.Body);
        return await reader.ReadToEndAsync(TestContext.Current.CancellationToken);
    }
}
