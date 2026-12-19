using System.Text.Json;
using Integracao.ControlID.PoC.Helpers;
using Integracao.ControlID.PoC.Middlewares;
using Integracao.ControlID.PoC.Services.Performance;
using Integracao.ControlID.PoC.Tests.TestSupport;
using Integracao.ControlID.PoC.ViewModels.Shared;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Logging.Abstractions;

namespace Integracao.ControlID.PoC.Tests.Helpers;

public sealed class MiddlewareResidualTests
{
    [Theory]
    [InlineData("text/html", "text/html")]
    [InlineData("application/json", "application/json")]
    public async Task Missing_path_preserves_error_negotiation_and_omits_exception_details(string accept, string type)
    {
        var context = new DefaultHttpContext { TraceIdentifier = "fixture-trace" };
        context.Features.Get<IHttpRequestFeature>()!.Path = null!;
        context.Request.Headers.Accept = accept;
        using var body = new MemoryStream();
        context.Response.Body = body;
        var middleware = new ExceptionHandlingMiddleware(_ => throw new InvalidOperationException("private-marker"),
            NullLogger<ExceptionHandlingMiddleware>.Instance);

        await middleware.InvokeAsync(context);

        Assert.Equal(500, context.Response.StatusCode);
        Assert.Equal(type + "; charset=utf-8", context.Response.ContentType);
        var text = System.Text.Encoding.UTF8.GetString(body.ToArray());
        Assert.Contains("fixture-trace", text);
        Assert.DoesNotContain("private-marker", text);
    }

    [Fact]
    public void Timing_does_not_append_metrics_after_response_started()
    {
        var context = new DefaultHttpContext();
        var response = new StartedResponse();
        response.Headers["Server-Timing"] = "initial;dur=1";
        context.Features.Set<IHttpResponseFeature>(response);

        ServerTimingHeaderWriter.AppendMetric(context.Response, "late", TimeSpan.FromSeconds(1));

        Assert.Equal("initial;dur=1", response.Headers["Server-Timing"].ToString());
    }

    [Fact]
    public async Task ApiSession_WaitsForUnavailableSessionBeforeDispatch()
    {
        var session = new DeferredSession();
        var context = new DefaultHttpContext { Session = session };
        var calls = 0;
        var middleware = new ApiSessionMiddleware(ctx =>
        {
            Assert.Same(session, ctx.Session);
            Assert.True(ctx.Session.IsAvailable);
            calls++;
            return Task.CompletedTask;
        }, NullLogger<ApiSessionMiddleware>.Instance);

        var request = middleware.InvokeAsync(context);
        Assert.False(request.IsCompleted);
        Assert.Equal(0, calls);
        session.CompleteLoad();
        await request;

        Assert.Equal(1, session.LoadCount);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task ApiSession_FeatureWithNullSessionStillDispatchesRequest()
    {
        var context = new DefaultHttpContext();
        context.Features.Set<ISessionFeature>(new TestSessionFeature { Session = null! });
        var middleware = new ApiSessionMiddleware(ctx =>
        {
            ctx.Response.StatusCode = StatusCodes.Status204NoContent;
            return Task.CompletedTask;
        }, NullLogger<ApiSessionMiddleware>.Instance);

        await middleware.InvokeAsync(context);

        Assert.Equal(StatusCodes.Status204NoContent, context.Response.StatusCode);
    }

    [Fact]
    public async Task ExceptionHandler_RethrowsOriginalFailureWithoutRewritingStartedResponse()
    {
        var context = new DefaultHttpContext();
        context.Features.Set<IHttpResponseFeature>(new StartedResponse
        {
            StatusCode = StatusCodes.Status206PartialContent
        });
        var failure = new IOException("Synthetic stream failure");
        var middleware = new ExceptionHandlingMiddleware(_ => throw failure,
            NullLogger<ExceptionHandlingMiddleware>.Instance);

        var thrown = await Assert.ThrowsAsync<IOException>(() => middleware.InvokeAsync(context));

        Assert.Same(failure, thrown);
        Assert.Equal(StatusCodes.Status206PartialContent, context.Response.StatusCode);
        Assert.Empty(context.Response.Headers);
    }

    [Fact]
    public void CorrelationId_AppliesLengthLimitAfterTrimmingWithoutTruncating()
    {
        var limit = new string('a', 128);
        Assert.True(CorrelationIdMiddleware.TryNormalizeCorrelationId($" {limit} ", out var accepted));
        Assert.Equal(limit, accepted);
        Assert.False(CorrelationIdMiddleware.TryNormalizeCorrelationId(limit + "b", out var rejected));
        Assert.Equal(string.Empty, rejected);
    }

    [Fact]
    public void LegacyChecksum_MatchesKnownMd5VectorInLowercase()
    {
        Assert.Equal("900150983cd24fb0d6963f7d28e17f72", CryptoHelper.ComputeMd5Hash("abc"));
    }

    [Fact]
    public void Navigation_ModuleRoundTripPreservesHelpLinkAndNormalizesCustomExperience()
    {
        var module = new NavigationModuleViewModel
        {
            DocumentationUrl = "https://example.invalid/docs/events#filters",
            ExperienceType = "  Event\u0000 viewer  "
        };

        var restored = JsonSerializer.Deserialize<NavigationModuleViewModel>(JsonSerializer.Serialize(module));

        Assert.NotNull(restored);
        Assert.Equal("https://example.invalid/docs/events#filters", restored.DocumentationUrl);
        Assert.Equal("Event viewer", NavigationPresentationHelper.GetExperienceLabel(restored.ExperienceType));
    }

    [Fact]
    public void Navigation_UnusableExperienceUsesDefaultLabel()
    {
        Assert.Equal("Opera\u00e7\u00e3o", NavigationPresentationHelper.GetExperienceLabel("\u0000\uFFFD"));
    }

    [Fact]
    public void PrivacyLog_RelativeEndpointIsOpaqueAndStableAcrossCaseAndWhitespace()
    {
        var endpoint = PrivacyLogHelper.PseudonymizeEndpoint("events/fixture");

        Assert.Matches("^endpoint:[a-f0-9]{12}$", endpoint);
        Assert.Equal(endpoint, PrivacyLogHelper.PseudonymizeEndpoint(" EVENTS/FIXTURE "));
        Assert.Equal("endpoint:unknown", PrivacyLogHelper.PseudonymizeEndpoint("\t "));
    }

    [Fact]
    public void PrivacyLog_UsesCallerFallbackForMissingIdAndMasksNonFormattableIds()
    {
        Assert.Equal("missing", PrivacyLogHelper.PseudonymizeIdentifier(null, "missing"));
        var id = new { Code = "fixture-42" };
        var masked = PrivacyLogHelper.PseudonymizeIdentifier(id);

        Assert.Matches("^ref:[a-f0-9]{12}$", masked);
        Assert.Equal(PrivacyLogHelper.Pseudonymize(id.ToString()), masked);
        Assert.Equal("missing", PrivacyLogHelper.SanitizeForLog("\r\n\t ", "missing"));
    }

    private sealed class StartedResponse : HttpResponseFeature
    {
        public override bool HasStarted => true;
    }

    private sealed class DeferredSession : ISession
    {
        private readonly TaskCompletionSource _loaded = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int LoadCount { get; private set; }
        public bool IsAvailable => _loaded.Task.IsCompletedSuccessfully;
        public string Id => "fixture";
        public IEnumerable<string> Keys => [];

        public Task LoadAsync(CancellationToken cancellationToken = default)
        {
            LoadCount++;
            return _loaded.Task;
        }

        public void CompleteLoad() => _loaded.SetResult();
        public Task CommitAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public void Clear() => throw new NotSupportedException();
        public void Remove(string key) => throw new NotSupportedException();
        public void Set(string key, byte[] value) => throw new NotSupportedException();
        public bool TryGetValue(string key, out byte[] value) => throw new NotSupportedException();
    }
}
