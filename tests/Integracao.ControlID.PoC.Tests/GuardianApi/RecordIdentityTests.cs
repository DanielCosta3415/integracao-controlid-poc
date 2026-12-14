using System.Text.Json;
using Integracao.ControlID.PoC.Controllers;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;

namespace Integracao.ControlID.PoC.Tests.GuardianApi;

public class RecordIdentityTests
{
    [Theory]
    [InlineData("users")]
    [InlineData("groups")]
    [InlineData("config_groups")]
    public async Task Details_RejectsUnrelatedRowAndFindsRequestedRowRegardlessOfOrder(string collection)
    {
        var device = new DeviceScenario();
        var api = device.Api;
        Func<long?, Task<IActionResult>> details = collection switch
        {
            "users" => device.Attach(new UsersController(api, NullLogger<UsersController>.Instance)).Details,
            "groups" => device.Attach(new GroupsController(api, NullLogger<GroupsController>.Instance)).Details,
            "config_groups" => device.Attach(new ConfigController(api, NullLogger<ConfigController>.Instance)).Details,
            _ => throw new ArgumentOutOfRangeException(nameof(collection))
        };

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
    public async Task MissingId_IsNotAnExplicitZero(string collection)
    {
        var device = new DeviceScenario();
        var api = device.Api;
        Func<long?, Task<IActionResult>> details = collection switch
        {
            "users" => device.Attach(new UsersController(api, NullLogger<UsersController>.Instance)).Details,
            "config_groups" => device.Attach(new ConfigController(api, NullLogger<ConfigController>.Instance)).Details,
            "catra_events" => device.Attach(new CatraController(api, NullLogger<CatraController>.Instance)).Details,
            "access_logs" => device.Attach(new AccessLogsController(api, NullLogger<AccessLogsController>.Instance)).Details,
            "change_logs" => device.Attach(new ChangeLogsController(api, NullLogger<ChangeLogsController>.Instance)).Details,
            _ => throw new ArgumentOutOfRangeException(nameof(collection))
        };
        device.Handler.EnqueueJson($$"""{"{{collection}}":[{}]}""");
        device.Handler.EnqueueJson($$"""{"{{collection}}":[{"id":0}]}""");
        var missing = await details(0);
        Assert.True(missing is NotFoundResult or NotFoundObjectResult);
        Assert.IsType<ViewResult>(await details(0));
        Assert.Equal(2, device.Handler.Requests.Count);
    }
}
