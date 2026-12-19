using System.Net;
using System.Text.Json.Nodes;
using Integracao.ControlID.PoC.Controllers;
using Integracao.ControlID.PoC.Services.ControlIDApi;
using Integracao.ControlID.PoC.Tests.TestSupport;
using Integracao.ControlID.PoC.ViewModels.AccessRules;
using Integracao.ControlID.PoC.ViewModels.Devices;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using static Integracao.ControlID.PoC.Tests.GuardianApi.DeviceScenario;

namespace Integracao.ControlID.PoC.Tests.GuardianApi;

public class DeviceAndRuleFlowTests
{
    private const long Id = 5000000001L;
    private const string DeviceQuery = """{"object":"devices","where":{"devices":{"id":5000000001}}}""";
    private const string RuleQuery = """{"object":"access_rules","where":{"access_rules":{"id":5000000001}}}""";
    private const string DeviceResponse = """
        {"devices":[{"id":"5000000001","name":"Lab","ip_address":"192.0.2.7","serialNumber":"SIM-7",
          "firmware":"1.2","status":"online","description":"A","created_at":1704067200,"updatedAt":"1704067200123"}]}
        """;
    private const string RuleResponse = """
        {"access_rules":[{"Id":5000000001,"Name":"Lab","Type":2,"Priority":17}]}
        """;

    private static DevicesController Devices(DeviceScenario scenario) =>
        scenario.Attach(new DevicesController(scenario.Api, NullLogger<DevicesController>.Instance));

    private static AccessRulesController Rules(DeviceScenario scenario) =>
        scenario.Attach(new AccessRulesController(scenario.Api, NullLogger<AccessRulesController>.Instance));

    private static void AssertPost(RecordedHttpRequest request, string path, string json)
    {
        Assert.Equal("POST", request.Method);
        Assert.Equal(path, new Uri(request.Url).AbsolutePath);
        Assert.Equal("application/json", request.ContentType);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(json), JsonNode.Parse(request.Body)),
            $"Expected {json}, received {request.Body}");
    }

    private static void AssertFeedback(Controller controller, IActionResult result, string status)
    {
        Assert.Equal("Index", Assert.IsType<RedirectToActionResult>(result).ActionName);
        Assert.Equal(status, controller.TempData["StatusType"]);
        AssertSafeMessage(Assert.IsType<string>(controller.TempData["StatusMessage"]));
    }

    private static void AssertSafeMessage(string message)
    {
        Assert.NotEmpty(message);
        Assert.DoesNotContain("internal-marker", message);
    }

    [Fact]
    public async Task WrongIdentifiersNeverOpenDeviceOrRuleDetails()
    {
        var scenario = new DeviceScenario();
        scenario.Handler.EnqueueJson(DeviceResponse);
        scenario.Handler.EnqueueJson(RuleResponse);
        Assert.IsType<NotFoundResult>(await Devices(scenario).Details(Id + 1));
        Assert.IsType<NotFoundResult>(await Rules(scenario).Details(Id + 1));
        Assert.Equal(2, scenario.Handler.Requests.Count);
    }

    [Fact]
    public async Task Device_index_orders_by_name_then_id_and_maps_native_fields()
    {
        var scenario = new DeviceScenario();
        scenario.Handler.EnqueueJson("""
            {"devices":[{"id":1,"name":"Z"},{"id":9,"name":"A"},
              {"id":4,"name":"A","ip":"192.0.2.4","serial_number":"SIM-4","registered_at":"2025-03-12T10:12:13"}]}
            """);
        var list = Model<DeviceListViewModel>(await Devices(scenario).Index());

        Assert.Empty(list.ErrorMessage);
        Assert.Equal(new long[] { 4, 9, 1 }, list.Devices.Select(d => d.Id));
        Assert.Equal("192.0.2.4", list.Devices[0].Ip);
        Assert.Equal("SIM-4", list.Devices[0].SerialNumber);
        Assert.Equal(new DateTime(2025, 3, 12, 10, 12, 13), list.Devices[0].RegisteredAt);
        Assert.Null(list.Devices[1].LastSeenAt);
        AssertPost(Assert.Single(scenario.Handler.Requests), "/load_objects.fcgi", """{"object":"devices"}""");
    }

    [Fact]
    public async Task Device_views_map_aliases_and_unix_units_without_modifying_the_record()
    {
        var scenario = new DeviceScenario();
        var devices = Devices(scenario);
        for (var i = 0; i < 3; i++)
            scenario.Handler.EnqueueJson(DeviceResponse);

        var details = Model<DeviceViewModel>(await devices.Details(Id));
        Assert.Equal((Id, "Lab", "192.0.2.7", "SIM-7"), (details.Id, details.Name, details.Ip, details.SerialNumber));
        Assert.Equal(("1.2", "online", "A"), (details.Firmware, details.Status, details.Description));
        var midnight = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc).ToLocalTime();
        Assert.Equal(midnight, details.RegisteredAt);
        Assert.Equal(midnight.AddMilliseconds(123), details.LastSeenAt);

        var edit = Model<DeviceEditViewModel>(await devices.Edit(Id));
        Assert.Equal(Id, edit.Id);
        Assert.Equal(("Lab", "192.0.2.7", "SIM-7"), (edit.Name, edit.Ip, edit.SerialNumber));
        Assert.Equal(("1.2", "online", "A"), (edit.Firmware, edit.Status, edit.Description));
        var confirmation = Model<DeviceDeleteViewModel>(await devices.Delete(Id));
        Assert.Equal((Id, "Lab"), (confirmation.Id, confirmation.Name));
        Assert.Equal(3, scenario.Handler.Requests.Count);
        Assert.All(scenario.Handler.Requests, request => AssertPost(request, "/load_objects.fcgi", DeviceQuery));
    }

    [Fact]
    public async Task Rule_index_is_unfiltered_and_record_views_preserve_type_and_priority()
    {
        var scenario = new DeviceScenario();
        var rules = Rules(scenario);
        for (var i = 0; i < 4; i++)
            scenario.Handler.EnqueueJson(RuleResponse);

        var list = Model<AccessRuleListViewModel>(await rules.Index());
        Assert.Empty(list.ErrorMessage);
        var item = Assert.Single(list.AccessRules);
        Assert.Equal((Id, "Lab", 2, 17), (item.Id, item.Name, item.Type, item.Priority));
        var details = Model<AccessRuleViewModel>(await rules.Details(Id));
        Assert.Equal((Id, "Lab", 2, 17), (details.Id, details.Name, details.Type, details.Priority));
        var edit = Model<AccessRuleEditViewModel>(await rules.Edit(Id));
        Assert.Equal(Id, edit.Id);
        Assert.Equal(("Lab", 2, 17), (edit.Name, edit.Type, edit.Priority));
        var confirmation = Model<AccessRuleDeleteViewModel>(await rules.Delete((long?)Id));
        Assert.Equal((Id, "Lab"), (confirmation.Id, confirmation.Name));
        Assert.Equal(4, scenario.Handler.Requests.Count);
        AssertPost(scenario.Handler.Requests[0], "/load_objects.fcgi", """{"object":"access_rules"}""");
        Assert.All(scenario.Handler.Requests.Skip(1), request => AssertPost(request, "/load_objects.fcgi", RuleQuery));
    }

    [Fact]
    public async Task Device_creation_sends_one_record_without_blank_optional_fields()
    {
        var scenario = new DeviceScenario();
        var devices = Devices(scenario);
        var form = Model<DeviceEditViewModel>(devices.Create());
        Assert.Null(form.Id);
        form.Name = "Lab";
        form.Ip = "192.0.2.7";
        form.SerialNumber = " ";
        form.Description = " ";

        AssertFeedback(devices, await devices.Create(form), "success");
        AssertPost(Assert.Single(scenario.Handler.Requests), "/create_objects.fcgi",
            """{"object":"devices","values":[{"name":"Lab","ip":"192.0.2.7"}]}""");
    }

    [Fact]
    public async Task Device_update_scopes_all_editable_values_to_one_id()
    {
        var scenario = new DeviceScenario();
        var devices = Devices(scenario);
        var form = new DeviceEditViewModel
        {
            Id = Id,
            Name = "Lab B",
            Ip = "192.0.2.8",
            SerialNumber = "SIM-8",
            Firmware = "1.3",
            Status = "online",
            Description = "B"
        };

        AssertFeedback(devices, await devices.Edit(Id, form), "success");
        AssertPost(Assert.Single(scenario.Handler.Requests), "/modify_objects.fcgi", """
            {"object":"devices","where":{"devices":{"id":5000000001}},
             "values":{"name":"Lab B","ip":"192.0.2.8","serial_number":"SIM-8","firmware":"1.3","status":"online","description":"B"}}
            """);
    }

    [Fact]
    public async Task Rule_creation_sends_one_record_with_numeric_type_and_priority()
    {
        var scenario = new DeviceScenario();
        var rules = Rules(scenario);
        var form = Model<AccessRuleEditViewModel>(rules.Create());
        Assert.Null(form.Id);
        form.Name = "Lab";
        form.Type = 2;
        form.Priority = 17;

        AssertFeedback(rules, await rules.Create(form), "success");
        AssertPost(Assert.Single(scenario.Handler.Requests), "/create_objects.fcgi",
            """{"object":"access_rules","values":[{"name":"Lab","type":2,"priority":17}]}""");
    }

    [Fact]
    public async Task Rule_update_keeps_zero_priority_and_limits_scope_to_one_id()
    {
        var scenario = new DeviceScenario();
        var rules = Rules(scenario);
        var form = new AccessRuleEditViewModel { Id = Id, Name = "Lab B", Type = 1, Priority = 0 };

        AssertFeedback(rules, await rules.Edit(Id, form), "success");
        AssertPost(Assert.Single(scenario.Handler.Requests), "/modify_objects.fcgi",
            """{"object":"access_rules","where":{"access_rules":{"id":5000000001}},"values":{"name":"Lab B","type":1,"priority":0}}""");
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, "success")]
    [InlineData(HttpStatusCode.BadRequest, "danger")]
    public async Task Confirmed_deletes_target_only_the_requested_resource_and_report_the_outcome(
        HttpStatusCode status, string expected)
    {
        var scenario = new DeviceScenario();
        var devices = Devices(scenario);
        var rules = Rules(scenario);
        var response = status == HttpStatusCode.OK ? """{"changes":1}""" : """{"error":"internal-marker"}""";
        scenario.Handler.EnqueueJson(response, status);
        scenario.Handler.EnqueueJson(response, status);

        AssertFeedback(devices, await devices.DeleteConfirmed(Id), expected);
        AssertFeedback(rules, await rules.Delete(Id), expected);
        Assert.Collection(scenario.Handler.Requests,
            request => AssertPost(request, "/destroy_objects.fcgi", DeviceQuery),
            request => AssertPost(request, "/destroy_objects.fcgi", RuleQuery));
    }

    [Fact]
    public async Task Missing_ids_and_mismatched_edits_never_reach_the_device()
    {
        var scenario = new DeviceScenario();
        var devices = Devices(scenario);
        var rules = Rules(scenario);

        Assert.IsType<NotFoundResult>(await devices.Details(null));
        Assert.IsType<NotFoundResult>(await devices.Edit(null));
        Assert.IsType<NotFoundResult>(await devices.Delete(null));
        Assert.IsType<NotFoundResult>(await rules.Details(null));
        Assert.IsType<NotFoundResult>(await rules.Edit(null));
        Assert.IsType<NotFoundResult>(await rules.Delete(null));
        Assert.IsType<NotFoundResult>(await devices.Edit(Id,
            new DeviceEditViewModel { Id = 3, Name = "Lab", Ip = "192.0.2.7" }));
        Assert.IsType<NotFoundResult>(await rules.Edit(Id,
            new AccessRuleEditViewModel { Id = 3, Name = "Lab", Type = 2, Priority = 17 }));
        Assert.Empty(scenario.Handler.Requests);
    }

    [Fact]
    public async Task Disconnected_lists_warn_and_record_views_and_deletes_are_blocked()
    {
        var scenario = new DeviceScenario(false);
        var devices = Devices(scenario);
        var rules = Rules(scenario);

        Assert.Contains("conectar", Model<DeviceListViewModel>(await devices.Index()).ErrorMessage);
        Assert.Contains("conectar", Model<AccessRuleListViewModel>(await rules.Index()).ErrorMessage);
        Assert.IsType<NotFoundResult>(await devices.Details(Id));
        Assert.IsType<NotFoundResult>(await devices.Edit(Id));
        Assert.IsType<NotFoundResult>(await devices.Delete(Id));
        Assert.IsType<NotFoundResult>(await rules.Details(Id));
        Assert.IsType<NotFoundResult>(await rules.Edit(Id));
        Assert.IsType<NotFoundResult>(await rules.Delete((long?)Id));
        AssertFeedback(devices, await devices.DeleteConfirmed(Id), "danger");
        AssertFeedback(rules, await rules.Delete(Id), "danger");
        Assert.Empty(scenario.Handler.Requests);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Invalid_or_disconnected_forms_preserve_input_without_writes(bool connected)
    {
        var scenario = new DeviceScenario(connected);
        var device = new DeviceEditViewModel { Name = "Lab", Ip = "192.0.2.7" };
        var rule = new AccessRuleEditViewModel { Name = "Lab", Type = 2, Priority = 17 };
        foreach (var editing in new[] { false, true })
        {
            var devices = Devices(scenario);
            var rules = Rules(scenario);
            if (connected)
            {
                devices.ModelState.AddModelError("Ip", "Invalid");
                rules.ModelState.AddModelError("Name", "Invalid");
            }

            device.Id = rule.Id = editing ? Id : null;
            var deviceResult = editing ? await devices.Edit(Id, device) : await devices.Create(device);
            var ruleResult = editing ? await rules.Edit(Id, rule) : await rules.Create(rule);
            Assert.Same(device, Model<DeviceEditViewModel>(deviceResult));
            Assert.Same(rule, Model<AccessRuleEditViewModel>(ruleResult));
            Assert.False(devices.ModelState.IsValid);
            Assert.False(rules.ModelState.IsValid);
            Assert.Empty(devices.TempData);
            Assert.Empty(rules.TempData);
        }
        Assert.Empty(scenario.Handler.Requests);
    }

    [Theory]
    [InlineData(HttpStatusCode.Accepted, 0)]
    [InlineData(HttpStatusCode.OK, 100)]
    public async Task Only_confirmed_device_pages_publish_lookahead(HttpStatusCode status, int expected)
    {
        var scenario = new DeviceScenario();
        scenario.Context.Request.Method = "GET";
        scenario.Context.Request.RouteValues["action"] = "Index";
        var devices = Enumerable.Range(1, 101).Select(id => new { id });
        var body = System.Text.Json.JsonSerializer.Serialize(new { metadata = new[] { 1 }, devices });
        scenario.Handler.Respond = _ => (status, body);

        var model = Model<DeviceListViewModel>(await Devices(scenario).Index());

        Assert.Equal(expected, model.Devices.Count);
        Assert.Equal(expected > 0, string.IsNullOrEmpty(model.ErrorMessage));
        Assert.Equal(expected > 0, scenario.Context.Items[OfficialObjectPaging.HasNextPageItemKey] is true);
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, "{}", false)]
    [InlineData(HttpStatusCode.OK, """{"devices":[],"access_rules":[]}""", true)]
    [InlineData(HttpStatusCode.OK, """{"devices":null,"access_rules":null}""", false)]
    [InlineData(HttpStatusCode.Accepted, """{"devices":[],"access_rules":[]}""", false)]
    public async Task Only_confirmed_empty_collections_succeed(HttpStatusCode status, string response, bool valid)
    {
        var scenario = new DeviceScenario();
        scenario.Handler.Respond = _ => (status, response);

        var devices = Model<DeviceListViewModel>(await Devices(scenario).Index());
        Assert.Empty(devices.Devices);
        Assert.Equal(valid, string.IsNullOrEmpty(devices.ErrorMessage));
        var rules = Model<AccessRuleListViewModel>(await Rules(scenario).Index());
        Assert.Empty(rules.AccessRules);
        Assert.Equal(valid, string.IsNullOrEmpty(rules.ErrorMessage));
        Assert.Collection(scenario.Handler.Requests,
            request => AssertPost(request, "/load_objects.fcgi", """{"object":"devices"}"""),
            request => AssertPost(request, "/load_objects.fcgi", """{"object":"access_rules"}"""));
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, """{"devices":[],"access_rules":[]}""")]
    [InlineData(HttpStatusCode.OK, """{"devices":false,"access_rules":false}""")]
    [InlineData(HttpStatusCode.BadRequest, """{"devices":[{"id":1}],"access_rules":[{"id":1}]}""")]
    public async Task Missing_malformed_or_rejected_records_do_not_open_views(HttpStatusCode status, string response)
    {
        var scenario = new DeviceScenario();
        scenario.Handler.Respond = _ => (status, response);
        var devices = Devices(scenario);
        var rules = Rules(scenario);

        Assert.IsType<NotFoundResult>(await devices.Details(Id));
        Assert.IsType<NotFoundResult>(await devices.Edit(Id));
        Assert.IsType<NotFoundResult>(await devices.Delete(Id));
        Assert.IsType<NotFoundResult>(await rules.Details(Id));
        Assert.IsType<NotFoundResult>(await rules.Edit(Id));
        Assert.IsType<NotFoundResult>(await rules.Delete((long?)Id));
        Assert.Equal(6, scenario.Handler.Requests.Count);
        Assert.All(scenario.Handler.Requests.Take(3), request => AssertPost(request, "/load_objects.fcgi", DeviceQuery));
        Assert.All(scenario.Handler.Requests.Skip(3), request => AssertPost(request, "/load_objects.fcgi", RuleQuery));
    }

    [Fact]
    public async Task Failed_lists_do_not_publish_records_or_raw_errors()
    {
        var scenario = new DeviceScenario();
        scenario.Handler.Respond = _ => (HttpStatusCode.BadRequest,
            """{"error":"internal-marker","devices":[{"id":1}],"access_rules":[{"id":1}]}""");

        var devices = Model<DeviceListViewModel>(await Devices(scenario).Index());
        var rules = Model<AccessRuleListViewModel>(await Rules(scenario).Index());
        Assert.Empty(devices.Devices);
        Assert.Empty(rules.AccessRules);
        AssertSafeMessage(devices.ErrorMessage);
        Assert.DoesNotContain("Nenhum dispositivo", devices.ErrorMessage);
        AssertSafeMessage(rules.ErrorMessage);
        Assert.Equal(2, scenario.Handler.Requests.Count);
    }

    [Theory]
    [InlineData(false, "/create_objects.fcgi")]
    [InlineData(true, "/modify_objects.fcgi")]
    public async Task Rejected_writes_return_forms_with_safe_errors_and_no_retry(bool editing, string path)
    {
        var scenario = new DeviceScenario();
        scenario.Handler.Respond = _ => (HttpStatusCode.BadRequest, """{"error":"internal-marker"}""");
        var devices = Devices(scenario);
        var rules = Rules(scenario);
        long? id = editing ? Id : null;
        var device = new DeviceEditViewModel { Id = id, Name = "Lab", Ip = "192.0.2.7" };
        var rule = new AccessRuleEditViewModel { Id = id, Name = "Lab", Type = 2, Priority = 17 };

        var deviceResult = editing ? await devices.Edit(Id, device) : await devices.Create(device);
        var ruleResult = editing ? await rules.Edit(Id, rule) : await rules.Create(rule);
        Assert.Same(device, Model<DeviceEditViewModel>(deviceResult));
        Assert.Same(rule, Model<AccessRuleEditViewModel>(ruleResult));
        foreach (var controller in new Controller[] { devices, rules })
        {
            AssertSafeMessage(Assert.Single(controller.ModelState[string.Empty]!.Errors).ErrorMessage);
            Assert.Empty(controller.TempData);
        }
        Assert.Equal(2, scenario.Handler.Requests.Count);
        Assert.All(scenario.Handler.Requests, request => Assert.Equal(path, new Uri(request.Url).AbsolutePath));
    }
}
