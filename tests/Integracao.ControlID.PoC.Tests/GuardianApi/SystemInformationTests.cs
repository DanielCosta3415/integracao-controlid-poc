using System.Net;
using Integracao.ControlID.PoC.Controllers;
using Integracao.ControlID.PoC.Services.ControlIDApi;
using Integracao.ControlID.PoC.Services.Files;
using Integracao.ControlID.PoC.ViewModels.System;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using static Integracao.ControlID.PoC.Tests.GuardianApi.DeviceScenario;

namespace Integracao.ControlID.PoC.Tests.GuardianApi;

public class SystemInformationTests
{
    private static SystemController Create(DeviceScenario scenario) =>
        scenario.Attach(new SystemController(scenario.Api, new ControlIdSystemClient(scenario.Api),
            new UploadedFileBase64Encoder(), NullLogger<SystemController>.Instance));

    [Theory]
    [InlineData("true", "Online")]
    [InlineData("false", "Standalone")]
    [InlineData("\"custom\"", "custom")]
    public async Task Info_maps_device_variants_and_formats_uptime(string online, string expected)
    {
        var scenario = new DeviceScenario();
        scenario.Handler.EnqueueJson($$$"""
            {"online":{{{online}}},"device_id":42,"product":"Fixture","firmware":"v2",
             "time":1000000,"uptime":{"days":2,"hours":3,"minutes":4,"seconds":5},
             "network":{"ip":"192.0.2.1","gateway":"192.0.2.2","mac":"synthetic"}}
            """);
        var view = Model<SystemInfoViewModel>(await Create(scenario).Info());
        var info = Assert.IsType<SystemInfoDto>(view.SystemInfo);
        Assert.Equal(expected, info.OnlineMode);
        Assert.Equal("42", info.DeviceId);
        Assert.Equal("Fixture", info.Model);
        Assert.Equal("v2", info.Firmware);
        Assert.Equal("2d 03h 04m 05s", info.Uptime);
        Assert.Equal("192.0.2.1", info.IpAddress);
        Assert.Equal("192.0.2.2", info.Gateway);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1000000).ToLocalTime().ToString("dd/MM/yyyy HH:mm:ss"), info.CurrentTime);
        Assert.Single(scenario.Handler.Requests);
    }

    [Theory]
    [InlineData("{}", "")]
    [InlineData("{\"uptime\":{},\"network\":null,\"time\":false}", "0d 00h 00m 00s")]
    [InlineData("{\"uptime\":false}", "")]
    public async Task Info_does_not_invent_missing_network_or_mode(string response, string uptime)
    {
        var scenario = new DeviceScenario();
        scenario.Handler.EnqueueJson(response);
        var info = Assert.IsType<SystemInfoDto>(Model<SystemInfoViewModel>(await Create(scenario).Info()).SystemInfo);
        Assert.Empty(info.OnlineMode);
        Assert.Empty(info.IpAddress);
        Assert.Empty(info.CurrentTime);
        Assert.Equal(uptime, info.Uptime);
    }

    [Theory]
    [InlineData("{\"uptime\":{\"days\":\"bad\"}}", HttpStatusCode.OK)]
    [InlineData("[]", HttpStatusCode.OK)]
    [InlineData("{\"error\":\"internal-marker\"}", HttpStatusCode.BadRequest)]
    public async Task Info_returns_safe_error_on_invalid_device_response(string response, HttpStatusCode status)
    {
        var scenario = new DeviceScenario();
        scenario.Handler.EnqueueJson(response, status);
        var view = Model<SystemInfoViewModel>(await Create(scenario).Info());
        Assert.NotEmpty(view.ErrorMessage!);
        Assert.DoesNotContain("internal-marker", view.ErrorMessage);
    }

    [Fact]
    public async Task Disconnected_administration_never_calls_device()
    {
        var scenario = new DeviceScenario(false);
        var controller = Create(scenario);
        Assert.NotEmpty(Model<SystemInfoViewModel>(await controller.Info()).ErrorMessage!);
        Assert.NotEmpty(Model<SystemNetworkViewModel>(await controller.Network()).ErrorMessage!);
        Assert.NotEmpty(Model<SystemNetworkViewModel>(await controller.Network(new())).ErrorMessage!);
        foreach (var operation in new Func<Task<IActionResult>>[]
        {
            () => controller.Reset(""), () => controller.FactoryReset(), () => controller.RebootRecovery(""),
            () => controller.DeleteAdmins(""), controller.SetDateTime
        })
        {
            controller.TempData.Clear();
            Assert.Equal("Info", Assert.IsType<RedirectToActionResult>(await operation()).ActionName);
            Assert.Equal("danger", controller.TempData["StatusType"]);
        }
        Assert.Empty(scenario.Handler.Requests);
    }
}
