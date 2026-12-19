using System.Net;
using System.Text.Json;
using Integracao.ControlID.PoC.Controllers;
using Integracao.ControlID.PoC.Helpers;
using Integracao.ControlID.PoC.Services.ControlIDApi;
using Integracao.ControlID.PoC.Services.Files;
using Integracao.ControlID.PoC.ViewModels.System;
using Microsoft.AspNetCore.Http;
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
    [InlineData(HttpStatusCode.OK, """{"password":"digest","salt":"nonce"}""", true)]
    [InlineData(HttpStatusCode.OK, "not-json", false)]
    [InlineData(HttpStatusCode.OK, "[]", false)]
    [InlineData(HttpStatusCode.BadRequest, "private-detail", false)]
    public async Task Hash_MapsDeviceResponseOrReportsSafeError(HttpStatusCode status, string json, bool valid)
    {
        var scenario = new DeviceScenario();
        var controller = Create(scenario);
        var input = new HashPasswordViewModel { Password = Guid.NewGuid().ToString("N") };
        scenario.Handler.EnqueueJson(json, status);
        var model = Model<HashPasswordViewModel>(await controller.HashPassword(input));
        var request = Assert.Single(scenario.Handler.Requests);
        Assert.Equal("/user_hash_password.fcgi", new Uri(request.Url).AbsolutePath);
        Assert.DoesNotContain(input.Password, request.Url);
        using var body = JsonDocument.Parse(request.Body);
        Assert.Equal(input.Password, body.RootElement.GetProperty("password").GetString());
        Assert.Equal(valid, controller.ModelState.IsValid);
        Assert.Equal(valid ? "digest" : "", model.Hash);
        Assert.Equal(valid ? "nonce" : "", model.Salt);
        if (!valid)
            Assert.DoesNotContain("private-detail", Assert.Single(controller.ModelState[string.Empty]!.Errors).ErrorMessage);
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, "", "success")]
    [InlineData(HttpStatusCode.OK, "{}", "success")]
    [InlineData(HttpStatusCode.OK, "echo", "success")]
    [InlineData(HttpStatusCode.BadRequest, "private-detail", "danger")]
    public async Task Credentials_OnlyOnePostWithSecretInBody(HttpStatusCode status, string json, string expected)
    {
        var scenario = new DeviceScenario();
        var input = new SystemLoginCredentialsViewModel { Login = "fixture", Password = Guid.NewGuid().ToString("N") };
        scenario.Handler.EnqueueJson(json == "echo" ? JsonSerializer.Serialize(new { password = input.Password }) : json, status);
        var model = Model<SystemLoginCredentialsViewModel>(await Create(scenario).LoginCredentials(input));
        var request = Assert.Single(scenario.Handler.Requests);
        Assert.Equal("POST", request.Method);
        Assert.Equal("/change_login.fcgi", new Uri(request.Url).AbsolutePath);
        Assert.DoesNotContain(input.Password, request.Url);
        using var body = JsonDocument.Parse(request.Body);
        Assert.Equal(input.Login, body.RootElement.GetProperty("login").GetString());
        Assert.Equal(input.Password, body.RootElement.GetProperty("password").GetString());
        Assert.Equal(expected, model.ResultStatusType);
        Assert.DoesNotContain("private-detail", model.ResultMessage);
        Assert.DoesNotContain(input.Password, model.ResponseJson);
        if (expected == "success")
        {
            using var response = JsonDocument.Parse(model.ResponseJson);
            Assert.Single(response.RootElement.EnumerateObject());
            Assert.Equal(200, response.RootElement.GetProperty("status").GetInt32());
        }
    }

    [Fact]
    public async Task InvalidForms_DoNotContactDevice()
    {
        var scenario = new DeviceScenario();
        var controller = Create(scenario);
        controller.ModelState.AddModelError("fixture", "invalid");
        Assert.IsType<ViewResult>(await controller.HashPassword(new()));
        Assert.IsType<ViewResult>(await controller.LoginCredentials(new()));
        Assert.IsType<ViewResult>(await controller.Network(new() { ConfirmationPhrase = HighImpactOperationGuard.ConfirmNetworkChange }));
        Assert.Empty(scenario.Handler.Requests);
    }

    [Fact]
    public async Task Network_ReadsNestedValuesAndHostName()
    {
        var scenario = new DeviceScenario();
        scenario.Handler.EnqueueJson("""
            {"hostname":"fixture","network":{"ip":"192.0.2.2","netmask":"255.255.255.0","gateway":"192.0.2.1"}}
            """);
        var model = Model<SystemNetworkViewModel>(await Create(scenario).Network());
        Assert.Equal("fixture", model.DeviceHostname);
        Assert.Equal("192.0.2.2", model.IpAddress);
        Assert.Equal("255.255.255.0", model.Netmask);
        Assert.Equal("192.0.2.1", model.Gateway);
    }

    private static FormFile FileFixture(string name, byte[] content) =>
        new(new MemoryStream(content), 0, content.Length, "fixture", name)
        {
            Headers = new HeaderDictionary(),
            ContentType = "application/octet-stream"
        };

    [Theory]
    [InlineData("fixture.conf", "config")]
    [InlineData("fixture.ovpn", "config")]
    [InlineData("fixture.ZIP", "zip")]
    [InlineData("invalid.zip", null)]
    [InlineData("invalid.txt", null)]
    [InlineData(null, null)]
    public async Task VpnUpload_ValidatesBeforeSendingAndPreservesBytes(string? fileName, string? fileType)
    {
        var scenario = new DeviceScenario();
        byte[] bytes = fileType == "zip" ? [80, 75, 5, 6, 0] : "client\n"u8.ToArray();
        var input = new SystemVpnViewModel { VpnFile = fileName == null ? null : FileFixture(fileName, bytes) };
        var model = Model<SystemVpnViewModel>(await Create(scenario).UploadVpnFile(input));
        var writes = scenario.Handler.Requests.Where(r => new Uri(r.Url).AbsolutePath == "/set_vpn_file.fcgi");
        if (fileType == null)
        {
            Assert.Empty(writes);
            Assert.Equal("danger", model.ResultStatusType);
            return;
        }
        var request = Assert.Single(writes);
        Assert.Equal("POST", request.Method);
        Assert.Contains($"file_type={fileType}", request.Url);
        Assert.Equal(bytes, request.BodyBytes);
        Assert.Equal("success", model.ResultStatusType);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("fixture.pem", false)]
    [InlineData("fixture.txt", true)]
    [InlineData("fixture.pem", true)]
    public async Task Certificate_RequiresMatchingExtensionAndPemEnvelope(string? name, bool envelope)
    {
        var scenario = new DeviceScenario();
        var bytes = envelope ? "-----BEGIN CERTIFICATE-----\nAAAA\n-----END CERTIFICATE-----"u8.ToArray() : "fixture"u8.ToArray();
        var input = new SystemNetworkViewModel { CertificateFile = name == null ? null : FileFixture(name, bytes) };
        var model = Model<SystemNetworkViewModel>(await Create(scenario).UploadSslCertificate(input));
        if (!envelope || name != "fixture.pem")
        {
            Assert.Empty(scenario.Handler.Requests);
            Assert.Equal("danger", model.ResultStatusType);
            return;
        }
        var request = Assert.Single(scenario.Handler.Requests);
        Assert.Equal("/ssl_certificate_change.fcgi", new Uri(request.Url).AbsolutePath);
        Assert.Equal(bytes, request.BodyBytes);
        Assert.Equal("success", model.ResultStatusType);
    }

    [Theory]
    [InlineData("application/zip", "zip")]
    [InlineData("application/octet-stream", "bin")]
    public async Task VpnDownload_StreamsWithMatchingExtension(string mime, string extension)
    {
        var scenario = new DeviceScenario();
        using var target = new MemoryStream();
        scenario.Context.Response.Body = target;
        byte[] bytes = [80, 75, 3, 4, 0, 255];
        var content = new ByteArrayContent(bytes);
        content.Headers.ContentType = new(mime);
        scenario.Handler.EnqueueResponse(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        Assert.IsType<EmptyResult>(await Create(scenario).DownloadVpnFile());
        var request = Assert.Single(scenario.Handler.Requests);
        Assert.Equal("GET", request.Method);
        Assert.Equal("/get_vpn_file.fcgi", new Uri(request.Url).AbsolutePath);
        Assert.Equal(bytes, target.ToArray());
        Assert.Contains($"openvpn_example.{extension}", scenario.Context.Response.Headers.ContentDisposition.ToString());
    }

    [Fact]
    public async Task VpnDownload_RejectionNeverStreamsErrorBody()
    {
        var scenario = new DeviceScenario();
        using var target = new MemoryStream();
        scenario.Context.Response.Body = target;
        scenario.Handler.EnqueueJson("private-detail", HttpStatusCode.BadRequest);
        var controller = Create(scenario);
        Assert.Equal("Vpn", Assert.IsType<RedirectToActionResult>(await controller.DownloadVpnFile()).ActionName);
        Assert.Equal("danger", controller.TempData["StatusType"]);
        Assert.DoesNotContain("private-detail", Assert.IsType<string>(controller.TempData["StatusMessage"]));
        Assert.Equal(0, target.Length);
    }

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

    [Fact]
    public async Task Vpn_panels_never_echo_unexpected_response_fields()
    {
        var scenario = new DeviceScenario();
        scenario.Handler.EnqueueJson("""{"password":"private-fixture"}""");
        scenario.Handler.EnqueueJson("""{"enabled":true,"login_enabled":false,"password":"private-fixture"}""");
        scenario.Handler.EnqueueJson("""{"status":8,"extra":"private-fixture"}""");
        scenario.Handler.EnqueueJson("""{"has_file":true,"extra":"private-fixture"}""");
        var model = Model<SystemVpnViewModel>(await Create(scenario).Vpn(new() { Enabled = true }));
        foreach (var panel in new[] { model.LastResponseJson, model.InformationJson, model.StatusJson, model.FileStatusJson })
        {
            Assert.NotEmpty(panel);
            Assert.DoesNotContain("private-fixture", panel);
        }
    }

    [Theory]
    [InlineData("true", "false", true)]
    [InlineData("1", "0", true)]
    [InlineData("\"TRUE\"", "\"false\"", true)]
    [InlineData("2", "true", false)]
    [InlineData("true", "\"unknown\"", false)]
    [InlineData("null", "true", false)]
    public async Task Vpn_requires_two_recognized_flags(string enabled, string login, bool confirmed)
    {
        var scenario = new DeviceScenario();
        scenario.Handler.EnqueueJson("{\"enabled\":" + enabled + ",\"login_enabled\":" + login + "}");
        scenario.Handler.EnqueueJson("{}");
        scenario.Handler.EnqueueJson("{}");
        var model = Model<SystemVpnViewModel>(await Create(scenario).Vpn());
        Assert.Equal(confirmed, model.ConfigurationRead);
    }

    [Theory]
    [InlineData("1.5", "0", "1", false, null, null)]
    [InlineData("1", "2147483648", "1", true, null, true)]
    [InlineData("1", "8", "0.5", true, 8, null)]
    public async Task Invalid_vpn_number_preserves_only_state_supported_by_valid_configuration(
        string enabled, string status, string file, bool expectedEnabled, int? expectedStatus, bool? expectedFile)
    {
        var scenario = new DeviceScenario();
        scenario.Handler.EnqueueJson("{\"enabled\":" + enabled + "}");
        scenario.Handler.EnqueueJson("{\"status\":" + status + "}");
        scenario.Handler.EnqueueJson("{\"has_file\":" + file + "}");
        var model = Model<SystemVpnViewModel>(await Create(scenario).Vpn());
        Assert.NotEmpty(model.ErrorMessage);
        Assert.Equal(expectedEnabled, model.Enabled);
        Assert.Equal(expectedStatus, model.StatusCode);
        Assert.Equal(expectedFile, model.HasFile);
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
