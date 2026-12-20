using System.Net;
using System.Text.Json;
using Integracao.ControlID.PoC.Controllers;
using Integracao.ControlID.PoC.Tests.GuardianApi;
using Integracao.ControlID.PoC.ViewModels.AccessLogs;
using Integracao.ControlID.PoC.ViewModels.Catra;
using Integracao.ControlID.PoC.ViewModels.ChangeLogs;
using Microsoft.Extensions.Logging.Abstractions;
using static Integracao.ControlID.PoC.Tests.GuardianApi.DeviceScenario;

namespace Integracao.ControlID.PoC.Tests.Controllers;

public class LogQueryBoundaryTests
{
    private static AccessLogsController Access(DeviceScenario device) =>
        device.Attach(new AccessLogsController(device.Api, NullLogger<AccessLogsController>.Instance));

    private static ChangeLogsController Changes(DeviceScenario device) =>
        device.Attach(new ChangeLogsController(device.Api, NullLogger<ChangeLogsController>.Instance));

    private static CatraController Catra(DeviceScenario device) =>
        device.Attach(new CatraController(device.Api, NullLogger<CatraController>.Instance));

    [Fact]
    public async Task Reversed_calendar_days_reject_the_query_before_contacting_the_device()
    {
        var device = new DeviceScenario();
        var start = new DateTime(2024, 3, 1);
        var model = Model<AccessLogListViewModel>(
            await Access(device).Index(null, null, null, start, start.AddMinutes(-1)));

        Assert.Contains("data inicial", model.ErrorMessage);
        Assert.Empty(model.AccessLogs);
        Assert.Empty(device.Handler.Requests);
    }

    [Fact]
    public async Task Same_calendar_day_sends_full_utc_day_and_preserves_identity_filters()
    {
        var device = new DeviceScenario();
        device.Handler.EnqueueJson("""
            {"access_logs":[
                {"id":"81","event":7,"deviceId":"5000000001","userId":42,"portalId":"3",
                 "time":253402300800,"timestamp":"2024-02-29T12:34:56","info":false,"description":"entry"},
                {"id":"bad","event":"bad","device_id":0,"user_id":"0","portal_id":"bad","time":-62135596801}
            ]}
            """);
        var day = new DateTime(2024, 2, 29, 0, 0, 0, DateTimeKind.Utc);
        var model = Model<AccessLogListViewModel>(
            await Access(device).Index(42, 5000000001L, 7, day.AddHours(23), day));

        var request = Assert.Single(device.Handler.Requests);
        var body = JsonSerializer.Deserialize<JsonElement>(request.Body);
        var filters = body.GetProperty("where").GetProperty("access_logs");
        Assert.Equal(42L, filters.GetProperty("user_id").GetInt64());
        Assert.Equal(5000000001L, filters.GetProperty("device_id").GetInt64());
        Assert.Equal(7, filters.GetProperty("event").GetInt32());
        var range = filters.GetProperty("time");
        Assert.Equal(new DateTimeOffset(day).ToUnixTimeSeconds(), range.GetProperty(">=").GetInt64());
        Assert.Equal(new DateTimeOffset(day.AddDays(1)).ToUnixTimeSeconds(), range.GetProperty("<").GetInt64());
        Assert.Empty(model.ErrorMessage);
        Assert.Collection(model.AccessLogs,
            row =>
            {
                Assert.Equal(81L, row.Id);
                Assert.Equal(7, row.Event);
                Assert.Equal(5000000001L, row.DeviceId);
                Assert.Equal(42L, row.UserId);
                Assert.Equal(3, row.PortalId);
                Assert.Equal("entry", row.Info);
                Assert.Equal(new DateTime(2024, 2, 29, 12, 34, 56), row.Time);
                Assert.Equal(row.Time, row.CreatedAt);
            },
            row =>
            {
                Assert.Equal(0L, row.Id);
                Assert.Equal(0, row.Event);
                Assert.Null(row.DeviceId);
                Assert.Null(row.UserId);
                Assert.Null(row.PortalId);
                Assert.Null(row.Time);
                Assert.Empty(row.Info);
            });
    }

    [Fact]
    public async Task Changes_sort_by_parsed_time_with_undated_records_last()
    {
        var device = new DeviceScenario();
        device.Handler.EnqueueJson("""
            {"change_logs":[
                {"id":"invalid","timestamp":"invalid","table_id":"invalid"},
                {"id":12,"timestamp":"2024-01-01T00:00:00","table_id":7},
                {"id":"11","timestamp":false,"time":"2024-01-02T00:00:00","type":"insert",
                 "object":"groups","record_id":"9","login":"fixture","info":"added"}
            ]}
            """);

        var model = Model<ChangeLogListViewModel>(await Changes(device).Index());

        Assert.Empty(model.ErrorMessage);
        Assert.Collection(model.ChangeLogs,
            row =>
            {
                Assert.Equal(11L, row.Id);
                Assert.Equal(new DateTime(2024, 1, 2), row.Timestamp);
                Assert.Equal(row.Timestamp, row.CreatedAt);
                Assert.Equal("insert", row.OperationType);
                Assert.Equal("groups", row.TableName);
                Assert.Equal(9L, row.TableId);
                Assert.Equal("fixture", row.PerformedBy);
                Assert.Equal("added", row.Description);
            },
            row =>
            {
                Assert.Equal(12L, row.Id);
                Assert.Equal(7L, row.TableId);
            },
            row =>
            {
                Assert.Equal(0L, row.Id);
                Assert.Null(row.Timestamp);
                Assert.Null(row.TableId);
                Assert.Empty(row.OperationType);
                Assert.Empty(row.TableName);
                Assert.Empty(row.PerformedBy);
                Assert.Empty(row.Description);
            });
    }

    [Fact]
    public async Task Disconnected_log_lists_request_authentication_without_sending_queries()
    {
        var device = new DeviceScenario(false);
        var access = Model<AccessLogListViewModel>(await Access(device).Index(null, null, null, null, null));
        var changes = Model<ChangeLogListViewModel>(await Changes(device).Index());

        Assert.Contains("autenticar", access.ErrorMessage);
        Assert.Contains("autenticar", changes.ErrorMessage);
        Assert.Empty(device.Handler.Requests);
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, "", "Erro ao consultar")]
    [InlineData(HttpStatusCode.OK, "{}", "Erro ao consultar")]
    [InlineData(HttpStatusCode.OK, """{"access_logs":false,"change_logs":{}}""", "Erro ao consultar")]
    [InlineData(HttpStatusCode.BadRequest, """{"detail":"private-marker"}""", "Erro ao consultar")]
    public async Task Log_lists_distinguish_missing_rows_from_device_failures(
        HttpStatusCode status, string response, string expected)
    {
        var device = new DeviceScenario();
        device.Handler.Respond = _ => (status, response);
        var access = Model<AccessLogListViewModel>(await Access(device).Index(null, null, null, null, null));
        var changes = Model<ChangeLogListViewModel>(await Changes(device).Index());

        Assert.Equal(2, device.Handler.Requests.Count);
        Assert.Empty(access.AccessLogs);
        Assert.Empty(changes.ChangeLogs);
        Assert.StartsWith(expected, access.ErrorMessage);
        Assert.StartsWith(expected, changes.ErrorMessage);
        Assert.DoesNotContain("private-marker", access.ErrorMessage);
        Assert.DoesNotContain("private-marker", changes.ErrorMessage);
    }

    [Fact]
    public async Task Catra_uses_alternate_fields_and_sorts_undated_events_by_id()
    {
        var device = new DeviceScenario();
        device.Handler.Respond = request => request.Method == "GET"
            ? (HttpStatusCode.OK, """{"leftTurns":"bad","totalTurns":"21"}""")
            : (HttpStatusCode.OK, """
                {"catra_events":[
                    {"id":"bad","direction":"bad","time":"bad","user_id":"bad"},
                    {"id":8},
                    {"id":4,"direction":2,"time":false,"timestamp":"2024-03-01T12:00:00",
                     "createdAt":"1709251200","reason":"exit","userId":"17","deviceId":9}
                ]}
                """);

        var model = Model<CatraEventListViewModel>(await Catra(device).Index());

        Assert.Empty(model.ErrorMessage);
        Assert.Null(model.LeftTurns);
        Assert.Equal(21L, model.TotalTurns);
        Assert.Collection(model.CatraEvents,
            row =>
            {
                Assert.Equal(4L, row.Id);
                Assert.Equal(2, row.Direction);
                Assert.Equal(new DateTime(2024, 3, 1, 12, 0, 0), row.Time);
                Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1709251200).LocalDateTime, row.CreatedAt);
                Assert.Equal("exit", row.Info);
                Assert.Equal(17L, row.UserId);
                Assert.Equal(9L, row.DeviceId);
            },
            row => Assert.Equal(8L, row.Id),
            row =>
            {
                Assert.Equal(0L, row.Id);
                Assert.Equal(0, row.Direction);
                Assert.Null(row.Time);
                Assert.Null(row.UserId);
                Assert.Empty(row.Info);
            });
    }

    [Theory]
    [InlineData("")]
    [InlineData("{}")]
    [InlineData("""{"catra_events":null}""")]
    public async Task Missing_catra_rows_do_not_discard_available_counters(string response)
    {
        var device = new DeviceScenario();
        device.Handler.Respond = request => (HttpStatusCode.OK,
            request.Method == "GET" ? """{"total_turns":23}""" : response);

        var model = Model<CatraEventListViewModel>(await Catra(device).Index());

        Assert.Contains("Consulta indisponível", model.ErrorMessage);
        Assert.Empty(model.CatraEvents);
        Assert.Equal(23L, model.TotalTurns);
    }

    [Fact]
    public async Task Catra_failure_without_a_body_is_not_reported_as_an_empty_success()
    {
        var device = new DeviceScenario();
        device.Handler.Respond = request => request.Method == "GET"
            ? (HttpStatusCode.OK, """{"total_turns":23}""")
            : (HttpStatusCode.BadRequest, "");

        var model = Model<CatraEventListViewModel>(await Catra(device).Index());

        Assert.StartsWith("Erro ao consultar eventos da catraca", model.ErrorMessage);
        Assert.Contains("400", model.ErrorMessage);
        Assert.Empty(model.CatraEvents);
        Assert.Equal(23L, model.TotalTurns);
        Assert.Empty(model.CatraInfoRawJson);
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, """{"left_turns":7,"total_turns":"\uD800"}""")]
    [InlineData(HttpStatusCode.Accepted, """{"total_turns":23}""")]
    [InlineData(HttpStatusCode.OK, """{"total_turns":23,"error":"private-marker"}""")]
    [InlineData(HttpStatusCode.OK, "[]")]
    [InlineData(HttpStatusCode.OK, "")]
    public async Task Unconfirmed_counters_do_not_hide_confirmed_events(HttpStatusCode status, string body)
    {
        var device = new DeviceScenario();
        device.Handler.Respond = request => request.Method == "GET"
            ? (status, body)
            : (HttpStatusCode.OK, """{"catra_events":[{"id":17}]}""");
        var model = Model<CatraEventListViewModel>(await Catra(device).Index());
        Assert.Empty(model.ErrorMessage);
        Assert.Equal(17, Assert.Single(model.CatraEvents).Id);
        Assert.Null(model.LeftTurns);
        Assert.Null(model.TotalTurns);
        Assert.Empty(model.CatraInfoRawJson);
    }
}
