using System.Net;
using Integracao.ControlID.PoC.ViewModels.Auth;
using Integracao.ControlID.PoC.ViewModels.Hardware;
using Integracao.ControlID.PoC.ViewModels.System;

namespace Integracao.ControlID.PoC.Tests.Frontend;

public sealed partial class RazorComponentTests
{
    [Theory]
    [InlineData("success", "success", "success")]
    [InlineData("warning", "warning", "warning")]
    [InlineData("danger", "danger", "danger")]
    [InlineData(" ", "danger", "neutral")]
    public async Task System_action_distinguishes_alert_and_badge_fallbacks(string status, string alert, string badge)
    {
        var html = await RenderAsync("System/ActionResult", new SystemActionResultViewModel
        {
            StatusType = status,
            Message = "<fixture-action>"
        });

        Assert.Contains($"alert alert-{alert}", html);
        Assert.Contains($"app-chip--{badge}\"", html);
        Assert.Contains("<strong>&lt;fixture-action&gt;</strong>", html);
    }

    [Theory]
    [InlineData(" ", "O contexto autenticado foi removido")]
    [InlineData("<fixture-logout>", "&lt;fixture-logout&gt;")]
    public async Task Logout_uses_default_or_encoded_message(string message, string expected)
    {
        var html = await RenderAsync("Auth/Logout", new LogoutViewModel { Message = message });

        Assert.Contains($"<p>{expected}", html);
        Assert.Contains("Fazer login novamente", html);
        Assert.Contains("Voltar ao painel", html);
    }

    [Fact]
    public async Task Credential_error_preserves_login_but_never_repopulates_password()
    {
        var model = new SystemLoginCredentialsViewModel
        {
            Login = "fixture-login",
            Password = Guid.NewGuid().ToString("N"),
            ErrorMessage = "<fixture-error>"
        };
        var html = await RenderAsync("System/LoginCredentials", model);

        Assert.Contains("method=\"post\"", html);
        Assert.Contains("__RequestVerificationToken", html);
        Assert.Contains("autocomplete=\"off\"", html);
        Assert.Contains("value=\"fixture-login\"", html);
        Assert.Contains("type=\"password\"", html);
        Assert.DoesNotContain(model.Password, html);
        Assert.Contains("alert-danger\">&lt;fixture-error&gt;", html);
        Assert.DoesNotContain("system-login-credentials-response", html);
    }

    [Theory]
    [InlineData("success", "success", "success")]
    [InlineData("", "info", "neutral")]
    public async Task Credential_result_expands_http_status_with_matching_feedback(string status, string alert, string tone)
    {
        var html = await RenderAsync("System/LoginCredentials", new SystemLoginCredentialsViewModel
        {
            ResultMessage = "fixture-updated",
            ResultStatusType = status,
            ResponseJson = "HTTP 204"
        });

        Assert.Contains($"alert-{alert}\">fixture-updated", html);
        Assert.Contains($"app-chip--{tone}\"", html);
        Assert.Contains("<details class=\"raw-panel\" open", html);
        Assert.Contains("id=\"system-login-credentials-response\"", html);
        Assert.Contains(">HTTP 204</pre>", html);
    }

    [Fact]
    public async Task Door_query_keeps_filter_and_separates_summary_from_encoded_response()
    {
        var html = await RenderAsync("Hardware/DoorState", new DoorStateViewModel
        {
            DoorNumber = 7,
            Summary = "fixture-door-open",
            ResponseJson = """{"door":"<fixture-door>"}"""
        });

        Assert.Contains("method=\"get\"", html);
        Assert.Contains("name=\"DoorNumber\"", html);
        Assert.Contains("value=\"7\"", html);
        Assert.Contains("Consultar todas", html);
        Assert.Contains("fixture-door-open", html);
        Assert.DoesNotContain("Nenhuma leitura", html);
        Assert.Contains("id=\"hardware-door-state-response\"", html);
        Assert.Contains("&lt;fixture-door&gt;", html);
    }

    [Fact]
    public async Task Door_query_failure_does_not_present_a_reading()
    {
        var html = await RenderAsync("Hardware/DoorState", new DoorStateViewModel { ErrorMessage = "<offline>" });

        Assert.Contains("alert-danger\">&lt;offline&gt;", html);
        Assert.Contains("Nenhuma leitura realizada", html);
        Assert.DoesNotContain("hardware-door-state-response", html);
    }

    [Fact]
    public async Task Relay_command_shows_selected_door_and_requires_protected_post()
    {
        var html = await RenderAsync("Hardware/RelayAction", new RelayActionViewModel { DoorNumber = 8 });

        Assert.Contains("<strong>8</strong>", html);
        Assert.Contains("method=\"post\"", html);
        Assert.Contains("__RequestVerificationToken", html);
        Assert.Contains("name=\"DoorNumber\"", html);
        Assert.Contains("min=\"1\"", html);
        Assert.Contains("value=\"8\"", html);
        Assert.Contains("Cancelar", html);
    }

    [Theory]
    [InlineData(true, false, "Sim", "Não")]
    [InlineData(false, true, "Não", "Sim")]
    [InlineData(null, null, "-", "-")]
    public async Task Hardware_status_distinguishes_unknown_from_negative_signals(
        bool? door, bool? tamper, string doorLabel, string tamperLabel)
    {
        var html = WebUtility.HtmlDecode(await RenderAsync("Hardware/Status", new HardwareStatusViewModel
        {
            HardwareStatus = new()
            {
                DoorOpen = door,
                Tamper = tamper,
                RawJson = door.HasValue ? """{"source":"fixture-status"}""" : "",
                RetrievedAt = door.HasValue ? DateTime.UnixEpoch : null
            }
        }));

        Assert.Contains($"Porta aberta</dt><dd class=\"col-sm-9\">{doorLabel}</dd>", html);
        Assert.Contains($"Violação (tamper)</dt><dd class=\"col-sm-9\">{tamperLabel}</dd>", html);
        Assert.Contains("Recarregar LEDs", html);
        Assert.Contains("__RequestVerificationToken", html);
        if (door.HasValue)
        {
            Assert.Contains("id=\"hardware-status-raw\"", html);
            Assert.Contains("fixture-status", html);
            Assert.Contains(DateTime.UnixEpoch.ToString("dd/MM/yyyy HH:mm"), html);
        }
        else
            Assert.DoesNotContain("hardware-status-raw", html);
    }

    [Fact]
    public async Task Missing_hardware_readings_hide_controls_and_do_not_imply_empty_channels()
    {
        var status = await RenderAsync("Hardware/Status", new HardwareStatusViewModel
        {
            HardwareStatus = null!,
            ErrorMessage = "<status-error>"
        });
        var gpio = await RenderAsync("Hardware/Gpio", new GpioStateViewModel
        {
            GpioState = null!,
            ErrorMessage = "<gpio-error>"
        });

        Assert.Contains("alert-danger\">&lt;status-error&gt;", status);
        Assert.DoesNotContain("Recarregar LEDs", status);
        Assert.Contains("alert-danger\">&lt;gpio-error&gt;", gpio);
        Assert.DoesNotContain("Nenhuma entrada", gpio);
        Assert.DoesNotContain("Nenhuma saída", gpio);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Gpio_empty_or_missing_collections_show_channel_placeholders(bool missing)
    {
        var html = await RenderAsync("Hardware/Gpio", new GpioStateViewModel
        {
            GpioState = new() { Inputs = missing ? null! : new(), Outputs = missing ? null! : new() }
        });

        Assert.Contains("Nenhuma entrada encontrada.", html);
        Assert.Contains("Nenhuma saída encontrada.", html);
        Assert.DoesNotContain("hardware-gpio-raw", html);
    }

    [Fact]
    public async Task Gpio_pairs_each_channel_with_its_actual_signal()
    {
        var html = await RenderAsync("Hardware/Gpio", new GpioStateViewModel
        {
            GpioState = new()
            {
                Inputs = { ["<in1>"] = true, ["in2"] = false },
                Outputs = { ["out1"] = false, ["out2"] = true },
                RetrievedAt = DateTime.UnixEpoch,
                RawJson = """{"source":"<fixture-gpio>"}"""
            }
        });

        Assert.Contains("&lt;in1&gt;</span><strong>Ativo</strong>", html);
        Assert.Contains("in2</span><strong>Inativo</strong>", html);
        Assert.Contains("out1</span><strong>Inativo</strong>", html);
        Assert.Contains("out2</span><strong>Ativo</strong>", html);
        Assert.Contains("id=\"hardware-gpio-raw\"", html);
        Assert.Contains("&lt;fixture-gpio&gt;", html);
    }

    [Fact]
    public async Task Biometry_upload_error_keeps_protected_multipart_retry_without_response()
    {
        var html = await RenderAsync("Hardware/ValidateBiometry", new BiometryValidationViewModel
        {
            ErrorMessage = "<missing-file>"
        });

        Assert.Contains("method=\"post\"", html);
        Assert.Contains("__RequestVerificationToken", html);
        Assert.Contains("enctype=\"multipart/form-data\"", html);
        Assert.Contains("type=\"file\"", html);
        Assert.Contains("name=\"BiometryFile\"", html);
        Assert.Contains("alert-danger\">&lt;missing-file&gt;", html);
        Assert.DoesNotContain("hardware-validate-biometry-response", html);
    }

    [Theory]
    [InlineData("warning", "warning", "warning")]
    [InlineData(" ", "info", "neutral")]
    public async Task Biometry_result_separates_feedback_from_encoded_diagnostics(string status, string alert, string tone)
    {
        var html = await RenderAsync("Hardware/ValidateBiometry", new BiometryValidationViewModel
        {
            ResultStatusType = status,
            ResultMessage = "fixture-result",
            ResponseJson = """{"reason":"<fixture-format>"}"""
        });

        Assert.Contains($"alert-{alert}\">fixture-result", html);
        Assert.Contains($"app-chip--{tone}\"", html);
        Assert.Contains("id=\"hardware-validate-biometry-response\"", html);
        Assert.Contains("&lt;fixture-format&gt;", html);
        Assert.DoesNotContain("<fixture-format>", html);
    }
}
