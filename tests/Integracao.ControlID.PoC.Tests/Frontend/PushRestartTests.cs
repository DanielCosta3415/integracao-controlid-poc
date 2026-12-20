using System.Net;
using System.Text;
using Integracao.ControlID.PoC.Services.Push;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Integracao.ControlID.PoC.Tests.Frontend;

public sealed class PushRestartTests
{
    private const string Payload = """{"synthetic":"restart-command"}""";
    private const string Result = """{"synthetic":"late-result"}""";

    // Rendezvous inside TestServer, before MVC, without blocking a worker thread.
    private sealed class PairGate(string path) : IStartupFilter
    {
        private readonly TaskCompletionSource _both = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _arrivals;

        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use(async (context, proceed) =>
            {
                if (context.Request.Path == path)
                {
                    if (Interlocked.Increment(ref _arrivals) == 2)
                        _both.TrySetResult();
                    await _both.Task.WaitAsync(TimeSpan.FromSeconds(10), context.RequestAborted);
                }
                await proceed(context);
            });
            next(app);
        };
    }

    [Theory]
    [InlineData("completed", "failed", false)]
    [InlineData("failed", "completed", false)]
    [InlineData("completed", "failed", true)]
    public async Task Restart_preserves_uncertain_delivery_and_accepts_only_matching_late_results(
        string outcome, string conflicting, bool race)
    {
        // The parent owns the temporary SQLite file and key ring, not the child hosts.
        using var root = new PocWebApplicationFactory();
        WebApplicationFactory<Program> Start(string? pairedPath = null) => root.WithWebHostBuilder(builder =>
        {
            if (pairedPath != null)
                builder.ConfigureServices(services => services.AddSingleton<IStartupFilter>(new PairGate(pairedPath)));
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Push:Origins:0:RemoteIp"] = "127.0.0.1",
                ["Push:Origins:0:DeviceId"] = "fixture",
                ["Push:Origins:1:RemoteIp"] = "127.0.0.2",
                ["Push:Origins:1:DeviceId"] = "other"
            }));
        });

        var id = Guid.NewGuid();
        using (var app = Start())
        {
            using var scope = app.Services.CreateScope();
            var workflow = scope.ServiceProvider.GetRequiredService<PushCommandWorkflowService>();
            var queued = await workflow.QueueOnceAsync(new() { DeviceId = "fixture", Payload = Payload }, id);
            Assert.True(queued!.IsQueued);
        }

        using (var app = Start("/push"))
        {
            await CheckState(app, id, PushCommandStatuses.Queued, PushCommandStatuses.QueueOrigin);
            var polls = await Task.WhenAll(Poll(app), Poll(app));
            var delivered = Assert.Single(polls, poll => poll.Id == id.ToString());
            Assert.Equal(Payload, delivered.Body);
            Assert.Contains((string.Empty, "{}"), polls);
            await CheckState(app, id, PushCommandStatuses.DeliveryUncertain, PushCommandStatuses.QueueOrigin);
        }

        using (var app = Start())
        {
            Assert.Equal((string.Empty, "{}"), await Poll(app));
            Assert.Equal(403, await Confirm(app, id, outcome, IPAddress.Parse("127.0.0.2")));
            await CheckState(app, id, PushCommandStatuses.DeliveryUncertain, PushCommandStatuses.QueueOrigin);
        }

        using (var app = Start(race ? "/result" : null))
        {
            if (race)
            {
                var confirmations = await Task.WhenAll(
                    Confirm(app, id, outcome, IPAddress.Loopback),
                    Confirm(app, id, conflicting, IPAddress.Loopback));
                Assert.Equal(new[] { 200, 409 }, confirmations.Order());
                if (confirmations[0] == 409)
                    (outcome, conflicting) = (conflicting, outcome);
            }
            else
            {
                Assert.Equal(200, await Confirm(app, id, outcome, IPAddress.Loopback));
            }
            await CheckState(app, id, outcome, PushCommandStatuses.ResultPrefix + Result);
        }

        using (var app = Start())
        {
            await CheckState(app, id, outcome, PushCommandStatuses.ResultPrefix + Result);
            Assert.Equal(200, await Confirm(app, id, outcome, IPAddress.Loopback));
            Assert.Equal(409, await Confirm(app, id, conflicting, IPAddress.Loopback));
            Assert.Equal((string.Empty, "{}"), await Poll(app));
            await CheckState(app, id, outcome, PushCommandStatuses.ResultPrefix + Result);
        }
    }

    private static async Task CheckState(WebApplicationFactory<Program> app, Guid id, string status, string raw)
    {
        using var scope = app.Services.CreateScope();
        var workflow = scope.ServiceProvider.GetRequiredService<PushCommandWorkflowService>();
        var command = Assert.Single(await workflow.GetAllAsync());
        Assert.Equal(id, command.CommandId);
        Assert.Equal("fixture", command.DeviceId);
        Assert.Equal(status, command.Status);
        Assert.Equal(Payload, command.Payload);
        Assert.Equal(raw, command.RawJson);
    }

    private static async Task<(string Id, string Body)> Poll(WebApplicationFactory<Program> app)
    {
        var response = await app.Server.SendAsync(context =>
        {
            context.Connection.RemoteIpAddress = IPAddress.Loopback;
            context.Request.Scheme = "https";
            context.Request.Host = new HostString("localhost");
            context.Request.Method = "GET";
            context.Request.Path = "/push";
            context.Request.QueryString = new QueryString("?device_id=fixture");
        }, TestContext.Current.CancellationToken);
        Assert.Equal(200, response.Response.StatusCode);
        Assert.Contains("no-store", response.Response.Headers.CacheControl.ToString());
        using var reader = new StreamReader(response.Response.Body);
        return (response.Response.Headers["X-ControlID-Command-Id"].ToString(),
            await reader.ReadToEndAsync(TestContext.Current.CancellationToken));
    }

    private static async Task<int> Confirm(WebApplicationFactory<Program> app, Guid id, string status, IPAddress source)
    {
        using var body = new MemoryStream(Encoding.UTF8.GetBytes(Result));
        var response = await app.Server.SendAsync(context =>
        {
            context.Connection.RemoteIpAddress = source;
            context.Request.Scheme = "https";
            context.Request.Host = new HostString("localhost");
            context.Request.Method = "POST";
            context.Request.Path = "/result";
            context.Request.QueryString = new QueryString($"?device_id=fixture&command_id={id}&status={status}");
            context.Request.ContentType = "application/json";
            context.Request.ContentLength = body.Length;
            context.Request.Body = body;
        }, TestContext.Current.CancellationToken);
        return response.Response.StatusCode;
    }
}
