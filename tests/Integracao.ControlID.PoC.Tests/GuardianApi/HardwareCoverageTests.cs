using System.Net;
using System.Text.Json;
using Integracao.ControlID.PoC.Controllers;
using Integracao.ControlID.PoC.Helpers;
using Integracao.ControlID.PoC.Services.ControlIDApi;
using Integracao.ControlID.PoC.Services.Files;
using Integracao.ControlID.PoC.ViewModels.Hardware;
using Integracao.ControlID.PoC.ViewModels.System;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using static Integracao.ControlID.PoC.Tests.GuardianApi.DeviceScenario;

namespace Integracao.ControlID.PoC.Tests.GuardianApi;

public class HardwareCoverageTests
{
    private static HardwareController Hardware(DeviceScenario scenario) =>
        scenario.Attach(new HardwareController(scenario.Api, new UploadedFileBase64Encoder(),
            NullLogger<HardwareController>.Instance));

    private static SystemController Administration(DeviceScenario scenario) =>
        scenario.Attach(new SystemController(scenario.Api, new ControlIdSystemClient(scenario.Api),
            new UploadedFileBase64Encoder(), NullLogger<SystemController>.Instance));

    [Theory]
    [InlineData(null, """[{"id":1},{"id":2,"open":true}]""", "aberta")]
    [InlineData(2, """{"id":2,"sensor":{},"door":{"open":false}}""", "fechadas")]
    [InlineData(1, """{"open":0}""", "fechadas")]
    [InlineData(3, """{"open":"unknown"}""", "sem um campo")]
    [InlineData(null, "[]", "sem um campo")]
    [InlineData(null, "", "Sem dados")]
    public async Task Door_query_preserves_scope_and_distinguishes_unknown_from_closed(int? door, string json, string summary)
    {
        var scenario = new DeviceScenario();
        scenario.Handler.EnqueueJson(json);
        var model = Model<DoorStateViewModel>(await Hardware(scenario).DoorState(door));

        Assert.Empty(model.ErrorMessage);
        Assert.Equal(door, model.DoorNumber);
        Assert.Contains(summary, model.Summary);
        if (json.Length == 0)
            Assert.Empty(model.ResponseJson);
        else
            Assert.True(JsonElement.DeepEquals(JsonSerializer.Deserialize<JsonElement>(json),
                JsonSerializer.Deserialize<JsonElement>(model.ResponseJson)));

        var request = Assert.Single(scenario.Handler.Requests);
        Assert.Equal("POST", request.Method);
        Assert.Equal("/door_state.fcgi", new Uri(request.Url).AbsolutePath);
        using var body = JsonDocument.Parse(request.Body);
        if (door.HasValue)
            Assert.Equal(door.Value, body.RootElement.GetProperty("door").GetInt32());
        else
            Assert.Empty(body.RootElement.EnumerateObject());
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest, """{"detail":"private-marker"}""")]
    [InlineData(HttpStatusCode.OK, """{"open":0.5}""")]
    public async Task Door_failure_never_claims_a_state(HttpStatusCode status, string response)
    {
        var scenario = new DeviceScenario();
        scenario.Handler.EnqueueJson(response, status);
        var model = Model<DoorStateViewModel>(await Hardware(scenario).DoorState(2));

        Assert.NotEmpty(model.ErrorMessage);
        Assert.DoesNotContain("private-marker", model.ErrorMessage);
        Assert.Empty(model.Summary);
        Assert.Single(scenario.Handler.Requests);
    }

    [Theory]
    [InlineData("{}", """{"open":false}""", "", false, "Fechada")]
    [InlineData("""{"online":"maintenance"}""", "{}", "maintenance", null, "Sem porta reportada")]
    public async Task Status_keeps_mode_separate_from_door_sensor(string info, string state, string mode, bool? open, string label)
    {
        var scenario = new DeviceScenario();
        ConfigureStatus(scenario, HttpStatusCode.OK, info, state);
        var model = Model<HardwareStatusViewModel>(await Hardware(scenario).Status());

        Assert.Empty(model.ErrorMessage);
        Assert.Equal(mode, model.HardwareStatus.Status);
        Assert.Equal(open, model.HardwareStatus.DoorOpen);
        Assert.StartsWith(label, model.HardwareStatus.SensorsInfo);
        AssertPaths(scenario, "/system_information.fcgi", "/door_state.fcgi");
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, "")]
    [InlineData(HttpStatusCode.OK, "[]")]
    [InlineData(HttpStatusCode.BadRequest, """{"detail":"private-marker"}""")]
    public async Task Door_read_cannot_mask_unusable_system_information(HttpStatusCode status, string info)
    {
        var scenario = new DeviceScenario();
        ConfigureStatus(scenario, status, info, """{"open":true}""");

        var model = Model<HardwareStatusViewModel>(await Hardware(scenario).Status());
        Assert.NotEmpty(model.ErrorMessage);
        Assert.DoesNotContain("private-marker", model.ErrorMessage);
        AssertPaths(scenario, "/system_information.fcgi", "/door_state.fcgi");
    }

    [Fact]
    public async Task Gpio_missing_or_non_numeric_flags_do_not_assert_a_live_pin()
    {
        var scenario = new DeviceScenario();
        scenario.Handler.Respond = _ => (HttpStatusCode.OK, """{"in":1,"value":"1"}""");
        var model = Model<GpioStateViewModel>(await Hardware(scenario).Gpio());

        Assert.Empty(model.ErrorMessage);
        Assert.Empty(model.GpioState.Outputs);
        Assert.Equal(8, model.GpioState.Inputs.Count);
        Assert.False(model.GpioState.Inputs["GPIO 1 [desabilitado]"]);
    }

    [Fact]
    public async Task Invalid_gpio_shape_reports_an_error_instead_of_partial_readings()
    {
        var scenario = new DeviceScenario();
        scenario.Handler.EnqueueJson("""{"enabled":1,"in":1,"value":1}""");
        scenario.Handler.EnqueueJson("[]");
        var model = Model<GpioStateViewModel>(await Hardware(scenario).Gpio());

        Assert.NotEmpty(model.ErrorMessage);
        Assert.Empty(model.GpioState.Inputs);
        Assert.Empty(model.GpioState.Outputs);
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, "success")]
    [InlineData(HttpStatusCode.BadRequest, "danger")]
    public async Task Reload_leds_posts_once_without_body(HttpStatusCode status, string expected)
    {
        var scenario = new DeviceScenario();
        scenario.Handler.EnqueueJson("""{"detail":"private-marker"}""", status);
        var controller = Hardware(scenario);
        var redirect = Assert.IsType<RedirectToActionResult>(await controller.RereadLeds());

        Assert.Equal("Status", redirect.ActionName);
        Assert.Equal(expected, controller.TempData["StatusType"]);
        Assert.DoesNotContain("private-marker", Assert.IsType<string>(controller.TempData["StatusMessage"]));
        var request = Assert.Single(scenario.Handler.Requests);
        Assert.Equal("/reread_leds_settings.fcgi", new Uri(request.Url).AbsolutePath);
        Assert.Equal("POST", request.Method);
        Assert.Empty(request.BodyBytes);
    }

    private sealed class UnavailableRequestLifetime : Microsoft.AspNetCore.Http.Features.IHttpRequestLifetimeFeature
    {
        public CancellationToken RequestAborted
        {
            get => throw new ObjectDisposedException("internal-marker");
            set => throw new NotSupportedException();
        }

        public void Abort() => throw new NotSupportedException();
    }

    [Fact]
    public async Task Relay_reports_uncertain_state_without_dispatch_when_request_lifetime_is_unavailable()
    {
        var scenario = new DeviceScenario();
        var controller = Hardware(scenario);
        var form = Model<RelayActionViewModel>(controller.RelayAction());
        form.DoorNumber = 1;
        scenario.Context.Features.Set<Microsoft.AspNetCore.Http.Features.IHttpRequestLifetimeFeature>(
            new UnavailableRequestLifetime());

        var redirect = Assert.IsType<RedirectToActionResult>(await controller.RelayAction(form));
        Assert.Equal("Status", redirect.ActionName);
        Assert.Equal("danger", controller.TempData["StatusType"]);
        Assert.Equal("Não foi possível confirmar o comando. Confira o estado da saída antes de repetir.",
            controller.TempData["StatusMessage"]);
        Assert.Empty(scenario.Handler.Requests);
    }

    [Fact]
    public async Task Invalid_binding_blocks_relay_even_with_a_positive_door()
    {
        var scenario = new DeviceScenario();
        var controller = Hardware(scenario);
        var form = Model<RelayActionViewModel>(controller.RelayAction());
        form.DoorNumber = 1;
        controller.ModelState.AddModelError(nameof(form.DoorNumber), "Invalid input");

        Assert.Equal("Status", Assert.IsType<RedirectToActionResult>(await controller.RelayAction(form)).ActionName);
        Assert.Equal("danger", controller.TempData["StatusType"]);
        Assert.Empty(scenario.Handler.Requests);
    }

    private static FormFile Upload(string name, byte[] bytes) =>
        new(new MemoryStream(bytes), 0, bytes.Length, "fixture", name)
        {
            Headers = new HeaderDictionary(),
            ContentType = "application/octet-stream"
        };

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Missing_or_empty_template_never_dispatches(bool empty)
    {
        var scenario = new DeviceScenario();
        var controller = Hardware(scenario);
        var form = Model<BiometryValidationViewModel>(controller.ValidateBiometry());
        if (empty)
            form.BiometryFile = Upload("template.bin", []);

        var model = Model<BiometryValidationViewModel>(await controller.ValidateBiometry(form));
        Assert.Equal("danger", model.ResultStatusType);
        Assert.Empty(model.ResponseJson);
        Assert.Empty(scenario.Handler.Requests);
    }

    [Fact]
    public async Task Disconnected_account_forms_cannot_submit_credentials()
    {
        var scenario = new DeviceScenario(false);
        var controller = Administration(scenario);
        var login = Model<SystemLoginCredentialsViewModel>(controller.LoginCredentials());
        login.Login = "fixture";
        login.Password = Guid.NewGuid().ToString("N");
        Assert.NotEmpty(Model<SystemLoginCredentialsViewModel>(await controller.LoginCredentials(login)).ErrorMessage!);

        var hash = Model<HashPasswordViewModel>(controller.HashPassword());
        hash.Password = login.Password;
        Assert.Empty(Model<HashPasswordViewModel>(await controller.HashPassword(hash)).Hash);
        Assert.Single(controller.ModelState[string.Empty]!.Errors);
        Assert.Empty(scenario.Handler.Requests);
    }

    [Fact]
    public async Task Missing_session_blocks_vpn_and_certificate_operations()
    {
        var scenario = new DeviceScenario();
        scenario.Api.ClearDeviceSession();
        var controller = Administration(scenario);

        Assert.NotEmpty(Model<SystemVpnViewModel>(await controller.Vpn()).ErrorMessage);
        Assert.NotEmpty(Model<SystemVpnViewModel>(await controller.Vpn(new() { Enabled = true })).ErrorMessage);
        Assert.NotEmpty(Model<SystemVpnViewModel>(await controller.UploadVpnFile(new())).ErrorMessage);
        Assert.NotEmpty(Model<SystemNetworkViewModel>(await controller.UploadSslCertificate(new())).ErrorMessage);
        Assert.Equal("Vpn", Assert.IsType<RedirectToActionResult>(await controller.DownloadVpnFile()).ActionName);
        Assert.Equal("danger", controller.TempData["StatusType"]);
        Assert.Empty(scenario.Handler.Requests);
    }

    [Fact]
    public async Task Biometry_without_response_body_confirms_only_submission()
    {
        var scenario = new DeviceScenario();
        using var handler = scenario.Handler;
        handler.EnqueueResponse(new HttpResponseMessage(HttpStatusCode.NoContent));
        using var controller = Hardware(scenario);
        using var stream = new MemoryStream([1, 2, 3]);
        var form = new BiometryValidationViewModel
        {
            BiometryFile = new FormFile(stream, 0, stream.Length, "BiometryFile", "fixture.bin")
        };

        var model = Model<BiometryValidationViewModel>(await controller.ValidateBiometry(form));

        Assert.Equal("success", model.ResultStatusType);
        Assert.Equal("Biometria enviada para validação com sucesso.", model.ResultMessage);
        Assert.Equal("Operação concluída sem corpo de resposta.", model.ResponseJson);
        Assert.Equal(stream.ToArray(), Assert.Single(handler.Requests).BodyBytes);
    }

    [Theory]
    [InlineData(HttpStatusCode.BadGateway, "{\"network\":{\"ip\":\"untrusted\"}}")]
    [InlineData(HttpStatusCode.OK, "not-json")]
    public async Task Network_form_never_imports_settings_from_unusable_responses(HttpStatusCode status, string body)
    {
        var scenario = new DeviceScenario();
        using var handler = scenario.Handler;
        handler.EnqueueJson(body, status);
        using var controller = Administration(scenario);

        var network = Model<SystemNetworkViewModel>(await controller.Network());

        Assert.Empty(network.IpAddress);
        Assert.Empty(network.Netmask);
        Assert.Empty(network.Gateway);
        Assert.DoesNotContain("untrusted", network.ErrorMessage ?? string.Empty);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task Empty_information_and_invalid_network_shape_produce_view_errors()
    {
        var scenario = new DeviceScenario();
        scenario.Handler.EnqueueJson("");
        scenario.Handler.EnqueueJson("[]");
        var controller = Administration(scenario);

        Assert.Contains("Resposta inesperada", Model<SystemInfoViewModel>(await controller.Info()).ErrorMessage!);
        var network = Model<SystemNetworkViewModel>(await controller.Network());
        Assert.NotEmpty(network.ErrorMessage);
        Assert.Empty(network.IpAddress);
        Assert.Equal(2, scenario.Handler.Requests.Count);
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, "success", "Sem corpo de resposta.")]
    [InlineData(HttpStatusCode.BadRequest, "danger", "")]
    public async Task Confirmed_network_write_distinguishes_empty_success_from_rejection(
        HttpStatusCode status, string expected, string body)
    {
        var scenario = new DeviceScenario();
        scenario.Handler.EnqueueJson(status == HttpStatusCode.OK ? "" : "private-marker", status);
        var input = new SystemNetworkViewModel
        {
            IpAddress = "192.0.2.12",
            Netmask = "255.255.255.0",
            Gateway = "192.0.2.1",
            ConfirmationPhrase = HighImpactOperationGuard.ConfirmNetworkChange
        };
        var model = Model<SystemNetworkViewModel>(await Administration(scenario).Network(input));

        Assert.Equal(expected, model.ResultStatusType);
        Assert.Equal(body, model.LastResponseJson);
        Assert.DoesNotContain("private-marker", model.ResultMessage);
        var request = Assert.Single(scenario.Handler.Requests);
        Assert.Equal("/set_system_network.fcgi", new Uri(request.Url).AbsolutePath);
        using var payload = JsonDocument.Parse(request.Body);
        Assert.Equal(input.IpAddress, payload.RootElement.GetProperty("ip").GetString());
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, "success")]
    [InlineData(HttpStatusCode.BadRequest, "danger")]
    public async Task File_writes_report_outcome_without_echoing_rejections(HttpStatusCode status, string expected)
    {
        var scenario = new DeviceScenario();
        var controller = Administration(scenario);
        string response = status == HttpStatusCode.OK ? "" : "private-marker";
        scenario.Handler.EnqueueJson(response, status);
        var network = Model<SystemNetworkViewModel>(await controller.UploadSslCertificate(new()
        {
            CertificateFile = Upload("device.pem", "-----BEGIN CERTIFICATE-----\nAAAA\n-----END CERTIFICATE-----"u8.ToArray())
        }));
        Assert.Equal(expected, network.ResultStatusType);
        Assert.DoesNotContain("private-marker", network.ResultMessage);
        Assert.DoesNotContain("private-marker", network.LastResponseJson);
        Assert.Equal("/ssl_certificate_change.fcgi", new Uri(Assert.Single(scenario.Handler.Requests).Url).AbsolutePath);

        scenario.Handler.Respond = request => new Uri(request.Url).AbsolutePath switch
        {
            "/set_vpn_file.fcgi" => (status, response),
            "/get_vpn_information.fcgi" => (HttpStatusCode.OK, """{"enabled":"false","login_enabled":"0","login":42}"""),
            "/get_vpn_status.fcgi" => (HttpStatusCode.OK, """{"status":8}"""),
            "/has_vpn_file.fcgi" => (HttpStatusCode.OK, """{"has_file":false}"""),
            _ => throw new InvalidOperationException("Unexpected VPN request.")
        };
        var vpn = Model<SystemVpnViewModel>(await controller.UploadVpnFile(new()
        {
            VpnFile = Upload("client.ovpn", "client\ndev tun\n"u8.ToArray())
        }));
        Assert.Equal(expected, vpn.ResultStatusType);
        Assert.DoesNotContain("private-marker", vpn.ResultMessage);
        Assert.DoesNotContain("private-marker", vpn.LastResponseJson);
        Assert.Equal(8, vpn.StatusCode);
        Assert.False(vpn.HasFile);
        Assert.Equal("42", vpn.Login);
        Assert.False(vpn.LoginEnabled);
        AssertPaths(scenario, "/ssl_certificate_change.fcgi", "/set_vpn_file.fcgi", "/get_vpn_information.fcgi",
            "/get_vpn_status.fcgi", "/has_vpn_file.fcgi");
        Assert.Equal("/set_vpn_file.fcgi", new Uri(scenario.Handler.Requests[1].Url).AbsolutePath);
    }

    [Fact]
    public async Task Invalid_vpn_information_does_not_claim_connected_status()
    {
        var scenario = new DeviceScenario();
        scenario.Handler.Respond = request => new Uri(request.Url).AbsolutePath switch
        {
            "/get_vpn_information.fcgi" => (HttpStatusCode.OK, "[]"),
            "/get_vpn_status.fcgi" => (HttpStatusCode.OK, """{"status":0}"""),
            "/has_vpn_file.fcgi" => (HttpStatusCode.OK, """{"has_file":true}"""),
            _ => throw new InvalidOperationException("Unexpected VPN request.")
        };

        var model = Model<SystemVpnViewModel>(await Administration(scenario).Vpn());
        Assert.NotEmpty(model.ErrorMessage);
        Assert.Null(model.StatusCode);
        Assert.Null(model.HasFile);
        AssertPaths(scenario, "/get_vpn_information.fcgi", "/get_vpn_status.fcgi", "/has_vpn_file.fcgi");
    }

    private static void AssertPaths(DeviceScenario scenario, params string[] expected) =>
        Assert.Equal(expected.Order(StringComparer.Ordinal),
            scenario.Handler.Requests.Select(r => new Uri(r.Url).AbsolutePath).Order(StringComparer.Ordinal));

    private static void ConfigureStatus(DeviceScenario scenario, HttpStatusCode status, string info, string state) =>
        scenario.Handler.Respond = request => new Uri(request.Url).AbsolutePath switch
        {
            "/system_information.fcgi" => (status, info),
            "/door_state.fcgi" => (HttpStatusCode.OK, state),
            _ => throw new InvalidOperationException("Unexpected status request.")
        };
}
