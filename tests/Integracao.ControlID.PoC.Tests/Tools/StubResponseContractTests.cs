extern alias ControlIdDeviceStub;

using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Runtime = ControlIdDeviceStub::StubRuntimeState;
using Scenario = ControlIdDeviceStub::StubScenario;
using Responder = ControlIdDeviceStub::StubScenarioResponder;

namespace Integracao.ControlID.PoC.Tests.Tools;

public sealed class StubResponseContractTests : IDisposable
{
    private const string Path = "/load_objects.fcgi";

    [Fact]
    public void Published_scenarios_are_unique_sorted_and_selectable_without_changing_the_device()
    {
        string[] names = ["bad-request", "conflict", "feature-unavailable", "forbidden", "invalid-json",
            "network-drop", "normal", "not-found", "oversized-response", "rate-limited", "server-error",
            "session-expired", "slow", "timeout", "truncated-json", "unauthorized", "unexpected-json", "wrong-content-type"];
        Assert.Equal(names, Scenario.Names);
        var device = _runtime.Device;
        foreach (var name in names)
        {
            _runtime.ConfigureScenario($" {name.ToUpperInvariant()} ");
            Assert.Equal(name, _runtime.Scenario.Name);
            Assert.Same(device, _runtime.Device);
        }
        Assert.Throws<ArgumentOutOfRangeException>(() => _runtime.ConfigureScenario("not-supported"));
        Assert.Equal(names[^1], _runtime.Scenario.Name);
    }
    private readonly Runtime _runtime = new();
    private readonly ServiceProvider _services = new ServiceCollection().AddLogging()
        .ConfigureHttpJsonOptions(static _ => { }).BuildServiceProvider();
    private readonly MemoryStream _body = new();

    public void Dispose()
    {
        _body.Dispose();
        _services.Dispose();
    }

    private async Task<HttpResponse> ExecuteAsync(string name)
    {
        var context = new DefaultHttpContext { RequestServices = _services };
        context.Request.QueryString = new QueryString("?session=fixture");
        context.Response.Body = _body;
        _runtime.ConfigureScenario(name, delayMs: 0, responseBytes: 1048577);
        var result = await Responder.TryCreateAsync(context, _runtime, Path);
        Assert.NotNull(result);
        await result.ExecuteAsync(context);
        return context.Response;
    }

    [Theory]
    [InlineData("bad-request", 400, "bad_request")]
    [InlineData("unauthorized", 401, "unauthorized")]
    [InlineData("session-expired", 401, "session_expired")]
    [InlineData("forbidden", 403, "forbidden")]
    [InlineData("not-found", 404, "feature_unavailable")]
    [InlineData("feature-unavailable", 404, "feature_unavailable")]
    [InlineData("conflict", 409, "conflict")]
    [InlineData("rate-limited", 429, "rate_limit")]
    [InlineData("server-error", 503, "service_unavailable")]
    [InlineData("timeout", 504, "timeout")]
    public async Task Error_response_exposes_only_the_scenario_code_and_optional_retry_hint(string scenario, int status, string code)
    {
        var response = await ExecuteAsync(scenario);
        Assert.Equal(status, response.StatusCode);
        Assert.Equal(status == 429 ? "2" : "", response.Headers.RetryAfter.ToString());
        using var document = JsonDocument.Parse(_body.ToArray());
        var field = Assert.Single(document.RootElement.EnumerateObject());
        Assert.Equal("error", field.Name);
        Assert.Equal("simulated_" + code, field.Value.GetString());
    }

    [Theory]
    [InlineData("normal", null)]
    [InlineData("session-expired", null)]
    [InlineData("slow", null)]
    [InlineData("forbidden", "/other.fcgi")]
    public async Task Unaffected_requests_continue_to_the_endpoint(string scenario, string? endpoint)
    {
        _runtime.ConfigureScenario(scenario, delayMs: 0, endpoint: endpoint);
        Assert.Null(await Responder.TryCreateAsync(new DefaultHttpContext(), _runtime, Path));
    }

    [Fact]
    public async Task Delay_honors_request_cancellation()
    {
        using var source = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        source.Cancel();
        var context = new DefaultHttpContext { RequestAborted = source.Token };
        _runtime.ConfigureScenario("timeout", delayMs: 1000);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Responder.TryCreateAsync(context, _runtime, Path));
    }

    [Theory]
    [InlineData("invalid-json", "not-json")]
    [InlineData("truncated-json", "{\"success\":")]
    public async Task Broken_json_is_delivered_as_declared_but_unparseable(string name, string expected)
    {
        var response = await ExecuteAsync(name);
        Assert.StartsWith("application/json", response.ContentType);
        Assert.Equal(expected, Encoding.UTF8.GetString(_body.ToArray()));
        Assert.ThrowsAny<JsonException>(() => JsonDocument.Parse(_body.ToArray()));
    }

    [Theory]
    [InlineData("unexpected-json", "application/json")]
    [InlineData("wrong-content-type", "application/octet-stream")]
    public async Task Unexpected_shape_is_distinct_from_incorrect_media_type(string name, string mediaType)
    {
        var response = await ExecuteAsync(name);
        Assert.StartsWith(mediaType, response.ContentType);
        using var json = JsonDocument.Parse(_body.ToArray());
        Assert.True(json.RootElement.GetProperty("success").GetBoolean());
        Assert.Equal(name == "unexpected-json", json.RootElement.TryGetProperty("unexpected", out _));
    }

    [Fact]
    public async Task Oversized_stream_writes_exact_length_including_partial_last_chunk()
    {
        var response = await ExecuteAsync("oversized-response");
        Assert.Equal(1048577L, response.ContentLength);
        Assert.Equal(response.ContentLength, _body.Length);
        Assert.Equal("application/octet-stream", response.ContentType);
        Assert.False(_body.GetBuffer().AsSpan(0, (int)_body.Length).ContainsAnyExcept((byte)'A'));
    }

    [Fact]
    public async Task Dropped_connection_aborts_instead_of_returning_an_error_document()
    {
        var context = new DefaultHttpContext();
        var lifetime = new RequestLifetime();
        context.Features.Set<IHttpRequestLifetimeFeature>(lifetime);
        context.Response.Body = _body;
        _runtime.ConfigureScenario("network-drop");
        var result = await Responder.TryCreateAsync(context, _runtime, Path);
        Assert.NotNull(result);
        await result.ExecuteAsync(context);
        Assert.True(lifetime.Aborted);
        Assert.Equal(0, _body.Length);
    }

    private sealed class RequestLifetime : IHttpRequestLifetimeFeature
    {
        public CancellationToken RequestAborted { get; set; }
        public bool Aborted { get; private set; }
        public void Abort() => Aborted = true;
    }

    [Fact]
    public void Listed_scenarios_round_trip_and_are_case_insensitively_sorted()
    {
        var names = Scenario.Names;
        Assert.Contains("normal", names);
        Assert.Contains("network-drop", names);
        Assert.Equal(names.Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase), names);
        foreach (var name in names)
            Assert.Equal(name, Scenario.Create(name.ToUpperInvariant(), null, null, null).Name);
    }
}
