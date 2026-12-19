using System.Net;
using System.Security.Claims;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Integracao.ControlID.PoC.Tests.Frontend;

public sealed class RateLimitPipelineTests
{
    [Fact]
    public async Task Recreating_rate_limit_options_does_not_share_permits_between_limiters()
    {
        using var root = new PocWebApplicationFactory();
        using var app = root.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Security:InteractiveRateLimit:PermitLimit", "1");
            builder.UseSetting("Security:InteractiveRateLimit:WindowSeconds", "300");
        });
        var factory = app.Services.GetRequiredService<IOptionsFactory<RateLimiterOptions>>();
        using var first = factory.Create(Microsoft.Extensions.Options.Options.DefaultName).GlobalLimiter!;
        using var second = factory.Create(Microsoft.Extensions.Options.Options.DefaultName).GlobalLimiter!;
        var request = new DefaultHttpContext();
        request.Connection.RemoteIpAddress = IPAddress.Loopback;
        using var initial = first.AttemptAcquire(request);
        using var rejected = first.AttemptAcquire(request);
        using var fresh = second.AttemptAcquire(request);
        Assert.True(initial.IsAcquired);
        Assert.False(rejected.IsAcquired);
        Assert.True(fresh.IsAcquired);
        Assert.Equal(200, await Send(app, "/Auth/LocalLogin", "GET", IPAddress.Loopback));
    }

    [Fact]
    public async Task Interactive_policy_partitions_by_name_then_address_then_unknown()
    {
        using var root = new PocWebApplicationFactory();
        using var app = root.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Security:InteractiveRateLimit:PermitLimit", "1");
            builder.UseSetting("Security:InteractiveRateLimit:WindowSeconds", "300");
            // Isolate the named policy so a global rejection cannot satisfy the assertions.
            builder.ConfigureServices(services =>
                services.PostConfigure<RateLimiterOptions>(options => options.GlobalLimiter = null));
        });
        // Use a test-only endpoint: production routes rely on the global limiter.
        var pipeline = new ApplicationBuilder(app.Services);
        pipeline.UseRateLimiter();
        pipeline.Run(context =>
        {
            context.Response.StatusCode = StatusCodes.Status204NoContent;
            return Task.CompletedTask;
        });
        var dispatch = pipeline.Build();
        async Task<int> Probe(string? name, IPAddress? address)
        {
            var context = new DefaultHttpContext { RequestServices = app.Services };
            context.SetEndpoint(new Endpoint(null,
                new EndpointMetadataCollection(new EnableRateLimitingAttribute("InteractiveUi")), "fixture"));
            context.Connection.RemoteIpAddress = address;
            context.User = name is null ? new ClaimsPrincipal() :
                new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, name)], "fixture"));
            await dispatch(context);
            return context.Response.StatusCode;
        }

        Assert.Equal(204, await Probe("first", IPAddress.Loopback));
        Assert.Equal(429, await Probe("first", IPAddress.IPv6Loopback));
        Assert.Equal(204, await Probe("second", IPAddress.Loopback));
        Assert.Equal(204, await Probe(null, IPAddress.Loopback));
        Assert.Equal(429, await Probe(null, IPAddress.Loopback));
        Assert.Equal(204, await Probe(null, IPAddress.IPv6Loopback));
        Assert.Equal(429, await Probe(null, IPAddress.IPv6Loopback));
        Assert.Equal(204, await Probe(null, null));
        Assert.Equal(429, await Probe(null, null));
    }

    [Theory]
    [InlineData("/push", "GET", "CallbackSecurity:RateLimit", 403, 200)]
    [InlineData("/Auth/LocalLogin", "POST", "Auth:RateLimit", 400, 400)]
    public async Task Missing_peer_uses_a_shared_limit_separate_from_known_addresses(
        string path, string method, string policy, int missingStatus, int knownStatus)
    {
        using var root = new PocWebApplicationFactory();
        using var app = root.WithWebHostBuilder(builder =>
        {
            builder.UseSetting($"{policy}:PermitLimit", "1");
            builder.UseSetting($"{policy}:WindowSeconds", "300");
            builder.UseSetting("Security:InteractiveRateLimit:PermitLimit", "100");
            builder.UseSetting("CallbackSecurity:AllowedRemoteIps:0", "127.0.0.1");
        });
        Assert.Equal(missingStatus, await Send(app, path, method, null));
        Assert.Equal(429, await Send(app, path, method, null));
        Assert.Equal(knownStatus, await Send(app, path, method, IPAddress.Loopback));
    }

    [Theory]
    [InlineData("/push", "CallbackSecurity:RateLimit", 200)]
    [InlineData("/Auth/LocalLogin", "Auth:RateLimit", 400)]
    public async Task RestrictedEndpoint_ThrottlesByPeerWithoutBlockingHealthOrOtherPeers(
        string path, string policy, int firstStatus)
    {
        using var root = new PocWebApplicationFactory();
        using var app = root.WithWebHostBuilder(builder =>
        {
            builder.UseSetting($"{policy}:PermitLimit", "1");
            builder.UseSetting($"{policy}:WindowSeconds", "300");
            builder.UseSetting("CallbackSecurity:AllowLoopback", "true");
            builder.UseSetting("Security:InteractiveRateLimit:PermitLimit", "100");
        });

        // The login POST deliberately has no antiforgery token. The first request should
        // reach MVC; the second should be rejected earlier by the endpoint limiter.
        var method = path == "/push" ? "GET" : "POST";
        Assert.Equal(firstStatus, await Send(app, path, method, IPAddress.Loopback));
        Assert.Equal(429, await Send(app, path, method, IPAddress.Loopback));
        Assert.Equal(200, await Send(app, "/health/live", "GET", IPAddress.Loopback));
        Assert.Equal(firstStatus, await Send(app, path, method, IPAddress.Parse("127.0.0.2")));
        Assert.Equal(firstStatus, await Send(app, path, method, IPAddress.IPv6Loopback));
    }

    [Fact]
    public async Task GlobalLimiter_UsesNamedIdentityAcrossAddressesAndFallsBackToAddressForUnnamedUsers()
    {
        using var root = new PocWebApplicationFactory();
        using var app = root.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Security:InteractiveRateLimit:PermitLimit", "1");
            builder.UseSetting("Security:InteractiveRateLimit:WindowSeconds", "300");
        });
        var first = IPAddress.Loopback;
        var second = IPAddress.IPv6Loopback;
        Task<int> Probe(IPAddress? ip, ClaimsPrincipal user) => Send(app, "/Auth/LocalLogin", "GET", ip, user);
        static ClaimsPrincipal Named(string name) =>
            new(new ClaimsIdentity([new Claim(ClaimTypes.Name, name)], "fixture"));

        // Authenticated users are redirected away from the login form.
        Assert.Equal(302, await Probe(first, Named("one")));
        Assert.Equal(429, await Probe(second, Named("one")));
        Assert.Equal(302, await Probe(first, Named("two")));
        Assert.Equal(302, await Probe(first, Named(" ")));
        Assert.Equal(429, await Probe(first, new ClaimsPrincipal()));
        Assert.Equal(200, await Send(app, "/health/live", "GET", first));
        Assert.Equal(200, await Send(app, "/health/ready", "GET", first));
        Assert.Equal(200, await Probe(IPAddress.Parse("127.0.0.2"), new ClaimsPrincipal()));
        Assert.Equal(200, await Probe(second, new ClaimsPrincipal()));
        Assert.Equal(200, await Probe(null, new ClaimsPrincipal()));
        Assert.Equal(429, await Probe(null, new ClaimsPrincipal()));
    }

    private static async Task<int> Send(WebApplicationFactory<Program> app, string path, string method,
        IPAddress? ip, ClaimsPrincipal? user = null)
    {
        var result = await app.Server.SendAsync(context =>
        {
            context.Request.Scheme = "https";
            context.Request.Host = new HostString("localhost");
            context.Request.Path = path;
            context.Request.Method = method;
            context.Connection.RemoteIpAddress = ip;
            if (user != null)
                context.User = user;
        }, TestContext.Current.CancellationToken);
        return result.Response.StatusCode;
    }
}
