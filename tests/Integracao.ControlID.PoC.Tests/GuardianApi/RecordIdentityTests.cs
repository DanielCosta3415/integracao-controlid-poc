using System.Text.Json;
using Integracao.ControlID.PoC.Controllers;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;

namespace Integracao.ControlID.PoC.Tests.GuardianApi;

public class RecordIdentityTests
{
    [Theory]
    [InlineData("Details")]
    [InlineData("Edit")]
    [InlineData("Delete")]
    public async Task Group_lookup_does_not_inherit_list_offset(string action)
    {
        var device = new DeviceScenario();
        using var groups = device.Attach(new GroupsController(device.Api, NullLogger<GroupsController>.Instance));
        device.Context.Request.Method = "GET";
        device.Context.Request.RouteValues["action"] = action;
        device.Context.Request.QueryString = new Microsoft.AspNetCore.Http.QueryString("?page=2");
        device.Handler.Respond = request =>
        {
            var body = JsonSerializer.Deserialize<JsonElement>(request.Body);
            var found = body.GetProperty("offset").GetInt32() == 0;
            return (System.Net.HttpStatusCode.OK, found ? """{"groups":[{"id":7,"name":"fixture"}]}""" : """{"groups":[]}""");
        };

        var result = await (action switch
        {
            "Edit" => groups.Edit(7),
            "Delete" => groups.Delete((long?)7),
            _ => groups.Details(7)
        });
        Assert.IsType<ViewResult>(result);
        var query = JsonSerializer.Deserialize<JsonElement>(Assert.Single(device.Handler.Requests).Body);
        Assert.Equal(7, query.GetProperty("where").GetProperty("groups").GetProperty("id").GetInt32());
        Assert.Equal(101, query.GetProperty("limit").GetInt32());
        Assert.Equal(0, query.GetProperty("offset").GetInt32());
    }

    private static Func<long?, Task<IActionResult>> DetailsFor(DeviceScenario device, string collection) =>
        collection switch
        {
            "users" => device.Attach(new UsersController(device.Api, NullLogger<UsersController>.Instance)).Details,
            "groups" => device.Attach(new GroupsController(device.Api, NullLogger<GroupsController>.Instance)).Details,
            "config_groups" => device.Attach(new ConfigController(device.Api, NullLogger<ConfigController>.Instance)).Details,
            "catra_events" => device.Attach(new CatraController(device.Api, NullLogger<CatraController>.Instance)).Details,
            "access_logs" => device.Attach(new AccessLogsController(device.Api, NullLogger<AccessLogsController>.Instance)).Details,
            "change_logs" => device.Attach(new ChangeLogsController(device.Api, NullLogger<ChangeLogsController>.Instance)).Details,
            "access_rules" => device.Attach(new AccessRulesController(device.Api, NullLogger<AccessRulesController>.Instance)).Details,
            "qrcodes" => device.Attach(new QRCodesController(device.Api, NullLogger<QRCodesController>.Instance)).Details,
            "cards" => device.Attach(new CardsController(device.Api, NullLogger<CardsController>.Instance)).Details,
            "devices" => device.Attach(new DevicesController(device.Api, NullLogger<DevicesController>.Instance)).Details,
            _ => throw new ArgumentOutOfRangeException(nameof(collection))
        };

    [Theory]
    [InlineData("users")]
    [InlineData("groups")]
    [InlineData("config_groups")]
    public async Task Details_RejectsUnrelatedRowAndFindsRequestedRowRegardlessOfOrder(string collection)
    {
        var device = new DeviceScenario();
        var details = DetailsFor(device, collection);

        device.Handler.EnqueueJson($$"""{"{{collection}}":[{"id":4}]}""");
        device.Handler.EnqueueJson($$"""{"{{collection}}":[{"id":4},{"id":7}]}""");
        Assert.IsType<NotFoundResult>(await details(7));
        var view = Assert.IsType<ViewResult>(await details(7));
        var model = JsonSerializer.SerializeToElement(view.Model);
        Assert.Equal(7, model.GetProperty("Id").GetInt64());
        Assert.Equal(2, device.Handler.Requests.Count);
        Assert.All(device.Handler.Requests, request =>
        {
            Assert.Equal("/load_objects.fcgi", new Uri(request.Url).AbsolutePath);
            using var query = JsonDocument.Parse(request.Body);
            Assert.Equal(collection, query.RootElement.GetProperty("object").GetString());
            Assert.Equal(7, query.RootElement.GetProperty("where").GetProperty(collection).GetProperty("id").GetInt64());
        });
    }

    [Theory]
    [InlineData("users")]
    [InlineData("config_groups")]
    [InlineData("catra_events")]
    [InlineData("access_logs")]
    [InlineData("change_logs")]
    [InlineData("access_rules")]
    [InlineData("qrcodes")]
    [InlineData("cards")]
    [InlineData("devices")]
    public async Task MissingId_IsNotAnExplicitZero(string collection)
    {
        var device = new DeviceScenario();
        var details = DetailsFor(device, collection);
        device.Handler.EnqueueJson($$"""{"{{collection}}":[{}]}""");
        device.Handler.EnqueueJson($$"""{"{{collection}}":[{"id":0}]}""");
        var missing = await details(0);
        Assert.True(missing is NotFoundResult or NotFoundObjectResult);
        Assert.IsType<ViewResult>(await details(0));
        Assert.Equal(2, device.Handler.Requests.Count);
    }

    [Fact]
    public async Task Group_list_skips_missing_and_nonpositive_ids_without_losing_valid_rows()
    {
        var device = new DeviceScenario();
        using var groups = device.Attach(new GroupsController(device.Api, NullLogger<GroupsController>.Instance));
        device.Handler.EnqueueJson("""{"groups":[null,{},{"id":null},{"id":0},{"id":-1},{"id":7,"name":"fixture"}]}""");
        var list = DeviceScenario.Model<ViewModels.Groups.GroupListViewModel>(await groups.Index());
        var group = Assert.Single(list.Groups);
        Assert.Equal(7, group.Id);
        Assert.Equal("fixture", group.Name);
        Assert.Single(device.Handler.Requests);
    }

    [Theory]
    [InlineData("groups")]
    [InlineData("access_rules")]
    [InlineData("cards")]
    [InlineData("devices")]
    [InlineData("qrcodes")]
    public async Task Detail_ignores_rows_without_identity_and_does_not_reuse_data_after_empty_response(string collection)
    {
        var device = new DeviceScenario();
        var details = DetailsFor(device, collection);
        device.Handler.EnqueueJson($$"""{"{{collection}}":[null,{},{"id":null},{"id":8},{"id":7}]}""");
        device.Handler.EnqueueResponse(new HttpResponseMessage(System.Net.HttpStatusCode.NoContent));

        var view = Assert.IsType<ViewResult>(await details(7));
        Assert.Equal(7L, JsonSerializer.SerializeToElement(view.Model).GetProperty("Id").GetInt64());
        Assert.IsType<NotFoundResult>(await details(7));
        Assert.Equal(2, device.Handler.Requests.Count);
    }
}
