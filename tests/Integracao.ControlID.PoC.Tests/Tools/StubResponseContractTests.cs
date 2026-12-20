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
        string[] names = ["accepted-pending", "array-login", "array-validity", "bad-request", "binary-empty-object", "binary-information", "binary-login", "binary-validity",
            "conflict", "duplicate-serial", "duplicate-session", "duplicate-validity", "empty-success", "error-envelope",
            "feature-unavailable", "forbidden", "information-error", "invalid-json",
            "nested-information", "network-drop", "normal", "not-found", "oversized-response", "rate-limited", "scalar-validity", "server-error",
            "session-expired", "session-response-drop", "slow", "timeout", "truncated-json", "unauthorized", "unexpected-json", "validity-error", "wrong-content-type"];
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

    private async Task<HttpResponse> ExecuteAsync(string name, string path = Path)
    {
        var context = new DefaultHttpContext { RequestServices = _services };
        context.Request.QueryString = new QueryString("?session=fixture");
        context.Response.Body = _body;
        _runtime.ConfigureScenario(name, delayMs: 0, endpoint: path, responseBytes: 1048577);
        var otherPath = path == "/system_information.fcgi" ? Path : "/system_information.fcgi";
        Assert.Null(await Responder.TryCreateAsync(context, _runtime, otherPath));
        var result = await Responder.TryCreateAsync(context, _runtime, path);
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

    [Fact]
    public async Task DuplicateLogin_PreservesTwoDistinctTokensOnTheWire()
    {
        var response = await ExecuteAsync("duplicate-session", "/login.fcgi");
        Assert.Equal(200, response.StatusCode);
        using var json = JsonDocument.Parse(_body.ToArray());
        Assert.Equal(new[] { "fixture-first", "fixture-second" }, json.RootElement.EnumerateObject()
            .Where(field => field.NameEquals("session")).Select(field => field.Value.GetString()));
    }

    [Fact]
    public async Task Duplicate_validity_preserves_both_values_in_wire_order()
    {
        var response = await ExecuteAsync("duplicate-validity", "/session_is_valid.fcgi");
        Assert.Equal(200, response.StatusCode);
        using var json = JsonDocument.Parse(_body.ToArray());
        Assert.Equal(new[] { false, true }, json.RootElement.EnumerateObject()
            .Where(field => field.NameEquals("session_is_valid")).Select(field => field.Value.GetBoolean()));
    }

    [Theory]
    [InlineData("binary-login", "/login.fcgi", """{"session":"fixture-first"}""", true)]
    [InlineData("binary-information", "/system_information.fcgi", """{"product_name":"fixture","version":"1"}""", false)]
    [InlineData("binary-validity", "/session_is_valid.fcgi", """{"session_is_valid":true}""", false)]
    [InlineData("binary-empty-object", "/logout.fcgi", "{}", true)]
    public async Task BinaryResponses_ContainPlausibleJsonWithoutJsonMediaType(string scenario, string path, string body, bool named)
    {
        var response = await ExecuteAsync(scenario, path);
        Assert.Equal(200, response.StatusCode);
        Assert.Equal(named ? "application/octet-stream; name=response.json" : "application/octet-stream", response.ContentType);
        Assert.Equal(body, Encoding.UTF8.GetString(_body.ToArray()));
    }

    [Fact]
    public async Task Identification_fixture_preserves_both_serials_in_the_wire_response()
    {
        var response = await ExecuteAsync("duplicate-serial", "/system_information.fcgi");
        Assert.Equal(200, response.StatusCode);
        using var json = JsonDocument.Parse(_body.ToArray());
        Assert.Equal(new[] { "first", "second" }, json.RootElement.EnumerateObject()
            .Where(field => field.NameEquals("serial")).Select(field => field.Value.GetString()));
    }

    [Fact]
    public async Task Logout_fixtures_distinguish_empty_success_from_application_error()
    {
        var pending = await ExecuteAsync("accepted-pending", "/logout.fcgi");
        Assert.Equal(202, pending.StatusCode);
        Assert.Empty(_body.ToArray());
        var empty = await ExecuteAsync("empty-success", "/logout.fcgi");
        Assert.Equal(204, empty.StatusCode);
        Assert.Empty(_body.ToArray());
        var error = await ExecuteAsync("error-envelope", "/logout.fcgi");
        Assert.Equal(200, error.StatusCode);
        using var json = JsonDocument.Parse(_body.ToArray());
        Assert.Equal("synthetic_failure", json.RootElement.GetProperty("error").GetString());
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
