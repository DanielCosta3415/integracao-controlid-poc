using System.Net;
using Integracao.ControlID.PoC.Controllers;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;

namespace Integracao.ControlID.PoC.Tests.GuardianApi;

public class SessionResponseTests
{
    [Theory]
    [InlineData("""{"session_is_valid":true}""", true)]
    [InlineData("""{"session_is_valid":true,"error":"synthetic_failure"}""", null)]
    [InlineData("""{"error":"synthetic_failure","session_is_valid":false}""", null)]
    [InlineData("""{"valid":1,"error":null}""", null)]
    [InlineData("""{"sessionIsValid":"false","error":{"code":1}}""", null)]
    [InlineData("""{"metadata":{"error":"unrelated"},"session_is_valid":true}""", true)]
    [InlineData("""{"session_is_valid":true,"session_is_valid":false}""", null)]
    [InlineData("""{"valid":false,"valid":true}""", null)]
    [InlineData("""{"session_is_valid":-1}""", null)]
    [InlineData("""{"session_is_valid":2}""", null)]
    [InlineData("""{"session_is_valid":null,"valid":true}""", null)]
    [InlineData("""{"sessionIsValid":"unknown","valid":1}""", null)]
    [InlineData("""{"session_is_valid":false,"valid":true}""", false)]
    [InlineData("""{"sessionIsValid":"True"}""", true)]
    [InlineData("""{"sessionIsValid":"false"}""", false)]
    [InlineData("""{"valid":"1"}""", true)]
    [InlineData("""{"valid":"0"}""", false)]
    [InlineData("""{"valid":1}""", true)]
    [InlineData("""{"valid":0}""", false)]
    [InlineData("""{"valid":0.5}""", null)]
    [InlineData("""{"valid":"unknown"}""", null)]
    [InlineData("""{"valid":null}""", null)]
    [InlineData("{}", null)]
    [InlineData("", null)]
    public async Task Validation_requires_an_affirmative_value_and_respects_alias_priority(string body, bool? valid)
    {
        var device = new DeviceScenario();
        device.Handler.EnqueueJson(body);
        using var controller = device.Attach(new SessionController(device.Api, NullLogger<SessionController>.Instance));
        var redirect = Assert.IsType<RedirectToActionResult>(await controller.Validate());
        Assert.Equal("Status", redirect.ActionName);
        Assert.Equal("/session_is_valid.fcgi", new Uri(Assert.Single(device.Handler.Requests).Url).AbsolutePath);
        Assert.Equal(valid == true ? "success" : "danger", controller.TempData["StatusType"]);
        Assert.Equal(valid switch
        {
            true => "Sessão válida!",
            false => "Sessão inválida ou expirada.",
            null => "Não foi possível confirmar a validade da sessão. Verifique a resposta do equipamento e tente novamente."
        }, controller.TempData["StatusMessage"]);
        Assert.Equal(valid != false, device.Api.TryGetConnection(out _, out _));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PendingValidation_NeitherConfirmsNorDiscardsSession(bool flag)
    {
        var device = new DeviceScenario();
        device.Handler.EnqueueJson(flag ? """{"session_is_valid":true}""" : """{"session_is_valid":false}""", HttpStatusCode.Accepted);
        using var controller = device.Attach(new SessionController(device.Api, NullLogger<SessionController>.Instance));
        await controller.Validate();
        Assert.Equal("danger", controller.TempData["StatusType"]);
        Assert.Contains("Não foi possível confirmar", Assert.IsType<string>(controller.TempData["StatusMessage"]));
        Assert.Equal("test-session", device.Api.GetSessionString());
        Assert.Single(device.Handler.Requests);
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest, "Falha ao validar")]
    [InlineData(HttpStatusCode.OK, "Erro ao validar")]
    public async Task Rejected_or_non_object_reply_never_confirms_session(HttpStatusCode status, string prefix)
    {
        var device = new DeviceScenario();
        device.Handler.EnqueueJson("""["response-marker"]""", status);
        using var controller = device.Attach(new SessionController(device.Api, NullLogger<SessionController>.Instance));
        Assert.IsType<RedirectToActionResult>(await controller.Validate());
        Assert.Equal("danger", controller.TempData["StatusType"]);
        var message = Assert.IsType<string>(controller.TempData["StatusMessage"]);
        Assert.StartsWith(prefix, message);
        Assert.DoesNotContain("response-marker", message);
        Assert.DoesNotContain("test-session", message);
        Assert.True(device.Api.TryGetConnection(out _, out _));
    }
}
