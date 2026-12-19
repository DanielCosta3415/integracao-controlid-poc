extern alias ControlIdDeviceStub;

using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration;
using StubHosting = ControlIdDeviceStub::StubHosting;
using StubState = ControlIdDeviceStub::StubState;

namespace Integracao.ControlID.PoC.Tests.Tools;

public sealed class StubStateBoundaryTests
{
    private sealed class UncopyableValue
    {
        public int Value => throw new InvalidOperationException("synthetic copy failure");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Late_copy_failure_restores_original_rows_and_next_id(bool upsert)
    {
        var state = new StubState();
        var query = JsonNode.Parse("""{"object":"sample"}""");
        state.CreateObjects(JsonNode.Parse("""{"object":"sample","values":{"name":"original","nested":{"keep":true}}}"""));
        var before = JsonSerializer.SerializeToNode(state.LoadObjects(query));
        var rows = new JsonArray(new JsonObject { ["name"] = "new" });
        if (upsert)
        {
            rows.Add(JsonNode.Parse("""{"id":1,"name":"first","nested":null}"""));
            rows.Add(JsonNode.Parse("""{"id":"1","name":"second","added":true}"""));
            rows.Add(JsonNode.Parse("""{"id":2,"name":"updated new row"}"""));
        }
        rows.Add(new JsonObject { ["invalid"] = JsonValue.Create(new UncopyableValue()) });
        var batch = new JsonObject { ["object"] = "sample", ["values"] = rows };

        var error = Assert.Throws<InvalidOperationException>(() =>
            upsert ? state.CreateOrModifyObjects(batch) : state.CreateObjects(batch));

        Assert.Equal("synthetic copy failure", error.Message);
        Assert.True(JsonNode.DeepEquals(before, JsonSerializer.SerializeToNode(state.LoadObjects(query))));
        AssertJson("""{"ids":[2]}""", state.CreateObjects(JsonNode.Parse("""{"object":"sample","values":{}}""")));
    }

    [Fact]
    public void Failed_composite_upsert_restores_multiple_links_and_allows_retry()
    {
        var state = new StubState();
        var query = JsonNode.Parse("""{"object":"user_groups"}""");
        state.CreateOrModifyObjects(JsonNode.Parse("""
            {"object":"user_groups","values":{"user_id":1,"group_id":2,"label":"original"}}
            """));
        var before = JsonSerializer.SerializeToNode(state.LoadObjects(query));
        var batch = JsonNode.Parse("""
            {"object":"user_groups","values":[
              {"user_id":1,"group_id":1,"label":"first"},
              {"user_id":1,"group_id":2,"label":"second"},
              {"user_id":2,"group_id":1,"label":"third"}
            ]}
            """)!;
        var rows = batch["values"]!.AsArray();
        rows.Add(new JsonObject { ["invalid"] = JsonValue.Create(new UncopyableValue()) });

        Assert.Throws<InvalidOperationException>(() => state.CreateOrModifyObjects(batch));
        Assert.True(JsonNode.DeepEquals(before, JsonSerializer.SerializeToNode(state.LoadObjects(query))));

        rows.RemoveAt(rows.Count - 1);
        AssertJson("""{"changes":3}""", state.CreateOrModifyObjects(batch));
        var links = Assert.IsType<JsonObject>(state.LoadObjects(query))["user_groups"];
        Assert.True(JsonNode.DeepEquals(rows, links));
    }

    [Fact]
    public void Numeric_upsert_finds_an_existing_id_changed_to_text_by_modify()
    {
        var state = new StubState();
        var query = JsonNode.Parse("""{"object":"sample"}""");
        state.CreateObjects(JsonNode.Parse("""{"object":"sample","values":{"keep":true}}"""));
        state.ModifyObjects(JsonNode.Parse("""{"object":"sample","where":{"sample":{"id":1}},"values":{"id":"1"}}"""));
        AssertJson("""{"sample":[{"id":"1","keep":true}]}""", state.LoadObjects(query));
        state.CreateOrModifyObjects(JsonNode.Parse("""{"object":"sample","values":{"id":1,"updated":true}}"""));
        AssertJson("""{"sample":[{"id":1,"keep":true,"updated":true}]}""", state.LoadObjects(query));
    }

    [Fact]
    public void Numeric_upsert_matches_textual_ids_without_mutating_the_request()
    {
        var state = new StubState();
        var request = JsonNode.Parse("""{"object":"sample","values":[{"keep":true},{"id":"1","updated":true},{"id":"2"},{}]}""")!;
        AssertJson("""{"changes":4}""", state.CreateOrModifyObjects(request));
        AssertJson("""{"sample":[{"id":1,"keep":true,"updated":true},{"id":2},{"id":3}]}""", state.LoadObjects(request));
        Assert.Equal("1", request["values"]![1]!["id"]!.GetValue<string>());
    }

    [Fact]
    public void Status_groups_unrecognized_paths_without_storing_request_identifiers()
    {
        var runtime = new ControlIdDeviceStub::StubRuntimeState();
        foreach (var path in new[] { "/login.fcgi", "/get_configuration.fcgi", "/sample/123", "/sample/456" })
            runtime.RecordArrival(path).Record(TimeSpan.Zero);
        var requests = JsonSerializer.SerializeToElement(runtime.CreateStatus()).GetProperty("requests");
        Assert.Equal(3, requests.EnumerateObject().Count());
        Assert.Equal(1, requests.GetProperty("/get_configuration.fcgi").GetProperty("count").GetInt32());
        Assert.Equal(2, requests.GetProperty("/other").GetProperty("count").GetInt32());
        Assert.Equal(1, requests.GetProperty("/login.fcgi").GetProperty("count").GetInt32());
    }

    [Fact]
    public void Stub_url_prefers_environment_then_configuration_then_loopback()
    {
        var configuration = new ConfigurationManager();
        Assert.Equal("http://127.0.0.1:6600", StubHosting.ResolveUrl(null, configuration));
        configuration["Stub:Url"] = "http://localhost:6610";
        Assert.Equal("http://localhost:6610", StubHosting.ResolveUrl(null, configuration));
        Assert.Equal("http://localhost:6620", StubHosting.ResolveUrl("http://localhost:6620", configuration));
    }

    [Fact]
    public void Stub_path_defaults_to_root_and_normalizes_endpoint_case()
    {
        Assert.Equal("/", StubHosting.NormalizePath(default));
        Assert.Equal("/login.fcgi", StubHosting.NormalizePath("/LOGIN.FCGI"));
    }

    [Fact]
    public void Generated_ids_use_free_positive_values_after_int64_maximum()
    {
        var state = new StubState();
        var request = JsonNode.Parse("""{"object":"sample","values":[{"id":1},{"id":9223372036854775807},{},{"id":3}]}""");
        AssertJson("""{"ids":[1,9223372036854775807,2,3]}""", state.CreateObjects(request));
        AssertJson("""{"ids":[4]}""", state.CreateObjects(JsonNode.Parse("""{"object":"sample","values":{}}""")));
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public void Generated_ids_respect_explicit_creates_and_preceding_upserts(bool upsert, bool explicitFirst)
    {
        var state = new StubState();
        var rows = explicitFirst ? """[{"id":1},{}]""" : """[{},{"id":1}]""";
        var request = JsonNode.Parse($$"""{"object":"sample","values":{{rows}}}""");
        if (upsert)
            AssertJson("""{"changes":2}""", state.CreateOrModifyObjects(request));
        else
            AssertJson(explicitFirst ? """{"ids":[1,2]}""" : """{"ids":[2,1]}""", state.CreateObjects(request));

        AssertJson("""{"sample":[{"id":1},{"id":2}]}""",
            state.LoadObjects(JsonNode.Parse("""{"object":"sample","order":["id"]}""")));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Negative_existing_id_does_not_generate_zero(bool upsert)
    {
        var state = new StubState();
        state.CreateObjects(JsonNode.Parse("""{"object":"sample","values":{"id":-1}}"""));
        var request = JsonNode.Parse("""{"object":"sample","values":{}}""");
        if (upsert)
            state.CreateOrModifyObjects(request);
        else
            state.CreateObjects(request);
        AssertJson("""{"sample":[{"id":-1},{"id":1}]}""", state.LoadObjects(request));
    }

    [Theory]
    [InlineData("sec_boxs", 65793)]
    [InlineData("network_interlocking_rules", 1)]
    [InlineData("pins", 1)]
    [InlineData("uhf_tags", 1)]
    public void Numeric_upsert_updates_seed_and_assigns_next_id_to_new_row(string table, int seedId)
    {
        var state = new StubState();
        var request = new JsonObject
        {
            ["object"] = table,
            ["values"] = new JsonArray(
                new JsonObject { ["id"] = seedId, ["marker"] = "updated" },
                new JsonObject { ["marker"] = "added" })
        };

        AssertJson("""{"changes":2}""", state.CreateOrModifyObjects(request));

        var query = new JsonObject
        {
            ["object"] = table,
            ["fields"] = new JsonArray("id", "marker"),
            ["order"] = new JsonArray("id")
        };
        var rows = Assert.IsType<JsonObject>(state.LoadObjects(query))[table]!;
        AssertJson($$"""[{"id":{{seedId}},"marker":"updated"},{"id":{{seedId + 1}},"marker":"added"}]""", rows);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("{}")]
    [InlineData("""{"values":false}""")]
    public void Missing_or_scalar_values_leave_unnamed_collection_unchanged(string? payload)
    {
        var state = new StubState();
        state.CreateObjects(JsonNode.Parse("""{"values":{"marker":"keep"}}"""));
        var body = payload is null ? null : JsonNode.Parse(payload);

        AssertJson("""{"ids":[]}""", state.CreateObjects(body));
        AssertJson("""{"changes":0}""", state.CreateOrModifyObjects(body));
        state.ModifyObjects(body);
        state.DestroyObjects(body);

        AssertJson("""{"":[{"id":1,"marker":"keep"}]}""", state.LoadObjects(body));
    }

    [Fact]
    public void Create_advances_past_large_string_id_and_falls_back_for_invalid_ids()
    {
        var state = new StubState();
        var request = JsonNode.Parse("""
            {"object":"sample","values":[{"id":"3000000000"},{"id":"invalid"},{"id":false},{"id":{}},{"id":2},{}]}
            """);

        AssertJson("""{"ids":[3000000000,3000000001,3000000002,3000000003,2,3000000004]}""",
            state.CreateObjects(request));
        AssertJson("""{"ids":[3000000005]}""",
            state.CreateObjects(JsonNode.Parse("""{"object":"sample","values":{}}""")));
    }

    [Fact]
    public void Null_and_scalar_batch_entries_receive_distinct_generated_ids()
    {
        var state = new StubState();
        var request = JsonNode.Parse("""{"object":"sample","values":[null,42]}""");

        AssertJson("""{"ids":[1,2]}""", state.CreateObjects(request));
        AssertJson("""{"changes":2}""", state.CreateOrModifyObjects(request));

        AssertJson("""{"sample":[{"id":1},{"id":2},{"id":3},{"id":4}]}""",
            state.LoadObjects(JsonNode.Parse("""{"object":"sample"}""")));
    }

    [Fact]
    public void Pagination_clamps_nonpositive_inputs_and_defaults_invalid_inputs()
    {
        var state = new StubState();
        state.CreateObjects(JsonNode.Parse("""{"object":"sample","values":[{},{}]}"""));

        AssertJson("""{"sample":[{"id":1}]}""",
            state.LoadObjects(JsonNode.Parse("""{"object":"sample","offset":-2,"limit":0}""")));
        AssertJson("""{"sample":[{"id":1},{"id":2}]}""",
            state.LoadObjects(JsonNode.Parse("""{"object":"sample","offset":[],"limit":"invalid"}""")));
    }

    [Fact]
    public void Empty_configuration_selection_returns_full_snapshot_and_non_object_updates_are_ignored()
    {
        var state = new StubState();
        var snapshot = JsonSerializer.SerializeToNode(state.GetConfiguration(null))!.AsObject();
        Assert.True(snapshot.ContainsKey("general"));
        Assert.True(snapshot.ContainsKey("buzzer"));

        Assert.True(JsonNode.DeepEquals(snapshot, JsonSerializer.SerializeToNode(state.SetConfiguration(new JsonArray()))));
        Assert.True(JsonNode.DeepEquals(snapshot, JsonSerializer.SerializeToNode(state.GetConfiguration(new JsonObject()))));
    }

    [Fact]
    public void Configuration_preserves_null_fields_but_omits_null_sections_from_selection()
    {
        var state = new StubState();
        state.SetConfiguration(JsonNode.Parse("""{"extra":{"mode":"test","level":2},"other":{"level":1}}"""));
        state.SetConfiguration(JsonNode.Parse("""{"extra":{"mode":null},"other":null}"""));

        var selection = JsonNode.Parse("""{"extra":[],"other":[]}""");
        AssertJson("""{"extra":{"mode":null,"level":2}}""", state.GetConfiguration(selection));

        state.SetConfiguration(JsonNode.Parse("""{"extra":"replacement"}"""));
        AssertJson("""{"extra":"replacement"}""", state.GetConfiguration(selection));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("{}")]
    [InlineData("""{"stop":null,"target":null}""")]
    public void Missing_options_preserve_alarm_state_and_start_sip_with_empty_target(string? payload)
    {
        var state = new StubState();
        var body = payload is null ? null : JsonNode.Parse(payload);

        AssertJson("""{"active":true,"cause":7}""", state.GetAlarmStatus(body));
        state.GetAlarmStatus(JsonNode.Parse("""{"stop":true}"""));
        AssertJson("""{"active":false,"cause":0}""", state.GetAlarmStatus(body));

        AssertJson("""{"success":true,"target":""}""", state.MakeSipCall(body));
        AssertJson("""{"status":200,"in_call":true}""", state.GetSipStatus());
        state.FinalizeSipCall();
        AssertJson("""{"status":200,"in_call":false}""", state.GetSipStatus());
    }

    private static void AssertJson(string expected, object response)
    {
        var actual = JsonSerializer.SerializeToNode(response);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(expected), actual), actual?.ToJsonString());
    }
}
