using System.Globalization;
using System.Net;
using Integracao.ControlID.PoC.Options;
using Integracao.ControlID.PoC.Services.Callbacks;
using Integracao.ControlID.PoC.Services.Database;
using Integracao.ControlID.PoC.Tests.TestSupport;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using OptionsFactory = Microsoft.Extensions.Options.Options;

namespace Integracao.ControlID.PoC.Tests.Services.Callbacks;

public class CallbackBoundaryTests
{
    [Theory]
    [InlineData("192.0.2.7", null, false)]
    [InlineData("invalid", "192.0.2.7", false)]
    [InlineData("192.0.2.7", "127.0.0.1", false)]
    [InlineData(" 192.0.2.7 ", "192.0.2.7", true)]
    [InlineData("192.0.2.7", "::ffff:192.0.2.7", true)]
    [InlineData("::ffff:192.0.2.7", "192.0.2.7", true)]
    [InlineData("192.0.2.7", "::ffff:192.0.2.8", false)]
    [InlineData("::ffff:192.0.2.7", "192.0.2.8", false)]
    [InlineData("192.0.2.7", "2001:db8::7", false)]
    [InlineData("2001:db8::7", "192.0.2.7", false)]
    public void Evaluate_RequiresExactOrMappedAddressMatch(string allowed, string? remote, bool expected)
    {
        var evaluator = new CallbackSecurityEvaluator(OptionsFactory.Create(new CallbackSecurityOptions
        {
            AllowLoopback = false,
            AllowedRemoteIps = [" ", "not-an-address", allowed]
        }));
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = remote is null ? null : IPAddress.Parse(remote);

        var result = evaluator.Evaluate(context);

        Assert.Equal(expected, result.IsAllowed);
        Assert.Equal(expected ? StatusCodes.Status200OK : StatusCodes.Status403Forbidden, result.StatusCode);
    }

    [Theory]
    [InlineData(" ", "X-ControlID-Callback-Key", "fixture", true)]
    [InlineData("X-Fixture", "X-ControlID-Callback-Key", "fixture", false)]
    [InlineData("X-Fixture", "X-Fixture", " ", false)]
    [InlineData("X-Fixture", "X-Fixture", "fixtur", false)]
    [InlineData("X-Fixture", "X-Fixture", "fixturE", false)]
    [InlineData("X-Fixture", "X-Fixture", "fixture", true)]
    public void Evaluate_RequiresExactKeyInEffectiveHeader(
        string configuredHeader, string requestHeader, string value, bool expected)
    {
        var evaluator = new CallbackSecurityEvaluator(OptionsFactory.Create(new CallbackSecurityOptions
        {
            RequireSharedKey = true,
            SharedKey = "fixture",
            SharedKeyHeaderName = configuredHeader
        }));
        var context = new DefaultHttpContext();
        context.Request.Headers[requestHeader] = value;

        var result = evaluator.Evaluate(context);

        Assert.Equal(expected, result.IsAllowed);
        Assert.Equal(expected ? StatusCodes.Status200OK : StatusCodes.Status401Unauthorized, result.StatusCode);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void Evaluate_NonPositiveLimitStillEnforcesOneMiB(int limit)
    {
        var evaluator = new CallbackSecurityEvaluator(OptionsFactory.Create(
            new CallbackSecurityOptions { MaxBodyBytes = limit }));
        var context = new DefaultHttpContext();
        context.Request.ContentLength = 1024 * 1024;
        Assert.True(evaluator.Evaluate(context).IsAllowed);

        context.Request.ContentLength++;
        var result = evaluator.Evaluate(context);

        Assert.False(result.IsAllowed);
        Assert.Equal(StatusCodes.Status413PayloadTooLarge, result.StatusCode);
    }

    [Fact]
    public async Task PersistAsync_WriteFailureRejectsAndReleasesNonceUntilSuccessfulRetry()
    {
        using var database = new SqliteTestDatabase();
        var options = OptionsFactory.Create(new CallbackSecurityOptions
        {
            RequireSharedKey = true,
            RequireSignedRequests = true,
            SharedKey = Guid.NewGuid().ToString("N")
        });
        var validator = new CallbackSignatureValidator(options, NullLogger<CallbackSignatureValidator>.Instance);
        var repository = new MonitorEventRepository(database.Context, NullLogger<MonitorEventRepository>.Instance);
        var service = new CallbackIngressService(
            new CallbackSecurityEvaluator(options), validator, new CallbackRequestBodyReader(options),
            repository, NullLogger<CallbackIngressService>.Instance);
        var token = TestContext.Current.CancellationToken;
        var timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);

        DefaultHttpContext SignedRequest()
        {
            const string nonce = "retry-fixture";
            var context = new DefaultHttpContext();
            var request = context.Request;
            request.Method = HttpMethods.Post;
            request.Path = "/new_card.fcgi";
            request.ContentType = "application/json";
            request.Body = new MemoryStream("{}"u8.ToArray());
            request.Headers[options.Value.SharedKeyHeaderName] = options.Value.SharedKey;
            request.Headers[options.Value.TimestampHeaderName] = timestamp;
            request.Headers[options.Value.NonceHeaderName] = nonce;
            request.Headers[options.Value.SignatureHeaderName] = validator.ComputeSignature(request, "{}", timestamp, nonce);
            return context;
        }

        await database.Context.Database.ExecuteSqlRawAsync("PRAGMA query_only = ON", token);
        var failed = await service.PersistAsync(SignedRequest(), "identification", token);

        Assert.False(failed.Accepted);
        Assert.Null(failed.EventId);
        Assert.Equal(StatusCodes.Status500InternalServerError, failed.StatusCode);
        Assert.Equal("Não foi possível persistir o callback recebido.", failed.Message);
        Assert.Equal(0, await repository.CountMonitorEventsAsync());

        // Simulate a fresh request scope while retaining the validator's replay cache.
        database.Context.ChangeTracker.Clear();
        await database.Context.Database.ExecuteSqlRawAsync("PRAGMA query_only = OFF", token);
        var retry = await service.PersistAsync(SignedRequest(), "identification", token);
        Assert.True(retry.Accepted);
        Assert.NotNull(retry.EventId);

        database.Context.ChangeTracker.Clear();
        var restarted = new CallbackIngressService(
            new CallbackSecurityEvaluator(options),
            new CallbackSignatureValidator(options, NullLogger<CallbackSignatureValidator>.Instance),
            new CallbackRequestBodyReader(options), repository, NullLogger<CallbackIngressService>.Instance);
        var replay = await restarted.PersistAsync(SignedRequest(), "identification", token);
        Assert.False(replay.Accepted);
        Assert.Null(replay.EventId);
        Assert.Equal(StatusCodes.Status409Conflict, replay.StatusCode);
        Assert.Equal(retry.EventId, Assert.Single(await repository.GetAllMonitorEventsAsync()).EventId);
    }
}
