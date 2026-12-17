using System.Net;
using System.Security.Claims;
using System.Text;
using System.Text.Encodings.Web;
using Integracao.ControlID.PoC.Services.Callbacks;
using Integracao.ControlID.PoC.Services.Security;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Integracao.ControlID.PoC.Tests.Frontend;

public sealed class HostBoundaryTests
{
    [Theory]
    [InlineData(false, false, HttpStatusCode.NotFound)]
    [InlineData(true, false, HttpStatusCode.Redirect)]
    [InlineData(true, true, HttpStatusCode.OK)]
    public async Task Metrics_RespectsDevelopmentExposureSettings(bool enabled, bool anonymous, HttpStatusCode expected)
    {
        using var root = new PocWebApplicationFactory();
        using var factory = root.WithWebHostBuilder(builder =>
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Observability:Metrics:Enabled"] = enabled.ToString(),
                ["Observability:Metrics:AllowAnonymous"] = anonymous.ToString()
            })));
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        var ct = TestContext.Current.CancellationToken;
        using var response = await client.GetAsync("/metrics", ct);
        Assert.Equal(expected, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync(ct);
        const string snapshot = "# TYPE controlid_observability_snapshot_unix_time_seconds gauge";
        if (anonymous)
        {
            Assert.Equal("text/plain", response.Content.Headers.ContentType?.MediaType);
            Assert.Contains(snapshot, body);
        }
        else
        {
            Assert.DoesNotContain(snapshot, body);
            if (enabled)
                Assert.StartsWith("/Auth/LocalLogin", response.Headers.Location?.PathAndQuery, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void MissingRequiredCallbackKey_RejectsEvenAllowedLoopback()
    {
        using var root = new PocWebApplicationFactory();
        using var factory = root.WithWebHostBuilder(builder =>
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["CallbackSecurity:RequireSharedKey"] = "true",
                ["CallbackSecurity:SharedKey"] = string.Empty,
                ["CallbackSecurity:AllowLoopback"] = "true"
            })));
        using var scope = factory.Services.CreateScope();
        var evaluator = scope.ServiceProvider.GetRequiredService<CallbackSecurityEvaluator>();
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = IPAddress.Loopback;

        var result = evaluator.Evaluate(context);

        Assert.False(result.IsAllowed);
        Assert.Equal(StatusCodes.Status500InternalServerError, result.StatusCode);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Simulator_RendersCatalogAndSortedMetricsOrOfflineFallback(bool available)
    {
        using var root = new PocWebApplicationFactory();
        using var factory = root.WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Demo:StubUrl"] = "http://127.0.0.1:6600/ignored"
            }));
            builder.ConfigureServices(services =>
            {
                services.AddAuthentication(options => options.DefaultAuthenticateScheme = "Fixture")
                    .AddScheme<AuthenticationSchemeOptions, AdministratorHandler>("Fixture", _ => { });
                services.AddSingleton<IHttpClientFactory>(new SimulatorClients(available));
            });
        });
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        var ct = TestContext.Current.CancellationToken;
        using var response = await client.GetAsync("/Development/Simulator", ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        var html = await response.Content.ReadAsStringAsync(ct);
        Assert.Contains("<small>http://127.0.0.1:6600/</small>", html);
        Assert.Contains("action=\"/Development/ApplyScenario\"", html);
        Assert.Contains("action=\"/Development/ResetSimulator\"", html);
        Assert.Contains("name=\"__RequestVerificationToken\"", html);
        if (available)
        {
            Assert.Contains("app-chip--success", html);
            Assert.Contains("value=\"fixture-scenario\"", html);
            Assert.Contains("value=\"fixture-profile\"", html);
            Assert.Contains("value=\"1000\"", html);
            Assert.Contains("<strong>1000</strong>", html);
            const string first = "<code>/busy</code>";
            const string second = "<code>/quiet&lt;fixture&gt;</code>";
            Assert.Contains(first, html);
            Assert.Contains(second, html);
            Assert.True(html.IndexOf(first, StringComparison.Ordinal) < html.IndexOf(second, StringComparison.Ordinal));
        }
        else
        {
            Assert.Contains("app-chip--danger", html);
            Assert.Contains("alert-warning", html);
            Assert.Contains("app-empty-state", html);
            Assert.Contains("value=\"network-drop\"", html);
            Assert.DoesNotContain("fixture-scenario", html);
            Assert.DoesNotContain("<code>/busy</code>", html);
        }
    }

    private sealed class AdministratorHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var identity = new ClaimsIdentity(
            [
                new Claim(ClaimTypes.Name, "fixture"),
                new Claim(ClaimTypes.Role, AppSecurityRoles.Administrator)
            ], Scheme.Name);
            var ticket = new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name);
            return Task.FromResult(AuthenticateResult.Success(ticket));
        }
    }

    private sealed class SimulatorClients(bool available) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new SimulatorHandler(available));
    }

    private sealed class SimulatorHandler(bool available) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            var json = request.RequestUri?.AbsolutePath switch
            {
                "/__stub/status" => """
                    {
                      "scenario":{"name":"fixture-scenario","delayMs":25,"endpoint":"/busy","responseBytes":80},
                      "profile":{"name":"fixture-profile"},"dataset_size":1000,
                      "requests":{
                        "/quiet<fixture>":{"count":1,"average_ms":2,"max_ms":2},
                        "/busy":{"count":9,"average_ms":4,"max_ms":7}
                      }
                    }
                    """,
                "/__stub/catalog" when available => """
                    {"scenarios":["fixture-scenario"],"profiles":["fixture-profile"],"dataset_sizes":[1000]}
                    """,
                "/__stub/catalog" => "null",
                _ => throw new InvalidOperationException("Unexpected simulator request.")
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            });
        }
    }
}
