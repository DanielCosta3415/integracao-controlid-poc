using System.Net;
using System.Text.Json;
using Integracao.ControlID.PoC.Controllers;
using Integracao.ControlID.PoC.ViewModels.DocumentedFeatures;
using Integracao.ControlID.PoC.ViewModels.Users;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using static Integracao.ControlID.PoC.Tests.GuardianApi.DeviceScenario;

namespace Integracao.ControlID.PoC.Tests.GuardianApi;

public class DeviceAdministrationTests
{
    private static DocumentedFeaturesController Features(DeviceScenario scenario) =>
        scenario.Attach(new DocumentedFeaturesController(scenario.Api, new(new()), new(), new(),
            NullLogger<DocumentedFeaturesController>.Instance));

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"ids":[]}""")]
    [InlineData("""{"ids":false}""")]
    [InlineData("""{"ids":["unknown"]}""")]
    [InlineData("""{"ids":[null]}""")]
    [InlineData("""{"ids":[false]}""")]
    public async Task Missing_server_id_stops_before_online_configuration(string invalid)
    {
        var scenario = new DeviceScenario();
        scenario.Handler.EnqueueJson(invalid);
        var result = Model<DocumentedFeaturesViewModel>(await Features(scenario).OnlineMode(
            new() { OnlineUseExistingDevice = false, OnlineEnabled = true }));
        Assert.NotEmpty(result.ErrorMessage);
        Assert.NotEqual("success", result.ResultStatusType);
        Assert.Equal("/create_objects.fcgi", new Uri(Assert.Single(scenario.Handler.Requests).Url).AbsolutePath);
    }

    [Theory]
    [InlineData(true, "{}")]
    [InlineData(false, """{"ids":[17]}""")]
    [InlineData(false, """{"ids":["17"]}""")]
    public async Task Online_configuration_reuses_or_creates_exactly_one_server(bool reuse, string reply)
    {
        var scenario = new DeviceScenario();
        if (!reuse)
            scenario.Handler.EnqueueJson(reply);
        var result = Model<DocumentedFeaturesViewModel>(await Features(scenario).OnlineMode(
            new() { OnlineUseExistingDevice = reuse, OnlineExistingDeviceId = 17, OnlineEnabled = true }));
        Assert.Equal("success", result.ResultStatusType);
        Assert.Equal(17, result.OnlineCurrentServerId);
        Assert.Equal(reuse ? 1 : 2, scenario.Handler.Requests.Count);
        var last = scenario.Handler.Requests.Last();
        Assert.Equal("/set_configuration.fcgi", new Uri(last.Url).AbsolutePath);
        using var document = JsonDocument.Parse(last.Body);
        Assert.Equal("17", document.RootElement.GetProperty("online_client").GetProperty("server_id").GetString());
    }

    [Theory]
    [InlineData("attendance")]
    [InlineData("security")]
    [InlineData("visitors")]
    [InlineData("idcloud")]
    [InlineData("alarm")]
    public async Task Settings_distinguish_no_session_rejected_and_accepted(string section)
    {
        foreach (var state in new[] { "disconnected", "rejected", "accepted" })
        {
            var scenario = new DeviceScenario(state != "disconnected");
            var controller = Features(scenario);
            if (state == "rejected")
                scenario.Handler.EnqueueJson("{}", HttpStatusCode.BadRequest);
            var response = section switch
            {
                "attendance" => await controller.Attendance(new()),
                "security" => await controller.Security(new()),
                "visitors" => await controller.Visitors(new()),
                "idcloud" => await controller.IdCloud(new()),
                "alarm" => await controller.Alarm(new()),
                _ => throw new ArgumentException(nameof(section))
            };
            var model = Model<DocumentedFeaturesViewModel>(response);
            Assert.Equal(section, model.ActiveSection);
            if (state == "accepted")
                Assert.Equal("success", model.ResultStatusType);
            else
                Assert.NotEmpty(model.ErrorMessage);
            if (state == "disconnected")
                Assert.Empty(scenario.Handler.Requests);
            else
                Assert.Equal("/set_configuration.fcgi", new Uri(scenario.Handler.Requests.First().Url).AbsolutePath);
        }
    }

    [Theory]
    [InlineData("""{"active":1,"cause":"12"}""", true, 12)]
    [InlineData("""{"active":0,"cause":"invalid"}""", false, 0)]
    [InlineData("""{"active":2147483648,"cause":false}""", false, 0)]
    [InlineData("""{"active":"1","cause":7}""", true, 7)]
    [InlineData("""{"active":"TrUe","cause":8}""", true, 8)]
    [InlineData("""{"active":"0","cause":null}""", false, 0)]
    [InlineData("""{"active":true,"cause":4}""", true, 4)]
    [InlineData("""{"active":false}""", false, 0)]
    public async Task AlarmRefresh_InterpretsDeviceTypesAndDefaultsInvalidFields(string status, bool active, int cause)
    {
        var scenario = new DeviceScenario();
        scenario.Handler.EnqueueJson("{}");
        scenario.Handler.EnqueueJson(status);
        scenario.Handler.EnqueueJson("{}");
        var model = Model<DocumentedFeaturesViewModel>(await Features(scenario).Alarm(new()));
        Assert.Equal("success", model.ResultStatusType);
        Assert.Equal(active, model.AlarmActive);
        Assert.Equal(cause, model.AlarmCause);
    }

    [Theory]
    [InlineData("""{"users":{}}""")]
    [InlineData("""{"users":null}""")]
    [InlineData("""{"users":[{"id":"invalid"},{"id":16},{"name":"no-id"}]}""")]
    public async Task EditRefusesMissingOrUnrelatedUsers(string response)
    {
        var scenario = new DeviceScenario();
        scenario.Handler.EnqueueJson(response);
        Assert.IsType<NotFoundResult>(await Users(scenario).Edit(17));
        Assert.Equal("/load_objects.fcgi", new Uri(Assert.Single(scenario.Handler.Requests).Url).AbsolutePath);
    }

    [Fact]
    public async Task EditPreservesContactFieldsAndFallsBackToValidAlternateNumericKeys()
    {
        var scenario = new DeviceScenario();
        scenario.Handler.EnqueueJson("""
            {"users":[{"id":17,"email":"fixture@example.invalid","phone":"fixture","status":"active",
                       "begin_time":"invalid","beginTime":"172800","user_type_id":"invalid","userTypeId":5}]}
            """);
        var edit = Model<UserEditViewModel>(await Users(scenario).Edit(17));
        Assert.Equal("fixture@example.invalid", edit.Email);
        Assert.Equal("fixture", edit.Phone);
        Assert.Equal("active", edit.Status);
        Assert.Equal(5, edit.UserTypeId);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(172800).LocalDateTime, edit.BeginTime);
    }

    [Fact]
    public async Task SuccessfulDeleteTargetsOnlyRequestedUserAndConfirmsSuccess()
    {
        var scenario = new DeviceScenario();
        scenario.Handler.EnqueueJson("""{"changes":1}""");
        var controller = Users(scenario);
        var result = Assert.IsType<RedirectToActionResult>(await controller.DeleteConfirmed(17));
        Assert.Equal("Index", result.ActionName);
        Assert.Equal("success", controller.TempData["StatusType"]);
        var request = Assert.Single(scenario.Handler.Requests);
        Assert.Equal("/destroy_objects.fcgi", new Uri(request.Url).AbsolutePath);
        using var json = JsonDocument.Parse(request.Body);
        Assert.Equal("users", json.RootElement.GetProperty("object").GetString());
        Assert.Equal(17, json.RootElement.GetProperty("where").GetProperty("users").GetProperty("id").GetInt32());
    }

    private static UsersController Users(DeviceScenario scenario) =>
        scenario.Attach(new UsersController(scenario.Api, NullLogger<UsersController>.Instance));

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"password":"synthetic"}""")]
    [InlineData("""{"salt":"synthetic"}""")]
    public async Task Incomplete_hash_prevents_saving_credentials(string response)
    {
        var scenario = new DeviceScenario();
        scenario.Handler.EnqueueJson(response);
        var controller = Users(scenario);
        var model = new UserEditViewModel { Password = Guid.NewGuid().ToString() };
        Assert.Same(model, Model<UserEditViewModel>(await controller.Create(model)));
        Assert.False(controller.ModelState.IsValid);
        Assert.Equal("/user_hash_password.fcgi", new Uri(Assert.Single(scenario.Handler.Requests).Url).AbsolutePath);
    }

    [Fact]
    public async Task User_edit_preserves_credentials_and_targets_only_requested_user()
    {
        var scenario = new DeviceScenario();
        var controller = Users(scenario);
        const string record = """{"users":[{"id":"17","registration":"X","name":"Fixture","userTypeId":"2","beginTime":"172800","end_time":259200}]}""";
        for (var i = 0; i < 3; i++)
            scenario.Handler.EnqueueJson(record);
        Assert.Equal("X", Model<UserViewModel>(await controller.Details(17)).Registration);
        var edit = Model<UserEditViewModel>(await controller.Edit(17));
        Assert.Equal(2, edit.UserTypeId);
        Assert.Equal("Fixture", Model<UserDeleteViewModel>(await controller.Delete(17)).Name);
        Assert.IsType<NotFoundResult>(await controller.Edit(18, edit));
        edit.Name = "Updated";
        Assert.IsType<RedirectToActionResult>(await controller.Edit(17, edit));
        Assert.Equal(4, scenario.Handler.Requests.Count);
        var request = scenario.Handler.Requests.Last();
        Assert.Equal("/modify_objects.fcgi", new Uri(request.Url).AbsolutePath);
        using var doc = JsonDocument.Parse(request.Body);
        var values = doc.RootElement.GetProperty("values");
        Assert.Equal("Updated", values.GetProperty("name").GetString());
        Assert.False(values.TryGetProperty("password", out _));
        Assert.False(values.TryGetProperty("salt", out _));
        Assert.Equal(17, doc.RootElement.GetProperty("where").GetProperty("users").GetProperty("id").GetInt32());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task No_session_or_rejected_request_never_reports_user_success(bool connected)
    {
        var scenario = new DeviceScenario(connected);
        scenario.Handler.Respond = _ => (HttpStatusCode.BadRequest, "{}");
        var controller = Users(scenario);
        Assert.NotEmpty(Model<UserListViewModel>(await controller.Index()).ErrorMessage);
        Assert.IsType<NotFoundResult>(await controller.Edit(17));
        Assert.IsType<NotFoundResult>(await controller.Details(17));
        Assert.IsType<NotFoundResult>(await controller.Delete(17));
        var model = Model<UserEditViewModel>(controller.Create());
        model.Id = 17;
        Assert.Same(model, Model<UserEditViewModel>(await controller.Create(model)));
        Assert.False(controller.ModelState.IsValid);
        controller.ModelState.Clear();
        Assert.Same(model, Model<UserEditViewModel>(await controller.Edit(17, model)));
        Assert.False(controller.ModelState.IsValid);
        Assert.IsType<RedirectToActionResult>(await controller.DeleteConfirmed(17));
        Assert.Equal("danger", controller.TempData["StatusType"]);
        if (!connected)
            Assert.Empty(scenario.Handler.Requests);
    }
}
