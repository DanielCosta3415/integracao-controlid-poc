using System.Net;
using System.Text.Json;
using Integracao.ControlID.PoC.Controllers;
using Integracao.ControlID.PoC.ViewModels.Config;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using static Integracao.ControlID.PoC.Tests.GuardianApi.DeviceScenario;

namespace Integracao.ControlID.PoC.Tests.GuardianApi;

public class ConfigFlowTests
{
    private static ConfigController CreateController(DeviceScenario scenario) =>
        scenario.Attach(new ConfigController(scenario.Api, NullLogger<ConfigController>.Instance));

    [Fact]
    public async Task Missing_session_blocks_reads_diagnostics_and_mutations()
    {
        var scenario = new DeviceScenario();
        scenario.Api.ClearDeviceSession();
        var controller = CreateController(scenario);
        Assert.NotEmpty(Model<ConfigListViewModel>(await controller.Index()).ErrorMessage);
        Assert.IsType<NotFoundResult>(await controller.Details(7));
        Assert.IsType<NotFoundResult>(await controller.Edit(7));
        Assert.IsType<NotFoundResult>(await controller.Delete((long?)7));
        Assert.NotEmpty(Model<ConfigDiagnosticsViewModel>(await controller.ConnectionTest(new())).ErrorMessage);
        Assert.NotEmpty(Model<ConfigDiagnosticsViewModel>(await controller.PingTest(new())).ErrorMessage);
        Assert.NotEmpty(Model<ConfigDiagnosticsViewModel>(await controller.NslookupTest(new())).ErrorMessage);
        Assert.NotEmpty(Model<ConfigOfficialViewModel>(await controller.GetOfficial(new())).ErrorMessage);
        Assert.NotEmpty(Model<ConfigOfficialViewModel>(await controller.SetOfficial(new())).ErrorMessage);
        var input = new ConfigEditViewModel { Id = 7, Group = "general", Key = "beep_enabled", Value = "1" };
        Assert.Same(input, Model<ConfigEditViewModel>(await controller.Create(input)));
        Assert.False(controller.ModelState.IsValid);
        controller.ModelState.Clear();
        Assert.Same(input, Model<ConfigEditViewModel>(await controller.Edit(7, input)));
        Assert.False(controller.ModelState.IsValid);
        Assert.Equal("Index", Assert.IsType<RedirectToActionResult>(await controller.Delete(7L)).ActionName);
        Assert.Equal("danger", controller.TempData["StatusType"]);
        Assert.Empty(scenario.Handler.Requests);
    }

    [Fact]
    public async Task Invalid_form_or_conflicting_identity_never_sends_a_write()
    {
        var scenario = new DeviceScenario();
        var controller = CreateController(scenario);
        var input = new ConfigEditViewModel { Id = 7 };
        Assert.IsType<NotFoundResult>(await controller.Edit(8, input));
        controller.ModelState.AddModelError(nameof(input.Key), "Required");
        Assert.Same(input, Model<ConfigEditViewModel>(await controller.Create(input)));
        Assert.Same(input, Model<ConfigEditViewModel>(await controller.Edit(7, input)));
        Assert.Empty(scenario.Handler.Requests);
    }

    [Fact]
    public async Task List_and_editor_map_config_groups_and_only_editor_filters_by_id()
    {
        var scenario = new DeviceScenario();
        const string response = """{"config_groups":[{"id":7,"group":"general","key":"beep_enabled","value":"0"}]}""";
        scenario.Handler.EnqueueJson(response);
        scenario.Handler.EnqueueJson(response);
        var controller = CreateController(scenario);
        var row = Assert.Single(Model<ConfigListViewModel>(await controller.Index()).Configs);
        Assert.Equal(7, row.Id);
        var editor = Model<ConfigEditViewModel>(await controller.Edit(7));
        Assert.Equal(7L, editor.Id);
        Assert.Equal("general", editor.Group);
        Assert.Equal("beep_enabled", editor.Key);
        Assert.Equal("0", editor.Value);
        Assert.Collection(scenario.Handler.Requests,
            r => Assert.Equal("/load_objects.fcgi", new Uri(r.Url).AbsolutePath),
            r => Assert.Equal("/load_objects.fcgi", new Uri(r.Url).AbsolutePath));
        using var list = JsonDocument.Parse(scenario.Handler.Requests[0].Body);
        Assert.Equal("config_groups", list.RootElement.GetProperty("object").GetString());
        Assert.False(list.RootElement.TryGetProperty("where", out _));
        using var single = JsonDocument.Parse(scenario.Handler.Requests[1].Body);
        Assert.Equal(7, single.RootElement.GetProperty("where").GetProperty("config_groups").GetProperty("id").GetInt64());
    }

    [Theory]
    [InlineData("create", "/create_objects.fcgi", HttpStatusCode.OK)]
    [InlineData("edit", "/modify_objects.fcgi", HttpStatusCode.OK)]
    [InlineData("delete", "/destroy_objects.fcgi", HttpStatusCode.OK)]
    [InlineData("create", "/create_objects.fcgi", HttpStatusCode.BadRequest)]
    [InlineData("edit", "/modify_objects.fcgi", HttpStatusCode.BadRequest)]
    [InlineData("delete", "/destroy_objects.fcgi", HttpStatusCode.BadRequest)]
    public async Task Writes_scope_payload_and_surface_rejections(string operation, string path, HttpStatusCode status)
    {
        var scenario = new DeviceScenario();
        scenario.Handler.EnqueueJson("""{"detail":"internal-marker"}""", status);
        var controller = CreateController(scenario);
        var input = new ConfigEditViewModel { Group = "general", Key = "beep_enabled", Value = "1" };
        if (operation == "edit")
            input.Id = 7;

        var result = operation switch
        {
            "create" => await controller.Create(input),
            "edit" => await controller.Edit(7, input),
            _ => await controller.Delete(7L)
        };
        var request = Assert.Single(scenario.Handler.Requests);
        Assert.Equal("POST", request.Method);
        Assert.Equal(path, new Uri(request.Url).AbsolutePath);
        using var json = JsonDocument.Parse(request.Body);
        var body = json.RootElement;
        Assert.Equal("config_groups", body.GetProperty("object").GetString());
        if (operation != "create")
            Assert.Equal(7, body.GetProperty("where").GetProperty("config_groups").GetProperty("id").GetInt64());
        else
            Assert.False(body.TryGetProperty("where", out _));
        if (operation != "delete")
        {
            var values = body.GetProperty("values");
            var record = operation == "create" ? Assert.Single(values.EnumerateArray()) : values;
            Assert.Equal("general", record.GetProperty("group").GetString());
            Assert.Equal("beep_enabled", record.GetProperty("key").GetString());
            Assert.Equal("1", record.GetProperty("value").GetString());
        }
        else
        {
            Assert.False(body.TryGetProperty("values", out _));
        }

        if (status == HttpStatusCode.OK || operation == "delete")
        {
            Assert.Equal("Index", Assert.IsType<RedirectToActionResult>(result).ActionName);
            Assert.Equal(status == HttpStatusCode.OK ? "success" : "danger", controller.TempData["StatusType"]);
            Assert.DoesNotContain("internal-marker", Assert.IsType<string>(controller.TempData["StatusMessage"]));
        }
        else
        {
            Assert.Same(input, Model<ConfigEditViewModel>(result));
            var error = Assert.Single(controller.ModelState[string.Empty]!.Errors);
            Assert.NotEmpty(error.ErrorMessage);
            Assert.DoesNotContain("internal-marker", error.ErrorMessage);
            Assert.Null(controller.TempData["StatusType"]);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Invalid_official_json_is_rejected_locally(bool write)
    {
        var scenario = new DeviceScenario();
        var controller = CreateController(scenario);
        var input = new ConfigOfficialViewModel { GetPayload = "{", SetPayload = " " };
        var result = write ? await controller.SetOfficial(input) : await controller.GetOfficial(input);
        Assert.Same(input, Model<ConfigOfficialViewModel>(result));
        Assert.NotEmpty(input.ErrorMessage);
        Assert.Empty(input.GetResponseJson);
        Assert.Empty(input.SetResponseJson);
        Assert.Empty(scenario.Handler.Requests);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Official_forms_validate_and_submit_only_active_payload(bool write)
    {
        var scenario = new DeviceScenario();
        scenario.Handler.EnqueueJson("""{"confirmed":true}""");
        var controller = CreateController(scenario);
        var input = new ConfigOfficialViewModel
        {
            GetPayload = """{"general":["beep_enabled"]}""",
            SetPayload = """{"general":{"beep_enabled":"0"}}"""
        };
        controller.ModelState.AddModelError(write ? nameof(input.GetPayload) : nameof(input.SetPayload), "Inactive");
        var result = write ? await controller.SetOfficial(input) : await controller.GetOfficial(input);
        var view = Assert.IsType<ViewResult>(result);
        Assert.Equal("Official", view.ViewName);
        Assert.Same(input, view.Model);
        Assert.Empty(input.ErrorMessage);
        var request = Assert.Single(scenario.Handler.Requests);
        Assert.Equal(write ? "/set_configuration.fcgi" : "/get_configuration.fcgi", new Uri(request.Url).AbsolutePath);
        using var expected = JsonDocument.Parse(write ? input.SetPayload : input.GetPayload);
        using var actual = JsonDocument.Parse(request.Body);
        Assert.True(JsonElement.DeepEquals(expected.RootElement, actual.RootElement));
        Assert.Empty(write ? input.GetResponseJson : input.SetResponseJson);
        using var response = JsonDocument.Parse(write ? input.SetResponseJson : input.GetResponseJson);
        Assert.True(response.RootElement.GetProperty("confirmed").GetBoolean());
    }

    [Fact]
    public async Task Connection_test_ignores_unrelated_errors_but_blocks_invalid_port()
    {
        var scenario = new DeviceScenario();
        var controller = CreateController(scenario);
        var input = new ConfigDiagnosticsViewModel { ConnectionHost = "example.invalid", ConnectionPort = 8080 };
        controller.ModelState.AddModelError(nameof(input.ConnectionPort), "Invalid");
        Assert.Same(input, Model<ConfigDiagnosticsViewModel>(await controller.ConnectionTest(input)));
        Assert.Empty(scenario.Handler.Requests);

        controller.ModelState.Clear();
        controller.ModelState.AddModelError(nameof(input.PingHost), "Inactive");
        controller.ModelState.AddModelError(nameof(input.NslookupHost), "Inactive");
        scenario.Handler.EnqueueJson("""{"reachable":true}""");
        var view = Assert.IsType<ViewResult>(await controller.ConnectionTest(input));
        Assert.Equal("Diagnostics", view.ViewName);
        Assert.Same(input, view.Model);
        var request = Assert.Single(scenario.Handler.Requests);
        Assert.Equal("/connection_test.fcgi", new Uri(request.Url).AbsolutePath);
        using var body = JsonDocument.Parse(request.Body);
        Assert.Equal("example.invalid", body.RootElement.GetProperty("host").GetString());
        Assert.Equal(8080, body.RootElement.GetProperty("port").GetInt32());
        using var response = JsonDocument.Parse(input.ConnectionResultJson);
        Assert.True(response.RootElement.GetProperty("reachable").GetBoolean());
        Assert.Empty(input.PingResultJson);
        Assert.Empty(input.NslookupResultJson);
    }
}
