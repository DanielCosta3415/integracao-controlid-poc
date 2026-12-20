extern alias ControlIdDeviceStub;

using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using StubEndpointRouter = ControlIdDeviceStub::StubEndpointRouter;
using StubRuntimeState = ControlIdDeviceStub::StubRuntimeState;

namespace Integracao.ControlID.PoC.Tests.Tools;

public sealed class StubRouterJourneyTests
{
    private readonly StubRuntimeState _runtime = new();

    [Fact]
    public void Strict_session_rotation_rejects_stale_and_ambiguous_queries_without_ending_the_current_session()
    {
        var runtime = new StubRuntimeState(true);
        JsonNode Post(string path, QueryString query = default)
        {
            var request = new DefaultHttpContext().Request;
            request.Method = HttpMethods.Post;
            request.QueryString = query;
            var result = StubEndpointRouter.Route(request, path, null, runtime.BeginRequest(path, request.Query));
            return JsonSerializer.SerializeToNode(Assert.IsAssignableFrom<IValueHttpResult>(result).Value)!;
        }

        bool Valid(QueryString query) => Post("/session_is_valid.fcgi", query)["session_is_valid"]!.GetValue<bool>();
        string Login() => Post("/login.fcgi")["session"]!.GetValue<string>();

        Assert.False(Valid(QueryString.Create("session", runtime.Device.Session)));
        var first = Login();
        var previous = QueryString.Create("session", first);
        Assert.True(Valid(previous));
        var second = Login();
        Assert.False(first == second);
        var current = QueryString.Create("session", second);
        foreach (var invalid in new[]
        {
            previous, QueryString.Empty, QueryString.Create("SESSION", second),
            current.Add(current), current.Add("other", "fixture")
        })
        {
            Assert.False(Valid(invalid));
            Post("/logout.fcgi", invalid);
            Assert.True(Valid(current));
        }

        Post("/logout.fcgi", current);
        Assert.False(Valid(current));
        Assert.False(runtime.Device.ProbeSessionActive);
        Assert.True(Json("/session_is_valid.fcgi")["session_is_valid"]!.GetValue<bool>());
    }

    [Fact]
    public void Group_mutations_are_visible_to_filtered_reads()
    {
        const string query = """{"object":"groups","where":{"groups":{"id":42}}}""";
        var created = Json("/create_or_modify_objects.fcgi", """
            {"object":"groups","values":[{"id":42,"name":"Initial"}]}
            """);
        Assert.Equal(1, created["changes"]!.GetValue<int>());
        Assert.Equal("Initial", Assert.Single(Json("/load_objects.fcgi", query)["groups"]!.AsArray())!["name"]!.GetValue<string>());

        var modified = Json("/modify_objects.fcgi", """
            {"object":"groups","where":{"groups":{"id":42}},"values":{"name":"Updated"}}
            """);
        Assert.True(modified["success"]!.GetValue<bool>());
        Assert.Equal("Updated", Assert.Single(Json("/load_objects.fcgi", query)["groups"]!.AsArray())!["name"]!.GetValue<string>());

        Assert.True(Json("/destroy_objects.fcgi", query)["success"]!.GetValue<bool>());
        Assert.Empty(Json("/load_objects.fcgi", query)["groups"]!.AsArray());
        Assert.NotEmpty(Json("/load_objects.fcgi", """{"object":"groups"}""")["groups"]!.AsArray());
    }

    [Fact]
    public void Partial_configuration_update_preserves_siblings_and_selective_read_omits_other_sections()
    {
        var updated = Json("/set_configuration.fcgi", """{"general":{"show_logo":"0"}}""");
        var selected = Json("/get_configuration.fcgi", """{"general":[]}""");
        Assert.Single(selected.AsObject());
        Assert.True(JsonNode.DeepEquals(updated["general"], selected["general"]));
        Assert.Equal("0", selected["general"]!["show_logo"]!.GetValue<string>());
        Assert.Equal("1", selected["general"]!["beep_enabled"]!.GetValue<string>());
    }

    [Fact]
    public void Cloud_code_rotation_is_visible_in_system_information()
    {
        var before = Json("/system_information.fcgi")["iDCloud_code"]!.GetValue<string>();
        Assert.True(Json("/change_idcloud_code.fcgi")["success"]!.GetValue<bool>());
        var after = Json("/system_information.fcgi")["iDCloud_code"]!.GetValue<string>();
        Assert.NotEqual(before, after);
        Assert.Equal(_runtime.Device.IdCloudCode, after);
    }

    [Fact]
    public void Image_inventory_aliases_reflect_dataset_and_match_first_image()
    {
        _runtime.Reset(100, null);
        var inventory = Json("/user_list_images.fcgi");
        Assert.True(JsonNode.DeepEquals(inventory, Json("/user_list_images")));
        Assert.Equal(Enumerable.Range(1, 100), inventory["user_ids"]!.AsArray().Select(id => id!.GetValue<int>()));
        var first = inventory["image_info"]![0]!;
        var image = Assert.Single(Json("/user_get_image_list.fcgi")["user_images"]!.AsArray())!;
        Assert.True(JsonNode.DeepEquals(first["user_id"], image["id"]));
        Assert.True(JsonNode.DeepEquals(first["timestamp"], image["timestamp"]));
        Assert.Equal(_runtime.Device.PngBytes, Convert.FromBase64String(image["image"]!.GetValue<string>()));
    }

    [Fact]
    public void Single_and_batch_image_results_agree_with_quality_test()
    {
        var preview = Json("/user_test_image.fcgi");
        var single = Json("/user_set_image.fcgi");
        var batch = Assert.Single(Json("/user_set_image_list.fcgi")["results"]!.AsArray());
        Assert.True(preview["success"]!.GetValue<bool>());
        Assert.Equal(950, preview["scores"]!["sharpness_quality"]!.GetValue<int>());
        Assert.True(single["success"]!.GetValue<bool>());
        Assert.Equal(1, single["user_id"]!.GetValue<int>());
        Assert.True(JsonNode.DeepEquals(preview["scores"], single["scores"]));
        Assert.True(JsonNode.DeepEquals(single, batch));
    }

    [Theory]
    [InlineData("/logout.fcgi", """{}""")]
    [InlineData("/user_destroy_image.fcgi", """{}""")]
    [InlineData("/logo_destroy.fcgi", """{}""")]
    [InlineData("/set_network_interlock.fcgi", """{"success":true}""")]
    [InlineData("/message_to_screen.fcgi", """{"success":true}""")]
    [InlineData("/buzzer_buzz.fcgi", """{"success":true}""")]
    [InlineData("/remote_led_control.fcgi", """{"success":true}""")]
    [InlineData("/set_pjsip_audio_message.fcgi", """{"success":true}""")]
    [InlineData("/set_audio_access_message.fcgi", """{"success":true}""")]
    [InlineData("/logo_change.fcgi", """{"success":true}""")]
    [InlineData("/send_video.fcgi", """{"success":true}""")]
    [InlineData("/set_custom_video.fcgi", """{"success":true}""")]
    [InlineData("/remove_custom_video.fcgi", """{"success":true}""")]
    [InlineData("/change_login.fcgi", """{"success":true}""")]
    [InlineData("/set_system_time.fcgi", """{"success":true}""")]
    [InlineData("/reset_to_factory_default.fcgi", """{"success":true}""")]
    [InlineData("/reboot.fcgi", """{"success":true}""")]
    [InlineData("/reboot_recovery.fcgi", """{"success":true}""")]
    [InlineData("/delete_admins.fcgi", """{"success":true}""")]
    [InlineData("/set_system_network.fcgi", """{"success":true}""")]
    [InlineData("/ssl_certificate_change.fcgi", """{"success":true}""")]
    [InlineData("/set_vpn_information.fcgi", """{"success":true}""")]
    [InlineData("/set_vpn_file.fcgi", """{"success":true}""")]
    [InlineData("/reread_leds_settings.fcgi", """{"success":true}""")]
    [InlineData("/user_hash_password.fcgi", """{"password":"stub-hash","salt":"stub-salt"}""")]
    [InlineData("/connection_test.fcgi", """{"success":true,"host":"127.0.0.1","port":80}""")]
    [InlineData("/ping_test.fcgi", """{"success":true,"host":"127.0.0.1","latency_ms":1}""")]
    [InlineData("/nslookup_test.fcgi", """{"success":true,"host":"localhost","addresses":["127.0.0.1"]}""")]
    [InlineData("/remote_user_authorization.fcgi", """{"success":true,"authorized":true}""")]
    [InlineData("/execute_actions.fcgi", """{"success":true,"executed":true}""")]
    [InlineData("/remote_enroll.fcgi", """{"success":true,"started":true}""")]
    [InlineData("/cancel_remote_enroll.fcgi", """{"success":true,"cancelled":true}""")]
    [InlineData("/upgrade_ten_thousand_face_templates.fcgi", """{"success":true,"upgraded":"pro"}""")]
    [InlineData("/idflex_upgrade_enterprise.fcgi", """{"success":true,"upgraded":"enterprise"}""")]
    [InlineData("/get_vpn_information.fcgi", """{"enabled":true,"login_enabled":true,"login":"Admin"}""")]
    [InlineData("/get_vpn_status.fcgi", """{"connected":true,"status":"connected"}""")]
    [InlineData("/has_vpn_file.fcgi", """{"has_vpn_file":true}""")]
    [InlineData("/is_valid_biometry.fcgi", """{"success":true,"score":1000}""")]
    public void Modeled_operations_return_their_own_payload_instead_of_echo(string path, string expected)
    {
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(expected), Json(path)), path);
    }

    [Theory]
    [InlineData("/report_generate.fcgi", "stub-report.txt", "text/plain", "Name (User);Id (User)\nAda Lovelace;1\n")]
    [InlineData("/export_afd.fcgi", "AFD1900001.txt", "text/plain", "0000000000000000000000000000000000000000000000000000000000000001\n")]
    [InlineData("/export_audit_logs.fcgi", "audit-logs.txt", "text/plain", "2026-04-13 10:00:00|config|Configuration changed\n")]
    [InlineData("/get_vpn_file.fcgi", "client.conf", "application/octet-stream", "client\nproto udp\nremote 127.0.0.1 1194\n")]
    public void Downloads_preserve_file_metadata_and_record_boundaries(string path, string name, string mediaType, string expected)
    {
        var file = Assert.IsType<FileContentHttpResult>(Route(path, null));
        Assert.Equal(name, file.FileDownloadName);
        Assert.Equal(mediaType, file.ContentType);
        Assert.Equal(expected, Encoding.UTF8.GetString(file.FileContents.Span));
    }

    private JsonNode Json(string path, string? body = null)
    {
        var result = Assert.IsAssignableFrom<IValueHttpResult>(Route(path, body));
        return JsonSerializer.SerializeToNode(result.Value)!;
    }

    private IResult Route(string path, string? body)
    {
        var request = new DefaultHttpContext().Request;
        request.Method = HttpMethods.Post;
        return StubEndpointRouter.Route(request, path, body is null ? null : JsonNode.Parse(body), _runtime.BeginRequest(path, request.Query));
    }
}
