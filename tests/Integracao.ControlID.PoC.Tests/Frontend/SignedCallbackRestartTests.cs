using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Integracao.ControlID.PoC.Data;
using Integracao.ControlID.PoC.Services.Callbacks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Integracao.ControlID.PoC.Tests.Frontend;

public sealed class SignedCallbackRestartTests
{
    private const string Query = "?device_id=fixture";
    private const string Payload = """{"synthetic":"evento de teste"}""";
    private readonly string _key = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
    private readonly string _timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);

    [Theory]
    [InlineData("/new_user_identified.fcgi", "identification")]
    [InlineData("/device_is_alive.fcgi", "callback")]
    [InlineData("/api/notifications/card", "monitor:card")]
    public async Task Persisted_receipt_rejects_duplicates_after_restart_but_accepts_a_new_event(string path, string family)
    {
        using var root = new PocWebApplicationFactory();
        var nonce = Guid.NewGuid().ToString("N");
        Guid originalId;
        using (var first = Start(root))
        {
            await Send(first, path, nonce, 401, signed: false);
            Assert.Empty(await ReadReceipts(first, path, family));
            await Send(first, path, nonce, 200);
            originalId = Assert.Single(await ReadReceipts(first, path, family));
            await Send(first, path, nonce, 409);
        }

        using (var second = Start(root))
        {
            await Send(second, path, nonce, 409);
            Assert.Equal(originalId, Assert.Single(await ReadReceipts(second, path, family)));
            await Send(second, path, Guid.NewGuid().ToString("N"), 200);
        }

        using var last = Start(root);
        var ids = await ReadReceipts(last, path, family);
        Assert.Equal(2, ids.Distinct().Count());
        Assert.Contains(originalId, ids);
    }

    [Fact]
    public async Task Concurrent_hosts_commit_one_receipt_and_reject_the_duplicate_after_restart()
    {
        const string path = "/api/notifications/card";
        const string family = "monitor:card";
        using var root = new PocWebApplicationFactory();
        var nonce = Guid.NewGuid().ToString("N");
        var gate = new HttpPairGate(path);
        Guid originalId;
        using (var first = Start(root, gate))
        using (var second = Start(root, gate))
        {
            // Finish both startups before racing the two HTTP requests.
            Assert.Empty(await ReadReceipts(first, path, family));
            Assert.Empty(await ReadReceipts(second, path, family));
            var statuses = await Task.WhenAll(Send(first, path, nonce), Send(second, path, nonce));
            Assert.Equal(new[] { 200, 409 }, statuses.Order());
            originalId = Assert.Single(await ReadReceipts(first, path, family));
            Assert.Equal(originalId, Assert.Single(await ReadReceipts(second, path, family)));
        }
        using var last = Start(root);
        await Send(last, path, nonce, 409);
        Assert.Equal(originalId, Assert.Single(await ReadReceipts(last, path, family)));
    }

    private WebApplicationFactory<Program> Start(PocWebApplicationFactory root, HttpPairGate? gate = null) =>
        root.WithWebHostBuilder(builder =>
        {
            if (gate != null)
                builder.ConfigureServices(services => services.AddSingleton<IStartupFilter>(gate));
            builder.ConfigureAppConfiguration((_, config) =>
            config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["CallbackSecurity:RequireSharedKey"] = "true",
                ["CallbackSecurity:RequireSignedRequests"] = "true",
                ["CallbackSecurity:SharedKey"] = _key
            }));
        });

    private async Task<int> Send(WebApplicationFactory<Program> app, string path, string nonce, int? expected = null, bool signed = true)
    {
        var bytes = Encoding.UTF8.GetBytes(Payload);
        using var body = new MemoryStream(bytes);
        var context = await app.Server.SendAsync(http =>
        {
            http.Connection.RemoteIpAddress = IPAddress.Loopback;
            var request = http.Request;
            request.Scheme = "https";
            request.Host = new HostString("localhost");
            request.Path = path;
            request.Method = "POST";
            request.QueryString = new QueryString(Query);
            request.ContentType = "application/json";
            request.ContentLength = bytes.Length;
            request.Body = body;
            request.Headers["X-ControlID-Callback-Key"] = _key;
            if (signed)
            {
                request.Headers["X-ControlID-Timestamp"] = _timestamp;
                request.Headers["X-ControlID-Nonce"] = nonce;
                request.Headers["X-ControlID-Signature"] = CallbackSignatureCanonicalizer.ComputeSignature(
                    _key, request.Method, path, Query, _timestamp, nonce, bytes);
            }
        }, TestContext.Current.CancellationToken);
        if (expected.HasValue)
            Assert.Equal(expected.Value, context.Response.StatusCode);
        using var reader = new StreamReader(context.Response.Body);
        var response = await reader.ReadToEndAsync(TestContext.Current.CancellationToken);
        Assert.False(response.Contains(_key, StringComparison.Ordinal));
        Assert.DoesNotContain(Payload, response);
        if (context.Response.StatusCode == 200)
        {
            if (path == "/new_user_identified.fcgi")
                Assert.Equal(14, JsonNode.Parse(response)!["result"]!["event"]!.GetValue<int>());
            else
                Assert.Empty(response);
        }
        return context.Response.StatusCode;
    }

    private static async Task<Guid[]> ReadReceipts(WebApplicationFactory<Program> app, string path, string family)
    {
        using var scope = app.Services.CreateScope();
        var database = scope.ServiceProvider.GetRequiredService<IntegracaoControlIDContext>();
        var events = await database.MonitorEvents.AsNoTracking().ToListAsync(TestContext.Current.CancellationToken);
        Assert.All(events, entry =>
        {
            Assert.Equal($"{family}:{path}", entry.EventType);
            Assert.Equal("fixture", entry.DeviceId);
            Assert.Equal("received", entry.Status);
            Assert.Equal(Payload, entry.Payload);
        });
        return events.Select(entry => entry.EventId).ToArray();
    }
}
