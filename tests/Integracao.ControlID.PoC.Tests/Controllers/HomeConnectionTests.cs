using System.Net;
using Integracao.ControlID.PoC.Controllers;
using Integracao.ControlID.PoC.Models.ControlIDApi;
using Integracao.ControlID.PoC.Services.ControlIDApi;
using Integracao.ControlID.PoC.Services.Navigation;
using Integracao.ControlID.PoC.Services.Security;
using Integracao.ControlID.PoC.Tests.TestSupport;
using Integracao.ControlID.PoC.ViewModels.Shared;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Routing;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Integracao.ControlID.PoC.Tests.Controllers;

public class HomeConnectionTests
{
    private const string Previous = "http://previous.invalid";
    private readonly RecordingHttpMessageHandler _handler = new();
    private readonly ConnectionPanelViewModel _panel = new()
    {
        Host = "device.local",
        Scheme = "http",
        Port = 80,
        ReturnUrl = "/Workspace"
    };

    private HomeController Create(IControlIdSystemClient? client = null,
        ILogger<HomeController>? logger = null)
    {
        var context = new DefaultHttpContext();
        context.Features.Set<ISessionFeature>(new TestSessionFeature());
        context.Session.SetString("ControlID_DeviceAddress", Previous);
        var api = OfficialApiTestFactory.Create(context, _handler);
        var navigation = new NavigationCatalogService();
        var controller = new HomeController(logger ?? NullLogger<HomeController>.Instance, api,
            client ?? new ControlIdSystemClient(api), new OfficialApiCatalogService(), null!, null!,
            navigation, new PageShellService(navigation, new ControlIdInputSanitizer()))
        {
            ControllerContext = new ControllerContext { HttpContext = context, RouteData = new RouteData() },
            TempData = new TempDataDictionary(context, new DictionaryTempDataProvider())
        };
        controller.Url = new UrlHelper(controller.ControllerContext);
        return controller;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Missing_return_target_after_invalid_input_goes_to_index_without_switching_device(bool probe)
    {
        using var controller = Create();
        _panel.ReturnUrl = " ";
        _panel.Host = " ";

        var result = probe ? await controller.TestDeviceConnectivity(_panel) : await controller.ConnectToDevice(_panel);

        Assert.Equal("Index", Assert.IsType<RedirectToActionResult>(result).ActionName);
        Assert.Equal(Previous, controller.HttpContext.Session.GetString("ControlID_DeviceAddress"));
        Assert.Empty(_handler.Requests);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task Invalid_connection_rejects_external_return_and_never_sends(bool probe, bool invalidModel)
    {
        using var controller = Create();
        _panel.ReturnUrl = "//external.invalid";
        if (invalidModel)
            controller.ModelState.AddModelError("Host", "Host inválido");
        else
            _panel.Host = " ";

        var result = probe ? await controller.TestDeviceConnectivity(_panel) : await controller.ConnectToDevice(_panel);
        Assert.Equal("Index", Assert.IsType<RedirectToActionResult>(result).ActionName);
        Assert.Equal("danger", controller.TempData["StatusType"]);
        Assert.False(string.IsNullOrWhiteSpace(controller.TempData["StatusMessage"] as string));
        Assert.Empty(_handler.Requests);
        Assert.Equal(Previous, controller.HttpContext.Session.GetString("ControlID_DeviceAddress"));
    }

    [Theory]
    [InlineData(HttpStatusCode.Accepted, """{"product_name":"fixture"}""")]
    [InlineData(HttpStatusCode.OK, """{"product_name":"fixture","error":null}""")]
    [InlineData(HttpStatusCode.OK, """{"product_name":"a","product_name":"b"}""")]
    [InlineData(HttpStatusCode.OK, """{"serial":"123","version":"a","version":"b"}""")]
    [InlineData(HttpStatusCode.OK, """{"version":"1"}""")]
    [InlineData(HttpStatusCode.OK, "[]")]
    [InlineData(HttpStatusCode.OK, "not-json")]
    public async Task Ambiguous_information_never_confirms_communication_or_changes_the_connection(HttpStatusCode status, string json)
    {
        using var controller = Create();
        foreach (var probe in new[] { true, false })
        {
            controller.TempData.Clear();
            _handler.EnqueueJson(json, status);
            var result = probe ? await controller.TestDeviceConnectivity(_panel) : await controller.ConnectToDevice(_panel);
            Assert.Equal(_panel.ReturnUrl, Assert.IsType<RedirectResult>(result).Url);
            Assert.Equal("warning", controller.TempData["StatusType"]);
            Assert.DoesNotContain("fixture", Assert.IsType<string>(controller.TempData["StatusMessage"]));
            Assert.Equal(Previous, controller.HttpContext.Session.GetString("ControlID_DeviceAddress"));
        }
        Assert.Equal(2, _handler.Requests.Count);
    }

    [Theory]
    [InlineData(true, HttpStatusCode.OK, "success")]
    [InlineData(true, HttpStatusCode.BadRequest, "warning")]
    [InlineData(false, HttpStatusCode.BadRequest, "danger")]
    [InlineData(false, HttpStatusCode.OK, "warning")]
    public async Task Probe_or_unidentified_device_never_switches_destination(bool probe, HttpStatusCode status, string tone)
    {
        using var controller = Create();
        _handler.EnqueueJson(probe ? """{"serial":"123"}""" : "{}", status);
        var result = probe ? await controller.TestDeviceConnectivity(_panel) : await controller.ConnectToDevice(_panel);
        Assert.Equal(_panel.ReturnUrl, Assert.IsType<RedirectResult>(result).Url);
        Assert.Single(_handler.Requests);
        Assert.Equal(tone, controller.TempData["StatusType"]);
        Assert.Equal(Previous, controller.HttpContext.Session.GetString("ControlID_DeviceAddress"));
    }

    [Theory]
    [InlineData("""{"serial":0,"device_serial":" ","sn":"19001","firmware_version":"v1"}""", "iDFace", "19001", "v1", "physical-unverified")]
    [InlineData("""{"name":"Local Stub"}""", "Local Stub", "", "", "simulated")]
    [InlineData("""{"name":"other","sn":"11","firmware_version":"old","product_name":"Fixture","serial":"22","version":"new","meta":{"error":null}}""",
        "Fixture", "22", "new", "physical-unverified")]
    [InlineData("""{"device_name":"Teste","serial":"120","version":"v2"}""", "Teste", "120", "v2", "physical-unverified")]
    public async Task Connection_resolves_aliases_and_marks_origin_without_certifying_hardware(
        string json, string name, string serial, string firmware, string origin)
    {
        using var controller = Create();
        _handler.EnqueueJson(json);
        await controller.ConnectToDevice(_panel);
        var session = controller.HttpContext.Session;
        Assert.Equal("success", controller.TempData["StatusType"]);
        Assert.Contains($"(Serial: {(serial.Length == 0 ? "n/d" : serial)})",
            Assert.IsType<string>(controller.TempData["StatusMessage"]));
        Assert.Equal(name, session.GetString("ControlID_DeviceName"));
        Assert.Equal(serial, session.GetString("ControlID_DeviceSerial"));
        Assert.Equal(firmware, session.GetString("ControlID_DeviceFirmware"));
        Assert.Equal(origin, session.GetString("ControlID_ConnectionOrigin"));
        Assert.Equal("device.local", new Uri(session.GetString("ControlID_DeviceAddress")!).Host);
    }

    [Theory]
    [InlineData("não-json")]
    [InlineData("{\"other\":\"ação\"}")]
    public async Task Unexpected_device_response_logs_only_its_utf8_size(string response)
    {
        var log = new RecordingLog<HomeController>(LogLevel.Warning);
        using var controller = Create(logger: log);
        _handler.EnqueueJson(response);
        await controller.ConnectToDevice(_panel);
        Assert.Equal("warning", controller.TempData["StatusType"]);
        var warning = Assert.Single(log.Messages);
        Assert.Contains($"ResponseLength: {System.Text.Encoding.UTF8.GetByteCount(response)} bytes", warning);
        Assert.DoesNotContain(response, warning);
        Assert.DoesNotContain("device.local", warning);
    }

    [Theory]
    [InlineData("network", "Falha de rede")]
    [InlineData("timeout", "Tempo de resposta")]
    [InlineData("other", "Erro ao conectar")]
    public async Task Client_failure_preserves_destination_and_omits_internal_diagnostics(string failure, string message)
    {
        Exception error = failure switch
        {
            "network" => new HttpRequestException("internal-detail"),
            "timeout" => new TaskCanceledException("internal-detail"),
            _ => new FormatException("internal-detail")
        };
        using var controller = Create(new FailedClient(error));
        await controller.ConnectToDevice(_panel);
        Assert.Equal("danger", controller.TempData["StatusType"]);
        var feedback = Assert.IsType<string>(controller.TempData["StatusMessage"]);
        Assert.Contains(message, feedback);
        Assert.DoesNotContain("internal-detail", feedback);
        Assert.Equal(Previous, controller.HttpContext.Session.GetString("ControlID_DeviceAddress"));
    }

    private sealed class FailedClient(Exception error) : IControlIdSystemClient
    {
        public Task<(OfficialApiInvocationResult Result, OfficialApiJsonPayload? Document)> GetInformationAsync(
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<(OfficialApiInvocationResult Result, OfficialApiJsonPayload? Document)> GetInformationDirectAsync(
            string deviceAddress, CancellationToken cancellationToken = default) => throw error;
    }

    [Theory]
    [InlineData(" ", "Equipamento desconhecido")]
    [InlineData("1234", "iDAccess")]
    [InlineData("2042", "iDBlock")]
    [InlineData("X", "Modelo não identificado")]
    public void Serial_hint_uses_only_known_prefixes(string serial, string expected) =>
        Assert.Equal(expected, DeviceModelMapper.GetDeviceNameBySerial(serial));
}
