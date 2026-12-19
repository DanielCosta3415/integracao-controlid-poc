using System.Reflection;
using Integracao.ControlID.PoC.Helpers;
using Integracao.ControlID.PoC.Models.ControlIDApi;
using Integracao.ControlID.PoC.Options;
using Integracao.ControlID.PoC.Services.ControlIDApi;
using Integracao.ControlID.PoC.Services.Observability;
using Integracao.ControlID.PoC.Services.Security;
using Integracao.ControlID.PoC.Tests.TestSupport;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace Integracao.ControlID.PoC.Tests.Services.ControlIDApi;

public class OfficialApiInvokerServiceTests
{
    [Fact]
    public void Display_url_omits_invalid_input_credentials_and_fragments()
    {
        Assert.Empty(OfficialApiInvokerService.BuildSafeDisplayUrl("relative?session=fixture"));
        var display = OfficialApiInvokerService.BuildSafeDisplayUrl(
            "https://fixture:fixture@example.invalid/read?flag&%74oken=fixture#fixture");
        Assert.Equal("https://example.invalid/read?flag&token=***", display);
    }

    [Fact]
    public void BuildSafeDisplayUrl_Masks_Sensitive_Query_Values()
    {
        var method = typeof(OfficialApiInvokerService).GetMethod(
            "BuildSafeDisplayUrl",
            BindingFlags.NonPublic | BindingFlags.Static);

        Assert.NotNull(method);

        var result = Assert.IsType<string>(method.Invoke(null, ["http://device.local/login.fcgi?session=abc123&foo=bar&token=secret"]));

        Assert.Contains("session=***", result);
        Assert.Contains("token=***", result);
        Assert.Contains("foo=bar", result);
        Assert.DoesNotContain("abc123", result);
        Assert.DoesNotContain("secret", result);
    }

    [Fact]
    public async Task InvokeAsync_PropagatesCorrelationIdHeaderToOfficialApiCall()
    {
        var handler = new RecordingHttpMessageHandler();
        var httpContext = new DefaultHttpContext();
        httpContext.Request.Headers[ObservabilityConstants.CorrelationIdHeaderName] = "operator-flow-1";
        httpContext.Items[ObservabilityConstants.CorrelationIdItemName] = "operator-flow-1";

        var invoker = new OfficialApiInvokerService(
            new StaticHttpClientFactory(handler),
            NullLogger<OfficialApiInvokerService>.Instance,
            new ControlIdInputSanitizer(),
            new OfficialApiCircuitBreaker(Microsoft.Extensions.Options.Options.Create(new ControlIdCircuitBreakerOptions
            {
                Enabled = false
            })),
            CreateConcurrencyLimiter(),
            new HttpContextAccessor { HttpContext = httpContext },
            new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ControlIDApi:ConnectionTimeoutSeconds"] = "5"
                })
                .Build());

        await invoker.InvokeAsync(
            new OfficialApiEndpointDefinition
            {
                Id = "health-probe",
                Method = "GET",
                Path = "/system_information.fcgi"
            },
            "http://device.local",
            string.Empty,
            string.Empty,
            string.Empty,
            TestContext.Current.CancellationToken);

        var request = Assert.Single(handler.Requests);
        Assert.True(request.Headers.TryGetValue(ObservabilityConstants.CorrelationIdHeaderName, out var correlationId));
        Assert.Equal("operator-flow-1", correlationId);
    }

    [Fact]
    public async Task InvokeAsync_RejectsResponseLargerThanConfiguredLimit()
    {
        var handler = new RecordingHttpMessageHandler();
        handler.EnqueueResponse(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(new byte[64 * 1024 + 1])
        });
        var httpContext = new DefaultHttpContext();
        var invoker = new OfficialApiInvokerService(
            new StaticHttpClientFactory(handler),
            NullLogger<OfficialApiInvokerService>.Instance,
            new ControlIdInputSanitizer(),
            new OfficialApiCircuitBreaker(Microsoft.Extensions.Options.Options.Create(new ControlIdCircuitBreakerOptions
            {
                Enabled = false
            })),
            CreateConcurrencyLimiter(),
            new HttpContextAccessor { HttpContext = httpContext },
            new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ControlIDApi:ConnectionTimeoutSeconds"] = "5",
                    ["ControlIDApi:MaxResponseBodyBytes"] = (64 * 1024).ToString(System.Globalization.CultureInfo.InvariantCulture)
                })
                .Build());

        var result = await invoker.InvokeAsync(
            new OfficialApiEndpointDefinition
            {
                Id = "oversized-response",
                Method = "GET",
                Path = "/large.fcgi"
            },
            "http://device.local",
            string.Empty,
            string.Empty,
            string.Empty,
            TestContext.Current.CancellationToken);

        Assert.False(result.Success);
        Assert.Equal(StatusCodes.Status502BadGateway, result.StatusCode);
        Assert.Contains("excedeu o limite", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task InvokeBinaryAsync_SendsExactBytesAndKeepsBinaryResponseOutOfBase64()
    {
        var handler = new RecordingHttpMessageHandler();
        handler.EnqueueResponse(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
        {
            Content = new ByteArrayContent([9, 8, 7])
            {
                Headers = { ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/octet-stream") }
            }
        });
        var invoker = new OfficialApiInvokerService(
            new StaticHttpClientFactory(handler),
            NullLogger<OfficialApiInvokerService>.Instance,
            new ControlIdInputSanitizer(),
            new OfficialApiCircuitBreaker(Microsoft.Extensions.Options.Options.Create(new ControlIdCircuitBreakerOptions { Enabled = false })),
            CreateConcurrencyLimiter(),
            new HttpContextAccessor { HttpContext = new DefaultHttpContext() },
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ControlIDApi:ConnectionTimeoutSeconds"] = "5"
            }).Build());

        var result = await invoker.InvokeBinaryAsync(
            new OfficialApiEndpointDefinition
            {
                Id = "send-video",
                Method = "POST",
                Path = "/send_video.fcgi",
                BodyKind = "binary",
                RequiresSession = true
            },
            "http://device.local",
            "session-1",
            "current=1&total=1",
            new byte[] { 1, 2, 3, 4 },
            TestContext.Current.CancellationToken);

        Assert.Equal(new byte[] { 1, 2, 3, 4 }, Assert.Single(handler.Requests).BodyBytes);
        Assert.Equal(new byte[] { 9, 8, 7 }, result.ResponseBytes);
        Assert.Empty(result.ResponseBody);
    }

    [Fact]
    public async Task InvokeToStreamAsync_CopiesBinaryResponseWithoutRetainingItInMemoryResult()
    {
        var responseBytes = Enumerable.Range(0, 256 * 1024)
            .Select(static index => (byte)(index % 251))
            .ToArray();
        var handler = new RecordingHttpMessageHandler();
        handler.EnqueueResponse(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(responseBytes)
            {
                Headers = { ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/octet-stream") }
            }
        });
        var invoker = new OfficialApiInvokerService(
            new StaticHttpClientFactory(handler),
            NullLogger<OfficialApiInvokerService>.Instance,
            new ControlIdInputSanitizer(),
            new OfficialApiCircuitBreaker(Microsoft.Extensions.Options.Options.Create(new ControlIdCircuitBreakerOptions { Enabled = false })),
            CreateConcurrencyLimiter(),
            new HttpContextAccessor { HttpContext = new DefaultHttpContext() },
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ControlIDApi:ConnectionTimeoutSeconds"] = "5",
                ["ControlIDApi:MaxStreamingResponseBytes"] = (512 * 1024).ToString(System.Globalization.CultureInfo.InvariantCulture)
            }).Build());
        await using var destination = new MemoryStream();
        OfficialApiStreamMetadata? metadata = null;

        var result = await invoker.InvokeToStreamAsync(
            new OfficialApiEndpointDefinition
            {
                Id = "binary-download",
                Method = "GET",
                Path = "/binary.fcgi"
            },
            "http://device.local",
            string.Empty,
            string.Empty,
            string.Empty,
            destination,
            (value, _) =>
            {
                metadata = value;
                return ValueTask.CompletedTask;
            },
            TestContext.Current.CancellationToken);

        Assert.True(result.Success);
        Assert.Equal(responseBytes.LongLength, result.ResponseBodyLength);
        Assert.Null(result.ResponseBytes);
        Assert.NotNull(metadata);
        Assert.Equal("application/octet-stream", metadata.ContentType);
        Assert.Equal(responseBytes, destination.ToArray());
    }

    [Fact]
    public async Task InvokeToStreamAsync_RejectsKnownOversizedResponseBeforeApplyingHeaders()
    {
        var handler = new RecordingHttpMessageHandler();
        handler.EnqueueResponse(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(new byte[64 * 1024 + 1])
        });
        var invoker = new OfficialApiInvokerService(
            new StaticHttpClientFactory(handler),
            NullLogger<OfficialApiInvokerService>.Instance,
            new ControlIdInputSanitizer(),
            new OfficialApiCircuitBreaker(Microsoft.Extensions.Options.Options.Create(new ControlIdCircuitBreakerOptions { Enabled = false })),
            CreateConcurrencyLimiter(),
            new HttpContextAccessor { HttpContext = new DefaultHttpContext() },
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ControlIDApi:ConnectionTimeoutSeconds"] = "5",
                ["ControlIDApi:MaxStreamingResponseBytes"] = (64 * 1024).ToString(System.Globalization.CultureInfo.InvariantCulture)
            }).Build());
        await using var destination = new MemoryStream();
        var headersApplied = false;

        var result = await invoker.InvokeToStreamAsync(
            new OfficialApiEndpointDefinition
            {
                Id = "oversized-download",
                Method = "GET",
                Path = "/large.fcgi"
            },
            "http://device.local",
            string.Empty,
            string.Empty,
            string.Empty,
            destination,
            (_, _) =>
            {
                headersApplied = true;
                return ValueTask.CompletedTask;
            },
            TestContext.Current.CancellationToken);

        Assert.False(result.Success);
        Assert.Equal(StatusCodes.Status502BadGateway, result.StatusCode);
        Assert.False(headersApplied);
        Assert.Equal(0, destination.Length);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task IncompleteBody_DoesNotReportSuccessAfterOkHeaders(bool streamResponse)
    {
        using var handler = new RecordingHttpMessageHandler();
        handler.EnqueueResponse(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
        {
            Content = new ByteArrayContent([1, 2]) { Headers = { ContentLength = 4 } }
        });
        using var limiter = CreateConcurrencyLimiter();
        var invoker = CreateInvokerWithBreaker(handler, limiter);
        await using var destination = new MemoryStream();
        var endpoint = new OfficialApiEndpointDefinition { Id = "incomplete", Method = "POST", Path = "/test.fcgi" };
        var token = TestContext.Current.CancellationToken;

        var result = streamResponse
            ? await invoker.InvokeToStreamAsync(endpoint, "http://device.local", "", "", "", destination,
                (_, _) => ValueTask.CompletedTask, token)
            : await invoker.InvokeAsync(endpoint, "http://device.local", "", "", "", token);

        Assert.False(result.Success);
        Assert.Equal(StatusCodes.Status200OK, result.StatusCode);
        Assert.Equal(0, result.ResponseBodyLength);
        Assert.Empty(result.ResponseBody);
        Assert.Contains("não foi confirmado", result.ErrorMessage);
        Assert.Equal(streamResponse ? 2 : 0, destination.Length);

        var next = await invoker.InvokeAsync(endpoint, "http://device.local", "", "", "", token);
        Assert.Equal(StatusCodes.Status503ServiceUnavailable, next.StatusCode);
        Assert.Single(handler.Requests);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InterruptedStream_DoesNotReportSuccessAfterPartialWrite(bool callerCancelled)
    {
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        using var handler = new RecordingHttpMessageHandler();
        handler.EnqueueResponse(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
        {
            Content = new StreamContent(new InterruptedResponseStream(callerCancelled ? caller : null))
            {
                Headers = { ContentLength = 4 }
            }
        });
        using var limiter = CreateConcurrencyLimiter();
        var invoker = CreateInvokerWithBreaker(handler, limiter);
        await using var destination = new MemoryStream();
        var endpoint = new OfficialApiEndpointDefinition { Id = "interrupted", Method = "GET", Path = "/test.fcgi" };

        var result = await invoker.InvokeToStreamAsync(endpoint, "http://device.local", "", "", "", destination,
            (_, _) => ValueTask.CompletedTask, caller.Token);

        Assert.False(result.Success);
        Assert.Equal(StatusCodes.Status200OK, result.StatusCode);
        Assert.NotEmpty(result.ErrorMessage);
        Assert.Equal(new byte[] { 1, 2 }, destination.ToArray());
        var next = await invoker.InvokeAsync(endpoint, "http://device.local", "", "", "", TestContext.Current.CancellationToken);
        Assert.Equal(callerCancelled ? StatusCodes.Status200OK : StatusCodes.Status503ServiceUnavailable, next.StatusCode);
    }

    [Fact]
    public async Task Transient_response_opens_the_breaker_for_the_affected_device_only()
    {
        using var handler = new RecordingHttpMessageHandler();
        using var limiter = CreateConcurrencyLimiter();
        var invoker = CreateInvokerWithBreaker(handler, limiter);
        var endpoint = new OfficialApiEndpointDefinition { Id = "probe", Method = "GET", Path = "/test.fcgi" };
        var token = TestContext.Current.CancellationToken;
        handler.EnqueueJson("{}", System.Net.HttpStatusCode.BadGateway);
        var failed = await invoker.InvokeAsync(endpoint, "http://device.local", "", "", "", token);
        Assert.Equal(StatusCodes.Status502BadGateway, failed.StatusCode);
        var blocked = await invoker.InvokeAsync(endpoint, "http://device.local", "", "", "", token);
        Assert.Equal(StatusCodes.Status503ServiceUnavailable, blocked.StatusCode);
        Assert.Single(handler.Requests);
        handler.EnqueueJson("{}");
        var other = await invoker.InvokeAsync(endpoint, "http://other.local", "", "", "", token);
        Assert.True(other.Success);
        Assert.Equal(2, handler.Requests.Count);
    }

    [Fact]
    public async Task QueueDeadline_DoesNotSendOrCountAgainstTheDevice()
    {
        using var handler = new RecordingHttpMessageHandler();
        using var limiter = new OfficialApiConcurrencyLimiter(Microsoft.Extensions.Options.Options.Create(
            new ControlIdConcurrencyOptions { MaxConcurrentRequestsPerDevice = 1, QueueLimitPerDevice = 1 }));
        var invoker = CreateInvokerWithBreaker(handler, limiter);
        var endpoint = new OfficialApiEndpointDefinition { Id = "queued", Method = "GET", Path = "/test.fcgi" };
        var token = TestContext.Current.CancellationToken;

        using (await limiter.AcquireAsync(PrivacyLogHelper.PseudonymizeEndpoint("http://device.local"), token))
        {
            var blocked = await invoker.InvokeAsync(endpoint, "http://device.local", "", "", "", token);

            Assert.False(blocked.Success);
            Assert.Equal(StatusCodes.Status429TooManyRequests, blocked.StatusCode);
            Assert.Contains("antes do envio", blocked.ErrorMessage);
            Assert.Empty(handler.Requests);
        }

        var next = await invoker.InvokeAsync(endpoint, "http://device.local", "", "", "", token);
        Assert.True(next.Success);
        Assert.Single(handler.Requests);
    }

    private static OfficialApiInvokerService CreateInvokerWithBreaker(
        RecordingHttpMessageHandler handler, OfficialApiConcurrencyLimiter limiter) =>
        new(
            new StaticHttpClientFactory(handler),
            NullLogger<OfficialApiInvokerService>.Instance,
            new ControlIdInputSanitizer(),
            new OfficialApiCircuitBreaker(Microsoft.Extensions.Options.Options.Create(
                new ControlIdCircuitBreakerOptions { Enabled = true, FailureThreshold = 1 })),
            limiter,
            new HttpContextAccessor(),
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ControlIDApi:ConnectionTimeoutSeconds"] = "5"
            }).Build());

    private sealed class InterruptedResponseStream(CancellationTokenSource? caller)
        : MemoryStream([1, 2])
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (Position == 0)
                return base.ReadAsync(buffer, cancellationToken);

            if (caller == null)
                throw new IOException("Synthetic interrupted response.");

            caller.Cancel();
            cancellationToken.ThrowIfCancellationRequested();
            throw new InvalidOperationException("Expected linked cancellation.");
        }
    }

    private static OfficialApiConcurrencyLimiter CreateConcurrencyLimiter()
    {
        return new OfficialApiConcurrencyLimiter(Microsoft.Extensions.Options.Options.Create(new ControlIdConcurrencyOptions()));
    }
}
