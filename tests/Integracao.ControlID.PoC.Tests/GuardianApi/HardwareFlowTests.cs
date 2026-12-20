using System.Net;
using System.Text.Json;
using Integracao.ControlID.PoC.Controllers;
using Integracao.ControlID.PoC.Services.Files;
using Integracao.ControlID.PoC.ViewModels.Hardware;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using static Integracao.ControlID.PoC.Tests.GuardianApi.DeviceScenario;

namespace Integracao.ControlID.PoC.Tests.GuardianApi;

public class HardwareFlowTests
{
    private static HardwareController CreateController(DeviceScenario scenario) =>
        scenario.Attach(new HardwareController(scenario.Api, new UploadedFileBase64Encoder(), NullLogger<HardwareController>.Instance));

    [Fact]
    public async Task Without_address_no_action_contacts_device()
    {
        var scenario = new DeviceScenario(false);
        var controller = CreateController(scenario);
        Assert.NotEmpty(Model<HardwareStatusViewModel>(await controller.Status()).ErrorMessage);
        Assert.NotEmpty(Model<GpioStateViewModel>(await controller.Gpio()).ErrorMessage);
        Assert.NotEmpty(Model<DoorStateViewModel>(await controller.DoorState(2)).ErrorMessage);
        Assert.NotEmpty(Model<BiometryValidationViewModel>(await controller.ValidateBiometry(new())).ErrorMessage);
        Assert.Equal("Status", Assert.IsType<RedirectToActionResult>(await controller.RereadLeds()).ActionName);
        Assert.Equal("danger", controller.TempData["StatusType"]);
        controller.TempData.Clear();
        var result = await controller.RelayAction(new() { DoorNumber = 2 });
        Assert.Equal("Status", Assert.IsType<RedirectToActionResult>(result).ActionName);
        Assert.Equal("danger", controller.TempData["StatusType"]);
        Assert.Empty(scenario.Handler.Requests);
    }

    [Fact]
    public async Task Address_without_session_allows_only_public_status()
    {
        var scenario = new DeviceScenario();
        scenario.Api.ClearDeviceSession();
        scenario.Handler.EnqueueJson("""{"online":false,"version":"1.2"}""");
        var controller = CreateController(scenario);
        var model = Model<HardwareStatusViewModel>(await controller.Status());
        Assert.Empty(model.ErrorMessage);
        Assert.Equal("Standalone", model.HardwareStatus.Status);
        Assert.Equal("1.2", model.HardwareStatus.Firmware);
        Assert.Null(model.HardwareStatus.DoorOpen);
        Assert.NotEmpty(Model<GpioStateViewModel>(await controller.Gpio()).ErrorMessage);
        var request = Assert.Single(scenario.Handler.Requests);
        Assert.Equal("/system_information.fcgi", new Uri(request.Url).AbsolutePath);
        Assert.DoesNotContain("session=", request.Url);
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, true)]
    [InlineData(HttpStatusCode.BadRequest, null)]
    public async Task Status_keeps_system_data_when_door_read_fails(HttpStatusCode doorStatus, bool? expected)
    {
        var scenario = new DeviceScenario();
        scenario.Handler.Respond = request => new Uri(request.Url).AbsolutePath switch
        {
            "/system_information.fcgi" => (HttpStatusCode.OK, """{"online":true,"device_id":42,"network":{"ip":"192.0.2.1"}}"""),
            "/door_state.fcgi" => (doorStatus, """{"door":{"open":1},"detail":"door-marker"}"""),
            _ => throw new InvalidOperationException("Unexpected route")
        };
        var model = Model<HardwareStatusViewModel>(await CreateController(scenario).Status());

        Assert.Empty(model.ErrorMessage);
        Assert.Equal("Online", model.HardwareStatus.Status);
        Assert.Equal("42", model.HardwareStatus.DeviceId);
        Assert.Equal("192.0.2.1", model.HardwareStatus.IpAddress);
        Assert.Equal(expected, model.HardwareStatus.DoorOpen);
        if (expected == null)
            Assert.DoesNotContain("door-marker", model.HardwareStatus.RawJson);
        Assert.Equal(new[] { "/door_state.fcgi", "/system_information.fcgi" },
            scenario.Handler.Requests.Select(r => new Uri(r.Url).AbsolutePath).Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Gpio_reads_each_pin_once_and_omits_failed_responses(bool partial)
    {
        var scenario = new DeviceScenario();
        scenario.Handler.Respond = request =>
        {
            using var payload = JsonDocument.Parse(request.Body);
            return payload.RootElement.GetProperty("gpio").GetInt32() switch
            {
                1 when partial => (HttpStatusCode.OK, """{"enabled":1,"in":1,"value":1,"pin":"A"}"""),
                2 when partial => (HttpStatusCode.OK, """{"enabled":0,"in":0,"value":0}"""),
                _ => (HttpStatusCode.BadRequest, """{"error":"internal-marker"}""")
            };
        };

        var model = Model<GpioStateViewModel>(await CreateController(scenario).Gpio());
        var pins = scenario.Handler.Requests.Select(request =>
        {
            Assert.Equal("/gpio_state.fcgi", new Uri(request.Url).AbsolutePath);
            using var json = JsonDocument.Parse(request.Body);
            return json.RootElement.GetProperty("gpio").GetInt32();
        });
        Assert.Equal(Enumerable.Range(1, 8), pins.Order());
        Assert.DoesNotContain("internal-marker", model.GpioState.RawJson);
        if (partial)
        {
            Assert.Empty(model.ErrorMessage);
            Assert.Equal(new KeyValuePair<string, bool>("GPIO 1 (A)", true), Assert.Single(model.GpioState.Inputs));
            Assert.Equal(new KeyValuePair<string, bool>("GPIO 2 [desabilitado]", false), Assert.Single(model.GpioState.Outputs));
        }
        else
        {
            Assert.NotEmpty(model.ErrorMessage);
            Assert.Empty(model.GpioState.Inputs);
            Assert.Empty(model.GpioState.Outputs);
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task Invalid_door_never_dispatches_action(int number)
    {
        var scenario = new DeviceScenario();
        var controller = CreateController(scenario);
        var result = await controller.RelayAction(new() { DoorNumber = number });
        Assert.Equal("Status", Assert.IsType<RedirectToActionResult>(result).ActionName);
        Assert.Equal("danger", controller.TempData["StatusType"]);
        Assert.Empty(scenario.Handler.Requests);
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, """{"success":false,"executed":true}""")]
    [InlineData(HttpStatusCode.OK, """{"executed":false,"executed":true}""")]
    [InlineData(HttpStatusCode.OK, """{"success":"true"}""")]
    [InlineData(HttpStatusCode.OK, """{"error":"private-marker"}""")]
    [InlineData(HttpStatusCode.OK, "[]")]
    [InlineData(HttpStatusCode.OK, "{")]
    [InlineData(HttpStatusCode.OK, "")]
    [InlineData(HttpStatusCode.Accepted, "{}")]
    public async Task Relay_does_not_confirm_negative_or_inconclusive_response(HttpStatusCode status, string payload)
    {
        var scenario = new DeviceScenario();
        scenario.Handler.EnqueueJson(payload, status);
        var controller = CreateController(scenario);
        await controller.RelayAction(new() { DoorNumber = 3 });
        Assert.Equal("danger", controller.TempData["StatusType"]);
        var message = Assert.IsType<string>(controller.TempData["StatusMessage"]);
        Assert.Contains("antes de repetir", message);
        Assert.DoesNotContain("private-marker", message);
        Assert.Single(scenario.Handler.Requests);
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, "success")]
    [InlineData(HttpStatusCode.BadRequest, "danger")]
    public async Task Relay_targets_only_requested_door_and_reports_outcome(HttpStatusCode status, string expected)
    {
        var scenario = new DeviceScenario();
        scenario.Handler.EnqueueJson("""{"detail":"internal-marker"}""", status);
        var controller = CreateController(scenario);
        var result = await controller.RelayAction(new() { DoorNumber = 3 });
        Assert.Equal("Status", Assert.IsType<RedirectToActionResult>(result).ActionName);
        Assert.Equal(expected, controller.TempData["StatusType"]);
        Assert.DoesNotContain("internal-marker", Assert.IsType<string>(controller.TempData["StatusMessage"]));
        var request = Assert.Single(scenario.Handler.Requests);
        Assert.Equal("POST", request.Method);
        Assert.Equal("/execute_actions.fcgi", new Uri(request.Url).AbsolutePath);
        using var body = JsonDocument.Parse(request.Body);
        var action = Assert.Single(body.RootElement.GetProperty("actions").EnumerateArray());
        Assert.Equal("door", action.GetProperty("action").GetString());
        Assert.Equal("door=3", action.GetProperty("parameters").GetString());
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, "success")]
    [InlineData(HttpStatusCode.BadRequest, "danger")]
    public async Task Validation_sends_synthetic_bytes_and_only_displays_success_body(HttpStatusCode status, string expected)
    {
        var scenario = new DeviceScenario();
        const string response = """{"valid":true}""";
        scenario.Handler.EnqueueJson(response, status);
        byte[] bytes = [0, 255, 17, 42];
        using var stream = new MemoryStream(bytes);
        var input = new BiometryValidationViewModel
        {
            BiometryFile = new FormFile(stream, 0, bytes.Length, "BiometryFile", "test.bin")
        };
        var result = await CreateController(scenario).ValidateBiometry(input);
        Assert.Same(input, Model<BiometryValidationViewModel>(result));
        Assert.Equal(expected, input.ResultStatusType);
        Assert.Equal(status == HttpStatusCode.OK ? response : string.Empty, input.ResponseJson);
        var request = Assert.Single(scenario.Handler.Requests);
        Assert.Equal("/is_valid_biometry.fcgi", new Uri(request.Url).AbsolutePath);
        Assert.Equal("application/octet-stream", request.ContentType);
        Assert.Equal(bytes, request.BodyBytes);
    }
}
