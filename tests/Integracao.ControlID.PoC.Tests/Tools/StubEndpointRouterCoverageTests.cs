extern alias ControlIdDeviceStub;

using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using StubContract = ControlIdDeviceStub::StubContract;
using StubEndpointRouter = ControlIdDeviceStub::StubEndpointRouter;
using StubRuntimeState = ControlIdDeviceStub::StubRuntimeState;

namespace Integracao.ControlID.PoC.Tests.Tools;

public sealed class StubEndpointRouterCoverageTests
{
    [Theory]
    [InlineData("idface", "/gpio_state.fcgi", "POST", """{"gpio":3}""")]
    [InlineData("idbox", "/get_catra_info.fcgi", "GET", null)]
    [InlineData("idblock-next", "/door_state.fcgi", "POST", "{}")]
    public async Task Strict_profile_rejects_valid_but_unavailable_operations(
        string profile, string path, string method, string? json)
    {
        var runtime = new StubRuntimeState(true);
        runtime.Reset(1, profile);

        var response = await Route(runtime, path, json, method, 501);

        Assert.Equal("fixture_not_supported", response["code"]!.GetValue<string>());
        Assert.False(string.IsNullOrWhiteSpace(response["error"]!.GetValue<string>()));
        Assert.Null(response["success"]);
    }

    [Theory]
    [InlineData(true, "idface-max", 3)]
    [InlineData(false, "idface", 1)]
    public async Task Gpio_uses_requested_channel_only_in_strict_mode(bool strict, string profile, int expected)
    {
        var runtime = new StubRuntimeState(strict);
        runtime.Reset(1, profile);
        var response = await Route(runtime, "/gpio_state.fcgi", """{"gpio":3}""");

        Assert.Equal(expected, response["gpio"]!.GetValue<int>());
        Assert.Equal(0, response["value"]!.GetValue<int>());
    }

    [Fact]
    public async Task Profile_switch_changes_available_hardware_and_system_information()
    {
        var runtime = new StubRuntimeState(true);
        runtime.Reset(1, "idbox");
        var response = await Route(runtime, "/door_state.fcgi", "{}");
        var doors = response["doors"]!.AsArray();
        Assert.Equal(new[] { 1, 2, 3, 4 }, doors.Select(d => d!["door"]!.GetValue<int>()));
        Assert.All(doors, d =>
        {
            Assert.False(d!["open"]!.GetValue<bool>());
            Assert.False(d!["locked"]!.GetValue<bool>());
        });

        runtime.Reset(1, "idblock-next");
        var info = await Route(runtime, "/system_information.fcgi");
        Assert.Equal("stub-idblock-next", info["device_id"]!.GetValue<string>());
        var counters = await Route(runtime, "/get_catra_info.fcgi", method: "GET");
        Assert.Equal(10, counters["clockwise"]!.GetValue<int>());
        Assert.Equal(8, counters["anticlockwise"]!.GetValue<int>());
    }

    [Fact]
    public async Task Unknown_route_is_echoed_only_by_permissive_fallback()
    {
        const string path = "/unmodeled.fcgi";
        var response = await Route(new StubRuntimeState(), path, method: "GET");
        Assert.True(response["success"]!.GetValue<bool>());
        Assert.Equal(path, response["path"]!.GetValue<string>());
        Assert.Equal("GET", response["method"]!.GetValue<string>());

        var context = new DefaultHttpContext();
        context.Request.Method = "GET";
        var error = StubContract.CheckRoute(context.Request, path);
        Assert.NotNull(error);
        var rejected = await ExecuteJson(context, error, 404);
        Assert.Equal("unknown_route", rejected["code"]!.GetValue<string>());
    }

    [Fact]
    public async Task Invalid_method_reports_allowed_verb()
    {
        var context = new DefaultHttpContext();
        context.Request.Method = "POST";
        var error = StubContract.CheckRoute(context.Request, "/get_catra_info.fcgi");
        Assert.NotNull(error);

        var rejected = await ExecuteJson(context, error, 405);
        Assert.Equal("GET", context.Response.Headers.Allow.ToString());
        Assert.Equal("invalid_method", rejected["code"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("/system_information.fcgi", "{}", "application/json", 400, "unexpected_body")]
    [InlineData("/load_objects.fcgi", null, "application/json", 400, "missing_body")]
    [InlineData("/load_objects.fcgi", """{"object":"users"}""", "text/plain", 415, "invalid_media_type")]
    [InlineData("/load_objects.fcgi", """{"object":"users","order":["id","ascending"]}""", "application/json", 400, "invalid_body")]
    [InlineData("/load_objects.fcgi", """{"object":"users","limit":10001}""", "application/json", 400, "invalid_body")]
    [InlineData("/load_objects.fcgi", """{"object":"users","offset":-1}""", "application/json", 400, "invalid_body")]
    [InlineData("/load_objects.fcgi", """{"object":"users","where":{"users":[]}}""", "application/json", 400, "invalid_body")]
    [InlineData("/load_objects.fcgi", """{"object":"users","fields":[null]}""", "application/json", 400, "invalid_body")]
    [InlineData("/create_objects.fcgi", """{"object":"users","values":[]}""", "application/json", 400, "invalid_body")]
    [InlineData("/create_objects.fcgi", """{"object":"users","values":[{},1]}""", "application/json", 400, "invalid_body")]
    [InlineData("/gpio_state.fcgi", """{"gpio":0}""", "application/json", 400, "invalid_body")]
    public async Task Strict_body_errors_are_distinct_before_dispatch(
        string path, string? json, string mediaType, int status, string code)
    {
        var context = new DefaultHttpContext();
        context.Request.ContentType = mediaType;
        var result = StubContract.CheckBody(context.Request, path, json == null ? null : JsonNode.Parse(json));
        Assert.NotNull(result);

        var response = await ExecuteJson(context, result, status);
        Assert.Equal(code, response["code"]!.GetValue<string>());
    }

    [Fact]
    public async Task Strict_creation_and_filtered_read_share_device_state()
    {
        var runtime = new StubRuntimeState(true);
        var created = await Route(runtime, "/create_objects.fcgi", """
            {"object":"groups","values":[{"id":20,"name":"B"},{"name":"A"}]}
            """);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse("[20,21]"), created["ids"]));

        var page = await Route(runtime, "/load_objects.fcgi", """
            {"object":"groups","fields":["name"],"where":{"groups":{"id":{">":1}}},
             "order":["descending","id"],"offset":0,"limit":1}
            """);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse("""[{"name":"A"}]"""), page["groups"]));
    }

    [Theory]
    [InlineData("/create_objects.fcgi")]
    [InlineData("/create_or_modify_objects.fcgi")]
    public async Task Invalid_batches_preserve_existing_rows_and_next_id(string path)
    {
        var runtime = new StubRuntimeState();
        const string query = """{"object":"groups"}""";
        var before = await Route(runtime, "/load_objects.fcgi", query);
        string?[] invalid =
        [
            """{"object":"groups","values":[{"id":1,"name":"changed"},null]}""",
            """{"object":"groups","values":[{"name":"new"},42]}""",
            """{"object":"groups","values":[[],{}]}""",
            """{"object":"groups","values":[]}""",
            """{"object":"groups","values":false}""",
            """{"object":"groups"}""",
            """{"object":" ","values":[{}]}""",
            """{"object":42,"values":[{}]}""",
            "[]", null
        ];
        foreach (var body in invalid)
        {
            var error = await Route(runtime, path, body, status: 400);
            Assert.Equal("invalid_body", error["code"]!.GetValue<string>());
            Assert.True(JsonNode.DeepEquals(before, await Route(runtime, "/load_objects.fcgi", query)));
        }

        await Route(runtime, path, """{"object":"groups","values":{"name":"valid"}}""");
        var result = await Route(runtime, "/load_objects.fcgi", """{"object":"groups","fields":["id","name"]}""");
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse("""[{"id":1,"name":"Administrators"},{"id":2,"name":"valid"}]"""), result["groups"]));
    }

    [Fact]
    public async Task Invalid_mutation_filters_never_change_the_fixture()
    {
        var runtime = new StubRuntimeState();
        const string query = """{"object":"groups"}""";
        var before = await Route(runtime, "/load_objects.fcgi", query);
        Assert.NotEmpty(before["groups"]!.AsArray());
        string?[] invalid =
        [
            null, "[]", "{}", """{"object":"groups"}""",
            """{"object":"groups","where":{"users":{"id":1}}}""",
            """{"object":"groups","where":{"groups":{"id":1},"users":{"id":1}}}""",
            """{"object":"groups","where":{"groups":{}}}""",
            """{"object":"groups","where":{"groups":{"id":{}}}}""",
            """{"object":"groups","where":{"groups":{"unknown":null}}}""",
            """{"object":"groups","where":{"groups":{" ":1}}}""",
            """{"object":"groups","where":{"groups":{"id":{"?":1}}}}""",
            """{"object":"groups","where":{"groups":{"id":{">":"invalid"}}}}"""
        ];
        foreach (var json in invalid)
        {
            foreach (var path in new[] { "/modify_objects.fcgi", "/destroy_objects.fcgi" })
            {
                var body = json == null ? null : JsonNode.Parse(json);
                if (path == "/modify_objects.fcgi" && body is JsonObject obj)
                    obj["values"] = new JsonObject { ["name"] = "changed" };
                var error = await Route(runtime, path, body?.ToJsonString(), status: 400);
                Assert.Equal("invalid_body", error["code"]!.GetValue<string>());
                Assert.True(JsonNode.DeepEquals(before, await Route(runtime, "/load_objects.fcgi", query)));
            }
        }
        foreach (var values in new JsonNode?[] { null, new JsonArray(), new JsonObject() })
        {
            var update = JsonNode.Parse("""{"object":"groups","where":{"groups":{"id":1}}}""")!;
            if (values != null)
                update["values"] = values;
            var error = await Route(runtime, "/modify_objects.fcgi", update.ToJsonString(), status: 400);
            Assert.Equal("invalid_body", error["code"]!.GetValue<string>());
            Assert.True(JsonNode.DeepEquals(before, await Route(runtime, "/load_objects.fcgi", query)));
        }
    }

    [Fact]
    public async Task Same_filter_updates_first_match_but_removes_all_matches()
    {
        var runtime = new StubRuntimeState();
        const string query = """{"object":"groups","fields":["id","name"]}""";
        var original = await Route(runtime, "/load_objects.fcgi", query);
        await Route(runtime, "/create_objects.fcgi",
            """{"object":"groups","values":[{"id":2,"name":"second"},{"id":3,"name":"third"}]}""");
        await Route(runtime, "/modify_objects.fcgi",
            """{"object":"groups","where":{"groups":{"id":{">":1}}},"values":{"name":"changed"}}""");
        var updated = await Route(runtime, "/load_objects.fcgi", query);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse("""
            [{"id":1,"name":"Administrators"},{"id":2,"name":"changed"},{"id":3,"name":"third"}]
            """), updated["groups"]));

        await Route(runtime, "/destroy_objects.fcgi", """{"object":"groups","where":{"groups":{"id":{">":1}}}}""");
        Assert.True(JsonNode.DeepEquals(original, await Route(runtime, "/load_objects.fcgi", query)));
    }

    [Fact]
    public async Task Numeric_mutation_filters_preserve_unmatched_rows()
    {
        var runtime = new StubRuntimeState();
        await Route(runtime, "/create_objects.fcgi", """{"object":"groups","values":[{"id":2},{"id":3}]}""");
        await Route(runtime, "/modify_objects.fcgi",
            """{"object":"groups","where":{"groups":{"id":{">":1,"<":3}}},"values":{"name":"updated"}}""");
        await Route(runtime, "/destroy_objects.fcgi", """{"object":"groups","where":{"groups":{"id":{">=":3}}}}""");
        var result = await Route(runtime, "/load_objects.fcgi", """{"object":"groups","fields":["id","name"]}""");
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse("""[{"id":1,"name":"Administrators"},{"id":2,"name":"updated"}]"""), result["groups"]));
    }

    [Fact]
    public async Task Invalid_sip_targets_cannot_start_or_end_a_call()
    {
        var runtime = new StubRuntimeState();
        foreach (var active in new[] { false, true })
        {
            if (active)
                await Route(runtime, "/make_sip_call.fcgi", """{"target":"101"}""");
            foreach (var body in new[] { null, "[]", "{}", """{"target":" "}""", """{"target":101}""" })
            {
                var error = await Route(runtime, "/make_sip_call.fcgi", body, status: 400);
                Assert.Equal("invalid_body", error["code"]!.GetValue<string>());
                Assert.Equal(active, (await Route(runtime, "/get_sip_status.fcgi"))["in_call"]!.GetValue<bool>());
            }
        }
    }

    [Fact]
    public async Task Sip_and_alarm_transitions_persist_until_device_reset()
    {
        var runtime = new StubRuntimeState();
        var start = await Route(runtime, "/make_sip_call.fcgi", """{"target":"101"}""");
        Assert.Equal("101", start["target"]!.GetValue<string>());
        Assert.True((await Route(runtime, "/get_sip_status.fcgi"))["in_call"]!.GetValue<bool>());
        Assert.True((await Route(runtime, "/finalize_sip_call.fcgi"))["success"]!.GetValue<bool>());
        Assert.False((await Route(runtime, "/get_sip_status.fcgi"))["in_call"]!.GetValue<bool>());

        var initial = await Route(runtime, "/alarm_status.fcgi", """{"stop":false}""");
        Assert.True(initial["active"]!.GetValue<bool>());
        Assert.Equal(7, initial["cause"]!.GetValue<int>());
        await Route(runtime, "/alarm_status.fcgi", """{"stop":true}""");
        var stopped = await Route(runtime, "/alarm_status.fcgi");
        Assert.False(stopped["active"]!.GetValue<bool>());
        Assert.Equal(0, stopped["cause"]!.GetValue<int>());
        runtime.Reset(1, null);
        Assert.True(JsonNode.DeepEquals(initial, await Route(runtime, "/alarm_status.fcgi")));
    }

    [Theory]
    [InlineData("/export_objects.fcgi", "application/zip", "stub-export.zip", "504B0304")]
    [InlineData("/user_get_image.fcgi", "image/png", "user_1.png", "89504E47")]
    [InlineData("/logo.fcgi", "image/png", "logo_1.png", "89504E47")]
    [InlineData("/save_screenshot.fcgi", "image/png", "camera.png", "89504E47")]
    [InlineData("/get_audio_access_message.fcgi", "audio/wav", "access-authorized.wav", "52494646")]
    [InlineData("/get_pjsip_audio_message.fcgi", "audio/wav", "sip-ring.wav", "52494646")]
    public async Task File_routes_return_named_attachments_with_expected_signature(
        string path, string contentType, string fileName, string signature)
    {
        var runtime = new StubRuntimeState();
        var context = new DefaultHttpContext();
        context.Request.Method = "POST";
        var result = StubEndpointRouter.Route(context.Request, path, null, runtime.BeginRequest(path, context.Request.Query));

        var bytes = await Execute(context, result);

        Assert.Equal(200, context.Response.StatusCode);
        Assert.Equal(contentType, context.Response.ContentType);
        Assert.Contains(fileName, context.Response.Headers.ContentDisposition.ToString());
        Assert.Equal(bytes.LongLength, context.Response.ContentLength);
        Assert.Equal(signature, Convert.ToHexString(bytes, 0, 4));
    }

    private static Task<JsonNode> Route(
        StubRuntimeState runtime, string path, string? json = null, string method = "POST", int status = 200)
    {
        var context = new DefaultHttpContext();
        context.Request.Method = method;
        context.Request.ContentType = "application/json";
        var body = json == null ? null : JsonNode.Parse(json);
        if (runtime.StrictContract)
        {
            Assert.Null(StubContract.CheckRoute(context.Request, path));
            Assert.Null(StubContract.CheckBody(context.Request, path, body));
        }

        var result = StubEndpointRouter.Route(context.Request, path, body, runtime.BeginRequest(path, context.Request.Query));
        return ExecuteJson(context, result, status);
    }

    private static async Task<JsonNode> ExecuteJson(DefaultHttpContext context, IResult result, int status)
    {
        var bytes = await Execute(context, result);
        Assert.Equal(status, context.Response.StatusCode);
        Assert.StartsWith("application/json", context.Response.ContentType);
        return JsonNode.Parse(bytes)!;
    }

    private static async Task<byte[]> Execute(DefaultHttpContext context, IResult result)
    {
        using var services = new ServiceCollection().AddLogging().ConfigureHttpJsonOptions(static _ => { }).BuildServiceProvider();
        using var stream = new MemoryStream();
        context.RequestServices = services;
        context.Response.Body = stream;
        await result.ExecuteAsync(context);
        return stream.ToArray();
    }
}
