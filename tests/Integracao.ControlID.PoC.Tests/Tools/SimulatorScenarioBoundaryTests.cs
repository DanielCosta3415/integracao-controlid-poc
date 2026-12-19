extern alias ControlIdDeviceStub;

using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using StubContract = ControlIdDeviceStub::StubContract;
using StubObjectFilter = ControlIdDeviceStub::StubObjectFilter;
using StubObjectQuery = ControlIdDeviceStub::StubObjectQuery;
using StubRequestBodyReader = ControlIdDeviceStub::StubRequestBodyReader;
using StubRuntimeState = ControlIdDeviceStub::StubRuntimeState;
using StubScenario = ControlIdDeviceStub::StubScenario;
using StubScenarioResponder = ControlIdDeviceStub::StubScenarioResponder;

namespace Integracao.ControlID.PoC.Tests.Tools;

public sealed class SimulatorScenarioBoundaryTests
{
    private const int BodyLimit = 32 * 1024 * 1024;

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" \t ")]
    public async Task Blank_name_disables_a_previously_active_fault(string? name)
    {
        var runtime = new StubRuntimeState();
        runtime.ConfigureScenario("forbidden");
        runtime.ConfigureScenario(name, endpoint: "  ");

        Assert.Equal("normal", runtime.Scenario.Name);
        Assert.Equal(string.Empty, runtime.Scenario.Endpoint);
        Assert.True(runtime.Scenario.AppliesTo("/login.fcgi"));
        Assert.Null(await StubScenarioResponder.TryCreateAsync(new DefaultHttpContext(), runtime, "/login.fcgi"));
    }

    [Theory]
    [InlineData(" TIMEOUT ", null, null, 15_000, 17 * 1024 * 1024)]
    [InlineData("slow", null, null, 750, 17 * 1024 * 1024)]
    [InlineData("slow", int.MinValue, int.MinValue, 0, 1_048_577)]
    [InlineData("timeout", int.MaxValue, int.MaxValue, 60_000, 64 * 1024 * 1024)]
    public void Scenario_normalizes_the_target_and_bounds_resource_usage(
        string name, int? delay, int? bytes, int expectedDelay, int expectedBytes)
    {
        var scenario = StubScenario.Create(name, delay, " ///Load_Objects.FCGI ", bytes);

        Assert.Equal("/load_objects.fcgi", scenario.Endpoint);
        Assert.True(scenario.AppliesTo("/LOAD_OBJECTS.fcgi"));
        Assert.False(scenario.AppliesTo("/load_objects.fcgi/extra"));
        Assert.Equal(expectedDelay, scenario.DelayMs);
        Assert.Equal(expectedBytes, scenario.ResponseBytes);
    }

    [Fact]
    public void Invalid_reconfiguration_keeps_the_last_valid_scenario()
    {
        var runtime = new StubRuntimeState();
        runtime.ConfigureScenario("conflict", endpoint: "create_objects.fcgi");
        var previous = runtime.Scenario;

        Assert.Throws<ArgumentOutOfRangeException>("name", () => runtime.ConfigureScenario("unsupported"));
        Assert.Same(previous, runtime.Scenario);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(BodyLimit + 1)]
    public async Task Empty_and_oversized_declared_lengths_are_handled_before_reading(int length)
    {
        using var body = new MemoryStream("{}"u8.ToArray());
        var request = new DefaultHttpContext().Request;
        request.Body = body;
        request.ContentLength = length;

        var read = StubRequestBodyReader.ReadJsonAsync(request, TestContext.Current.CancellationToken, strict: true);
        if (length == 0)
            Assert.Null(await read);
        else
        {
            var error = await Assert.ThrowsAsync<BadHttpRequestException>(() => read);
            Assert.Equal(StatusCodes.Status413PayloadTooLarge, error.StatusCode);
        }

        Assert.Equal(0L, body.Position);
    }

    private sealed class SyntheticBody : MemoryStream
    {
        public override long Length => BodyLimit + 1;

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var count = (int)Math.Min(buffer.Length, Length - Position);
            buffer.Span[..count].Clear();
            Position += count;
            return ValueTask.FromResult(count);
        }
    }

    [Fact]
    public async Task Unknown_length_body_is_rejected_when_accumulated_bytes_exceed_the_limit()
    {
        using var body = new SyntheticBody();
        var request = new DefaultHttpContext().Request;
        request.Body = body;
        Assert.Null(request.ContentLength);

        var error = await Assert.ThrowsAsync<BadHttpRequestException>(() =>
            StubRequestBodyReader.ReadJsonAsync(request, TestContext.Current.CancellationToken));

        Assert.Equal(StatusCodes.Status413PayloadTooLarge, error.StatusCode);
        Assert.Equal(body.Length, body.Position);
    }

    [Theory]
    [InlineData("""{"object":""")]
    [InlineData("""{"object":"users","object":"cards"}""")]
    [InlineData("""{"values":[{"id":1},{"id":2,"\u0069d":3}]}""")]
    public async Task Malformed_json_is_ignored_only_for_untyped_permissive_bodies(string json)
    {
        using var body = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(json));
        var request = new DefaultHttpContext().Request;
        request.Body = body;
        var token = TestContext.Current.CancellationToken;

        Assert.Null(await StubRequestBodyReader.ReadJsonAsync(request, token));
        request.ContentType = "application/json; charset=utf-8";
        body.Position = 0;
        var declared = await Assert.ThrowsAsync<BadHttpRequestException>(() =>
            StubRequestBodyReader.ReadJsonAsync(request, token));
        Assert.Equal(StatusCodes.Status400BadRequest, declared.StatusCode);
        request.ContentType = null;
        body.Position = 0;
        var error = await Assert.ThrowsAsync<BadHttpRequestException>(() =>
            StubRequestBodyReader.ReadJsonAsync(request, token, strict: true));
        Assert.Equal(StatusCodes.Status400BadRequest, error.StatusCode);
    }

    [Theory]
    [InlineData("/login.fcgi", """{"login":"fixture","password":"fixture"}""")]
    [InlineData("/export_objects.fcgi", """{"object":"users"}""")]
    public void Strict_contract_accepts_required_text_fields(string path, string json)
    {
        var request = new DefaultHttpContext().Request;
        request.ContentType = "application/json";

        Assert.Null(StubContract.CheckBody(request, path, JsonNode.Parse(json)));
    }

    [Theory]
    [InlineData("/login.fcgi", """{"login":" ","password":"fixture"}""")]
    [InlineData("/login.fcgi", """{"login":"fixture"}""")]
    [InlineData("/export_objects.fcgi", """{"object":[]}""")]
    [InlineData("/load_objects.fcgi", """{"object":"users","fields":"id"}""")]
    [InlineData("/load_objects.fcgi", """{"object":"users","order":"id"}""")]
    [InlineData("/load_objects.fcgi", """{"object":"users","where":[]}""")]
    [InlineData("/create_objects.fcgi", """{"object":"users","values":{}}""")]
    public void Strict_contract_rejects_missing_or_mistyped_fields(string path, string json)
    {
        var request = new DefaultHttpContext().Request;
        request.ContentType = "application/json";

        var result = StubContract.CheckBody(request, path, JsonNode.Parse(json));

        Assert.Equal(StatusCodes.Status400BadRequest, Assert.IsAssignableFrom<IStatusCodeHttpResult>(result).StatusCode);
    }

    [Fact]
    public void Null_filter_matches_missing_or_null_values_but_not_empty_text()
    {
        var where = new JsonObject { ["label"] = null };

        Assert.True(StubObjectFilter.Matches(new JsonObject(), where));
        Assert.True(StubObjectFilter.Matches(new JsonObject { ["label"] = null }, where));
        Assert.False(StubObjectFilter.Matches(new JsonObject { ["label"] = "" }, where));
    }

    [Fact]
    public void Composite_sort_keys_follow_numbers_and_compare_as_ordinal_json()
    {
        var rows = new[]
        {
            new JsonObject { ["id"] = 1, ["key"] = new JsonObject() },
            new JsonObject { ["id"] = 2, ["key"] = new JsonArray() },
            new JsonObject { ["id"] = 3, ["key"] = 10 }
        };

        var ordered = StubObjectQuery.Order(rows, new JsonArray("key"));

        Assert.Equal(new[] { 3, 2, 1 }, ordered.Select(row => row["id"]!.GetValue<int>()));
    }
}
