using System.Net;
using System.Text.Json;
using Integracao.ControlID.PoC.Controllers;
using Integracao.ControlID.PoC.Helpers;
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

    [Theory]
    [InlineData("0", "Conectado")]
    [InlineData("1", "Falha de autenticação")]
    [InlineData("2", "CA ausente")]
    [InlineData("3", "Falha ao validar CA")]
    [InlineData("4", "Certificado ou chave ausente")]
    [InlineData("5", "Falha no certificado público")]
    [InlineData("6", "Falha na chave privada")]
    [InlineData("7", "Falha TLS")]
    [InlineData("8", "Desconectado")]
    [InlineData("\"9\"", "Tentando conectar")]
    [InlineData("10", "Sem conexão de rede")]
    [InlineData("999", "Status não identificado")]
    [InlineData("null", "Status não identificado")]
    public async Task Vpn_reports_status_without_assuming_an_unknown_connection(string status, string label)
    {
        var scenario = new DeviceScenario();
        scenario.Handler.EnqueueJson("""{"enabled":true,"login_enabled":"1"}""");
        scenario.Handler.EnqueueJson("{\"status\":" + status + "}");
        scenario.Handler.EnqueueJson("""{"has_file":1}""");
        var model = Model<SystemVpnViewModel>(await Create(scenario).Vpn());
        Assert.Equal(label, model.StatusDescription);
        Assert.True(model.Enabled);
        Assert.True(model.LoginEnabled);
        Assert.True(model.HasFile);
        Assert.Equal(3, scenario.Handler.Requests.Count);
    }

    [Theory]
    [InlineData("false", false, "false", false)]
    [InlineData("1", true, "0", false)]
    [InlineData("0", false, "true", true)]
    [InlineData("\"TRUE\"", true, "null", null)]
    [InlineData("null", false, "\"unknown\"", null)]
    public async Task Vpn_handles_legacy_flags(string enabled, bool expected, string file, bool? present)
    {
        var scenario = new DeviceScenario();
        scenario.Handler.EnqueueJson("{\"enabled\":" + enabled + "}");
        scenario.Handler.EnqueueJson("{}");
        scenario.Handler.EnqueueJson("{\"has_file\":" + file + "}");
        var model = Model<SystemVpnViewModel>(await Create(scenario).Vpn());
        Assert.Equal(expected, model.Enabled);
        Assert.False(model.LoginEnabled);
        Assert.Equal(present, model.HasFile);
        Assert.Null(model.StatusCode);
    }

    [Theory]
    [InlineData(true, HttpStatusCode.OK, "success")]
    [InlineData(false, HttpStatusCode.BadRequest, "danger")]
    [InlineData(false, HttpStatusCode.OK, "success")]
    public async Task Vpn_sends_credentials_only_for_enabled_login(bool enabled, HttpStatusCode response, string outcome)
    {
        var scenario = new DeviceScenario();
        scenario.Handler.EnqueueJson("{}", response);
        var model = new SystemVpnViewModel { LoginEnabled = enabled, Login = "fixture", Password = Guid.NewGuid().ToString() };
        var result = Model<SystemVpnViewModel>(await Create(scenario).Vpn(model));
        Assert.Equal(outcome, result.ResultStatusType);
        using var payload = JsonDocument.Parse(scenario.Handler.Requests.First().Body);
        Assert.Equal(enabled, payload.RootElement.TryGetProperty("login", out _));
        Assert.Equal(enabled, payload.RootElement.TryGetProperty("password", out _));
    }

    [Theory]
    [InlineData(false, "fixture", false)]
    [InlineData(true, "", false)]
    [InlineData(true, "fixture", true)]
    public async Task Network_sends_only_explicit_custom_hostname(bool enabled, string hostname, bool included)
    {
        var scenario = new DeviceScenario();
        scenario.Handler.EnqueueJson("""{"hostname":"initial","network":{"ip":"192.0.2.1","netmask":"255.255.255.0","gateway":"192.0.2.2"}}""");
        var controller = Create(scenario);
        var model = Model<SystemNetworkViewModel>(await controller.Network());
        Assert.Equal("192.0.2.1", model.IpAddress);
        Assert.Equal("initial", model.DeviceHostname);
        model.DeviceHostname = hostname;
        model.CustomHostnameEnabled = enabled;
        model.ConfirmationPhrase = HighImpactOperationGuard.ConfirmNetworkChange;
        Assert.Equal("success", Model<SystemNetworkViewModel>(await controller.Network(model)).ResultStatusType);
        using var payload = JsonDocument.Parse(scenario.Handler.Requests.Last().Body);
        Assert.Equal(included, payload.RootElement.TryGetProperty("device_hostname", out _));
    }

    [Theory]
    [InlineData(HttpStatusCode.OK)]
    [InlineData(HttpStatusCode.BadRequest)]
    public async Task Confirmed_commands_report_device_rejection_without_retry(HttpStatusCode status)
    {
        var scenario = new DeviceScenario();
        var controller = Create(scenario);
        var commands = new (Func<Task<IActionResult>> Execute, string Success, string Endpoint)[]
        {
            (() => controller.Reset(HighImpactOperationGuard.ConfirmReboot), "success", "reboot"),
            (controller.SetDateTime, "success", "set_system_time"),
            (() => controller.FactoryReset(true, HighImpactOperationGuard.ConfirmFactoryReset), "warning", "reset_to_factory_default"),
            (() => controller.RebootRecovery(HighImpactOperationGuard.ConfirmRebootRecovery), "warning", "reboot_recovery"),
            (() => controller.DeleteAdmins(HighImpactOperationGuard.ConfirmDeleteAdmins), "warning", "delete_admins")
        };
        foreach (var command in commands)
        {
            var before = scenario.Handler.Requests.Count;
            scenario.Handler.EnqueueJson("{}", status);
            controller.TempData.Clear();
            Assert.Equal("Info", Assert.IsType<RedirectToActionResult>(await command.Execute()).ActionName);
            Assert.Equal(status == HttpStatusCode.OK ? command.Success : "danger", controller.TempData["StatusType"]);
            Assert.Equal(before + 1, scenario.Handler.Requests.Count);
            var sent = scenario.Handler.Requests.Last();
            Assert.Equal("POST", sent.Method);
            Assert.Equal($"/{command.Endpoint}.fcgi", new Uri(sent.Url).AbsolutePath);
            if (command.Endpoint == "reset_to_factory_default")
            {
                using var body = JsonDocument.Parse(sent.Body);
                Assert.True(body.RootElement.GetProperty("keep_network_info").GetBoolean());
            }
            else if (command.Endpoint == "set_system_time")
            {
                using var body = JsonDocument.Parse(sent.Body);
                var time = body.RootElement;
                _ = new DateTime(time.GetProperty("year").GetInt32(), time.GetProperty("month").GetInt32(),
                    time.GetProperty("day").GetInt32(), time.GetProperty("hour").GetInt32(),
                    time.GetProperty("minute").GetInt32(), time.GetProperty("second").GetInt32());
            }
            else
                Assert.Empty(sent.BodyBytes);
        }
    }
}
