using System.Net;
using System.Text.Json;
using Integracao.ControlID.PoC.Controllers;
using Integracao.ControlID.PoC.ViewModels.Groups;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using static Integracao.ControlID.PoC.Tests.GuardianApi.DeviceScenario;

namespace Integracao.ControlID.PoC.Tests.GuardianApi;

public class GroupContractTests
{
    private static GroupsController AttachGroups(DeviceScenario scenario) =>
        scenario.Attach(new GroupsController(scenario.Api, NullLogger<GroupsController>.Instance));

    [Theory]
    [InlineData(null)]
    [InlineData(0L)]
    [InlineData(-1L)]
    public async Task Invalid_identity_never_queries_device(long? id)
    {
        var scenario = new DeviceScenario();
        var groups = AttachGroups(scenario);
        Assert.IsType<NotFoundResult>(await groups.Details(id));
        Assert.IsType<NotFoundResult>(await groups.Edit(id));
        Assert.IsType<NotFoundResult>(await groups.Delete(id));
        Assert.Empty(scenario.Handler.Requests);
    }

    [Fact]
    public async Task Disconnected_forms_preserve_input_without_device_writes()
    {
        var scenario = new DeviceScenario(false);
        var groups = AttachGroups(scenario);
        var model = new GroupEditViewModel { Id = 7, Name = "Laboratório" };
        Assert.NotEmpty(Model<GroupListViewModel>(await groups.Index()).ErrorMessage!);
        Assert.IsType<NotFoundResult>(await groups.Details(7));
        Assert.IsType<NotFoundResult>(await groups.Edit(7));
        Assert.IsType<NotFoundResult>(await groups.Delete((long?)7));
        Assert.Same(model, Model<GroupEditViewModel>(await groups.Create(model)));
        Assert.False(groups.ModelState.IsValid);
        groups.ModelState.Clear();
        Assert.Same(model, Model<GroupEditViewModel>(await groups.Edit(7, model)));
        Assert.False(groups.ModelState.IsValid);
        Assert.IsType<RedirectToActionResult>(await groups.Delete(7));
        Assert.Equal("danger", groups.TempData["StatusType"]);
        Assert.Empty(scenario.Handler.Requests);
    }

    [Fact]
    public async Task Invalid_forms_and_conflicting_ids_do_not_modify_device()
    {
        var scenario = new DeviceScenario();
        var groups = AttachGroups(scenario);
        var model = Model<GroupEditViewModel>(groups.Create());
        model.Id = 7;
        Assert.IsType<NotFoundResult>(await groups.Edit(8, model));
        groups.ModelState.AddModelError("Name", "Obrigatório");
        Assert.Same(model, Model<GroupEditViewModel>(await groups.Edit(7, model)));
        Assert.Same(model, Model<GroupEditViewModel>(await groups.Create(model)));
        Assert.Empty(scenario.Handler.Requests);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"groups\":null}")]
    [InlineData("{\"groups\":[]}")]
    [InlineData("{\"groups\":false}")]
    public async Task Missing_or_malformed_record_never_opens_editor(string response)
    {
        var scenario = new DeviceScenario();
        var groups = AttachGroups(scenario);
        for (var i = 0; i < 3; i++)
            scenario.Handler.EnqueueJson(response);
        Assert.IsType<NotFoundResult>(await groups.Details(7));
        Assert.IsType<NotFoundResult>(await groups.Edit(7));
        Assert.IsType<NotFoundResult>(await groups.Delete((long?)7));
    }

    [Fact]
    public async Task Reads_and_mutations_target_the_expected_group()
    {
        var scenario = new DeviceScenario();
        var groups = AttachGroups(scenario);
        for (var i = 0; i < 4; i++)
            scenario.Handler.EnqueueJson("""{"groups":[{"id":7,"name":"Laboratório"}]}""");
        Assert.Equal(7, Assert.Single(Model<GroupListViewModel>(await groups.Index()).Groups).Id);
        Assert.Equal("Laboratório", Model<GroupViewModel>(await groups.Details(7)).Name);
        var model = Model<GroupEditViewModel>(await groups.Edit(7));
        Assert.Equal(7, model.Id);
        Assert.Equal("Laboratório", Model<GroupDeleteViewModel>(await groups.Delete((long?)7)).Name);
        model.Name = "Novo";
        Assert.Equal("Index", Assert.IsType<RedirectToActionResult>(await groups.Edit(7, model)).ActionName);
        Assert.Equal("Index", Assert.IsType<RedirectToActionResult>(await groups.Delete(7)).ActionName);
        Assert.Equal("success", groups.TempData["StatusType"]);
        Assert.Equal(6, scenario.Handler.Requests.Count);
        foreach (var request in scenario.Handler.Requests.Skip(1))
        {
            using var body = JsonDocument.Parse(request.Body);
            Assert.Equal("groups", body.RootElement.GetProperty("object").GetString());
            Assert.Equal(7, body.RootElement.GetProperty("where").GetProperty("groups").GetProperty("id").GetInt64());
            if (request.Url.Contains("modify_objects.fcgi", StringComparison.Ordinal))
                Assert.Equal("Novo", body.RootElement.GetProperty("values").GetProperty("name").GetString());
        }
        Assert.Contains("modify_objects.fcgi", scenario.Handler.Requests[4].Url);
        Assert.Contains("destroy_objects.fcgi", scenario.Handler.Requests[5].Url);
    }

    [Fact]
    public async Task Rejected_operations_do_not_report_success_or_echo_device_response()
    {
        var scenario = new DeviceScenario();
        for (var i = 0; i < 4; i++)
            scenario.Handler.EnqueueJson("""{"error":"internal-marker"}""", HttpStatusCode.BadRequest);
        var groups = AttachGroups(scenario);
        var error = Model<GroupListViewModel>(await groups.Index()).ErrorMessage;
        Assert.NotEmpty(error!);
        Assert.DoesNotContain("internal-marker", error);
        var model = new GroupEditViewModel { Id = 7, Name = "Teste" };
        Assert.Same(model, Model<GroupEditViewModel>(await groups.Create(model)));
        Assert.False(groups.ModelState.IsValid);
        groups.ModelState.Clear();
        Assert.Same(model, Model<GroupEditViewModel>(await groups.Edit(7, model)));
        Assert.False(groups.ModelState.IsValid);
        Assert.IsType<RedirectToActionResult>(await groups.Delete(7));
        Assert.Equal("danger", groups.TempData["StatusType"]);
        Assert.DoesNotContain("internal-marker", Assert.IsType<string>(groups.TempData["StatusMessage"]));
    }
}
