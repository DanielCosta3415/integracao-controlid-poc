using Integracao.ControlID.PoC.Options;
using Integracao.ControlID.PoC.Services.ControlIDApi;
using Integracao.ControlID.PoC.Services.Security;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Integracao.ControlID.PoC.Tests.TestSupport;

public static class OfficialApiTestFactory
{
    // HttpContextAccessor compartilha AsyncLocal e apaga o contexto de requisições simuladas concorrentes.
    private sealed class TestAccessor(HttpContext context) : IHttpContextAccessor
    {
        public HttpContext? HttpContext { get; set; } = context;
    }

    public static OfficialControlIdApiService Create(
        HttpContext httpContext,
        RecordingHttpMessageHandler handler)
    {
        var invoker = CreateInvoker(httpContext, handler);

        return new OfficialControlIdApiService(
            new TestAccessor(httpContext),
            new OfficialApiCatalogService(),
            invoker,
            new ControlIdInputSanitizer(),
            NullLogger<OfficialControlIdApiService>.Instance);
    }

    public static OfficialApiInvokerService CreateInvoker(
        HttpContext httpContext,
        RecordingHttpMessageHandler handler)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ControlIDApi:ConnectionTimeoutSeconds"] = "5"
            })
            .Build();

        return new OfficialApiInvokerService(
            new StaticHttpClientFactory(handler),
            NullLogger<OfficialApiInvokerService>.Instance,
            new ControlIdInputSanitizer(),
            new OfficialApiCircuitBreaker(Microsoft.Extensions.Options.Options.Create(new ControlIdCircuitBreakerOptions
            {
                Enabled = false
            })),
            new OfficialApiConcurrencyLimiter(Microsoft.Extensions.Options.Options.Create(new ControlIdConcurrencyOptions())),
            new TestAccessor(httpContext),
            configuration);
    }
}
