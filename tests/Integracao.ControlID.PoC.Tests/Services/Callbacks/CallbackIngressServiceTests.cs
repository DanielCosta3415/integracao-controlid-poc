using System.Net;
using System.Text;
using Integracao.ControlID.PoC.Options;
using Integracao.ControlID.PoC.Services.Callbacks;
using Integracao.ControlID.PoC.Services.Database;
using Integracao.ControlID.PoC.Tests.TestSupport;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Integracao.ControlID.PoC.Tests.Services.Callbacks;

public class CallbackIngressServiceTests
{
    [Theory]
    [InlineData("accepted", 200, false)]
    [InlineData("key", 401, false)]
    [InlineData("signature", 401, false)]
    [InlineData("size", 413, false)]
    [InlineData("accepted", 200, true)]
    [InlineData("key", 401, true)]
    [InlineData("signature", 401, true)]
    [InlineData("size", 413, true)]
    public async Task Missing_path_does_not_override_ingress_checks_or_persist_rejected_events(
        string scenario, int expectedStatus, bool missingFeaturePath)
    {
        using var database = new SqliteTestDatabase();
        var service = CreateService(database, options =>
        {
            options.RequireSharedKey = scenario == "key";
            options.RequireSignedRequests = scenario == "signature";
            options.SharedKey = Guid.NewGuid().ToString("N");
            options.MaxBodyBytes = scenario == "size" ? 1 : 1024;
        });
        var context = CreateHttpContext("/fixture", "{}");
        var feature = context.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpRequestFeature>()!;
        feature.Path = missingFeaturePath ? null! : string.Empty;
        Assert.Equal(missingFeaturePath ? null : string.Empty, context.Request.Path.Value);
        context.Request.ContentLength = null;
        Assert.False(context.Request.Path.HasValue);
        var result = await service.PersistAsync(context, "monitor", TestContext.Current.CancellationToken);
        Assert.Equal(expectedStatus, result.StatusCode);
        var events = await CreateRepository(database).GetAllMonitorEventsAsync();
        if (scenario == "accepted")
        {
            Assert.True(result.Accepted);
            var item = Assert.Single(events);
            Assert.Equal(result.EventId, item.EventId);
            Assert.Equal("monitor:", item.EventType);
        }
        else
        {
            Assert.False(result.Accepted);
            Assert.Null(result.EventId);
            Assert.Empty(events);
        }
    }

    [Fact]
    public async Task PersistAsync_PersistsAcceptedCallbackWithFamilyPathAndQueryMetadata()
    {
        using var database = new SqliteTestDatabase();
        var service = CreateService(database);
        var context = CreateHttpContext(
            "/new_user_identified.fcgi",
            "{\"event\":14}",
            "?device_id=device-1&user_id=101");

        var result = await service.PersistAsync(context, "identification", TestContext.Current.CancellationToken);

        Assert.True(result.Accepted);
        Assert.Equal(StatusCodes.Status200OK, result.StatusCode);

        var repository = CreateRepository(database);
        var events = await repository.GetAllMonitorEventsAsync();
        var item = Assert.Single(events);
        Assert.Equal(result.EventId, item.EventId);
        Assert.Equal("identification:/new_user_identified.fcgi", item.EventType);
        Assert.Equal("device-1", item.DeviceId);
        Assert.Equal("101", item.UserId);
        Assert.Equal("received", item.Status);
        Assert.Equal("{\"event\":14}", item.Payload);
        Assert.Empty(item.RawJson);
    }

    [Fact]
    public async Task PersistAsync_RejectsUnauthorizedCallbackWithoutPersisting()
    {
        using var database = new SqliteTestDatabase();
        var service = CreateService(database, options =>
        {
            options.RequireSharedKey = true;
            options.SharedKey = "expected";
        });
        var context = CreateHttpContext("/new_card.fcgi", "{\"card\":1}");

        var result = await service.PersistAsync(context, "identification", TestContext.Current.CancellationToken);

        Assert.False(result.Accepted);
        Assert.Equal(StatusCodes.Status401Unauthorized, result.StatusCode);

        var repository = CreateRepository(database);
        Assert.Empty(await repository.GetAllMonitorEventsAsync());
    }

    [Fact]
    public async Task PersistAsync_RejectsOversizedBodyWithoutPersisting()
    {
        using var database = new SqliteTestDatabase();
        var service = CreateService(database, options => options.MaxBodyBytes = 4);
        var context = CreateHttpContext("/new_card.fcgi", "payload-too-large");
        context.Request.ContentLength = null;

        var result = await service.PersistAsync(context, "identification", TestContext.Current.CancellationToken);

        Assert.False(result.Accepted);
        Assert.Equal(StatusCodes.Status413PayloadTooLarge, result.StatusCode);

        var repository = CreateRepository(database);
        Assert.Empty(await repository.GetAllMonitorEventsAsync());
    }

    [Fact]
    public async Task PersistAsync_RejectsReusedSignedNonceAcrossValidatorInstances()
    {
        using var database = new SqliteTestDatabase();
        var key = Guid.NewGuid().ToString("N");
        void Configure(CallbackSecurityOptions options)
        {
            options.SharedKey = key;
            options.RequireSignedRequests = true;
        }
        var options = new CallbackSecurityOptions();
        Configure(options);
        var signer = new CallbackSignatureValidator(Microsoft.Extensions.Options.Options.Create(options),
            NullLogger<CallbackSignatureValidator>.Instance);
        var timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture);
        foreach (var (body, expected) in new[] { ("{}", 200), ("{}", 409), ("{\"event\":1}", 409) })
        {
            var context = CreateHttpContext("/new_card.fcgi", body);
            var request = context.Request;
            request.Method = HttpMethods.Post;
            request.Headers[options.TimestampHeaderName] = timestamp;
            request.Headers[options.NonceHeaderName] = "fixture";
            request.Headers[options.SignatureHeaderName] = signer.ComputeSignature(request, body, timestamp, "fixture");
            var result = await CreateService(database, Configure).PersistAsync(context, "identification", TestContext.Current.CancellationToken);
            Assert.Equal(expected, result.StatusCode);
            database.Context.ChangeTracker.Clear();
        }
        Assert.Single(await CreateRepository(database).GetAllMonitorEventsAsync());
    }

    private static CallbackIngressService CreateService(
        SqliteTestDatabase database,
        Action<CallbackSecurityOptions>? configure = null)
    {
        var options = new CallbackSecurityOptions();
        configure?.Invoke(options);
        var optionsMonitor = Microsoft.Extensions.Options.Options.Create(options);

        return new CallbackIngressService(
            new CallbackSecurityEvaluator(optionsMonitor),
            new CallbackSignatureValidator(optionsMonitor, NullLogger<CallbackSignatureValidator>.Instance),
            new CallbackRequestBodyReader(optionsMonitor),
            CreateRepository(database),
            NullLogger<CallbackIngressService>.Instance);
    }

    private static MonitorEventRepository CreateRepository(SqliteTestDatabase database)
    {
        return new MonitorEventRepository(database.Context, NullLogger<MonitorEventRepository>.Instance);
    }

    private static DefaultHttpContext CreateHttpContext(string path, string body, string query = "")
    {
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = IPAddress.Parse("127.0.0.1");
        context.Request.Path = path;
        context.Request.QueryString = new QueryString(query);
        context.Request.ContentType = "application/json";
        var bytes = Encoding.UTF8.GetBytes(body);
        context.Request.ContentLength = bytes.Length;
        context.Request.Body = new MemoryStream(bytes);
        return context;
    }
}
