using System.Net;
using System.Text.Json;
using Integracao.ControlID.PoC.Controllers;
using Integracao.ControlID.PoC.ViewModels.Config;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using static Integracao.ControlID.PoC.Tests.GuardianApi.DeviceScenario;

namespace Integracao.ControlID.PoC.Tests.GuardianApi;

public class ConfigCoverageTests
{
    private const string Rejection = """{"detail":"device-private-marker"}""";

    private static ConfigController CreateController(DeviceScenario scenario) =>
        scenario.Attach(new ConfigController(scenario.Api, NullLogger<ConfigController>.Instance));

    private static void AssertSafeError(string message)
    {
        Assert.NotEmpty(message);
        Assert.DoesNotContain("device-private-marker", message);
    }

    [Fact]
    public void Opening_forms_prepares_inputs_without_contacting_the_device()
    {
        var scenario = new DeviceScenario();
        var controller = CreateController(scenario);
        var editor = Model<ConfigEditViewModel>(controller.Create());
        Assert.Null(editor.Id);
        Assert.Empty(editor.Value);
        var diagnostics = Model<ConfigDiagnosticsViewModel>(controller.Diagnostics());
        Assert.InRange(diagnostics.ConnectionPort, 1, 65535);
        Assert.Empty(diagnostics.ErrorMessage);
        var official = Model<ConfigOfficialViewModel>(controller.Official());
        using var read = JsonDocument.Parse(official.GetPayload);
        using var write = JsonDocument.Parse(official.SetPayload);
        Assert.Equal(JsonValueKind.Array, read.RootElement.GetProperty("general").ValueKind);
        Assert.Equal(JsonValueKind.Object, write.RootElement.GetProperty("general").ValueKind);
        Assert.Empty(scenario.Handler.Requests);
    }

    [Fact]
    public async Task Missing_id_blocks_all_single_record_views_before_lookup()
    {
        var scenario = new DeviceScenario();
        var controller = CreateController(scenario);
        Assert.IsType<NotFoundResult>(await controller.Details(null));
        Assert.IsType<NotFoundResult>(await controller.Edit(null));
        Assert.IsType<NotFoundResult>(await controller.Delete((long?)null));
        Assert.Empty(scenario.Handler.Requests);
    }

    [Fact]
    public async Task Details_and_delete_confirmation_select_only_the_requested_record()
    {
        const string response = """
            {"config_groups":[
              {"id":9,"group":"general","key":"relay1_timeout","value":"500"},
              {"id":12,"group":"general","key":"beep_enabled","value":"1"}
            ]}
            """;
        var scenario = new DeviceScenario();
        scenario.Handler.EnqueueJson(response);
        scenario.Handler.EnqueueJson(response);
        var controller = CreateController(scenario);
        var detail = Model<ConfigViewModel>(await controller.Details(12));
        Assert.Equal(12L, detail.Id);
        Assert.Equal("general", detail.Group);
        Assert.Equal("beep_enabled", detail.Key);
        Assert.Equal("1", detail.Value);
        var confirmation = Model<ConfigDeleteViewModel>(await controller.Delete((long?)12));
        Assert.Equal(detail.Id, confirmation.Id);
        Assert.Equal(detail.Group, confirmation.Group);
        Assert.Equal(detail.Key, confirmation.Key);
        Assert.Collection(scenario.Handler.Requests,
            request => AssertLookup(request.Url, request.Body),
            request => AssertLookup(request.Url, request.Body));

        static void AssertLookup(string url, string body)
        {
            Assert.Equal("/load_objects.fcgi", new Uri(url).AbsolutePath);
            using var json = JsonDocument.Parse(body);
            Assert.Equal("config_groups", json.RootElement.GetProperty("object").GetString());
            Assert.Equal(12L, json.RootElement.GetProperty("where").GetProperty("config_groups").GetProperty("id").GetInt64());
        }
    }

    [Theory]
    [InlineData("""{"config_groups":[{"id":9},{"key":"beep_enabled"}]}""", HttpStatusCode.OK)]
    [InlineData(Rejection, HttpStatusCode.BadRequest)]
    public async Task Missing_or_rejected_record_never_opens_a_view(string response, HttpStatusCode status)
    {
        var scenario = new DeviceScenario();
        scenario.Handler.Respond = _ => (status, response);
        var controller = CreateController(scenario);
        Assert.IsType<NotFoundResult>(await controller.Details(12));
        Assert.IsType<NotFoundResult>(await controller.Edit(12));
        Assert.IsType<NotFoundResult>(await controller.Delete((long?)12));
        Assert.Equal(3, scenario.Handler.Requests.Count);
        Assert.All(scenario.Handler.Requests, request =>
            Assert.Equal("/load_objects.fcgi", new Uri(request.Url).AbsolutePath));
    }

    [Theory]
    [InlineData("", false)]
    [InlineData("{}", false)]
    [InlineData("""{"config_groups":null}""", false)]
    [InlineData("""{"config_groups":[]}""", true)]
    public async Task Only_confirmed_empty_config_groups_are_successful(string response, bool confirmed)
    {
        var scenario = new DeviceScenario();
        scenario.Handler.EnqueueJson(response);
        var list = Model<ConfigListViewModel>(await CreateController(scenario).Index());
        Assert.Empty(list.Configs);
        if (confirmed)
            Assert.Empty(list.ErrorMessage);
        else
            Assert.Contains("Consulta indisponível", list.ErrorMessage);
        Assert.Single(scenario.Handler.Requests);
    }

    [Theory]
    [InlineData(Rejection, HttpStatusCode.BadRequest)]
    [InlineData("""{"config_groups":[{"id":12},{"id":"device-private-marker"}]}""", HttpStatusCode.OK)]
    public async Task Failed_read_returns_safe_error_without_partial_rows(string response, HttpStatusCode status)
    {
        var scenario = new DeviceScenario();
        scenario.Handler.EnqueueJson(response, status);
        var list = Model<ConfigListViewModel>(await CreateController(scenario).Index());
        Assert.Empty(list.Configs);
        AssertSafeError(list.ErrorMessage);
        Assert.Single(scenario.Handler.Requests);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Official_forms_keep_active_validation_errors_and_hide_device_rejections(bool write)
    {
        var scenario = new DeviceScenario();
        var controller = CreateController(scenario);
        var input = new ConfigOfficialViewModel();
        var field = write ? nameof(input.SetPayload) : nameof(input.GetPayload);
        controller.ModelState.AddModelError(field, "Invalid payload");
        var invalid = write ? await controller.SetOfficial(input) : await controller.GetOfficial(input);
        Assert.Same(input, Model<ConfigOfficialViewModel>(invalid));
        Assert.Single(controller.ModelState[field]!.Errors);
        Assert.Empty(scenario.Handler.Requests);

        controller.ModelState.Clear();
        scenario.Handler.EnqueueJson(Rejection, HttpStatusCode.BadRequest);
        var rejected = write ? await controller.SetOfficial(input) : await controller.GetOfficial(input);
        Assert.Same(input, Model<ConfigOfficialViewModel>(rejected));
        AssertSafeError(input.ErrorMessage);
        Assert.Empty(input.GetResponseJson);
        Assert.Empty(input.SetResponseJson);
        var request = Assert.Single(scenario.Handler.Requests);
        Assert.Equal(write ? "/set_configuration.fcgi" : "/get_configuration.fcgi", new Uri(request.Url).AbsolutePath);
        using var expected = JsonDocument.Parse(write ? input.SetPayload : input.GetPayload);
        using var actual = JsonDocument.Parse(request.Body);
        Assert.True(JsonElement.DeepEquals(expected.RootElement, actual.RootElement));
    }

    private static ConfigDiagnosticsViewModel DiagnosticsInput() => new()
    {
        ConnectionHost = "tcp.invalid",
        ConnectionPort = 443,
        PingHost = "192.0.2.8",
        NslookupHost = "reader.invalid"
    };

    [Theory]
    [InlineData(true, "/ping_test.fcgi")]
    [InlineData(false, "/nslookup_test.fcgi")]
    public async Task Host_diagnostics_validate_and_send_only_the_active_host(bool ping, string path)
    {
        var scenario = new DeviceScenario();
        var controller = CreateController(scenario);
        var input = DiagnosticsInput();
        var active = ping ? nameof(input.PingHost) : nameof(input.NslookupHost);
        controller.ModelState.AddModelError(active, "Invalid host");
        var invalid = ping ? await controller.PingTest(input) : await controller.NslookupTest(input);
        Assert.Same(input, Model<ConfigDiagnosticsViewModel>(invalid));
        Assert.Single(controller.ModelState[active]!.Errors);
        Assert.Empty(scenario.Handler.Requests);

        controller.ModelState.Clear();
        controller.ModelState.AddModelError(nameof(input.ConnectionHost), "Inactive");
        controller.ModelState.AddModelError(nameof(input.ConnectionPort), "Inactive");
        controller.ModelState.AddModelError(ping ? nameof(input.NslookupHost) : nameof(input.PingHost), "Inactive");
        scenario.Handler.EnqueueJson(ping ? """{"reachable":true}""" : """{"address":"192.0.2.8"}""");
        var result = ping ? await controller.PingTest(input) : await controller.NslookupTest(input);
        Assert.Equal("Diagnostics", Assert.IsType<ViewResult>(result).ViewName);
        Assert.Same(input, Model<ConfigDiagnosticsViewModel>(result));
        Assert.Empty(input.ErrorMessage);
        var request = Assert.Single(scenario.Handler.Requests);
        Assert.Equal("POST", request.Method);
        Assert.Equal(path, new Uri(request.Url).AbsolutePath);
        using var payload = JsonDocument.Parse(request.Body);
        var host = Assert.Single(payload.RootElement.EnumerateObject());
        Assert.Equal("host", host.Name);
        Assert.Equal(ping ? input.PingHost : input.NslookupHost, host.Value.GetString());
        Assert.Empty(input.ConnectionResultJson);
        Assert.Empty(ping ? input.NslookupResultJson : input.PingResultJson);
        using var response = JsonDocument.Parse(ping ? input.PingResultJson : input.NslookupResultJson);
        if (ping)
            Assert.True(response.RootElement.GetProperty("reachable").GetBoolean());
        else
            Assert.Equal("192.0.2.8", response.RootElement.GetProperty("address").GetString());
    }

    [Fact]
    public async Task Ping_preserves_plain_text_when_the_device_returns_no_json_document()
    {
        var scenario = new DeviceScenario();
        const string output = "3 packets transmitted, 3 received";
        scenario.Handler.EnqueueResponse(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(output) });
        var result = Model<ConfigDiagnosticsViewModel>(await CreateController(scenario).PingTest(DiagnosticsInput()));
        Assert.Equal(output, result.PingResultJson);
        Assert.Empty(result.ErrorMessage);
    }

    [Theory]
    [InlineData("/connection_test.fcgi")]
    [InlineData("/ping_test.fcgi")]
    [InlineData("/nslookup_test.fcgi")]
    public async Task Rejected_diagnostic_never_presents_error_payload_as_output(string path)
    {
        var scenario = new DeviceScenario();
        scenario.Handler.EnqueueJson(Rejection, HttpStatusCode.BadRequest);
        var controller = CreateController(scenario);
        var input = DiagnosticsInput();
        var result = path switch
        {
            "/connection_test.fcgi" => await controller.ConnectionTest(input),
            "/ping_test.fcgi" => await controller.PingTest(input),
            _ => await controller.NslookupTest(input)
        };
        Assert.Equal("Diagnostics", Assert.IsType<ViewResult>(result).ViewName);
        Assert.Same(input, Model<ConfigDiagnosticsViewModel>(result));
        Assert.Equal(path, new Uri(Assert.Single(scenario.Handler.Requests).Url).AbsolutePath);
        AssertSafeError(input.ErrorMessage);
        Assert.Empty(input.ConnectionResultJson);
        Assert.Empty(input.PingResultJson);
        Assert.Empty(input.NslookupResultJson);
    }
}
