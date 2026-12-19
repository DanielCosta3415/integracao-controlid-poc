using System.Net;
using System.Text.Json;
using Integracao.ControlID.PoC.Controllers;
using Integracao.ControlID.PoC.Tests.TestSupport;
using Integracao.ControlID.PoC.ViewModels.AccessLogs;
using Integracao.ControlID.PoC.ViewModels.Catra;
using Integracao.ControlID.PoC.ViewModels.ChangeLogs;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using static Integracao.ControlID.PoC.Tests.GuardianApi.DeviceScenario;

namespace Integracao.ControlID.PoC.Tests.GuardianApi;

public class EventFlowTests
{
    private const long Id = 5_000_000_001L;

    private static CatraController Catra(DeviceScenario device) =>
        device.Attach(new CatraController(device.Api, NullLogger<CatraController>.Instance));

    private static AccessLogsController Access(DeviceScenario device) =>
        device.Attach(new AccessLogsController(device.Api, NullLogger<AccessLogsController>.Instance));

    private static ChangeLogsController Changes(DeviceScenario device) =>
        device.Attach(new ChangeLogsController(device.Api, NullLogger<ChangeLogsController>.Instance));

    private static JsonElement PostBody(RecordedHttpRequest request, string path)
    {
        Assert.Equal("POST", request.Method);
        Assert.Equal(path, new Uri(request.Url).AbsolutePath);
        Assert.Equal("application/json", request.ContentType);
        return JsonSerializer.Deserialize<JsonElement>(request.Body);
    }

    private static void AssertTarget(DeviceScenario device, string resource, string path = "/load_objects.fcgi")
    {
        var body = PostBody(Assert.Single(device.Handler.Requests), path);
        Assert.Equal(resource, body.GetProperty("object").GetString());
        var target = Assert.Single(body.GetProperty("where").EnumerateObject());
        Assert.Equal(resource, target.Name);
        var filter = Assert.Single(target.Value.EnumerateObject());
        Assert.Equal("id", filter.Name);
        Assert.Equal(Id, filter.Value.GetInt64());
    }

    private static void AssertFeedback(CatraController controller, IActionResult result, string status)
    {
        Assert.Equal("Index", Assert.IsType<RedirectToActionResult>(result).ActionName);
        Assert.Equal(status, controller.TempData["StatusType"]);
        var message = Assert.IsType<string>(controller.TempData["StatusMessage"]);
        Assert.NotEmpty(message);
        Assert.DoesNotContain("internal-marker", message);
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, HttpStatusCode.OK)]
    [InlineData(HttpStatusCode.OK, HttpStatusCode.BadRequest)]
    [InlineData(HttpStatusCode.BadRequest, HttpStatusCode.OK)]
    public async Task Index_orders_events_and_tolerates_missing_counters(HttpStatusCode events, HttpStatusCode info)
    {
        var device = new DeviceScenario();
        device.Handler.Respond = request => new Uri(request.Url).AbsolutePath switch
        {
            "/load_objects.fcgi" => (events, """
                {"catra_events":[{"id":7,"time":1704067200},{"id":3,"created_at":1704067201000},
                    {"id":8,"event_time":"1704067200000"}],"detail":"internal-marker"}
                """),
            "/get_catra_info.fcgi" => (info, """
                {"left_turns":"12","rightTurns":8,"entrance_turns":13,"exitTurns":"7","total_turns":20}
                """),
            _ => throw new InvalidOperationException("Unexpected route")
        };

        var model = Model<CatraEventListViewModel>(await Catra(device).Index());
        Assert.Collection(device.Handler.Requests.OrderBy(r => r.Method, StringComparer.Ordinal),
            request =>
            {
                Assert.Equal("GET", request.Method);
                Assert.Equal("/get_catra_info.fcgi", new Uri(request.Url).AbsolutePath);
            },
            request =>
            {
                var body = PostBody(request, "/load_objects.fcgi");
                Assert.Equal("catra_events", body.GetProperty("object").GetString());
                Assert.False(body.TryGetProperty("where", out _));
            });

        if (events != HttpStatusCode.OK)
        {
            Assert.Empty(model.CatraEvents);
            Assert.NotEmpty(model.ErrorMessage);
            Assert.DoesNotContain("internal-marker", model.ErrorMessage);
            return;
        }

        Assert.Empty(model.ErrorMessage);
        Assert.Equal(new long[] { 3, 8, 7 }, model.CatraEvents.Select(e => e.Id));
        if (info != HttpStatusCode.OK)
        {
            Assert.Null(model.TotalTurns);
            Assert.Empty(model.CatraInfoRawJson);
            return;
        }

        Assert.Equal(12L, model.LeftTurns);
        Assert.Equal(8L, model.RightTurns);
        Assert.Equal(13L, model.EntranceTurns);
        Assert.Equal(7L, model.ExitTurns);
        Assert.Equal(20L, model.TotalTurns);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Catra_details_and_delete_preview_only_read_the_requested_event(bool preview, bool unrelatedFirst)
    {
        var device = new DeviceScenario();
        var prefix = unrelatedFirst ? """{"id":1},""" : "";
        device.Handler.EnqueueJson($$"""
            {"catra_events":[{{prefix}}{"id":"5000000001","direction":"2","time":1704067200123,
                "message":"turn","user_id":42,"deviceId":"17"}]}
            """);
        var controller = Catra(device);
        var result = preview ? await controller.Delete(Id) : await controller.Details(Id);
        AssertTarget(device, "catra_events");
        var model = Model<CatraEventViewModel>(result);
        Assert.Equal(Id, model.Id);
        Assert.Equal(2, model.Direction);
        Assert.Equal("turn", model.Info);
        Assert.Equal(42L, model.UserId);
        Assert.Equal(17L, model.DeviceId);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(1704067200123).LocalDateTime, model.Time);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Access_details_map_only_the_requested_log(bool unrelatedFirst)
    {
        var device = new DeviceScenario();
        var prefix = unrelatedFirst ? """{"id":1},""" : "";
        device.Handler.EnqueueJson($$"""
            {"access_logs":[{{prefix}}{"id":5000000001,"event":"7","device_id":17,"user_id":"42","portal_id":3,"time":1704067200}]}
            """);
        var result = await Access(device).Details(Id);
        AssertTarget(device, "access_logs");
        var model = Model<AccessLogViewModel>(result);
        Assert.Equal(Id, model.Id);
        Assert.Equal(7, model.Event);
        Assert.Equal(17L, model.DeviceId);
        Assert.Equal(42L, model.UserId);
        Assert.Equal(3, model.PortalId);
        Assert.Equal(new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc), model.Time);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Change_details_distinguish_log_id_from_record_id(bool unrelatedFirst)
    {
        var device = new DeviceScenario();
        var prefix = unrelatedFirst ? """{"id":1,"table_id":5000000001},""" : "";
        device.Handler.EnqueueJson($$"""
            {"change_logs":[{{prefix}}{"id":"5000000001","operation":"update","table":"groups","table_id":"42",
                "timestamp":"2024-01-02T12:30:00","performed_by":"sim","description":"rename"}]}
            """);
        var result = await Changes(device).Details(Id);
        AssertTarget(device, "change_logs");
        var model = Model<ChangeLogViewModel>(result);
        Assert.Equal(Id, model.Id);
        Assert.Equal("update", model.OperationType);
        Assert.Equal("groups", model.TableName);
        Assert.Equal(42L, model.TableId);
        Assert.Equal(new DateTime(2024, 1, 2, 12, 30, 0), model.Timestamp);
        Assert.Equal("sim", model.PerformedBy);
        Assert.Equal("rename", model.Description);
    }

    [Theory]
    [InlineData("catra_events", false)]
    [InlineData("catra_events", true)]
    [InlineData("access_logs", false)]
    [InlineData("change_logs", false)]
    public async Task Unrelated_id_never_opens_details_or_delete_preview(string resource, bool preview)
    {
        var device = new DeviceScenario();
        device.Handler.EnqueueJson($$"""{"{{resource}}":[{"id":5000000002}]}""");
        var result = resource switch
        {
            "access_logs" => await Access(device).Details(Id),
            "change_logs" => await Changes(device).Details(Id),
            "catra_events" when preview => await Catra(device).Delete(Id),
            "catra_events" => await Catra(device).Details(Id),
            _ => throw new ArgumentOutOfRangeException(nameof(resource))
        };
        AssertTarget(device, resource);
        if (resource == "access_logs")
            Assert.IsType<NotFoundObjectResult>(result);
        else
            Assert.IsType<NotFoundResult>(result);
    }

    [Theory]
    [InlineData("\"unknown\"")]
    [InlineData("\"9223372036854775808\"")]
    [InlineData("false")]
    public async Task Malformed_turnstile_record_never_matches_the_requested_event(string id)
    {
        var device = new DeviceScenario();
        device.Handler.EnqueueJson("{\"catra_events\":[{\"id\":" + id + "}]}");
        Assert.IsType<NotFoundResult>(await Catra(device).Details(Id));
        AssertTarget(device, "catra_events");
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, "[]")]
    [InlineData(HttpStatusCode.BadRequest, "[{\"id\":5000000001}]")]
    public async Task Empty_or_failed_reads_do_not_render_a_record(HttpStatusCode status, string rows)
    {
        var device = new DeviceScenario();
        device.Handler.Respond = _ => (status, $$"""
            {"catra_events":{{rows}},"access_logs":{{rows}},"change_logs":{{rows}} }
            """);
        Assert.IsType<NotFoundResult>(await Catra(device).Details(Id));
        Assert.IsType<NotFoundResult>(await Catra(device).Delete(Id));
        Assert.IsType<NotFoundObjectResult>(await Access(device).Details(Id));
        Assert.IsType<NotFoundResult>(await Changes(device).Details(Id));
        Assert.Equal(Enumerable.Repeat("/load_objects.fcgi", 4),
            device.Handler.Requests.Select(r => new Uri(r.Url).AbsolutePath));
    }

    [Theory]
    [InlineData(true, null)]
    [InlineData(false, Id)]
    public async Task Missing_id_or_session_prevents_individual_reads(bool connected, long? id)
    {
        var device = new DeviceScenario();
        if (!connected)
            device.Api.ClearDeviceSession();
        Assert.IsType<NotFoundResult>(await Catra(device).Details(id));
        Assert.IsType<NotFoundResult>(await Catra(device).Delete(id));
        Assert.IsType<NotFoundObjectResult>(await Access(device).Details(id));
        Assert.IsType<NotFoundResult>(await Changes(device).Details(id));
        Assert.Empty(device.Handler.Requests);
    }

    [Fact]
    public async Task Disconnected_catra_neither_reads_nor_writes()
    {
        var device = new DeviceScenario(false);
        var controller = Catra(device);
        Assert.NotEmpty(Model<CatraEventListViewModel>(await controller.Index()).ErrorMessage);
        AssertFeedback(controller, await controller.Open(new()), "danger");
        controller.TempData.Clear();
        AssertFeedback(controller, await controller.DeleteConfirmed(Id), "danger");
        Assert.Empty(device.Handler.Requests);
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, "success")]
    [InlineData(HttpStatusCode.BadRequest, "danger")]
    public async Task Confirmed_delete_targets_one_event_and_reports_outcome(HttpStatusCode status, string expected)
    {
        var device = new DeviceScenario();
        device.Handler.EnqueueJson("""{"changes":1,"detail":"internal-marker"}""", status);
        var controller = Catra(device);
        AssertFeedback(controller, await controller.DeleteConfirmed(Id), expected);
        AssertTarget(device, "catra_events", "/destroy_objects.fcgi");
    }

    [Theory]
    [InlineData(" Allow ", " Clockwise ", null, "catra", "allow=clockwise", HttpStatusCode.OK)]
    [InlineData("allow", "anticlockwise", null, "catra", "allow=anticlockwise", HttpStatusCode.OK)]
    [InlineData("allow", "both", null, "catra", "allow=both", HttpStatusCode.OK)]
    [InlineData("relay", "", 1, "catra", "relay=1", HttpStatusCode.OK)]
    [InlineData("relay", "", 2, "catra", "relay=2", HttpStatusCode.OK)]
    [InlineData("collector", "", null, "open_collector", "", HttpStatusCode.OK)]
    [InlineData("allow", "both", null, "catra", "allow=both", HttpStatusCode.BadRequest)]
    public async Task Open_sends_one_normalized_action_and_reports_outcome(
        string type, string direction, int? relay, string action, string parameters, HttpStatusCode status)
    {
        var device = new DeviceScenario();
        device.Handler.EnqueueJson("""{"detail":"internal-marker"}""", status);
        var controller = Catra(device);
        var result = await controller.Open(new() { ActionType = type, AllowDirection = direction, Relay = relay });
        AssertFeedback(controller, result, status == HttpStatusCode.OK ? "success" : "danger");
        var body = PostBody(Assert.Single(device.Handler.Requests), "/execute_actions.fcgi");
        var command = Assert.Single(body.GetProperty("actions").EnumerateArray());
        Assert.Equal(action, command.GetProperty("action").GetString());
        Assert.Equal(parameters, command.GetProperty("parameters").GetString());
    }

    [Theory]
    [InlineData("allow", "unknown", null)]
    [InlineData("relay", "both", null)]
    [InlineData("relay", "both", 0)]
    [InlineData("relay", "both", 3)]
    [InlineData("unknown", "both", 1)]
    public async Task Invalid_commands_never_reach_the_device(string type, string direction, int? relay)
    {
        var device = new DeviceScenario();
        var controller = Catra(device);
        var result = await controller.Open(new() { ActionType = type, AllowDirection = direction, Relay = relay });
        AssertFeedback(controller, result, "danger");
        Assert.Empty(device.Handler.Requests);
    }
}
