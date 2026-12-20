extern alias ControlIdDeviceStub;

using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using StubRequestStatistics = ControlIdDeviceStub::StubRequestStatistics;
using StubRuntimeState = ControlIdDeviceStub::StubRuntimeState;
using StubState = ControlIdDeviceStub::StubState;

namespace Integracao.ControlID.PoC.Tests.Tools;

public sealed class StubStateCoverageTests
{
    [Fact]
    public async Task Lost_session_response_preserves_the_effect_only_in_the_original_device_generation()
    {
        const string login = "/login.fcgi";
        const string logout = "/logout.fcgi";
        var runtime = new StubRuntimeState(true);
        bool Active() => JsonSerializer.SerializeToNode(runtime.CreateStatus())!["probe_session_active"]!.GetValue<bool>();
        var context = new DefaultHttpContext();
        runtime.ConfigureScenario("session-response-drop", endpoint: login);
        var arrival = runtime.BeginRequest(login, context.Request.Query);
        Assert.False(Active());
        Assert.Null(await ControlIdDeviceStub::StubScenarioResponder.TryCreateAsync(context, runtime, login));
        Assert.IsType<ControlIdDeviceStub::StubNetworkDropResult>(
            ControlIdDeviceStub::StubEndpointRouter.Route(context.Request, login, null, arrival));
        Assert.True(Active());

        context.Request.QueryString = new QueryString("?session=unrelated");
        var wrong = runtime.BeginRequest(logout, context.Request.Query);
        Assert.IsNotType<ControlIdDeviceStub::StubNetworkDropResult>(
            ControlIdDeviceStub::StubEndpointRouter.Route(context.Request, logout, null, wrong));
        Assert.True(Active());

        runtime.ConfigureScenario("session-response-drop", endpoint: logout);
        context.Request.QueryString = QueryString.Create("session", runtime.Device.Session);
        var valid = runtime.BeginRequest(logout, context.Request.Query);
        Assert.IsType<ControlIdDeviceStub::StubNetworkDropResult>(
            ControlIdDeviceStub::StubEndpointRouter.Route(context.Request, logout, null, valid));
        Assert.False(Active());

        runtime.Reset(1, null);
        ControlIdDeviceStub::StubEndpointRouter.Route(new DefaultHttpContext().Request, login, null, arrival);
        Assert.True(arrival.Device.ProbeSessionActive);
        Assert.False(Active());
    }

    [Fact]
    public void Strict_probe_checks_session_placement_and_encoding_without_retaining_query_values()
    {
        var runtime = new StubRuntimeState(true);
        var session = runtime.Device.Session;
        var encoded = Uri.EscapeDataString(session);
        var query = "?session=" + encoded;
        void Arrive(string path, string search)
        {
            var request = new DefaultHttpContext().Request;
            request.QueryString = new QueryString(search);
            runtime.RecordArrival(path, request.Query);
        }

        Arrive("/login.fcgi", "");
        Arrive("/system_information.fcgi", "");
        Arrive("/session_is_valid.fcgi", query);
        Arrive("/logout.fcgi", query);
        Arrive("/load_objects.fcgi", "?other=fixture");
        Assert.Equal(0L, Mismatches());

        Arrive("/login.fcgi", query);
        Arrive("/system_information.fcgi", query);
        Arrive("/session_is_valid.fcgi", "");
        Arrive("/logout.fcgi", "?SESSION=" + encoded);
        Arrive("/logout.fcgi", query + "&session=" + encoded);
        Arrive("/logout.fcgi", query + "&extra=private-marker");
        Arrive("/session_is_valid.fcgi", "?session=private-marker");
        Assert.Equal(7L, Mismatches());
        var status = JsonSerializer.Serialize(runtime.CreateStatus());
        Assert.DoesNotContain("private-marker", status);
        Assert.DoesNotContain(encoded, status);
        Assert.DoesNotContain(JsonEncodedText.Encode(session).ToString(), status);

        runtime.Reset(1, null);
        Assert.Equal(0L, Mismatches());
        Arrive("/logout.fcgi", query);
        Assert.Equal(1L, Mismatches());

        long Mismatches() => JsonSerializer.SerializeToNode(runtime.CreateStatus())!["probe_query_mismatches"]!.GetValue<long>();
    }

    [Theory]
    [InlineData(2, "idface", "size")]
    [InlineData(100, "missing", "name")]
    public void Rejected_reset_preserves_device_scenario_profile_and_statistics(int size, string profile, string parameter)
    {
        var runtime = new StubRuntimeState(true);
        runtime.Reset(1, "idbox");
        runtime.ConfigureScenario("slow", 5, "load_objects.fcgi");
        runtime.RecordArrival("/load_objects.fcgi").Record(TimeSpan.FromMilliseconds(4));
        var device = runtime.Device;
        var before = JsonSerializer.SerializeToNode(runtime.CreateStatus());

        Assert.Throws<ArgumentOutOfRangeException>(parameter, () => runtime.Reset(size, profile));

        Assert.Same(device, runtime.Device);
        Assert.True(JsonNode.DeepEquals(before, JsonSerializer.SerializeToNode(runtime.CreateStatus())));
    }

    [Fact]
    public void Arrival_sample_is_bounded_redacted_and_reset_independently_of_completion_order()
    {
        var runtime = new StubRuntimeState(true);
        runtime.RecordArrival("/login.fcgi");
        runtime.RecordArrival("/unrecognized-fixture");
        runtime.RecordArrival("/session_is_valid.fcgi");
        runtime.RecordArrival("/logout.fcgi").Record(TimeSpan.Zero);
        runtime.RecordArrival("/login.fcgi");
        var sample = JsonSerializer.SerializeToNode(runtime.CreateStatus())!;
        runtime.Reset(1, null);
        Assert.Equal(5L, sample["arrivals"]!.GetValue<long>());
        Assert.Equal(new[] { "/login.fcgi", "/other", "/session_is_valid.fcgi", "/logout.fcgi" },
            sample["first_routes"]!.AsArray().Select(route => route!.GetValue<string>()));
        Assert.Empty(JsonSerializer.SerializeToNode(runtime.CreateStatus())!["first_routes"]!.AsArray());
    }

    [Fact]
    public void Reset_between_arrival_and_dispatch_isolates_late_writes_and_statistics()
    {
        var runtime = new StubRuntimeState();
        runtime.ConfigureScenario("slow", 5);
        const string path = "/change_idcloud_code.fcgi";
        var arrival = runtime.BeginRequest(path);
        var originalCode = arrival.Device.IdCloudCode;
        runtime.Reset(1000, "idbox");
        ControlIdDeviceStub::StubEndpointRouter.Route(new DefaultHttpContext().Request, path, null, arrival);
        arrival.Statistics.Record(TimeSpan.FromMilliseconds(5));

        Assert.NotEqual(originalCode, arrival.Device.IdCloudCode);
        Assert.Equal(originalCode, runtime.Device.IdCloudCode);
        Assert.Equal(1, arrival.DatasetSize);
        Assert.Equal(1000, runtime.DatasetSize);
        Assert.NotEqual(arrival.Profile, runtime.Profile);
        Assert.Equal("slow", arrival.Scenario.Name);
        Assert.Equal("normal", runtime.Scenario.Name);
        Assert.Empty(JsonSerializer.SerializeToNode(runtime.CreateStatus())!["requests"]!.AsObject());
    }

    [Fact]
    public void Late_completion_does_not_change_the_next_scenarios_count_or_duration()
    {
        var runtime = new StubRuntimeState(true);
        var previous = runtime.RecordArrival("/login.fcgi");
        runtime.Reset(1, null);
        runtime.RecordArrival("/login.fcgi").Record(TimeSpan.FromMilliseconds(3));
        previous.Record(TimeSpan.FromSeconds(1));
        var status = JsonSerializer.SerializeToNode(runtime.CreateStatus())!;
        var login = status["requests"]!["/login.fcgi"]!;
        Assert.Equal(1L, login["count"]!.GetValue<long>());
        Assert.Equal(3d, login["max_ms"]!.GetValue<double>());
        Assert.Single(status["first_routes"]!.AsArray());
        Assert.Equal(1L, status["arrivals"]!.GetValue<long>());
    }

    [Fact]
    public void Successful_reset_discards_requests_and_faults_but_preserves_contract_mode()
    {
        var runtime = new StubRuntimeState(true);
        var device = runtime.Device;
        runtime.ConfigureScenario("timeout");
        runtime.RecordArrival("/login.fcgi").Record(TimeSpan.FromMilliseconds(12));
        runtime.RecordArrival(ControlIdDeviceStub::StubHosting.NormalizePath("/LOGIN.fcgi")).Record(TimeSpan.FromMilliseconds(-3));
        runtime.RecordArrival("/login.fcgi").Record(TimeSpan.FromMilliseconds(3));
        var before = JsonSerializer.SerializeToNode(runtime.CreateStatus())!;
        var counters = Assert.Single(before["requests"]!.AsObject()).Value!;
        Assert.Equal(3L, counters["count"]!.GetValue<long>());
        Assert.Equal(5d, counters["average_ms"]!.GetValue<double>());
        Assert.Equal(12d, counters["max_ms"]!.GetValue<double>());

        runtime.Reset(100, " IDBOX ");

        Assert.NotSame(device, runtime.Device);
        Assert.Equal("normal", runtime.Scenario.Name);
        Assert.Equal("idbox", runtime.Profile.Name);
        var after = JsonSerializer.SerializeToNode(runtime.CreateStatus())!;
        Assert.Equal("strict", after["contract_mode"]!.GetValue<string>());
        Assert.Empty(after["requests"]!.AsObject());
        Assert.Equal(100, after["dataset_size"]!.GetValue<int>());
    }

    [Fact]
    public void Empty_statistics_have_zero_duration()
    {
        var snapshot = JsonSerializer.SerializeToNode(new StubRequestStatistics().Snapshot())!;
        Assert.Equal(0L, snapshot["count"]!.GetValue<long>());
        Assert.Equal(0d, snapshot["average_ms"]!.GetValue<double>());
        Assert.Equal(0d, snapshot["max_ms"]!.GetValue<double>());
    }

    [Theory]
    [InlineData("user_groups", "user_id", "group_id")]
    [InlineData("portal_actions", "portal_id", "action_id")]
    [InlineData("portal_access_rules", "portal_id", "access_rule_id")]
    [InlineData("group_access_rules", "group_id", "access_rule_id")]
    [InlineData("scheduled_unlock_access_rules", "scheduled_unlock_id", "access_rule_id")]
    [InlineData("alarm_zone_time_zones", "alarm_zone_id", "time_zone_id")]
    [InlineData("access_rule_time_zones", "access_rule_id", "time_zone_id")]
    [InlineData("user_access_rules", "user_id", "access_rule_id")]
    [InlineData("area_access_rules", "area_id", "access_rule_id")]
    public void Composite_upsert_matches_both_keys_including_rows_inserted_in_same_batch(
        string table, string first, string second)
    {
        var state = new StubState();
        JsonObject Link(int left, int right, string marker) =>
            new() { [first] = left, [second] = right, ["marker"] = marker };
        var payload = new JsonObject
        {
            ["object"] = table,
            ["values"] = new JsonArray(Link(1, 2, "old"), Link(2, 2, "other"), Link(1, 2, "new"), Link(1, 1, "seed"))
        };

        var result = JsonSerializer.SerializeToNode(state.CreateOrModifyObjects(payload))!;

        Assert.Equal(4, result["changes"]!.GetValue<int>());
        var rows = Assert.IsType<JsonObject>(state.LoadObjects(new JsonObject { ["object"] = table }))[table]!;
        var expected = new JsonArray(Link(1, 1, "seed"), Link(1, 2, "new"), Link(2, 2, "other"));
        Assert.True(JsonNode.DeepEquals(expected, rows), table);
    }

    [Theory]
    [InlineData("user_roles", "user_id")]
    [InlineData("actions", "group_id")]
    [InlineData("alarm_zones", "zone")]
    [InlineData("contingency_card_access_rules", "access_rule_id")]
    [InlineData("custom_thresholds", "user_id")]
    public void Natural_key_upsert_does_not_generate_a_numeric_id(string table, string key)
    {
        var state = new StubState();
        var value = new JsonObject { [key] = 8, ["marker"] = "initial" };
        var command = new JsonObject { ["object"] = table, ["values"] = value };
        state.CreateOrModifyObjects(command);
        value["marker"] = "updated";
        state.CreateOrModifyObjects(command);

        var query = new JsonObject
        {
            ["object"] = table,
            ["fields"] = new JsonArray(key, "id", "marker"),
            ["order"] = new JsonArray(key)
        };
        var rows = Assert.IsType<JsonObject>(state.LoadObjects(query))[table]!.AsArray();
        Assert.Collection(rows,
            seed =>
            {
                Assert.Equal(1, seed![key]!.GetValue<int>());
                Assert.False(seed!.AsObject().ContainsKey("marker"));
            },
            updated =>
            {
                Assert.Equal(8, updated![key]!.GetValue<int>());
                Assert.Equal("updated", updated!["marker"]!.GetValue<string>());
                Assert.False(updated!.AsObject().ContainsKey("id"));
            });
    }

    [Fact]
    public void Numeric_upsert_generates_identity_and_merges_without_dropping_fields()
    {
        var state = new StubState();
        state.CreateOrModifyObjects(JsonNode.Parse("""
            {"object":"sample","values":[{"name":"original","enabled":true},{"id":1,"name":"updated"},{"id":9}]}
            """));

        AssertRows(state, """{"object":"sample"}""", """{"sample":[{"id":1,"name":"updated","enabled":true},{"id":9}]}""");
    }

    [Fact]
    public void Missing_predicate_or_values_and_unmatched_filters_leave_rows_intact()
    {
        var state = new StubState();
        var create = JsonNode.Parse("""{"object":"sample","values":{"name":"before"}}""")!;
        state.CreateObjects(create);
        create["values"]!["name"] = "changed outside";
        state.ModifyObjects(JsonNode.Parse("""{"object":"sample","values":{"name":"all"}}"""));
        state.ModifyObjects(JsonNode.Parse("""{"object":"sample","where":{"sample":{"id":1}}}"""));
        state.ModifyObjects(JsonNode.Parse("""{"object":"sample","where":{"sample":{"id":2}},"values":{"name":"wrong"}}"""));
        state.DestroyObjects(JsonNode.Parse("""{"object":"sample"}"""));

        AssertRows(state, """{"object":"sample"}""", """{"sample":[{"id":1,"name":"before"}]}""");
    }

    [Fact]
    public void Log_alias_shares_updates_and_deletions_with_access_logs()
    {
        var state = new StubState();
        state.CreateObjects(JsonNode.Parse("""{"object":"logs","values":[{"event":5},{"event":6}]}"""));
        state.ModifyObjects(JsonNode.Parse("""{"object":"logs","where":{"logs":{"id":2}},"values":{"event":8}}"""));
        state.DestroyObjects(JsonNode.Parse("""{"object":"logs","where":{"logs":{"event":7}}}"""));

        AssertRows(state, """{"object":"access_logs","fields":["id","event"]}""",
            """{"access_logs":[{"id":2,"event":8},{"id":3,"event":6}]}""");
        AssertRows(state, """{"object":"logs","offset":"1","limit":"1","fields":["id"]}""", """{"logs":[{"id":3}]}""");
    }

    [Fact]
    public void Configuration_merges_existing_sections_and_detaches_new_sections_from_input()
    {
        var state = new StubState();
        var patch = JsonNode.Parse("""{"general":{"show_logo":"0"},"extra":{"mode":"test"}}""")!;
        state.SetConfiguration(patch);
        patch["extra"]!["mode"] = "external";
        patch["general"]!["show_logo"] = "1";

        var selection = JsonNode.Parse("""{"general":[],"extra":[],"missing":[]}""");
        var result = JsonSerializer.SerializeToNode(state.GetConfiguration(selection))!.AsObject();

        Assert.Equal("0", result["general"]!["show_logo"]!.GetValue<string>());
        Assert.Equal("1", result["general"]!["beep_enabled"]!.GetValue<string>());
        Assert.Equal("test", result["extra"]!["mode"]!.GetValue<string>());
        Assert.False(result.ContainsKey("missing"));
        Assert.False(result.ContainsKey("ntp"));
    }

    private static void AssertRows(StubState state, string query, string expected)
    {
        var actual = Assert.IsType<JsonObject>(state.LoadObjects(JsonNode.Parse(query)));
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(expected), actual), actual.ToJsonString());
    }
}
