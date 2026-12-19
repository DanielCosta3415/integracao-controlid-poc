using System.Net;
using Integracao.ControlID.PoC.Controllers;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;

namespace Integracao.ControlID.PoC.Tests.GuardianApi;

public class SessionResponseTests
{
    [Theory]
    [InlineData("""{"session_is_valid":true}""", true)]
    [InlineData("""{"session_is_valid":-1}""", false)]
    [InlineData("""{"session_is_valid":2}""", false)]
    [InlineData("""{"session_is_valid":null,"valid":true}""", false)]
    [InlineData("""{"sessionIsValid":"unknown","valid":1}""", false)]
    [InlineData("""{"session_is_valid":false,"valid":true}""", false)]
    [InlineData("""{"sessionIsValid":"True"}""", true)]
    [InlineData("""{"sessionIsValid":"false"}""", false)]
    [InlineData("""{"valid":"1"}""", true)]
    [InlineData("""{"valid":"0"}""", false)]
    [InlineData("""{"valid":1}""", true)]
    [InlineData("""{"valid":0}""", false)]
    [InlineData("""{"valid":0.5}""", false)]
    [InlineData("""{"valid":"unknown"}""", false)]
    [InlineData("""{"valid":null}""", false)]
    [InlineData("{}", false)]
    [InlineData("", false)]
    public async Task Validation_requires_an_affirmative_value_and_respects_alias_priority(string body, bool valid)
    {
        var device = new DeviceScenario();
        device.Handler.EnqueueJson(body);
        using var controller = device.Attach(new SessionController(device.Api, NullLogger<SessionController>.Instance));
        var redirect = Assert.IsType<RedirectToActionResult>(await controller.Validate());
        Assert.Equal("Status", redirect.ActionName);
        Assert.Equal("/session_is_valid.fcgi", new Uri(Assert.Single(device.Handler.Requests).Url).AbsolutePath);
        Assert.Equal(valid ? "success" : "danger", controller.TempData["StatusType"]);
        Assert.Equal(valid ? "Sessão válida!" : "Sessão inválida ou expirada.", controller.TempData["StatusMessage"]);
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
    }
}
