using System.Text.Json;
using Integracao.ControlID.PoC.Controllers;
using Integracao.ControlID.PoC.ViewModels.AccessLogs;
using Integracao.ControlID.PoC.ViewModels.BiometricTemplates;
using Integracao.ControlID.PoC.ViewModels.ChangeLogs;
using Integracao.ControlID.PoC.ViewModels.Devices;
using Integracao.ControlID.PoC.ViewModels.Users;
using Microsoft.Extensions.Logging.Abstractions;
using static Integracao.ControlID.PoC.Tests.GuardianApi.DeviceScenario;

namespace Integracao.ControlID.PoC.Tests.GuardianApi;

public class DeviceResponseBoundaryTests
{
    private readonly DeviceScenario _device = new();

    private UsersController Users() =>
        _device.Attach(new UsersController(_device.Api, NullLogger<UsersController>.Instance));

    private BiometricTemplatesController Templates() =>
        _device.Attach(new BiometricTemplatesController(_device.Api, NullLogger<BiometricTemplatesController>.Instance));

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"users":null,"templates":{}}""")]
    public async Task Missing_or_non_array_collections_clear_previous_rows(string body)
    {
        var users = Users();
        var templates = Templates();
        _device.Handler.EnqueueJson("""{"users":[{"id":55}]}""");
        _device.Handler.EnqueueJson(body);
        _device.Handler.EnqueueJson("""{"templates":[{"id":66}]}""");
        _device.Handler.EnqueueJson(body);

        Assert.Equal(55, Assert.Single(Model<UserListViewModel>(await users.Index()).Users).Id);
        var emptyUsers = Model<UserListViewModel>(await users.Index());
        Assert.Empty(emptyUsers.Users);
        Assert.Contains("Consulta indisponível", emptyUsers.ErrorMessage);

        Assert.Equal(66, Assert.Single(Model<BiometricTemplateListViewModel>(await templates.Index()).Templates).Id);
        var emptyTemplates = Model<BiometricTemplateListViewModel>(await templates.Index());
        Assert.Empty(emptyTemplates.Templates);
        Assert.StartsWith("Erro ao consultar", emptyTemplates.ErrorMessage);
    }

    [Fact]
    public async Task User_list_keeps_unknown_dates_null_and_does_not_coerce_booleans_to_ids()
    {
        _device.Handler.EnqueueJson("""
            {"users":[{"id":true,"name":"A","begin_time":false,"user_type_id":{}},
                      {"name":"B","end_time":null,"user_type_id":"bad"}]}
            """);
        var model = Model<UserListViewModel>(await Users().Index());
        Assert.Empty(model.ErrorMessage);
        Assert.Equal(2, model.Users.Count);
        Assert.All(model.Users, user =>
        {
            Assert.Equal(0, user.Id);
            Assert.Null(user.BeginTime);
            Assert.Null(user.EndTime);
        });
    }

    [Fact]
    public async Task Template_falls_back_to_numeric_aliases_when_primary_fields_are_not_scalars()
    {
        _device.Handler.EnqueueJson("""
            {"templates":[{"id":"42","user_id":null,"userId":"5000000001",
                           "finger_position":false,"fingerPosition":"4","type":{}}]}
            """);
        var row = Assert.Single(Model<BiometricTemplateListViewModel>(await Templates().Index()).Templates);
        Assert.Equal(42, row.Id);
        Assert.Equal(5000000001L, row.UserId);
        Assert.Equal(4, row.FingerPosition);
        Assert.Equal(0, row.Type);
    }

    [Fact]
    public async Task Last_calendar_day_keeps_lower_bound_without_overflowing_the_upper_bound()
    {
        var controller = _device.Attach(new AccessLogsController(_device.Api, NullLogger<AccessLogsController>.Instance));
        _device.Handler.EnqueueJson("""{"access_logs":[{"id":null,"event":false,"portal_id":[],"user_id":true}]}""");
        var result = await controller.Index(null, null, null, DateTime.UnixEpoch, DateTime.MaxValue);
        var row = Assert.Single(Model<AccessLogListViewModel>(result).AccessLogs);
        Assert.Equal(0, row.Id);
        Assert.Equal(0, row.Event);
        Assert.Null(row.PortalId);
        Assert.Null(row.UserId);
        var body = JsonSerializer.Deserialize<JsonElement>(Assert.Single(_device.Handler.Requests).Body);
        var range = body.GetProperty("where").GetProperty("access_logs").GetProperty("time");
        Assert.Equal(0L, range.GetProperty(">=").GetInt64());
        Assert.False(range.TryGetProperty("<", out _));
    }

    [Fact]
    public async Task Change_log_preserves_record_alias_and_distinguishes_unknown_table_from_zero()
    {
        var controller = _device.Attach(new ChangeLogsController(_device.Api, NullLogger<ChangeLogsController>.Instance));
        _device.Handler.EnqueueJson("""{"change_logs":[{"id":false,"table_id":{},"record_id":"91"},{}]}""");
        var rows = Model<ChangeLogListViewModel>(await controller.Index()).ChangeLogs;
        Assert.Equal(2, rows.Count);
        Assert.All(rows, row => Assert.Equal(0, row.Id));
        Assert.Contains(rows, row => row.TableId == 91);
        Assert.Contains(rows, row => row.TableId is null);
    }

    [Fact]
    public async Task Device_list_preserves_row_when_id_is_not_numeric()
    {
        var controller = _device.Attach(new DevicesController(_device.Api, NullLogger<DevicesController>.Instance));
        _device.Handler.EnqueueJson("""{"devices":[{"id":false,"name":"Lab"}]}""");
        var row = Assert.Single(Model<DeviceListViewModel>(await controller.Index()).Devices);
        Assert.Equal(0, row.Id);
        Assert.Equal("Lab", row.Name);
    }
}
