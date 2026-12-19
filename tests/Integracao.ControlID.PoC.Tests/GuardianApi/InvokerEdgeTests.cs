using System.Diagnostics;
using System.Net;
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

namespace Integracao.ControlID.PoC.Tests.GuardianApi;

public sealed class InvokerEdgeTests : IDisposable
{
    private const string Device = "http://device.local";
    private const string Session = "synthetic-session";
    private const string Body = """{"object":"users","limit":1}""";
    private static readonly OfficialApiEndpointDefinition Load = new()
    {
        Id = "load-objects",
        Path = "/load_objects.fcgi",
        BodyKind = "json",
        RequiresSession = true
    };

    private readonly RecordingHttpMessageHandler _handler = new();
    private readonly OfficialApiConcurrencyLimiter _limiter = new(Microsoft.Extensions.Options.Options.Create(
        new ControlIdConcurrencyOptions { MaxConcurrentRequestsPerDevice = 1, QueueLimitPerDevice = 0 }));

    [Theory]
    [InlineData("  ", "", "Informe o endereco do equipamento.")]
    [InlineData(Device, "limit=%0A1%0A2", "query adicional")]
    public async Task InvalidInput_StopsBeforeDispatch(string address, string query, string expectedError)
    {
        var result = await CreateInvoker().InvokeAsync(Load, address, Session, query, Body,
            TestContext.Current.CancellationToken);

        Assert.False(result.Success);
        Assert.Equal(0, result.StatusCode);
        Assert.Contains(expectedError, result.ErrorMessage);
        Assert.DoesNotContain("antes de repetir", result.ErrorMessage);
        Assert.Empty(_handler.Requests);
    }

    [Fact]
    public async Task BinaryUpload_RejectsJsonEndpointBeforeDispatch()
    {
        var invoker = CreateInvoker();
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            invoker.InvokeBinaryAsync(Load, Device, Session, "", new byte[] { 1, 2 },
                TestContext.Current.CancellationToken));

        Assert.Contains("endpoint informado", error.Message);
        Assert.Empty(_handler.Requests);
    }

    [Fact]
    public async Task FullDeviceGate_RejectsWithoutSendingOrOpeningCircuit()
    {
        var invoker = CreateInvoker();
        var token = TestContext.Current.CancellationToken;
        using (await _limiter.AcquireAsync(PrivacyLogHelper.PseudonymizeEndpoint(Device), token))
        {
            var rejected = await invoker.InvokeAsync(Load, Device, Session, "", Body, token);

            Assert.False(rejected.Success);
            Assert.Equal(StatusCodes.Status429TooManyRequests, rejected.StatusCode);
            Assert.Contains("simultâneas", rejected.ErrorMessage);
            Assert.DoesNotContain("antes de repetir", rejected.ErrorMessage);
            Assert.Empty(_handler.Requests);
        }

        var retry = await invoker.InvokeAsync(Load, Device, Session, "", Body, token);
        Assert.True(retry.Success);
        Assert.Equal(Body, Assert.Single(_handler.Requests).Body);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TimeoutWhileReadingResponse_ReportsUnconfirmedPostAndRespectsCircuitPolicy(bool enabled)
    {
        _handler.EnqueueResponse(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(new StalledStream())
        });
        var log = new RecordingLog<OfficialApiInvokerService>(Microsoft.Extensions.Logging.LogLevel.Error);
        var invoker = CreateInvoker(enableBreaker: enabled, log: log);
        var token = TestContext.Current.CancellationToken;

        var result = await invoker.InvokeAsync(Load, Device, Session, "", Body, token)
            .WaitAsync(TimeSpan.FromSeconds(20), token);

        Assert.False(result.Success);
        Assert.Equal(StatusCodes.Status200OK, result.StatusCode);
        Assert.Contains("Tempo limite excedido", result.ErrorMessage);
        Assert.Empty(log.Exceptions);
        Assert.Contains("Timeout", Assert.Single(log.Messages));
        Assert.Contains("antes de repetir", result.ErrorMessage);
        Assert.Empty(result.ResponseBody);
        Assert.Equal(Body, Assert.Single(_handler.Requests).Body);
        var retry = await invoker.InvokeAsync(Load, Device, Session, "", Body, token);
        Assert.Equal(enabled ? StatusCodes.Status503ServiceUnavailable : StatusCodes.Status200OK, retry.StatusCode);
        Assert.Equal(!enabled, retry.Success);
        Assert.Equal(enabled ? 1 : 2, _handler.Requests.Count);
    }

    [Fact]
    public async Task AbortedHttpContext_StopsBeforeSendUnlessExplicitTokenIsProvided()
    {
        var context = new DefaultHttpContext { RequestAborted = new CancellationToken(canceled: true) };
        var invoker = CreateInvoker(context: context);
        var cancelled = await invoker.InvokeAsync(Load, Device, Session, "", Body, CancellationToken.None);

        Assert.False(cancelled.Success);
        Assert.Equal(0, cancelled.StatusCode);
        Assert.Contains("cancelada", cancelled.ErrorMessage);
        Assert.Empty(_handler.Requests);

        using var caller = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var result = await invoker.InvokeAsync(Load, Device, Session, "", Body, caller.Token);
        Assert.True(result.Success);
        Assert.Single(_handler.Requests);
    }

    [Fact]
    public async Task Background_call_without_request_or_token_masks_session_in_display_url()
    {
        var result = await CreateInvoker().InvokeAsync(Load, Device, Session, "", Body, CancellationToken.None);
        Assert.True(result.Success);
        Assert.Equal($"{Device}/load_objects.fcgi?session=***", result.RequestUrl);
        Assert.Equal($"{Device}/load_objects.fcgi?session={Session}", Assert.Single(_handler.Requests).Url);
    }

    [Fact]
    public async Task MissingTrace_OmitsCorrelationHeaderAndMasksOnlyDisplayUrl()
    {
        var invoker = CreateInvoker(context: new DefaultHttpContext { TraceIdentifier = "" });
        var previous = Activity.Current;
        try
        {
            Activity.Current = null;
            var result = await invoker.InvokeAsync(Load, Device, Session, "?limit=1&ToKeN=synthetic", Body,
                TestContext.Current.CancellationToken);

            Assert.True(result.Success);
            var request = Assert.Single(_handler.Requests);
            Assert.False(request.Headers.ContainsKey(ObservabilityConstants.CorrelationIdHeaderName));
            Assert.Equal($"{Device}/load_objects.fcgi?session={Session}&limit=1&ToKeN=synthetic", request.Url);
            Assert.Equal($"{Device}/load_objects.fcgi?session=***&limit=1&ToKeN=***", result.RequestUrl);
        }
        finally
        {
            Activity.Current = previous;
        }
    }

    [Theory]
    [InlineData(65536)]
    [InlineData(65537)]
    public async Task UnknownLengthStream_EnforcesLimitOnActualBytes(int size)
    {
        var bytes = new byte[size];
        bytes[^1] = 42;
        _handler.EnqueueResponse(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(bytes) { Headers = { ContentLength = null } }
        });
        await using var destination = new MemoryStream();
        OfficialApiStreamMetadata? headers = null;
        var result = await CreateInvoker().InvokeToStreamAsync(Load, Device, Session, "", Body, destination,
            (metadata, _) =>
            {
                headers = metadata;
                return ValueTask.CompletedTask;
            }, TestContext.Current.CancellationToken);

        Assert.Single(_handler.Requests);
        Assert.NotNull(headers);
        Assert.Null(headers.ContentLength);
        if (size == 65536)
        {
            Assert.True(result.Success);
            Assert.Equal(bytes.LongLength, result.ResponseBodyLength);
            Assert.Equal(bytes, destination.ToArray());
        }
        else
        {
            Assert.False(result.Success);
            Assert.Equal(StatusCodes.Status502BadGateway, result.StatusCode);
            Assert.Contains("excedeu o limite", result.ErrorMessage);
            Assert.True(destination.Length < size);
        }
    }

    [Fact]
    public async Task No_content_stream_reports_status_without_copying_or_enforcing_a_body_length()
    {
        _handler.EnqueueResponse(new HttpResponseMessage(HttpStatusCode.NoContent)
        {
            Content = new ByteArrayContent([42]) { Headers = { ContentLength = 65537 } }
        });
        await using var destination = new MemoryStream();
        OfficialApiStreamMetadata? headers = null;
        var result = await CreateInvoker(enableBreaker: false).InvokeToStreamAsync(
            Load, Device, Session, "", Body, destination, (metadata, _) =>
            {
                headers = metadata;
                return ValueTask.CompletedTask;
            }, TestContext.Current.CancellationToken);
        Assert.True(result.Success);
        Assert.Equal(StatusCodes.Status204NoContent, headers?.StatusCode);
        Assert.Equal(0, destination.Length);
        Assert.Single(_handler.Requests);
    }

    [Fact]
    public async Task DisabledBreaker_PreservesTransientErrorAndAllowsNextRequest()
    {
        const string error = """{"error":"busy"}""";
        _handler.EnqueueJson(error, HttpStatusCode.ServiceUnavailable);
        var invoker = CreateInvoker(enableBreaker: false);
        var token = TestContext.Current.CancellationToken;
        var result = await invoker.InvokeAsync(Load, Device, Session, "", Body, token);

        Assert.False(result.Success);
        Assert.Equal(StatusCodes.Status503ServiceUnavailable, result.StatusCode);
        Assert.Equal(error, result.ResponseBody);
        Assert.DoesNotContain("antes de repetir", result.ErrorMessage);
        var retry = await invoker.InvokeAsync(Load, Device, Session, "", Body, token);
        Assert.True(retry.Success);
        Assert.Equal(2, _handler.Requests.Count);
    }

    private OfficialApiInvokerService CreateInvoker(bool enableBreaker = true, HttpContext? context = null,
        Microsoft.Extensions.Logging.ILogger<OfficialApiInvokerService>? log = null) =>
        new(
            new StaticHttpClientFactory(_handler),
            log ?? NullLogger<OfficialApiInvokerService>.Instance,
            new ControlIdInputSanitizer(),
            new OfficialApiCircuitBreaker(Microsoft.Extensions.Options.Options.Create(
                new ControlIdCircuitBreakerOptions { Enabled = enableBreaker, FailureThreshold = 1 })),
            _limiter,
            new ContextAccessor { HttpContext = context },
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ControlIDApi:ConnectionTimeoutSeconds"] = "5",
                ["ControlIDApi:MaxStreamingResponseBytes"] = "65536"
            }).Build());

    public void Dispose()
    {
        _handler.Dispose();
        _limiter.Dispose();
    }

    private sealed class ContextAccessor : IHttpContextAccessor
    {
        public HttpContext? HttpContext { get; set; }
    }

    private sealed class StalledStream() : MemoryStream("{}"u8.ToArray())
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return 0;
        }
    }
}
